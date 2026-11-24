# План разработки для AI-агента: P2P Аудиозвонок (MVP) на .NET MAUI + SIPSorcery

## Контекст и цель проекта
Разработать минимально жизнеспособный продукт (MVP) для прямого P2P-аудиозвонка между двумя физическими Android-устройствами с открытым приложением. Весь стек строго на .NET / C#.

## Жесткие ограничения для AI (НЕ реализовывать в MVP)
- НЕ писать код для iOS, Windows, macOS (таргет проекта только `net10.0-android` или `net8.0-android`).
- НЕ делать фоновые сервисы (Foreground Service), пуш-уведомления (FCM) и системный экран звонка (`ConnectionService`). Считаем, что оба экрана активны.
- НЕ подключать внешние нативные C++ библиотеки для кодеков (Opus и т.д.). Использовать встроенный в SIPSorcery кодек **PCMU / PCMA (G.711, 8000 Hz, 16-bit, Mono)** — он работает на чистом C# без внешних зависимостей.
- НЕ делать регистрацию и БД. Идентификация по вводимому вручную строковому ID (например, "user1" и "user2").

## Технологический стек
1. **Signaling Server:** ASP.NET Core Web App + SignalR (один хаб для пересылки WebRTC-сигналов).
2. **Mobile Client:** .NET MAUI (только Android).
3. **WebRTC Engine:** NuGet-пакет `SIPSorcery` (чистый C# стек WebRTC, RTP, ICE, DTLS, SRTP).
4. **Signaling Client:** NuGet-пакет `Microsoft.AspNetCore.SignalR.Client`.
5. **Audio Capture/Playback:** Нативные Android API (`Android.Media.AudioRecord`, `Android.Media.AudioTrack`, `Android.Media.AudioManager`) обернутые в `IAudioEndPoint` от SIPSorcery.

---

## Пошаговый план реализации (Выполнять итеративно по шагам)

### Шаг 1: Создание Solution и SignalR-сервера (`CallServer`)
1. Создай минимальный ASP.NET Core проект `CallServer`.
2. Реализуй `SignalingHub : Hub` с хранением маппинга `ConcurrentDictionary<string, string>` (`UserId` -> `ConnectionId`).
3. Добавь методы хаба:
   - `Register(string userId)` — привязывает `Context.ConnectionId` к `userId`.
   - `SendOffer(string targetUserId, string callerId, string sdpOffer)` — пересылает SDP Offer целевому пользователю.
   - `SendAnswer(string targetUserId, string sdpAnswer)` — пересылает SDP Answer инициатору.
   - `SendIceCandidate(string targetUserId, string candidateJson)` — пересылает ICE-кандидата собеседнику.
   - `HangUp(string targetUserId)` — сигнал завершения звонка.
4. Настрой CORS (разрешить всё для локальной разработки) и замапь хаб на `/signaling`.

### Шаг 2: Настройка .NET MAUI проекта под Android (`CallClient`)
1. Создай .NET MAUI проект, оставь в `.csproj` только `TargetFrameworks` для Android.
2. Установи NuGet-пакеты: `SIPSorcery`, `Microsoft.AspNetCore.SignalR.Client`, `Microsoft.Extensions.Logging.Debug`.
3. В `Platforms/Android/AndroidManifest.xml` добавь разрешения:
   - `android.permission.INTERNET`
   - `android.permission.RECORD_AUDIO`
   - `android.permission.MODIFY_AUDIO_SETTINGS`
   - Добавь атрибут `android:usesCleartextTraffic="true"` в тег `<application>`, чтобы разрешить подключение к локальному HTTP SignalR-серверу по IP в локальной сети.

### Шаг 3: Реализация `AndroidAudioEndPoint` (Критически важный узел)
В `SIPSorcery` нет готового захвата звука под Android MAUI из коробки. Напиши класс `Platforms/Android/AndroidAudioEndPoint.cs`, реализующий интерфейс `SIPSorceryMedia.Abstractions.IAudioEndPoint` (или напрямую подключающийся к `MediaStreamTrack`).
Требования к классу:
1. **Формат аудио:** `AudioFormat` — `PCMU` (или `PCMA`), частота дискретизации `8000 Hz`, `ChannelIn.Mono` / `ChannelOut.Mono`, `Encoding.Pcm16bit`.
2. **Аудиорежим ОС:** При старте звонка переключать `AudioManager.Mode = Mode.InCommunication`, чтобы включилось аппаратное эхоподавление Android (AEC) и разговорный динамик (или `SpeakerphoneOn = true` для удобства теста).
3. **Захват микрофона (`AudioRecord`):**
   - Запускать чтение в фоновом потоке (`Task.Run`) с размером буфера 160 сэмплов (320 байт = 20 мс аудио при 8000 Гц).
   - Кодировать сырые PCM16 сэмплы через встроенный в SIPSorcery `MuLawEncoder.LinearToMuLawSample` (или `G711` энкодер из `SIPSorcery.Media`).
   - Вызывать событие `OnAudioSourceEncodedSample(uint durationRtpUnits, byte[] sample)` каждые 20 мс (`durationRtpUnits = 160`).
4. **Воспроизведение (`AudioTrack`):**
   - Настроить `AudioTrack` с `AudioUsageKind.VoiceCommunication` и `AudioContentType.Speech`.
   - В методе приема закодированных RTP-пакетов (`GotAudioRtp` / `ExternalAudioSinkGotSample`) декодировать байты обратно в PCM16 (`MuLawDecoder.MuLawToLinearSample`) и писать в `AudioTrack.Write(...)`.
5. **Очистка ресурсов:** Гарантированно останавливать и освобождать (`Stop()`, `Release()`, `Dispose()`) `AudioRecord` и `AudioTrack` при завершении звонка, возвращая `AudioManager.Mode = Mode.Normal`.

### Шаг 4: Реализация сервиса WebRTC + SignalR (`WebRtcCallService`)
Создай сервис для управления соединением:
1. Подключение к SignalR по заданному URL сервера и регистрация своего `UserId`.
2. Метод создания `RTCPeerConnection`:
   - В `RTCConfiguration` укажи публичный STUN-сервер: `stun:://google.com`.
   - Инициализируй `AndroidAudioEndPoint`, создай `MediaStreamTrack` с форматами `AudioEndPoint.GetAudioSourceFormats()` и `MediaStreamStatusEnum.SendRecv`, добавь трек в `RTCPeerConnection`.
   - Подпиши `RTCPeerConnection.OnAudioFormatsNegotiated` на установку формата в `AndroidAudioEndPoint`.
   - Подпиши `AndroidAudioEndPoint.OnAudioSourceEncodedSample` на `RTCPeerConnection.SendAudio`.
   - Подпиши `RTCPeerConnection.OnRtpPacketReceived` на передачу payload в `AndroidAudioEndPoint` для воспроизведения.
   - Подпиши `Onicecandidate` -> отправка кандидата через SignalR собеседнику.
   - Подпиши `Onconnectionstatechange` -> при статусе `connected` запускать `AndroidAudioEndPoint.StartAudio()`, при `disconnected/failed/closed` останавливать аудио.
3. Реализуй методы:
   - `StartCallAsync(string targetUserId)`: создает `RTCPeerConnection`, генерирует `createOffer()`, вызывает `setLocalDescription()`, отправляет Offer через SignalR.
   - Обработчик `OnOfferReceived`: сохраняет `callerId`, при нажатии "Ответить" (или автоматически для простоты MVP) создает `RTCPeerConnection`, вызывает `setRemoteDescription(offer)`, генерирует `createAnswer()`, вызывает `setLocalDescription(answer)` и шлет Answer обратно.
   - Обработчик `OnAnswerReceived`: вызывает `setRemoteDescription(answer)`.
   - Обработчик `OnIceCandidateReceived`: вызывает `addIceCandidate(...)` (учти буферизацию кандидатов, если они пришли до установки `RemoteDescription`).
   - `HangUpAsync()`: закрывает `RTCPeerConnection`, останавливает `AndroidAudioEndPoint` и уведомляет собеседника через SignalR.

### Шаг 5: Минималистичный UI (`MainPage.xaml`)
Сделай простой одностраничный интерфейс без сложной навигации:
1. Поле ввода `Server URL` (по умолчанию, например, `http://192.168.1`).
2. Поле ввода `My ID` (например, `user1`) и кнопка `Connect` (с запросом `Permissions.RequestAsync<Permissions.Microphone>()`).
3. Поле ввода `Target ID` (например, `user2`).
4. Кнопки: `Call`, `Answer` (активна при входящем), `Hang Up`.
5. Текстовый лог (`Label` или `Editor` внутри `ScrollView`), куда в реальном времени выводятся статусы SignalR, ICE-состояния (`checking`, `connected`) и ошибки для удобной отладки на телефонах без кабеля.

---

## Инструкция для работы AI
Не генерируй весь код одним сообщением. Начни с **Шага 1 (CallServer)**, покажи полную структуру файлов и код, затем жди моего подтверждения для перехода к **Шагу 2 и 3**. Особое внимание удели точной совместимости сигнатур методов актуальной версии пакета `SIPSorcery`.
