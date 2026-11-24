# VoiceBy2k — P2P аудиозвонок (MVP) на .NET MAUI + SIPSorcery

Прямой P2P-аудиозвонок между двумя Android-устройствами. Весь стек на .NET/C#:
ASP.NET Core + SignalR (сигналинг) и .NET MAUI + SIPSorcery (клиент).

[![Android APK](https://github.com/Saimon2k/VoiceBy2k/actions/workflows/android-release.yml/badge.svg)](https://github.com/Saimon2k/VoiceBy2k/actions/workflows/android-release.yml)
[Релиз v0.2](https://github.com/Saimon2k/VoiceBy2k/releases/tag/v0.2) — APK собран в CI.

План работ — [`docs/plan.md`](docs/plan.md) (исходный документ, sha256 совпадает с выданным).

## Статус

| Шаг | Содержание | Статус |
|-----|------------|--------|
| 1 | Solution + SignalR-сервер `CallServer` | ✅ готово, проверено интеграционным тестом (23/23) |
| 2 | .NET MAUI проект `CallClient` под Android | ✅ готово, собирается в подписанный APK |
| 3 | `AndroidAudioEndPoint` (AudioRecord/AudioTrack + G.711) | ✅ готово, компилируется в составе APK |
| 4 | `WebRtcCallService` (SIPSorcery + SignalR) | ✅ готово, собирается в APK |
| 5 | Минималистичный UI (`MainPage.xaml`) | ✅ готово, собирается в APK |

## Структура репозитория

```
VoiceBy2k/
├── VoiceBy2k.slnx                  # solution
├── README.md
├── nuget.config                    # локальный globalPackagesFolder внутри репозитория
├── .gitignore
├── .github/workflows/
│   └── android-release.yml         # CI: сборка APK и релиз по тегу v*
├── docs/
│   └── plan.md                     # исходный план разработки
├── notes/                          # результаты исследования API (проверено компиляцией/reflection)
│   ├── sipsorcery-api.md           # точные сигнатуры SIPSorcery 10.0.17 + аудит допущений плана
│   ├── android-audio-api.md        # точные API android.media + подводные камни
│   └── review-step2-3.md           # независимый ревью Шагов 2–3
├── src/
│   ├── CallServer/                 # Шаг 1: ASP.NET Core + SignalR
│   │   ├── CallServer.csproj
│   │   ├── Program.cs              # DI, CORS, /health, /api/users, MapHub("/signaling")
│   │   ├── Hubs/SignalingHub.cs
│   │   ├── Services/SignalingDirectory.cs
│   │   ├── appsettings.json        # Urls: http://0.0.0.0:5000
│   │   └── Properties/launchSettings.json
│   └── CallClient/                 # Шаги 2–3: .NET MAUI (только Android)
│       ├── CallClient.csproj       # TargetFramework net10.0-android, SIPSorcery 10.0.17
│       ├── MauiProgram.cs                  # DI: эндпоинт, сервис звонка, страница
│       ├── App.xaml(.cs)                   # старт без Shell: сразу MainPage
│       ├── MainPage.xaml(.cs)              # ★ Шаг 5: единственный экран + лог
│       ├── Services/WebRtcCallService.cs   # ★ Шаг 4: SignalR + RTCPeerConnection + аудио
│       ├── Platforms/Android/
│       │   ├── AndroidManifest.xml         # INTERNET/RECORD_AUDIO/MODIFY_AUDIO_SETTINGS + cleartext
│       │   ├── MainActivity.cs, MainApplication.cs
│       │   └── AndroidAudioEndPoint.cs     # ★ Шаг 3: IAudioEndPoint на AudioRecord/AudioTrack
│       └── Resources/…                     # иконка/сплэш/шрифты/стили MAUI
├── tests/
│   └── SignalingSmokeTest/         # интеграционный тест сервера (23 проверки)
└── tools/
    └── dotnet.sh                   # обёртка над локальным SDK + Android SDK/JDK
```

`probe/` — одноразовые проекты, которыми проверялись API (в git не входит, пересоздаются).
Локальные toolchain-папки `.dotnet/`, `android-sdk/`, `jdk/` тоже в `.gitignore`.

## 0. Среда этой машины (важно)

Системного `dotnet`/Java/Android SDK здесь нет — всё поставлено локально внутрь рабочей папки:

- `.dotnet/` — .NET SDK 10.0.404;
- `android-sdk/` — Android SDK (platform 36, build-tools 36.0.0), ставился через
  `InstallAndroidDependencies`;
- `jdk/` — Microsoft OpenJDK 17.

Всё запускается через `tools/dotnet.sh` (прокидывает `DOTNET_ROOT`, `ANDROID_HOME`, `JAVA_HOME`,
уводит кэши NuGet/CLI в репозиторий и обходит ограничения sandbox — см. комментарии в скрипте).

> На обычной машине с установленными .NET 10 SDK + `dotnet workload install maui-android` +
> Android SDK/JDK 17 достаточно обычного `dotnet` вместо `./tools/dotnet.sh`.

Однократная подготовка Android-тулчейна (уже выполнена здесь):

```bash
./tools/dotnet.sh workload install maui-android

./tools/dotnet.sh build src/CallClient/CallClient.csproj -t:InstallAndroidDependencies \
  -f net10.0-android \
  -p:AndroidSdkDirectory="$PWD/android-sdk" \
  -p:JavaSdkDirectory="$PWD/jdk" \
  -p:AcceptAndroidSDKLicenses=True
```

## 1. SignalR-сервер (`CallServer`)

```bash
./tools/dotnet.sh build VoiceBy2k.slnx
./tools/dotnet.sh run --project src/CallServer          # http://0.0.0.0:5000
```

Сервер слушает все интерфейсы на 5000 (`appsettings.json` → `"Urls": "http://0.0.0.0:5000"`),
поэтому доступен с телефонов в локальной сети. Порт: `ASPNETCORE_URLS=http://0.0.0.0:5001 ...`.

Отладочные эндпоинты (открываются браузером с телефона):

| Метод | Путь | Назначение |
|-------|------|------------|
| GET | `/` | «сервер жив» + список онлайн-пользователей |
| GET | `/health` | `{"status":"ok","utc":"..."}` |
| GET | `/api/users` | `{"count":2,"users":["user1","user2"]}` |

### Контракт сигналинга

Клиент → сервер (хаб `/signaling`), все методы возвращают `bool` (`false` = адресат не в сети):

| Метод | Параметры | Пересылает событие |
|-------|-----------|--------------------|
| `Register` | `string userId` | — |
| `SendOffer` | `string targetUserId, string callerId, string sdpOffer` | `OfferReceived(callerId, sdpOffer)` |
| `SendAnswer` | `string targetUserId, string sdpAnswer` | `AnswerReceived(sdpAnswer)` |
| `SendIceCandidate` | `string targetUserId, string candidateJson` | `IceCandidateReceived(candidateJson)` |
| `HangUp` | `string targetUserId` | `PeerHungUp()` |

Дополнительно сервер шлёт `RegistrationLost()` старому соединению, если этот `userId`
зарегистрировало другое соединение (перезапуск приложения на телефоне).

### Интеграционный тест сервера

```bash
./tools/dotnet.sh run --project src/CallServer    # в отдельном терминале
./tools/dotnet.sh run --project tests/SignalingSmokeTest --no-build -- http://127.0.0.1:5000
```

23 проверки: доступность сервера, регистрация, Offer→Answer→ICE→HangUp, офлайн-адресат,
`HubException` при пустом ID и отправке без регистрации, перехват занятого ID, освобождение ID
после disconnect. Фактический прогон: **23/23 PASS**.

## 2. MAUI-клиент (`CallClient`, только Android)

- `<TargetFramework>net10.0-android</TargetFramework>` — один таргет, платформы iOS/Windows/macOS удалены.
- Пакеты: `SIPSorcery 10.0.17`, `Microsoft.AspNetCore.SignalR.Client 10.0.15`,
  `Microsoft.Extensions.Logging.Debug 10.0.0`, `Microsoft.Maui.Controls`.
- `Platforms/Android/AndroidManifest.xml`:
  `INTERNET`, `ACCESS_NETWORK_STATE`, `RECORD_AUDIO`, `MODIFY_AUDIO_SETTINGS`,
  `android:usesCleartextTraffic="true"` (локальный HTTP-сигналинг по IP).
- `minSdk 24` / `targetSdk 36` (нужны `AudioRecord.Builder`, `AudioTrack.Builder`,
  `RecordStatus.ErrorDeadObject`; API 21–23 не нужны для MVP).

Сборка APK (обычная отладочная, fast deployment — не самодостаточная):

```bash
./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android
# результат: src/CallClient/bin/Debug/net10.0-android/com.voiceby2k.callclient-Signed.apk (~16 МБ)
```

Для установки на **два реальных телефона** через `adb install` нужен самодостаточный APK
со встроенными managed-сборками (Debug-сборка по умолчанию использует fast deployment и без
deploy-tooling на втором телефоне не запустится):

```bash
# только arm64 (все современные телефоны), ~54 МБ
./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android \
  -p:EmbedAssembliesIntoApk=true -p:RuntimeIdentifier=android-arm64
adb install -r src/CallClient/bin/Debug/net10.0-android/android-arm64/com.voiceby2k.callclient-Signed.apk

# либо все ABI (arm64 + x86_64), ~99 МБ
./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android -p:EmbedAssembliesIntoApk=true
```

Проверка манифеста собранного APK:

```bash
./android-sdk/build-tools/36.0.0/aapt2 dump permissions \
  src/CallClient/bin/Debug/net10.0-android/com.voiceby2k.callclient-Signed.apk
```

### CI и релизы (GitHub Actions)

Флоу [`.github/workflows/android-release.yml`](.github/workflows/android-release.yml) собирает
подписанный APK (Release, arm64, managed-сборки встроены) и прикладывает его к GitHub Release:

- **по тегу**: `git tag -a v0.2 -m "..." && git push origin v0.2` — флоу запустится сам,
  соберёт APK и создаст/обновит релиз с этим тегом;
- **вручную**: `gh workflow run "Android APK" --ref main -f tag=v0.1` — сборка с публикацией
  релиза для указанного тега (без параметра `tag` — только артефакт workflow).

Релиз v0.2: <https://github.com/Saimon2k/VoiceBy2k/releases/tag/v0.2> (APK ~27 МБ,
`com.voiceby2k.callclient-Signed.apk`, подписан debug-ключом CI — только для тестов).

Скачать APK из последнего релиза:

```bash
gh release download v0.2 -p com.voiceby2k.callclient-Signed.apk
adb install -r com.voiceby2k.callclient-Signed.apk
```

Версия APK берётся из `CallClient.csproj` (`ApplicationDisplayVersion`); при новом теге
обновляйте её, чтобы артефакт соответствовал тегу.

## 3. `AndroidAudioEndPoint` (критический узел)

Готового Android-эндпоинта в SIPSorcery **нет** (пакета `SIPSorceryMedia.Android` не существует),
поэтому класс реализует `SIPSorceryMedia.Abstractions.IAudioEndPoint` напрямую поверх
`Android.Media.AudioRecord` / `AudioTrack`.

```
микрофон ──AudioRecord(PCM16, 8 кГц, моно)──▶ 160 сэмплов (20 мс)
        ──MuLawEncoder.LinearToMuLawSample──▶ 160 байт PCMU
        ──OnAudioSourceEncodedSample(160 units, 160 Б)──▶ pc.SendAudio

pc.OnAudioFrameReceived(EncodedAudioFrame) ──▶ GotEncodedMediaFrame
        ──MuLawDecoder.MuLawToLinearSample (или ALawDecoder для PCMA)──▶ short[160]
        ──AudioTrack.Write──▶ динамик
```

Ключевые решения:

- **Формат:** только PCMU (G.711 µ-law), 8 кГц, моно, 20 мс кадры; `AudioFormat`
  создаётся как `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)`. PCMA сознательно не
  предлагается, пока нет A-law-кодирования (иначе возможен µ-law байт под PCMA payload type).
- **AEC/разговорный режим:** при старте `AudioManager.Mode = Mode.InCommunication` (включает
  аппаратный эхоподавитель/шумоподавление) и `SpeakerphoneOn = true` (MVP — чтобы тестировать без
  наушников). При `Close()` — `SpeakerphoneOn = false`, `Mode = Normal`.
- **Захват:** `AudioSource.VoiceCommunication` с откатом на `AudioSource.Mic`; чтение в отдельном
  `LongRunning`-потоке, `AudioRecord.Read(short[])` блокирующий ~20 мс и сам задаёт темп; короткое
  чтение добивается тишиной, чтобы не поплыли RTP-таймстампы.
- **Воспроизведение:** `AudioTrack` в `AudioTrackMode.Stream`, `AudioUsageKind.VoiceCommunication`,
  `AudioContentType.Speech`; декодирование и `Write(short[])` прямо в колбэке RTP-потока.
- **Очистка:** нативным `AudioRecord` владеет **сам цикл захвата** и освобождает его в `finally`
  (после того как блокирующий `Read()` точно вернулся) — `CloseAudio()` только отменяет токен,
  делает `Stop()` и ждёт завершения цикла; при таймауте ресурс не освобождается снаружи, чтобы
  не поймать native use-after-release. `AudioTrack` освобождается под `_playbackLock`.
  `Dispose()` вызывает `Close()` (на UI-потоке лучше сначала `await Close()`).

### Отличия от буквы плана (подтверждено реальным API 10.0.17)

План писался по памяти о старом API SIPSorcery, часть имён не существует. Сверено reflection-дампом
и компиляцией (см. [`notes/sipsorcery-api.md`](notes/sipsorcery-api.md)):

| В плане | В реальности (10.0.17) |
|---|---|
| `AudioFormatEnum.PCMU` | `AudioCodecsEnum.PCMU` (=1) или `SDPWellKnownMediaFormatsEnum.PCMU` (=0); `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)` |
| `Encoding.Pcm16bit`, `ChannelIn.Mono/ChannelOut.Mono` в AudioFormat | Это типы **Android.Media**, а не SIPSorcery; у `AudioFormat` есть `ChannelCount`/`ClockRate`. `Encoding.Pcm16bit` используется для AudioRecord/AudioTrack |
| `IAudioEndPoint` с `GotAudioRtp` | Основной путь — `GotEncodedMediaFrame(EncodedAudioFrame)`; `GotAudioRtp` помечен `[Obsolete]`, но реализован для совместимости |
| `pc.SendAudio` | Существует, но объявлен в базовом `RTPSession`; на `pc` доступен как `pc.SendAudio(uint durationRtpUnits, byte[] sample)` |
| `pc.setRemoteDescription(...)` как async | Синхронный, возвращает `SetDescriptionResultEnum` (проверять `== OK`) |
| `RTCIceCandidate.ToJson()` | `toJSON()` (нижний регистр), `candidate.candidate` — SDP-строка |
| `OnAudioFormatsNegotiated`, `OnRtpPacketReceived`, `onicecandidate` | Существуют как `Action<...>`; `OnAudioFormatsNegotiated`/`OnRtpPacketReceived` — в `RTPSession` |
| `AudioSinkErrorDelegate`, `RawSampleDelegate` | `SourceErrorDelegate(string)` и `RawAudioSampleDelegate(AudioSamplingRatesEnum, uint, short[])` |

### Подводные камни Android, которые учтены

- `AudioFormat.Builder.SetChannelMask` в биндингах типизирован как `ChannelOut`. Для **захвата**
  нужен входной mask `0x10`, поэтому используется `(ChannelOut)(int)ChannelIn.Mono`; для
  воспроизведения — обычный `ChannelOut.Mono` (`0x4`). Иначе `AudioRecord` падает на устройстве.
- `AudioTrack.ModeStream/ModeStatic` в этом биндинге нет — только `AudioTrackMode.Stream`.
- `Encoding.Pcm16bit` (именно так, с маленькой `b`).
- `AudioManager.SpeakerphoneOn` помечен obsolete с API 34; для MVP оставлен под
  `#pragma warning disable CA1422` (перспективная замена — `SetCommunicationDevice()` на API 31+).
- Permission `RECORD_AUDIO` — runtime-разрешение; запрос будет в UI Шага 5
  (`Permissions.RequestAsync<Permissions.Microphone>()`), до этого эндпоинт падает с понятной ошибкой.

## 4. `WebRtcCallService` — сигналинг + WebRTC

Один класс держит одно SignalR-соединение и один `RTCPeerConnection` на звонок.

**Исходящий звонок** (`StartCallAsync`): `createOffer()` → `setLocalDescription()` →
`SendOffer` через хаб → приём `AnswerReceived` → `setRemoteDescription(answer)` (синхронный,
возвращает `SetDescriptionResultEnum`, проверяем `== OK`).

**Входящий** (`OfferReceived` → состояние `Ringing` → кнопка «Ответить» → `AnswerAsync`):
`setRemoteDescription(offer)` → `createAnswer()` → `setLocalDescription()` → `SendAnswer`.

**ICE**: `onicecandidate` → `candidate.toJSON()` → `SendIceCandidate`; входящие кандидаты
разбираются через `RTCIceCandidateInit.TryParse` и буферизуются, пока remote SDP не применён
(включая случай, когда входящий звонок ещё звонит и `pc` ещё не создан).

**Аудио-обвязка (ровно по одной подписке, чтобы не дублировать звук):**
- трек: `new MediaStreamTrack(_audioEndPoint.GetAudioSourceFormats(), SendRecv)` → `pc.addTrack`;
- отправка: `endpoint.OnAudioSourceEncodedSample` → `pc.SendAudio(durationRtpUnits, sample)`;
- приём: `pc.OnAudioFrameReceived` → `endpoint.GotEncodedMediaFrame(frame)`;
- кодек: `pc.OnAudioFormatsNegotiated` → `SetAudioSourceFormat/SetAudioSinkFormat`;
- старт аудио: `onconnectionstatechange == connected` → `endpoint.Start()`;
  `disconnected` → пауза/стоп аудио (ICE может восстановиться), `failed/closed` → полная очистка
  (`pc.close()` + `Dispose()`, отписка обработчиков, `endpoint.Close()`).

**Отличия от буквы плана:** STUN из плана (`stun:://google.com`) невалиден — используются
`stun:stun.cloudflare.com:3478` и `stun:stun.l.google.com:19302`; ответ на входящий — вручную
кнопкой «Ответить» (в плане допускалось и авто-ответ); при занятости входящему отправляется
`HangUp` («занято»).

## 5. UI (`MainPage`)

Один экран, без Shell:
1. **Адрес сервера** (по умолчанию `http://10.0.2.2:5000` для эмулятора; для реальных телефонов —
   `http://<LAN-IP Windows>:5000`, см. раздел WSL2 ниже);
2. **Мой ID** + кнопка **«Подключиться»** (запрашивает разрешение `RECORD_AUDIO` и регистрирует ID);
3. **ID собеседника** + кнопка **«Позвонить»**;
4. **«Ответить»** (активна при входящем) и **«Сбросить»**;
5. **Статус** (Idle/Ringing/In call/Ended) и **живой лог**: SignalR-статусы, SDP/ICE, состояния
   `checking/connected`, ошибки, сообщения `AndroidAudioEndPoint` — всё с временем.
Адрес/IDы запоминаются в `Preferences` между запусками.

### Ручной тест на двух телефонах

1. На Windows: запустить `CallServer` (в WSL) и пробросить порт (см. WSL2 ниже).
2. На обоих телефонах установить APK, открыть приложение.
3. Телефон A: адрес сервера, `Мой ID = user1` → «Подключиться» (разрешить микрофон).
4. Телефон B: `Мой ID = user2` → «Подключиться».
5. A: `ID собеседника = user2` → «Позвонить»; на B — «Ответить».
6. Ожидаемо в логе обоих: `Offer доставлен`, `Answer применён`, серия `ICE: кандидат ...`,
   `Состояние соединения: connected`, затем `Аудио запущено: PCMU 8 кГц`.
7. Проверить, что `/api/users` на сервере показывает `user1, user2`, а на сервере в логе —
   `Offer routed`, `Answer routed`, `ICE candidate routed`.
8. «Сбросить» на любом телефоне → у собеседника `PeerHungUp` и состояние `Ended`.

### Ревью Шагов 4–5 и исправления

Независимое ревью: [`notes/review-step4-5.md`](notes/review-step4-5.md) — вердикт **fix-then-ship**.
Ключевое доказательство из ревью: на Linux-пробе (`probe/review45/`) два реальных
`RTCPeerConnection` через наш CallServer дошли до состояния `connected`, согласовали PCMU/8000 и
передали 25/25 аудио-кадров — то есть контракт сигналинга и вызовы SIPSorcery 10.0.17 корректны.
Ревью нашло 3 Major в обработке ICE; все исправлены (см. раздел «Fixes applied» в отчёте):

- **F1**: буфер ICE-кандидатов больше не очищается при создании `pc` (кандидаты, пришедшие пока
  телефон звонил, не теряются);
- **F2**: кандидаты, пришедшие **до** `OfferReceived` (SIPSorcery собирает их ещё в
  `setLocalDescription`), складываются в orphan-буфер и переносятся в очередь звонка;
- **F3**: не-`OK` `setRemoteDescription(answer)` теперь завершает звонок с уведомлением собеседника,
  а не оставляет UI в `Connecting`;
- плюс F4–F15: неблокирующие обработчики SignalR, логирование ICE-состояний
  (`checking/connected/failed`), авто-перерегистрация при `RegistrationLost`, таймаут «нет ответа» 45 с,
  аудио-ошибки в UI, вынос создания `pc` с UI-потока, guard от двойного Connect.

## Ревью Шагов 2–3 и исправления

Шаги 2–3 прошли независимый ревью: [`notes/review-step2-3.md`](notes/review-step2-3.md)
(вердикт **fix-then-ship**). Найдено 1 Critical + 3 Major — исправлено:

| ID | Что было | Что сделано |
|----|----------|-------------|
| F1 (C) | `CloseAudio` освобождал `AudioRecord`, пока цикл мог быть внутри `Read` → native use-after-release | владение ресурсом передано циклу захвата (`finally` освобождает после возврата из `Read`), `CloseAudio` ждёт задачу `WaitAsync(2s)` и при таймауте не освобождает снаружи; после `Read` — повторная проверка отмены |
| F2 (M) | `Start()` без отката: ошибка после старта динамика оставляла грязный `AudioMode`/полуоткрытый трек | `Start()` при любой ошибке делает `Close()` (освобождение + `Mode = Normal`) и бросает `InvalidOperationException` с подсказкой про `RECORD_AUDIO`; `Play()`/`StartRecording()` обёрнуты |
| F3 (M) | PCMA предлагался приёмнику, но источник умел только µ-law | PCMA убран из форматов; PCMU — единственный формат в обе стороны |
| F4 (M) | смерть цикла захвата (`Read`-ошибка/`ErrorDeadObject`) оставляла `_captureTask != null` → `StartAudio` больше никогда не запускался | цикл сам чистит состояние в `finally`; `StartAudio` проверяет `IsCompleted: false` и может перезапуститься; `ErrorDeadObject` явно сигналит о необходимости Close/Start |
| F6/F9 (m) | результат `AudioTrack.Write` игнорировался; старт-фейл освобождал трек вне `_playbackLock` | досылка остатка по возврату `Write`, отрицательные коды → ошибка; освобождение только под `_playbackLock`, публикация трека после успешного `Play()` |
| F7 (m) | `RestrictFormats` при пустом результате возвращал нефильтрованный список | возвращается пустой список (согласование честно падает) |
| F13 (m) | `Close()` всегда сбрасывал чужой аудиорежим | восстанавливаем, только если сами включали (`_audioModeEntered`) |
| F14 | Debug-APK fast-deployment не самодостаточен для второго телефона | добавлена инструкция сборки с `-p:EmbedAssembliesIntoApk=true` |

Остались осознанно отложенными (не мешают MVP, отмечены в ревью): аллокация 160 Б на кадр
захвата (безопаснее переиспользования буфера при асинхронной отправке RTP), 60 мс буферы устройств
и блокирующий `AudioTrack.Write` на RTP-потоке (латентность/джиттер — мерить на телефонах),
принудительная громкая связь вместо `SetCommunicationDevice` на API 31+, отсутствие
audio focus/jitter-буфера в эндпоинте, `ExternalAudioSourceRawSample`/устаревший `GotAudioRtp`
как неиспользуемые пути.

## Проверено на этой машине

```
./tools/dotnet.sh build VoiceBy2k.slnx
→ Build succeeded. 0 Warning(s), 0 Error(s) (CallServer + SignalingSmokeTest + CallClient)

./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android -p:EmbedAssembliesIntoApk=true -p:RuntimeIdentifier=android-arm64
→ Build succeeded. 0 Warning(s), 0 Error(s)
→ src/CallClient/bin/Debug/net10.0-android/android-arm64/com.voiceby2k.callclient-Signed.apk (~54 МБ,
  managed-сборки внутри APK: lib/arm64-v8a/lib_{CallClient,SIPSorcery,SIPSorceryMedia.Abstractions}.dll.so)
```

Манифест собранного APK (`aapt2`): `minSdkVersion=24`, `targetSdkVersion=36`,
`usesCleartextTraffic=true`, permissions: `INTERNET`, `ACCESS_NETWORK_STATE`, `RECORD_AUDIO`,
`MODIFY_AUDIO_SETTINGS`, label `VoiceBy2k`, package `com.voiceby2k.callclient`.

CI (GitHub Actions, run 45469956150): **success** — все шаги зелёные (SDK 36, MAUI workload,
Release-сборка, проверка манифеста/подписи, upload artifact, создание релиза). APK релиза v0.1:
26 381 361 байт, `sha256:11bdb3e4…` (на CI debug-keystore создаётся заново, поэтому digest
отличается от локальной сборки — это нормально).

Ревью Шагов 4–5 и Linux-проба: `notes/review-step4-5.md` + `probe/review45/` — два реальных
`RTCPeerConnection` через CallServer дошли до `connected`, PCMU/8000 согласован, 25/25 кадров
получено. После исправлений must-fix заново проверено: клиент собирается с **0 warnings / 0 errors**.

Релиз **v0.2** собран и опубликован CI по тегу (`Android APK`, run 45483593069): success,
APK `com.voiceby2k.callclient-Signed.apk` — 26 710 049 байт, `versionName=0.2`, `versionCode=2`,
`sha256:35822a37…` (совпадает с digest ассета). Релиз v0.1 (Шаги 1–3) остаётся в истории.

Шаги 4–5 добавляют `WebRtcCallService` и UI; клиент по-прежнему собирается без предупреждений,
APK содержит встроенные managed-сборки (`lib/arm64-v8a/lib_{CallClient,SIPSorcery,...}.dll.so`).

Оговорка: **на реальном устройстве звонок ещё не запускался** — подключённого Android-устройства
в этой среде нет. Проверены: компиляция, XAML-генерация, сборка APK, контракт сигналинга
(интеграционный тест сервера). Проверка 8 кГц G.711, задержки, эха и AEC — только на железе,
по шагам «Ручной тест на двух телефонах» выше.

## Подключение Android-устройств к серверу в этой среде (WSL2)

Сервер запускается внутри WSL2, у него адрес вида `172.24.x.x`. Телефоны в домашней LAN его не видят.

**A. Mirrored networking (рекомендуется, Windows 11 22H2+ / WSL 2.0+)**
`%UserProfile%\.wslconfig`:
```ini
[wsl2]
networkingMode=mirrored
```
затем `wsl --shutdown`, открыть WSL заново. Сервер на `0.0.0.0:5000` доступен по LAN-IP Windows.

**B. Port proxy (если mirrored недоступен)**
В PowerShell от администратора:
```powershell
$wslIp = (wsl hostname -I).Trim().Split(' ')[0]
netsh interface portproxy add v4tov4 listenport=5000 listenaddress=0.0.0.0 connectport=5000 connectaddress=$wslIp
New-NetFirewallRule -DisplayName "VoiceBy2k CallServer" -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow
```
Телефон подключать на `http://<LAN-IP Windows>:5000`; IP WSL меняется после перезагрузки — повторить.

**Android-эмулятор** (на Windows): адрес сервера `http://10.0.2.2:5000`.

## Что дальше

Все пять шагов плана реализованы. Осталось проверить на реальном железе (два телефона) по
инструкции выше. Возможные улучшения после MVP-теста:
- jitter-буфер и подстройка задержки на клиенте (сейчас кадры играются в порядке прихода);
- `AudioManager.SetCommunicationDevice` на API 31+ вместо устаревшего `SpeakerphoneOn`;
- audio focus, чтобы музыка других приложений не играла поверх звонка;
- индикация качества соединения и таймаут «нет ответа»;
- CI: автоматический прогон сборки сервера/тестов на PR (сейчас флоу только собирает APK).
