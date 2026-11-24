using CallClient.Audio;
using Microsoft.AspNetCore.SignalR.Client;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace CallClient.Services;

/// <summary>Состояние звонка для UI.</summary>
public enum CallState
{
    /// <summary>Нет активного звонка (может быть подключение к серверу).</summary>
    Idle,

    /// <summary>Идёт установка соединения (Offer/Answer/ICE).</summary>
    Connecting,

    /// <summary>Входящий звонок, ждём "Ответить".</summary>
    Ringing,

    /// <summary>Соединение установлено, аудио идёт.</summary>
    InCall,

    /// <summary>Звонок завершён (сброс, ошибка или обрыв).</summary>
    Ended,
}

/// <summary>
/// Шаг 4: управление одним P2P-аудиозвонком на SIPSorcery + SignalR-сигналинг.
///
/// Сервис держит одно SignalR-соединение и один <see cref="RTCPeerConnection"/> на звонок.
/// Аудио полностью отдано <see cref="AndroidAudioEndPoint"/>:
///   захват: endpoint.OnAudioSourceEncodedSample -> pc.SendAudio (единственная подписка);
///   воспроизведение: pc.OnAudioFrameReceived -> endpoint.GotEncodedMediaFrame (единственная подписка).
///
/// ICE-кандидаты, пришедшие раньше Offer/Answer (SIPSorcery начинает собирать их ещё в
/// setLocalDescription, до вызова SendOffer), не теряются: они складываются в
/// <see cref="_orphanRemoteCandidates"/><see cref="_pendingRemoteCandidates"/> и применяются,
/// когда remote SDP будет установлен.
/// </summary>
public sealed class WebRtcCallService : IAsyncDisposable
{
    // Публичный STUN. В плане был "stun:://google.com" — невалидный URL, поэтому используем рабочие.
    private const string StunServer = "stun:stun.cloudflare.com:3478";
    private const string StunFallbackServer = "stun:stun.l.google.com:19302";

    private static readonly TimeSpan HubInvokeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NoAnswerTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Сколько ICE-кандидатов максимум держим «до Offer».</summary>
    private const int OrphanCandidatesLimit = 32;

    private readonly AndroidAudioEndPoint _audioEndPoint;

    /// <summary>Сериализует операции со звонком (иначе UI-кнопки и ICE-колбэки гоняются).</summary>
    private readonly SemaphoreSlim _callGate = new(1, 1);

    /// <summary>Сериализует запуск/остановку аудио (connected/disconnected могут прийти внахлёст).</summary>
    private readonly SemaphoreSlim _audioGate = new(1, 1);

    private readonly object _stateLock = new();

    private HubConnection? _hub;
    private RTCPeerConnection? _peerConnection;
    private string _myUserId = string.Empty;
    private string? _peerUserId;

    private RTCSessionDescriptionInit? _pendingOffer;
    private readonly List<RTCIceCandidateInit> _pendingRemoteCandidates = [];

    /// <summary>Кандидаты, пришедшие до Offer (в т.ч. до создания pc).</summary>
    private readonly List<RTCIceCandidateInit> _orphanRemoteCandidates = [];

    private bool _hasRemoteDescription;
    private volatile bool _isCleaningUp;
    private bool _isAudioStarted;
    private int _isConnecting; // 0/1, Interlocked

    private CancellationTokenSource? _noAnswerTimeoutCts;

    // Сохранённые делегаты, чтобы корректно отписываться от событий peer connection/endpoint.
    private Action<List<AudioFormat>>? _audioFormatsHandler;
    private Action<EncodedAudioFrame>? _audioFrameHandler;
    private Action<RTCIceCandidate>? _iceCandidateHandler;
    private Action<RTCIceConnectionState>? _iceConnectionStateHandler;
    private Action<RTCIceGatheringState>? _iceGatheringStateHandler;
    private Action<RTCIceCandidate, string>? _iceCandidateErrorHandler;
    private Action<RTCPeerConnectionState>? _connectionStateHandler;
    private EncodedSampleDelegate? _encodedSampleHandler;

    public WebRtcCallService(AndroidAudioEndPoint audioEndPoint)
    {
        _audioEndPoint = audioEndPoint;

        _audioEndPoint.OnAudioSourceError += message => LogLine($"Ошибка аудио: {message}");
        _audioEndPoint.OnAudioSinkError += message => LogLine($"Ошибка динамика: {message}");
    }

    // --- События для UI -------------------------------------------------------

    /// <summary>Строка лога (с временем) для вывода в UI.</summary>
    public event Action<string>? Log;

    /// <summary>Смена состояния звонка.</summary>
    public event Action<CallState>? StateChanged;

    /// <summary>Входящий звонок: нужно показать кнопку «Ответить» (аргумент — callerId).</summary>
    public event Action<string>? IncomingCall;

    /// <summary>Аудио не удалось запустить (нет разрешения/микрофон занят) — сообщение для UI.</summary>
    public event Action<string>? AudioFailed;

    // --- Состояние ------------------------------------------------------------

    public CallState State { get; private set; } = CallState.Idle;

    public bool IsSignalRConnected => _hub?.State == HubConnectionState.Connected;

    public string MyUserId => _myUserId;

    public string? PeerUserId => _peerUserId;

    // --- SignalR --------------------------------------------------------------

    /// <summary>Подключается к Signaling-серверу и регистрирует свой ID.</summary>
    public async Task ConnectAsync(string serverUrl, string userId)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new ArgumentException("Не указан адрес сервера.", nameof(serverUrl));
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("Не указан ваш ID.", nameof(userId));
        }

        if (Interlocked.Exchange(ref _isConnecting, 1) == 1)
        {
            throw new InvalidOperationException("Подключение уже выполняется.");
        }

        try
        {
            if (_peerConnection is not null || _pendingOffer is not null)
            {
                throw new InvalidOperationException("Нельзя переподключиться во время звонка — сначала завершите его.");
            }

            await DisconnectAsync().ConfigureAwait(false);

            var hubUrl = BuildHubUrl(serverUrl);
            _myUserId = userId.Trim();

            var hub = new HubConnectionBuilder()
                .WithUrl(hubUrl)
                .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)])
                .Build();

            RegisterHubHandlers(hub);

            hub.Reconnecting += error =>
            {
                LogLine($"SignalR: переподключение ({error?.Message ?? "нет связи"})...");
                return Task.CompletedTask;
            };

            hub.Reconnected += async _ =>
            {
                try
                {
                    LogLine("SignalR: соединение восстановлено, повторная регистрация...");
                    await hub.InvokeAsync<bool>("Register", _myUserId).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
                    LogLine($"SignalR: снова онлайн как '{_myUserId}'.");
                }
                catch (Exception ex)
                {
                    LogLine($"SignalR: не удалось перерегистрироваться: {ex.Message}");
                }
            };

            hub.Closed += error =>
            {
                LogLine($"SignalR: соединение закрыто ({error?.Message ?? "без ошибки"}).");

                // Если звонок уже установлен, медиа идёт напрямую (P2P) и переживёт потерю сигналинга.
                if (_peerConnection is null && _pendingOffer is null)
                {
                    RaiseState(CallState.Idle);
                }

                return Task.CompletedTask;
            };

            _hub = hub;
            RaiseState(CallState.Connecting);

            try
            {
                LogLine($"SignalR: подключение к {hubUrl}...");
                await hub.StartAsync().ConfigureAwait(false);
                var registered = await hub.InvokeAsync<bool>("Register", _myUserId).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
                LogLine($"SignalR: подключено, ID '{_myUserId}' зарегистрирован ({registered}).");
                RaiseState(CallState.Idle);
            }
            catch (Exception ex)
            {
                _hub = null;
                try
                {
                    await hub.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // ignored
                }

                RaiseState(CallState.Idle);
                throw new InvalidOperationException(
                    $"Не удалось подключиться к серверу {hubUrl}. Проверьте адрес и что CallServer запущен.", ex);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isConnecting, 0);
        }
    }

    /// <summary>Отключается от сигналинга (предварительно завершает звонок).</summary>
    public async Task DisconnectAsync()
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CleanupCallAsync(notifyPeer: _peerUserId is not null).ConfigureAwait(false);

            var hub = _hub;
            _hub = null;

            if (hub is not null)
            {
                try
                {
                    await hub.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogLine($"SignalR: ошибка при остановке: {ex.Message}");
                }

                try
                {
                    await hub.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // ignored
                }

                LogLine("SignalR: отключено.");
            }

            _myUserId = string.Empty;
            RaiseState(CallState.Idle);
        }
        finally
        {
            _callGate.Release();
        }
    }

    // --- Исходящий звонок (Offer) --------------------------------------------

    /// <summary>Создаёт Offer и отправляет его целевому пользователю.</summary>
    public async Task StartCallAsync(string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(targetUserId))
        {
            throw new ArgumentException("Не указан ID собеседника.", nameof(targetUserId));
        }

        if (!IsSignalRConnected)
        {
            throw new InvalidOperationException("Сначала подключитесь к серверу.");
        }

        var target = targetUserId.Trim();

        await _callGate.WaitAsync().ConfigureAwait(false);

        // Проверка занятости — ДО try, чтобы не рвать чужой входящий звонок в catch.
        if (_peerConnection is not null || _pendingOffer is not null)
        {
            _callGate.Release();
            throw new InvalidOperationException("Звонок уже идёт — сначала завершите текущий.");
        }

        try
        {
            // Осиротевшие кандидаты от прошлых попыток к новому звонку не относятся.
            _orphanRemoteCandidates.Clear();
            _pendingRemoteCandidates.Clear();

            _peerUserId = target;
            RaiseState(CallState.Connecting);

            // Создание pc/createOffer — синхронная работа с сокетами/SDP, уводим с UI-потока.
            var (peerConnection, offer) = await Task.Run(() =>
            {
                var pc = CreatePeerConnection();
                var offerInit = pc.createOffer(null);
                return (pc, offerInit);
            }).ConfigureAwait(false);

            LogLine($"Offer создан ({offer.sdp?.Length ?? 0} символов), установка локального описания...");
            await peerConnection.setLocalDescription(offer).ConfigureAwait(false);

            LogLine($"SignalR: отправка Offer -> '{target}'...");
            var delivered = await _hub!.InvokeAsync<bool>("SendOffer", target, _myUserId, offer.sdp)
                .WaitAsync(HubInvokeTimeout)
                .ConfigureAwait(false);

            if (!delivered)
            {
                LogLine($"'{target}' не в сети — звонок отменить.");
                await CleanupCallAsync(notifyPeer: false).ConfigureAwait(false);
                RaiseState(CallState.Idle);
                return;
            }

            LogLine($"Offer доставлен '{target}', ждём Answer и ICE...");
            ArmNoAnswerTimeout();
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка звонка: {ex.Message}");
            await CleanupCallAsync(notifyPeer: false).ConfigureAwait(false);
            RaiseState(CallState.Idle);
            throw;
        }
        finally
        {
            _callGate.Release();
        }
    }

    // --- Входящий звонок (Offer -> Answer) -----------------------------------

    /// <summary>Пользователь нажал «Ответить»: применяем Offer, создаём и отправляем Answer.</summary>
    public async Task AnswerAsync()
    {
        await _callGate.WaitAsync().ConfigureAwait(false);

        if (_pendingOffer is null || _peerUserId is null)
        {
            _callGate.Release();
            throw new InvalidOperationException("Нет входящего звонка для ответа.");
        }

        if (!IsSignalRConnected)
        {
            _callGate.Release();
            throw new InvalidOperationException("Нет соединения с сервером сигналинга — ответить нельзя.");
        }

        try
        {
            RaiseState(CallState.Connecting);

            var offer = _pendingOffer;
            var peer = _peerUserId;

            var (peerConnection, setResult, answer) = await Task.Run(() =>
            {
                var pc = CreatePeerConnection();
                var result = pc.setRemoteDescription(offer);
                var answerInit = result == SetDescriptionResultEnum.OK ? pc.createAnswer(null) : null;
                return (pc, result, answerInit);
            }).ConfigureAwait(false);

            if (setResult != SetDescriptionResultEnum.OK || answer is null)
            {
                LogLine($"setRemoteDescription(offer): {setResult}");
                await CleanupCallAsync(notifyPeer: true).ConfigureAwait(false);
                RaiseState(CallState.Ended);
                return;
            }

            // Применяем накопленные (в т.ч. пришедшие до Offer) ICE-кандидаты.
            OnRemoteDescriptionSet();
            _pendingOffer = null;

            await peerConnection.setLocalDescription(answer).ConfigureAwait(false);

            LogLine($"SignalR: отправка Answer -> '{peer}'...");
            var delivered = await _hub!.InvokeAsync<bool>("SendAnswer", peer!, answer.sdp)
                .WaitAsync(HubInvokeTimeout)
                .ConfigureAwait(false);

            LogLine(delivered
                ? $"Answer доставлен '{peer}', ждём установки ICE..."
                : $"Answer не доставлен: '{peer}' не в сети.");

            if (!delivered)
            {
                await CleanupCallAsync(notifyPeer: false).ConfigureAwait(false);
                RaiseState(CallState.Idle);
            }
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка ответа: {ex.Message}");
            await CleanupCallAsync(notifyPeer: true).ConfigureAwait(false);
            RaiseState(CallState.Ended);
            throw;
        }
        finally
        {
            _callGate.Release();
        }
    }

    // --- Завершение звонка ----------------------------------------------------

    /// <summary>Завершает звонок и уведомляет собеседника через SignalR.</summary>
    public async Task HangUpAsync()
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var hadPeer = _peerUserId is not null;
            await CleanupCallAsync(notifyPeer: hadPeer).ConfigureAwait(false);
            RaiseState(hadPeer ? CallState.Ended : CallState.Idle);
            LogLine(hadPeer ? "Звонок завершён." : "Звонка нет.");
        }
        finally
        {
            _callGate.Release();
        }
    }

    // --- Обработчики SignalR --------------------------------------------------

    private void RegisterHubHandlers(HubConnection hub)
    {
        // Каждый обработчик запускает работу в фоне и сразу возвращает Task.CompletedTask:
        // SignalR не должен ждать наш _callGate, иначе входящие ICE/Answer задерживаются.
        hub.On<string, string>("OfferReceived", (callerId, sdpOffer) =>
            Fire("OfferReceived", () => HandleOfferReceivedAsync(callerId, sdpOffer)));

        hub.On<string>("AnswerReceived", sdpAnswer =>
            Fire("AnswerReceived", () => HandleAnswerReceivedAsync(sdpAnswer)));

        hub.On<string>("IceCandidateReceived", candidateJson =>
            Fire("IceCandidateReceived", () => HandleIceCandidateReceivedAsync(candidateJson)));

        hub.On("PeerHungUp", () =>
            Fire("PeerHungUp", HandlePeerHungUpAsync));

        hub.On("RegistrationLost", () =>
            Fire("RegistrationLost", HandleRegistrationLostAsync));
    }

    private async Task HandleOfferReceivedAsync(string callerId, string sdpOffer)
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            LogLine($"Входящий звонок от '{callerId}'.");

            if (string.IsNullOrWhiteSpace(sdpOffer))
            {
                LogLine("Пустой SDP offer — игнорируем.");
                return;
            }

            if (_peerConnection is not null || _pendingOffer is not null)
            {
                LogLine("Уже идёт звонок — отправляем занято (HangUp) вызывающему.");
                _pendingRemoteCandidates.Clear();
                _orphanRemoteCandidates.Clear();

                if (IsSignalRConnected)
                {
                    try
                    {
                        await _hub!.InvokeAsync<bool>("HangUp", callerId).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogLine($"Не удалось отправить «занято»: {ex.Message}");
                    }
                }

                return;
            }

            _peerUserId = callerId;
            _pendingOffer = new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = sdpOffer,
            };

            // Кандидаты, пришедшие до Offer (SIPSorcery собирает их в setLocalDescription до SendOffer),
            // переносим в очередь этого звонка.
            _pendingRemoteCandidates.Clear();
            if (_orphanRemoteCandidates.Count > 0)
            {
                _pendingRemoteCandidates.AddRange(_orphanRemoteCandidates);
                LogLine($"ICE: переношу {_orphanRemoteCandidates.Count} кандидатов, пришедших до Offer, в очередь звонка.");
                _orphanRemoteCandidates.Clear();
            }

            RaiseState(CallState.Ringing);
            IncomingCall?.Invoke(callerId);
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка обработки входящего звонка: {ex.Message}");
        }
        finally
        {
            _callGate.Release();
        }
    }

    private async Task HandleAnswerReceivedAsync(string sdpAnswer)
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_peerConnection is null)
            {
                LogLine("Answer без активного звонка — игнорируем (устаревшее событие).");
                return;
            }

            if (string.IsNullOrWhiteSpace(sdpAnswer))
            {
                LogLine("Пустой SDP answer — игнорируем.");
                return;
            }

            var setResult = _peerConnection.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.answer,
                sdp = sdpAnswer,
            });

            if (setResult != SetDescriptionResultEnum.OK)
            {
                LogLine($"setRemoteDescription(answer): {setResult} — завершаем звонок.");
                await CleanupCallAsync(notifyPeer: true).ConfigureAwait(false);
                RaiseState(CallState.Ended);
                return;
            }

            CancelNoAnswerTimeout();
            LogLine("Answer применён — ICE-соединение устанавливается...");
            OnRemoteDescriptionSet();
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка применения Answer: {ex.Message}");
        }
        finally
        {
            _callGate.Release();
        }
    }

    private async Task HandleIceCandidateReceivedAsync(string candidateJson)
    {
        if (string.IsNullOrWhiteSpace(candidateJson))
        {
            return;
        }

        if (!RTCIceCandidateInit.TryParse(candidateJson, out var candidateInit) || candidateInit is null)
        {
            LogLine($"Не удалось разобрать ICE-кандидата: {candidateJson}");
            return;
        }

        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Звонка пока нет вовсе: кандидаты могли прийти раньше Offer — придержим их.
            if (_peerConnection is null && _pendingOffer is null)
            {
                if (_orphanRemoteCandidates.Count < OrphanCandidatesLimit)
                {
                    _orphanRemoteCandidates.Add(candidateInit);
                    LogLine($"ICE: кандидат пришёл до Offer — отложен (в очереди {_orphanRemoteCandidates.Count}).");
                }
                else
                {
                    LogLine("ICE: слишком много кандидатов до Offer — лишний отброшен.");
                }

                return;
            }

            if (_hasRemoteDescription && _peerConnection is not null)
            {
                _peerConnection.addIceCandidate(candidateInit);
                LogLine($"ICE: добавлен кандидат {ShortCandidate(candidateInit.candidate)}.");
            }
            else
            {
                // Кандидаты приходят раньше, чем создан pc/применён remote SDP — буферизуем.
                _pendingRemoteCandidates.Add(candidateInit);
                LogLine($"ICE: кандидат буферизован до применения remote SDP (в очереди {_pendingRemoteCandidates.Count}).");
            }
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка добавления ICE-кандидата: {ex.Message}");
        }
        finally
        {
            _callGate.Release();
        }
    }

    private async Task HandlePeerHungUpAsync()
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_peerConnection is null && _pendingOffer is null)
            {
                LogLine("PeerHungUp без активного звонка — игнорируем (устаревшее событие).");
                return;
            }

            LogLine("Собеседник завершил звонок.");
            await CleanupCallAsync(notifyPeer: false).ConfigureAwait(false);
            RaiseState(CallState.Ended);
        }
        finally
        {
            _callGate.Release();
        }
    }

    /// <summary>ID перехватило другое соединение — пробуем перерегистрироваться автоматически.</summary>
    private async Task HandleRegistrationLostAsync()
    {
        LogLine("Этот ID перехватило другое соединение — регистрация потеряна. Пробую перерегистрироваться...");

        var hub = _hub;
        if (hub is null || hub.State != HubConnectionState.Connected || string.IsNullOrEmpty(_myUserId))
        {
            if (_peerConnection is null)
            {
                RaiseState(CallState.Idle);
            }

            return;
        }

        try
        {
            await hub.InvokeAsync<bool>("Register", _myUserId).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
            LogLine("Повторная регистрация выполнена — ID снова активен.");
        }
        catch (Exception ex)
        {
            LogLine($"Повторная регистрация не удалась: {ex.Message}. Переподключитесь вручную.");
            if (_peerConnection is null)
            {
                RaiseState(CallState.Idle);
            }
        }
    }

    /// <summary>
    /// Запускает обработчик в фоне и сразу отдаёт SignalR управление.
    /// Исключения логируются здесь же.
    /// </summary>
    private Task Fire(string eventName, Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogLine($"Ошибка обработчика {eventName}: {ex.Message}");
            }
        });

        return Task.CompletedTask;
    }

    // --- RTCPeerConnection ----------------------------------------------------

    private RTCPeerConnection CreatePeerConnection()
    {
        var configuration = new RTCConfiguration
        {
            iceServers =
            [
                new RTCIceServer { urls = StunServer },
                new RTCIceServer { urls = StunFallbackServer },
            ],
        };

        var peerConnection = new RTCPeerConnection(configuration);
        _peerConnection = peerConnection;
        _hasRemoteDescription = false;
        // _pendingRemoteCandidates НЕ чистим: там могут лежать кандидаты, пришедшие пока звонил
        // телефон (Ringing) до создания pc. Очистка — только в CleanupCallAsync / начале звонка.

        // Трек строим ИЗ ИСТОЧНИКА (PCMU), чтобы не согласовать формат, который не умеем кодировать.
        var audioTrack = new MediaStreamTrack(
            _audioEndPoint.GetAudioSourceFormats(),
            MediaStreamStatusEnum.SendRecv);
        peerConnection.addTrack(audioTrack);

        _audioFormatsHandler = formats =>
        {
            if (formats is not { Count: > 0 })
            {
                LogLine("Внимание: не согласовано ни одного аудио-формата.");
                return;
            }

            LogLine($"Согласованные аудио-форматы: {string.Join(", ", formats.Select(f => $"{f.Codec}/{f.ClockRate}"))}.");

            var negotiated = formats.FirstOrDefault(f => f.Codec == AudioCodecsEnum.PCMU);
            if (negotiated.Codec != AudioCodecsEnum.PCMU)
            {
                LogLine($"PCMU не согласован (получен {formats[0].Codec}) — звук может отсутствовать.");
                negotiated = formats[0];
            }

            _audioEndPoint.SetAudioSourceFormat(negotiated);
            _audioEndPoint.SetAudioSinkFormat(negotiated);
            LogLine($"Выбран кодек: {negotiated.Codec}, {negotiated.ClockRate} Гц, каналов {negotiated.ChannelCount}.");
        };
        peerConnection.OnAudioFormatsNegotiated += _audioFormatsHandler;

        // ЕДИНСТВЕННАЯ подписка на отправку: PCM16 -> µ-law -> RTP.
        _encodedSampleHandler = (durationRtpUnits, sample) =>
        {
            try
            {
                peerConnection.SendAudio(durationRtpUnits, sample);
            }
            catch (Exception ex)
            {
                LogLine($"SendAudio: {ex.Message}");
            }
        };
        _audioEndPoint.OnAudioSourceEncodedSample += _encodedSampleHandler;

        // ЕДИНСТВЕННАЯ подписка на приём: RTP -> PCM16 -> AudioTrack.
        _audioFrameHandler = frame => _audioEndPoint.GotEncodedMediaFrame(frame);
        peerConnection.OnAudioFrameReceived += _audioFrameHandler;

        _iceCandidateHandler = OnLocalIceCandidate;
        peerConnection.onicecandidate += _iceCandidateHandler;

        _iceConnectionStateHandler = state => LogLine($"ICE-состояние: {state}.");
        peerConnection.oniceconnectionstatechange += _iceConnectionStateHandler;

        _iceGatheringStateHandler = state => LogLine($"ICE-сбор кандидатов: {state}.");
        peerConnection.onicegatheringstatechange += _iceGatheringStateHandler;

        _iceCandidateErrorHandler = (candidate, error) => LogLine($"ICE-ошибка: {error}{ShortCandidate(candidate?.candidate, "Источник")}");
        peerConnection.onicecandidateerror += _iceCandidateErrorHandler;

        _connectionStateHandler = OnConnectionStateChanged;
        peerConnection.onconnectionstatechange += _connectionStateHandler;

        LogLine($"RTCPeerConnection создан (STUN: {StunServer}).");
        return peerConnection;
    }

    /// <summary>Локальный ICE-кандидат -> отправляем собеседнику через SignalR.</summary>
    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        // SIPSorcery может прислать null/пустой candidate как «сбор кандидатов завершён».
        if (candidate is null || string.IsNullOrEmpty(candidate.candidate))
        {
            return;
        }

        var peer = _peerUserId;
        var hub = _hub;
        if (peer is null || hub is null)
        {
            return;
        }

        string json;
        try
        {
            json = candidate.toJSON();
        }
        catch (Exception ex)
        {
            LogLine($"ICE: не удалось сериализовать кандидата: {ex.Message}");
            return;
        }

        _ = SendLocalIceCandidateAsync(hub, peer, json);
    }

    private async Task SendLocalIceCandidateAsync(HubConnection hub, string peer, string candidateJson)
    {
        try
        {
            await hub.InvokeAsync<bool>("SendIceCandidate", peer, candidateJson).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
            LogLine($"ICE: кандидат отправлен '{peer}'.");
        }
        catch (Exception ex)
        {
            LogLine($"ICE: ошибка отправки кандидата: {ex.Message}");
        }
    }

    private void OnConnectionStateChanged(RTCPeerConnectionState state)
    {
        LogLine($"Состояние соединения: {state}.");

        if (_isCleaningUp || _peerConnection is null)
        {
            return;
        }

        var sourcePeerConnection = _peerConnection;

        switch (state)
        {
            case RTCPeerConnectionState.connected:
                CancelNoAnswerTimeout();
                RaiseState(CallState.InCall);
                _ = StartAudioAsync();
                break;

            case RTCPeerConnectionState.disconnected:
                // ICE может восстановиться сам — просто приостанавливаем аудио и ждём.
                LogLine("Соединение прервано (disconnected), аудио приостановлено до восстановления.");
                _ = StopAudioAsync();
                break;

            case RTCPeerConnectionState.failed:
            case RTCPeerConnectionState.closed:
                _ = Fire("ConnectionClosed", async () =>
                {
                    await _callGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        // Пока мы ждали gate, звонок мог быть завершён или начат заново — сверяем pc.
                        if (!ReferenceEquals(_peerConnection, sourcePeerConnection))
                        {
                            return;
                        }

                        await CleanupCallAsync(notifyPeer: false).ConfigureAwait(false);
                        RaiseState(CallState.Ended);
                        LogLine("Соединение закрыто — звонок завершён.");
                    }
                    finally
                    {
                        _callGate.Release();
                    }
                });
                break;
        }
    }

    private void OnRemoteDescriptionSet()
    {
        _hasRemoteDescription = true;

        if (_pendingRemoteCandidates.Count == 0 || _peerConnection is null)
        {
            return;
        }

        LogLine($"ICE: применяю {_pendingRemoteCandidates.Count} буферизованных кандидатов...");
        foreach (var candidate in _pendingRemoteCandidates)
        {
            try
            {
                _peerConnection.addIceCandidate(candidate);
            }
            catch (Exception ex)
            {
                LogLine($"ICE: ошибка применения буферизованного кандидата: {ex.Message}");
            }
        }

        _pendingRemoteCandidates.Clear();
    }

    // --- Таймаут «нет ответа» -------------------------------------------------

    private void ArmNoAnswerTimeout()
    {
        CancelNoAnswerTimeout();

        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _noAnswerTimeoutCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(NoAnswerTimeout, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                cts.Dispose();
            }

            await Fire("NoAnswerTimeout", async () =>
            {
                await _callGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_peerConnection is null)
                    {
                        return;
                    }

                    LogLine($"Нет ответа за {NoAnswerTimeout.TotalSeconds:F0} с — завершаем звонок.");
                    await CleanupCallAsync(notifyPeer: true).ConfigureAwait(false);
                    RaiseState(CallState.Ended);
                }
                finally
                {
                    _callGate.Release();
                }
            }).ConfigureAwait(false);
        });
    }

    private void CancelNoAnswerTimeout()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _noAnswerTimeoutCts;
            _noAnswerTimeoutCts = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    // --- Аудио ----------------------------------------------------------------

    private async Task StartAudioAsync()
    {
        await _audioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isAudioStarted)
            {
                return;
            }

            await _audioEndPoint.Start().ConfigureAwait(false);
            _isAudioStarted = true;
            LogLine("Аудио запущено: PCMU 8 кГц, микрофон -> RTP, RTP -> динамик.");
        }
        catch (Exception ex)
        {
            LogLine($"Не удалось запустить аудио: {ex.Message}");
            AudioFailed?.Invoke($"Аудио не запущено: {ex.Message}");
        }
        finally
        {
            _audioGate.Release();
        }
    }

    private async Task StopAudioAsync()
    {
        await _audioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isAudioStarted)
            {
                return;
            }

            _isAudioStarted = false;
            await _audioEndPoint.Close().ConfigureAwait(false);
            LogLine("Аудио остановлено.");
        }
        catch (Exception ex)
        {
            LogLine($"Ошибка остановки аудио: {ex.Message}");
        }
        finally
        {
            _audioGate.Release();
        }
    }

    // --- Очистка --------------------------------------------------------------

    private async Task CleanupCallAsync(bool notifyPeer)
    {
        if (_isCleaningUp)
        {
            return;
        }

        _isCleaningUp = true;
        try
        {
            CancelNoAnswerTimeout();

            var peerConnection = _peerConnection;
            _peerConnection = null;

            if (peerConnection is not null)
            {
                DetachHandlers(peerConnection);

                try
                {
                    peerConnection.close();
                }
                catch (Exception ex)
                {
                    LogLine($"RTCPeerConnection.close(): {ex.Message}");
                }

                try
                {
                    peerConnection.Dispose();
                }
                catch (Exception ex)
                {
                    LogLine($"RTCPeerConnection.Dispose(): {ex.Message}");
                }

                LogLine("RTCPeerConnection закрыт.");
            }

            _hasRemoteDescription = false;
            _pendingRemoteCandidates.Clear();
            _orphanRemoteCandidates.Clear();
            _pendingOffer = null;

            await StopAudioAsync().ConfigureAwait(false);

            var peer = _peerUserId;
            _peerUserId = null;

            if (notifyPeer && peer is not null && IsSignalRConnected)
            {
                try
                {
                    await _hub!.InvokeAsync<bool>("HangUp", peer).WaitAsync(HubInvokeTimeout).ConfigureAwait(false);
                    LogLine($"Собеседнику '{peer}' отправлен сигнал завершения.");
                }
                catch (Exception ex)
                {
                    LogLine($"Не удалось уведомить '{peer}' о завершении: {ex.Message}");
                }
            }
        }
        finally
        {
            _isCleaningUp = false;
        }
    }

    private void DetachHandlers(RTCPeerConnection peerConnection)
    {
        if (_audioFormatsHandler is not null)
        {
            peerConnection.OnAudioFormatsNegotiated -= _audioFormatsHandler;
        }

        if (_audioFrameHandler is not null)
        {
            peerConnection.OnAudioFrameReceived -= _audioFrameHandler;
        }

        if (_iceCandidateHandler is not null)
        {
            peerConnection.onicecandidate -= _iceCandidateHandler;
        }

        if (_iceConnectionStateHandler is not null)
        {
            peerConnection.oniceconnectionstatechange -= _iceConnectionStateHandler;
        }

        if (_iceGatheringStateHandler is not null)
        {
            peerConnection.onicegatheringstatechange -= _iceGatheringStateHandler;
        }

        if (_iceCandidateErrorHandler is not null)
        {
            peerConnection.onicecandidateerror -= _iceCandidateErrorHandler;
        }

        if (_connectionStateHandler is not null)
        {
            peerConnection.onconnectionstatechange -= _connectionStateHandler;
        }

        if (_encodedSampleHandler is not null)
        {
            _audioEndPoint.OnAudioSourceEncodedSample -= _encodedSampleHandler;
        }

        _audioFormatsHandler = null;
        _audioFrameHandler = null;
        _iceCandidateHandler = null;
        _iceConnectionStateHandler = null;
        _iceGatheringStateHandler = null;
        _iceCandidateErrorHandler = null;
        _connectionStateHandler = null;
        _encodedSampleHandler = null;
    }

    // --- Вспомогательное ------------------------------------------------------

    private void RaiseState(CallState state)
    {
        lock (_stateLock)
        {
            State = state;
        }

        StateChanged?.Invoke(state);
    }

    private void LogLine(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {message}";
        System.Diagnostics.Debug.WriteLine($"[WebRtcCallService] {line}");
        Log?.Invoke(line);
    }

    private static string ShortCandidate(string? candidate, string prefix = "кандидат") =>
        candidate is { Length: > 0 }
            ? $"{prefix}: {(candidate.Length > 70 ? candidate[..70] + "..." : candidate)}"
            : prefix;

    /// <summary>Принимает "host:port/path", "http://..." и нормализует до hub-URL.</summary>
    private static string BuildHubUrl(string serverUrl)
    {
        var url = serverUrl.Trim();

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }

        url = url.TrimEnd('/');

        if (!url.EndsWith("/signaling", StringComparison.OrdinalIgnoreCase))
        {
            url += "/signaling";
        }

        return url;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        _audioEndPoint.Dispose();
        _audioGate.Dispose();
        _callGate.Dispose();
    }
}
