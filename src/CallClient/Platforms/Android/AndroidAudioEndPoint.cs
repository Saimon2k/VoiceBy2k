using System.Net;
using Android.Content;
using Android.Media;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using AndroidLog = Android.Util.Log;
using SipAudioFormat = SIPSorceryMedia.Abstractions.AudioFormat;

namespace CallClient.Audio;

/// <summary>
/// Аудио-эндпоинт для Android: микрофон + динамик, формат G.711 PCMU (µ-law) 8 кГц / моно / 16 бит.
/// Реализует <see cref="IAudioEndPoint"/> из SIPSorceryMedia.Abstractions — готового Android-эндпоинта
/// в пакетах SIPSorcery нет, поэтому захват/воспроизведение сделаны напрямую на AudioRecord/AudioTrack.
///
/// Поток данных:
///   AudioRecord (PCM16) -> MuLawEncoder -> OnAudioSourceEncodedSample(160 units, 160 байт PCMU) -> pc.SendAudio
///   pc.OnAudioFrameReceived -> GotEncodedMediaFrame -> MuLawDecoder -> AudioTrack.
///
/// 20 мс кадра при 8 кГц = 160 сэмплов = 320 байт PCM16 = 160 байт PCMU (RTP timestamp units = 160).
///
/// Владение ресурсами: нативный AudioRecord освобождает только сам цикл захвата (в finally),
/// потому что только он знает, что блокирующий Read() действительно вернулся. CloseAudio() лишь
/// просит цикл остановиться и ждёт его завершения.
/// </summary>
public sealed class AndroidAudioEndPoint : IAudioEndPoint, IDisposable
{
    private const string LogTag = "VoiceBy2k.AudioEndPoint";

    private const int SampleRate = 8000;
    private const int FrameMilliseconds = 20;
    private const int FrameSamples = SampleRate * FrameMilliseconds / 1000; // 160
    private const int FrameBytes = FrameSamples * sizeof(short);            // 320

    /// <summary>Длительность кадра в единицах RTP-таймстампа: 20 мс @ 8 кГц = 160.</summary>
    private const uint RtpUnitsPerFrame = FrameSamples;

    /// <summary>
    /// Сколько 20-мс кадров держим в буфере аудио-устройства (3 = 60 мс).
    /// Меньше — лучше задержка; больше — устойчивее к jitter, но AudioTrack.Write блокирует
    /// RTP-поток, поэтому 60 мс разумный компромисс для MVP.
    /// </summary>
    private const int BufferedFrames = 3;

    private static readonly SipAudioFormat PcmuFormat = new(SDPWellKnownMediaFormatsEnum.PCMU);

    private readonly object _sourceLock = new();
    private readonly object _sinkLock = new();

    /// <summary>Защищает общий буфер декодирования и запись в AudioTrack от гонки с CloseAudioSink().</summary>
    private readonly object _playbackLock = new();

    private readonly short[] _captureSamples = new short[FrameSamples];
    private readonly short[] _playbackSamples = new short[FrameSamples * 8];

    private SipAudioFormat _sourceFormat = PcmuFormat;
    private SipAudioFormat _sinkFormat = PcmuFormat;
    private Func<SipAudioFormat, bool>? _sourceFormatFilter;
    private Func<SipAudioFormat, bool>? _sinkFormatFilter;

    private AudioRecord? _audioRecord;
    private AudioTrack? _audioTrack;
    private AudioManager? _audioManager;

    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;

    private volatile bool _isSourcePaused;
    private volatile bool _isSinkPaused;

    /// <summary>true, если мы реально переключили AudioManager в разговорный режим (чтобы не сбрасывать чужой).</summary>
    private bool _audioModeEntered;

    private int _disposed; // 0/1, меняется через Interlocked

    // --- IAudioSource события -------------------------------------------------

    public event EncodedSampleDelegate? OnAudioSourceEncodedSample;

    public event Action<EncodedAudioFrame>? OnAudioSourceEncodedFrameReady;

    public event SourceErrorDelegate? OnAudioSourceError;

    public event RawAudioSampleDelegate? OnAudioSourceRawSample;

    // --- IAudioSink события ---------------------------------------------------

    public event SourceErrorDelegate? OnAudioSinkError;

    // --- IAudioSource: форматы ------------------------------------------------

    /// <summary>Единственный формат, который мы умеем и отдавать, и принимать: PCMU (G.711 µ-law, 8 кГц).</summary>
    public List<SipAudioFormat> GetAudioSourceFormats() =>
        ApplyFilter(new List<SipAudioFormat> { PcmuFormat }, _sourceFormatFilter);

    public void SetAudioSourceFormat(SipAudioFormat audioFormat)
    {
        if (audioFormat.Codec != AudioCodecsEnum.PCMU)
        {
            RaiseSourceError($"Неподдерживаемый формат источника: {audioFormat.Codec}. Ожидается PCMU.");
            return;
        }

        _sourceFormat = audioFormat;
        LogInfo($"Формат источника: {_sourceFormat.Codec}, {_sourceFormat.ClockRate} Гц");
    }

    // --- IAudioSink: форматы --------------------------------------------------

    /// <summary>Формат приёмника тот же: PCMU. PCMA сознательно не предлагаем, пока не умеем A-law-кодирование.</summary>
    public List<SipAudioFormat> GetAudioSinkFormats() =>
        ApplyFilter(new List<SipAudioFormat> { PcmuFormat }, _sinkFormatFilter);

    public void SetAudioSinkFormat(SipAudioFormat audioFormat)
    {
        if (audioFormat.Codec != AudioCodecsEnum.PCMU)
        {
            RaiseSinkError($"Неподдерживаемый формат приёмника: {audioFormat.Codec}. Ожидается PCMU.");
            return;
        }

        _sinkFormat = audioFormat;
        LogInfo($"Формат приёмника: {_sinkFormat.Codec}, {_sinkFormat.ClockRate} Гц");
    }

    // --- IAudioSource / IAudioSink: общее ------------------------------------

    /// <summary>
    /// Ограничение списка форматов (SIPSorcery вызывает его при согласовании). Если фильтр отсекает
    /// все форматы — возвращаем пустой список, чтобы согласование честно упало, а не взять формат,
    /// который мы не умеем.
    /// </summary>
    public void RestrictFormats(Func<SipAudioFormat, bool> filter)
    {
        _sourceFormatFilter = filter;
        _sinkFormatFilter = filter;
    }

    public bool HasEncodedAudioSubscribers() => OnAudioSourceEncodedSample is not null;

    public bool IsAudioSourcePaused() => _isSourcePaused;

    // --- IAudioSource: захват ------------------------------------------------

    public Task StartAudio()
    {
        ThrowIfDisposed();

        lock (_sourceLock)
        {
            if (_captureTask is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            // Предыдущий цикл уже завершился (штатно или с ошибкой) — его состояние
            // должно быть зачищено в finally; на всякий случай освобождаем остатки.
            ReleaseCaptureStateLocked();

            try
            {
                EnterCallAudioMode();
                EnsureCaptureInitialized();

                var record = _audioRecord
                    ?? throw new InvalidOperationException("AudioRecord не инициализирован.");

                record.StartRecording();
                if (record.RecordingState != RecordState.Recording)
                {
                    throw new InvalidOperationException(
                        "AudioRecord не перешёл в состояние записи (нет разрешения RECORD_AUDIO или микрофон занят).");
                }

                _isSourcePaused = false;
                _captureCts = new CancellationTokenSource();
                var token = _captureCts.Token;

                // LongRunning: Read() блокирует поток на ~20 мс на кадр — не отдаём это thread pool.
                // AudioRecord передаём в цикл: кто владеет — тот и освобождает (см. finally).
                _captureTask = Task.Factory.StartNew(
                    () => CaptureLoop(record, token),
                    token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);

                LogInfo("Захват микрофона запущен.");
            }
            catch (Exception ex)
            {
                ReleaseCaptureStateLocked();
                throw new InvalidOperationException(
                    "Не удалось запустить захват микрофона. Проверьте разрешение RECORD_AUDIO и что микрофон не занят.",
                    ex);
            }
        }

        return Task.CompletedTask;
    }

    public Task PauseAudio()
    {
        _isSourcePaused = true;
        return Task.CompletedTask;
    }

    public Task ResumeAudio()
    {
        _isSourcePaused = false;
        return Task.CompletedTask;
    }

    public async Task CloseAudio()
    {
        Task? captureTask;
        CancellationTokenSource? cts;
        AudioRecord? record;

        lock (_sourceLock)
        {
            captureTask = _captureTask;
            cts = _captureCts;
            record = _audioRecord;
        }

        cts?.Cancel();

        // Stop() должен разблокировать висящий Read(); если не разблокирует — НЕ освобождаем
        // AudioRecord отсюда (иначе native use-after-release из цикла). Освободит сам цикл.
        if (record is not null)
        {
            try
            {
                record.Stop();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioRecord.Stop(): {ex.Message}");
            }
        }

        if (captureTask is not null)
        {
            try
            {
                await captureTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                RaiseSourceError(
                    "Цикл захвата не завершился за 2 с. AudioRecord не освобождаем, чтобы не словить use-after-release; " +
                    "ресурс освободится при выходе из Read().");
            }
            catch (Exception ex)
            {
                LogWarn($"Ожидание остановки захвата: {ex.Message}");
            }
        }
        else
        {
            // Цикла не было (например, StartAudio упал до запуска) — можно освободить здесь.
            lock (_sourceLock)
            {
                if (ReferenceEquals(_audioRecord, record))
                {
                    _audioRecord = null;
                }
            }

            SafeRelease(record);
        }

        _isSourcePaused = false;
        LogInfo("Захват микрофона остановлен.");
    }

    /// <summary>
    /// Цикл захвата — единственный владелец нативного AudioRecord: освобождает его в finally,
    /// когда блокирующий Read() гарантированно вернулся.
    /// </summary>
    private void CaptureLoop(AudioRecord record, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                int samplesRead;
                try
                {
                    samplesRead = record.Read(_captureSamples, 0, FrameSamples);
                }
                catch (Exception ex)
                {
                    RaiseSourceError($"AudioRecord.Read(): {ex.Message}");
                    break;
                }

                // Stop()/Cancel() могли разблокировать Read — после него сразу выходим,
                // не отправляя «хвостовой» кадр уже закрытого звонка.
                if (token.IsCancellationRequested)
                {
                    break;
                }

                if (samplesRead < 0)
                {
                    if (samplesRead == (int)RecordStatus.ErrorDeadObject)
                    {
                        RaiseSourceError(
                            "AudioRecord потерян (ErrorDeadObject) — нужен перезапуск эндпоинта (Close/Start).");
                        break;
                    }

                    // -1 (Error), -2 (BadValue), -3 (InvalidOperation): прерываемся, чтобы не крутиться вхолостую.
                    RaiseSourceError($"AudioRecord.Read() вернул ошибку {samplesRead}.");
                    break;
                }

                if (samplesRead == 0 || _isSourcePaused)
                {
                    continue;
                }

                // Кадр RTP всегда фиксированной длительности: короткое чтение добиваем тишиной,
                // иначе поедут таймстампы. Заодно зануляем хвост, чтобы событие raw-сэмплов
                // не отдавало старые данные.
                for (var i = samplesRead; i < FrameSamples; i++)
                {
                    _captureSamples[i] = 0;
                }

                var encodedHandler = OnAudioSourceEncodedSample;
                var frameReadyHandler = OnAudioSourceEncodedFrameReady;
                var rawHandler = OnAudioSourceRawSample;

                if (encodedHandler is null && frameReadyHandler is null && rawHandler is null)
                {
                    continue; // нет подписчиков (до connect) — кадр не нужен
                }

                if (encodedHandler is not null || frameReadyHandler is not null)
                {
                    // Аллокация на кадр (50/с по 160 Б) сознательно оставлена: pc.SendAudio ставит
                    // пакет в очередь отправки, переиспользование буфера рискнуло бы алиасингом.
                    var encoded = new byte[FrameSamples];
                    for (var i = 0; i < FrameSamples; i++)
                    {
                        encoded[i] = MuLawEncoder.LinearToMuLawSample(_captureSamples[i]);
                    }

                    encodedHandler?.Invoke(RtpUnitsPerFrame, encoded);
                    frameReadyHandler?.Invoke(
                        new EncodedAudioFrame(0, _sourceFormat, FrameMilliseconds, encoded));
                }

                rawHandler?.Invoke(AudioSamplingRatesEnum.Rate8KHz, FrameMilliseconds, _captureSamples);
            }
        }
        catch (Exception ex)
        {
            RaiseSourceError($"Критическая ошибка захвата: {ex.Message}");
        }
        finally
        {
            CancellationTokenSource? ctsToDispose = null;
            AudioRecord? recordToRelease = null;

            lock (_sourceLock)
            {
                // Маркер владения: пока _audioRecord указывает на наш record, этот цикл —
                // единственный владелец ресурса и состояния захвата (повторный StartAudio
                // не мог подменить поля, пока задача не завершена).
                if (ReferenceEquals(_audioRecord, record))
                {
                    _audioRecord = null;
                    _captureTask = null;
                    ctsToDispose = _captureCts;
                    _captureCts = null;
                    recordToRelease = record;
                }
            }

            SafeRelease(recordToRelease);
            ctsToDispose?.Dispose();
            LogInfo("Цикл захвата завершён.");
        }
    }

    private void EnsureCaptureInitialized()
    {
        lock (_sourceLock)
        {
            if (_audioRecord is not null)
            {
                return;
            }

            var minBufferBytes = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
            if (minBufferBytes <= 0)
            {
                throw new InvalidOperationException(
                    $"AudioRecord.GetMinBufferSize вернул {minBufferBytes}: 8 кГц/моно/PCM16 не поддерживается устройством.");
            }

            var bufferBytes = Math.Max(minBufferBytes, FrameBytes * BufferedFrames);

            // VoiceCommunication даёт аппаратный AEC/шумоподавление (вместе с Mode.InCommunication),
            // но на части устройств инициализация падает — тогда откатываемся на Mic (AEC при этом
            // может пропасть, о чём честно сообщаем в лог/событие).
            Exception? lastError = null;
            foreach (var source in new[] { AudioSource.VoiceCommunication, AudioSource.Mic })
            {
                AudioRecord? candidate = null;
                try
                {
                    // SetChannelMask в биндингах типизирован как ChannelOut, но AudioRecord ждёт
                    // ВХОДНОЙ mask (AudioFormat.CHANNEL_IN_MONO == 0x10), поэтому приводим явно.
                    var formatBuilder = new Android.Media.AudioFormat.Builder();
                    formatBuilder.SetEncoding(Encoding.Pcm16bit);
                    formatBuilder.SetSampleRate(SampleRate);
                    formatBuilder.SetChannelMask((ChannelOut)(int)ChannelIn.Mono);
                    var nativeFormat = formatBuilder.Build()
                        ?? throw new InvalidOperationException("Не удалось создать AudioFormat для микрофона.");

                    var recordBuilder = new AudioRecord.Builder();
                    recordBuilder.SetAudioSource(source);
                    recordBuilder.SetAudioFormat(nativeFormat);
                    recordBuilder.SetBufferSizeInBytes(bufferBytes);
                    candidate = recordBuilder.Build();

                    if (candidate is not null && candidate.State == State.Initialized)
                    {
                        _audioRecord = candidate;
                        LogInfo($"AudioRecord готов: source={source}, buffer={bufferBytes} B.");

                        if (source == AudioSource.Mic)
                        {
                            RaiseSourceError(
                                "AudioSource.VoiceCommunication недоступен — используется Mic: аппаратный AEC/шумоподавление могут быть недоступны.");
                        }

                        return;
                    }

                    LogWarn($"AudioRecord не инициализировался (source={source}).");
                    SafeRelease(candidate);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    LogWarn($"AudioRecord (source={source}): {ex.Message}");
                    SafeRelease(candidate);
                }
            }

            throw new InvalidOperationException(
                "Не удалось инициализировать микрофон. Проверьте разрешение RECORD_AUDIO и что микрофон не занят.",
                lastError);
        }
    }

    // --- IAudioSink: воспроизведение -----------------------------------------

    public Task StartAudioSink()
    {
        ThrowIfDisposed();

        lock (_sinkLock)
        {
            if (_audioTrack is not null)
            {
                return Task.CompletedTask;
            }

            EnterCallAudioMode();

            // Трек публикуем в поле только после успешного Play(), чтобы RTP-поток не увидел
            // полусобранный AudioTrack.
            var track = CreatePlaybackTrack();
            try
            {
                track.Play();
                if (track.PlayState != PlayState.Playing)
                {
                    throw new InvalidOperationException("AudioTrack не перешёл в состояние воспроизведения.");
                }

                _audioTrack = track;
                _isSinkPaused = false;
                LogInfo("Воспроизведение запущено.");
            }
            catch (Exception ex)
            {
                lock (_playbackLock)
                {
                    SafeRelease(track);
                }

                throw new InvalidOperationException(
                    "Не удалось запустить воспроизведение на динамике.", ex);
            }
        }

        return Task.CompletedTask;
    }

    public Task PauseAudioSink()
    {
        _isSinkPaused = true;
        lock (_sinkLock)
        {
            try
            {
                _audioTrack?.Pause();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioTrack.Pause(): {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }

    public Task ResumeAudioSink()
    {
        _isSinkPaused = false;
        lock (_sinkLock)
        {
            try
            {
                _audioTrack?.Play();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioTrack.Play(): {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }

    public Task CloseAudioSink()
    {
        AudioTrack? track;

        lock (_sinkLock)
        {
            track = _audioTrack;
            _audioTrack = null;
            _isSinkPaused = false;
        }

        lock (_playbackLock)
        {
            try
            {
                track?.Pause();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioTrack.Pause(): {ex.Message}");
            }

            try
            {
                track?.Flush();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioTrack.Flush(): {ex.Message}");
            }

            try
            {
                track?.Stop();
            }
            catch (Exception ex)
            {
                LogWarn($"AudioTrack.Stop(): {ex.Message}");
            }

            SafeRelease(track);
        }

        LogInfo("Воспроизведение остановлено.");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Приём закодированного аудио-кадра от WebRTC-стека (основной путь в SIPSorcery 10.x).
    /// Декодирует G.711 µ-law и пишет PCM16 в AudioTrack.
    /// </summary>
    public void GotEncodedMediaFrame(EncodedAudioFrame encodedMediaFrame)
    {
        if (encodedMediaFrame?.EncodedAudio is not { Length: > 0 } payload || _isSinkPaused)
        {
            return;
        }

        if (encodedMediaFrame.AudioFormat.Codec != AudioCodecsEnum.PCMU)
        {
            RaiseSinkError($"Пришёл неподдерживаемый кодек {encodedMediaFrame.AudioFormat.Codec}; кадр отброшен.");
            return;
        }

        // RTP-кадры могут приходить с другого потока, а CloseAudioSink() освобождает AudioTrack:
        // декодирование и запись делаем под _playbackLock, чтобы не писать в освобождённый трек.
        lock (_playbackLock)
        {
            var track = _audioTrack;
            if (track is null || _isSinkPaused)
            {
                return; // воспроизведение ещё не запущено или на паузе
            }

            var count = payload.Length;

            // Буфер многоразовый: держим типичный G.711-кадр без аллокаций на каждый пакет.
            var samples = count <= _playbackSamples.Length ? _playbackSamples : new short[count];

            for (var i = 0; i < count; i++)
            {
                samples[i] = MuLawDecoder.MuLawToLinearSample(payload[i]);
            }

            try
            {
                // Write(short[], offset, size) блокирующий и может записать меньше, чем просили —
                // досылаем остаток, а отрицательные коды (ErrorDeadObject и т.п.) не игнорируем.
                var offset = 0;
                while (offset < count)
                {
                    var written = track.Write(samples, offset, count - offset);
                    if (written < 0)
                    {
                        RaiseSinkError($"AudioTrack.Write() вернул ошибку {written}.");
                        return;
                    }

                    if (written == 0)
                    {
                        RaiseSinkError($"AudioTrack.Write() не принял данные ({offset} из {count} сэмплов).");
                        return;
                    }

                    offset += written;
                }
            }
            catch (Exception ex)
            {
                RaiseSinkError($"AudioTrack.Write(): {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Устаревший путь приёма, оставлен для совместимости интерфейса
    /// (SIPSorcery вызывает его только у старых интеграций; наша обвязка использует GotEncodedMediaFrame).
    /// </summary>
    [Obsolete("Use GotEncodedMediaFrame instead.")]
    public void GotAudioRtp(
        IPEndPoint remoteEndPoint,
        uint ssrc,
        uint seqnum,
        uint timestamp,
        int payloadID,
        bool marker,
        byte[] payload)
    {
        if (payload is null || payload.Length == 0)
        {
            return;
        }

        GotEncodedMediaFrame(new EncodedAudioFrame(0, _sinkFormat, FrameMilliseconds, payload));
    }

    private AudioTrack CreatePlaybackTrack()
    {
        var minBufferBytes = AudioTrack.GetMinBufferSize(SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        if (minBufferBytes <= 0)
        {
            throw new InvalidOperationException(
                $"AudioTrack.GetMinBufferSize вернул {minBufferBytes}: 8 кГц/моно/PCM16 не поддерживается устройством.");
        }

        var bufferBytes = Math.Max(minBufferBytes, FrameBytes * BufferedFrames);

        var formatBuilder = new Android.Media.AudioFormat.Builder();
        formatBuilder.SetEncoding(Encoding.Pcm16bit);
        formatBuilder.SetSampleRate(SampleRate);
        formatBuilder.SetChannelMask(ChannelOut.Mono);
        var nativeFormat = formatBuilder.Build()
            ?? throw new InvalidOperationException("Не удалось создать AudioFormat для динамика.");

        var attributesBuilder = new AudioAttributes.Builder();
        attributesBuilder.SetUsage(AudioUsageKind.VoiceCommunication);
        attributesBuilder.SetContentType(AudioContentType.Speech);
        var attributes = attributesBuilder.Build()
            ?? throw new InvalidOperationException("Не удалось создать AudioAttributes для динамика.");

        var trackBuilder = new AudioTrack.Builder();
        trackBuilder.SetAudioAttributes(attributes);
        trackBuilder.SetAudioFormat(nativeFormat);
        trackBuilder.SetBufferSizeInBytes(bufferBytes);
        trackBuilder.SetTransferMode(AudioTrackMode.Stream);
        var track = trackBuilder.Build();

        if (track is null || track.State != AudioTrackState.Initialized)
        {
            SafeRelease(track);
            throw new InvalidOperationException("Не удалось инициализировать AudioTrack (динамик).");
        }

        LogInfo($"AudioTrack создан: buffer={bufferBytes} B.");
        return track;
    }

    // --- IAudioEndPoint: жизненный цикл --------------------------------------

    /// <summary>
    /// Запускает воспроизведение и захват. Вызывать после установления соединения.
    /// При любой ошибке откатывает частичный запуск (закрывает треки и возвращает аудиорежим).
    /// </summary>
    public async Task Start()
    {
        ThrowIfDisposed();

        try
        {
            await StartAudioSink().ConfigureAwait(false);
            await StartAudio().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await Close().ConfigureAwait(false);
            }
            catch (Exception closeEx)
            {
                LogWarn($"Откат после неудачного Start(): {closeEx.Message}");
            }

            throw new InvalidOperationException(
                "Не удалось запустить аудио. Проверьте разрешение RECORD_AUDIO и что микрофон не занят.",
                ex);
        }
    }

    public async Task Pause()
    {
        await PauseAudioSink().ConfigureAwait(false);
        await PauseAudio().ConfigureAwait(false);
    }

    public async Task Resume()
    {
        await ResumeAudioSink().ConfigureAwait(false);
        await ResumeAudio().ConfigureAwait(false);
    }

    /// <summary>Останавливает аудио и (если мы его включали) возвращает AudioManager.Mode = Normal.</summary>
    public async Task Close()
    {
        await CloseAudioSink().ConfigureAwait(false);
        await CloseAudio().ConfigureAwait(false);
        RestoreCallAudioMode();
    }

    /// <summary>Внешняя инъекция сырого PCM16 (например, из файла): кодируем в PCMU и отдаём в RTP.</summary>
    public void ExternalAudioSourceRawSample(
        AudioSamplingRatesEnum samplingRate,
        uint durationMilliseconds,
        short[] sample)
    {
        if (sample is null || sample.Length == 0)
        {
            return;
        }

        if (samplingRate != AudioSamplingRatesEnum.Rate8KHz)
        {
            RaiseSourceError($"ExternalAudioSourceRawSample: поддерживается только 8 кГц, пришло {samplingRate}.");
            return;
        }

        var handler = OnAudioSourceEncodedSample;
        if (handler is null)
        {
            return;
        }

        var encoded = new byte[sample.Length];
        for (var i = 0; i < sample.Length; i++)
        {
            encoded[i] = MuLawEncoder.LinearToMuLawSample(sample[i]);
        }

        var rtpUnits = (uint)((ulong)durationMilliseconds * (ulong)SampleRate / 1000UL);
        handler(rtpUnits, encoded);
    }

    // --- Аудиорежим Android (AEC + громкая связь) ----------------------------

    private void EnterCallAudioMode()
    {
        try
        {
            _audioManager ??= (AudioManager?)Android.App.Application.Context
                .GetSystemService(Context.AudioService);

            if (_audioManager is null)
            {
                LogWarn("AudioManager недоступен — AEC/громкая связь не включены.");
                return;
            }

            // InCommunication включает обработку речи: аппаратный AEC, шумоподавление, gain control.
            _audioManager.Mode = Mode.InCommunication;

            // SpeakerphoneOn помечен obsolete с Android 14 (API 34): официальная замена —
            // AudioManager.SetCommunicationDevice(). Для MVP оставляем простой путь под pragma,
            // при необходимости позже перейдём на SetCommunicationDevice для API 31+.
#pragma warning disable CA1422
            _audioManager.SpeakerphoneOn = true;
#pragma warning restore CA1422

            _audioModeEntered = true;
            LogInfo($"AudioManager: Mode={_audioManager.Mode}");
        }
        catch (Exception ex)
        {
            RaiseSourceError($"Не удалось переключить аудиорежим: {ex.Message}");
        }
    }

    private void RestoreCallAudioMode()
    {
        if (!_audioModeEntered)
        {
            return; // мы ничего не меняли — чужой аудиорежим не трогаем
        }

        try
        {
            if (_audioManager is null)
            {
                return;
            }

#pragma warning disable CA1422
            _audioManager.SpeakerphoneOn = false;
#pragma warning restore CA1422
            _audioManager.Mode = Mode.Normal;
            _audioModeEntered = false;
            LogInfo("Аудиорежим восстановлен (Mode=Normal).");
        }
        catch (Exception ex)
        {
            LogWarn($"Не удалось восстановить аудиорежим: {ex.Message}");
        }
    }

    // --- Вспомогательное -----------------------------------------------------

    private static List<SipAudioFormat> ApplyFilter(
        List<SipAudioFormat> formats,
        Func<SipAudioFormat, bool>? filter) =>
        filter is null ? formats : formats.Where(filter).ToList();

    /// <summary>Аварийная зачистка состояния захвата (до запуска или после падения цикла).</summary>
    private void ReleaseCaptureStateLocked()
    {
        SafeRelease(_audioRecord);
        _audioRecord = null;

        _captureTask = null;
        _captureCts?.Dispose();
        _captureCts = null;
    }

    private static void SafeRelease(AudioRecord? record)
    {
        if (record is null)
        {
            return;
        }

        try
        {
            record.Release();
        }
        catch (Exception ex)
        {
            LogWarn($"AudioRecord.Release(): {ex.Message}");
        }

        try
        {
            record.Dispose();
        }
        catch (Exception ex)
        {
            LogWarn($"AudioRecord.Dispose(): {ex.Message}");
        }
    }

    private static void SafeRelease(AudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            track.Release();
        }
        catch (Exception ex)
        {
            LogWarn($"AudioTrack.Release(): {ex.Message}");
        }

        try
        {
            track.Dispose();
        }
        catch (Exception ex)
        {
            LogWarn($"AudioTrack.Dispose(): {ex.Message}");
        }
    }

    private void RaiseSourceError(string message)
    {
        LogWarn(message);
        OnAudioSourceError?.Invoke(message);
    }

    private void RaiseSinkError(string message)
    {
        LogWarn(message);
        OnAudioSinkError?.Invoke(message);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AndroidAudioEndPoint));
        }
    }

    private static void LogInfo(string message)
    {
        AndroidLog.Info(LogTag, message);
        System.Diagnostics.Debug.WriteLine($"[{LogTag}] {message}");
    }

    private static void LogWarn(string message)
    {
        AndroidLog.Warn(LogTag, message);
        System.Diagnostics.Debug.WriteLine($"[{LogTag}] WARN {message}");
    }

    /// <summary>
    /// Синхронный Dispose для удобства; на UI-потоке предпочтительно сначала вызвать
    /// <see cref="Close"/> (await), чтобы не блокировать интерфейс.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Close().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogWarn($"Ошибка при Dispose: {ex.Message}");
        }
    }
}
