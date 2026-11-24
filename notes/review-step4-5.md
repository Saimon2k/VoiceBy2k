# Review — Steps 4–5 (`WebRtcCallService` + single-page UI)

- Reviewer: `step45-reviewer` (independent review, task-4 on the team board)
- Date: 2026-11-25
- Reviewed snapshot (hashes taken before the review and re-checked afterwards — unchanged):
  - `src/CallClient/Services/WebRtcCallService.cs` — 951 lines, sha256 `65ff897c…2eea9a2`, mtime 00:53:52
  - `src/CallClient/MainPage.xaml.cs` — sha256 `85ed0428…11310ad`, `MainPage.xaml` — `cb9fe0d9…6e1dda`
  - `src/CallClient/MauiProgram.cs` — `b1706a01…2f2c9`, `App.xaml.cs` — `d5c6ceb3…e5a392`
  - Step-3 endpoint used as read-only API surface: `Platforms/Android/AndroidAudioEndPoint.cs` — `4eb049de…0f58`
- Read: `docs/plan.md` (Steps 4–5), `notes/sipsorcery-api.md`, `notes/review-step2-3.md`,
  `src/CallServer/Hubs/SignalingHub.cs`, `SignalingDirectory.cs`, `CallServer/Program.cs`, manifest,
  `CallClient.csproj`, all files above.
- **Limitation: no Android device/emulator was available.** `adb` cannot even start its daemon in this
  sandbox (`~/.android` is read-only, no USB devices), so on-device behaviour (permissions dialog,
  `AndroidAudioEndPoint` capture/playback, audio routing/AEC) is **reasoned, not executed**. Everything
  signalling/WebRTC below *was* executed end-to-end on Linux against the real CallServer (see E2).

---

## Verdict: **FIX-THEN-SHIP**

The service gets the hard parts right: the SignalR contract matches the server exactly, the
SIPSorcery 10.0.17 calls are the verified ones, audio wiring is single-subscription (no double audio),
handlers are detached and the peer connection/audio endpoint are closed on every path. Build is clean
and a full offer/answer/trickle-ICE/PCMU call between two real `RTCPeerConnection`s over the real hub
**reaches `connected` and passes audio frames** (probe E2).

However, ICE candidate handling has **3 Major defects** that make calls unreliable on a real phone —
one of them is proven by the probe to discard candidates on *every* call:

1. candidates that arrive before `OfferReceived` are silently dropped (F2) — the probe shows the
   caller's host+srflx candidates are always emitted **before** its `SendOffer` invoke, so the callee
   always loses them;
2. candidates buffered while `Ringing` are thrown away by `_pendingRemoteCandidates.Clear()` inside
   `CreatePeerConnection` (F1) — the probe shows the callee ending up with **0** remote candidates
   even though 2 were buffered;
3. a failed `setRemoteDescription(answer)` leaves the caller stuck in `Connecting` with a live peer
   connection and no recovery other than pressing Hang Up (F3).

The probe calls still connected in all variants only because SIPSorcery discovered peer-reflexive
candidates from the caller's checks — i.e. they worked *despite* the wiring, which is exactly the kind
of fragility that fails on real NAT/phone networks. All three fixes are small and localized
(~30 lines total in `WebRtcCallService.cs`). UI, DI wiring, permission flow and plan coverage are fine.

---

## Evidence (commands actually run in this workspace)

### E1 — required build (workspace-local SDK 10.0.404 via `./tools/dotnet.sh`)

```
$ ./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android
  Restored /home/saimon2k/VoiceBy2k/src/CallClient/CallClient.csproj (in 2.83 sec).
  XAML source generation is enabled (MauiXamlInflator=SourceGen). ...
  CallClient -> .../bin/Debug/net10.0-android/CallClient.dll

Build succeeded.
    0 Warning(s)
    0 Error(s)

Time Elapsed 00:00:27.89        (wall 38.4 s incl. restore; second incremental run 00:00:06.07)
```
Log: `probe/review45/build-callclient.log`. **0 warnings / 0 errors** — required status met.

### E2 — end-to-end signaling + SIPSorcery probe (the important evidence)

Scratch project `probe/review45/` (`net10.0`, `SIPSorcery 10.0.17`,
`Microsoft.AspNetCore.SignalR.Client 10.0.15` — exact client versions). It reproduces
`WebRtcCallService`'s flow: two hub clients (`probe-user1` caller, `probe-user2` callee) against the
real CallServer on `http://127.0.0.1:5000/signaling`; real `RTCPeerConnection`s; `MediaStreamTrack`
built from a PCMU `AudioFormat` list exactly like `GetAudioSourceFormats()`; candidates serialized
with `candidate.toJSON()` and parsed with `RTCIceCandidateInit.TryParse`; buffering until remote
description; `SendAudio(160, pcmu160)` after connect. Three variants:
`v1` = exact current service behaviour (buffer cleared in `CreatePeerConnection` + flush before
`setLocalDescription`), `v2` = keep buffer, `v3` = keep buffer + flush after `setLocalDescription`.
Run with `./tools/dotnet.sh run --project probe/review45/Review45Probe.csproj -- <variant> <ringMs> <candDelayMs>`;
raw outputs in `probe/review45/out-*.txt`. Server killed afterwards (required).

Result — **all variants prove the API usage is correct**:

| run | callee candidates | outcome |
|---|---|---|
| `v1 1500 0` (exact service) | 3 received: 1 **dropped pre-offer**, 1 **buffered→cleared@create**, 1 added | both PCs `connected`, PCMU@8000 negotiated, **25/25 audio frames received** |
| `v1 6000 1200` (exact service, candidates land while Ringing) | 2 buffered, **2 cleared@CreatePeerConnection**, **0 added** | both PCs still `connected` (via peer-reflexive discovery), audio OK |
| `v2 6000 1200` (only F1 fixed) | 2 buffered, 2 flushed, 2 added | `connected`, audio OK — confirms the minimal F1 fix works |
| `v3 6000 1200` (output `out-ringing-v3.txt`) | 2 buffered, flush AFTER `setLocalDescription` also works | `connected`, audio OK → flush ordering at `:322` is **fine**, no change needed |

Key probe excerpts (exact-service run `v1 1500 0`):

```
[  1838 ms] caller: local candidate #1 emitted (SendOffer issued=False ...) host 172.x
[  1921 ms] caller: local candidate #2 emitted (SendOffer issued=False ...) srflx
[  2005 ms] caller: SendOffer invoke issued (candidates already emitted before SendOffer: 2)
[  2086 ms] callee: ICE recv #1 DROPPED (no offer/pc yet)
[  2731 ms] callee: ICE recv #2 BUFFERED during Ringing (... queue=1)
[  2995 ms] CreatePeerConnection: CLEARED 1 buffered candidate(s) (service line :580)
...
caller pc state : connected   callee pc state : connected
callee audio frames rx : 25
PROBE_RESULT: OK
```

Conclusions from E2 (no guessing):
- hub method/event names + argument order are **correct** (`Register`, `SendOffer(target,callerId,sdp)`,
  `SendAnswer(target,sdp)`, `SendIceCandidate(target,json)`, `HangUp(target)`; events
  `OfferReceived(callerId,sdp)`, `AnswerReceived(sdp)`, `IceCandidateReceived(json)`, `PeerHungUp`,
  `RegistrationLost`);
- `createOffer` → `setLocalDescription` (Task) → `createAnswer` → `setRemoteDescription` (sync
  `SetDescriptionResultEnum`) → `addIceCandidate` are the right 10.0.17 calls; `RTCIceCandidateInit.TryParse`
  on `toJSON()` parsed all candidates with zero failures;
- PCMU is negotiated on both sides and `SendAudio(160, byte[])` → `OnAudioFrameReceived` works
  (single-subscription direction the service uses);
- **F2 is not theoretical**: `setLocalDescription` starts ICE gathering and SIPSorcery emits host +
  srflx candidates *before* the `SendOffer` invoke is even made (2 of 2 candidates in the run above),
  so the callee's `:509-512` guard discards them on every call;
- **F1 is reproduced**: candidates that do arrive while `Ringing` are buffered (`:522`) and then wiped by
  `CreatePeerConnection` (`:580`) → `callee ICE added to pc: 0`;
- a call still reaches `connected` with zero remote candidates at the callee only because of
  peer-reflexive candidate discovery — fragile, not "working";

### E3 — no device
`./android-sdk/platform-tools/adb devices` cannot start the daemon (`adb_utils.cpp: Cannot mkdir
'/home/saimon2k/.android': Read-only file system`; no USB devices). So the on-device half of the
verdict (Android audio, permissions, routing, backgrounding) is **unverified**; see caveats.

---

## Findings

Severity: **C**ritical / **M**ajor / **m**inor / **nit**. `S` = `WebRtcCallService.cs`, `U` = `MainPage.xaml.cs`.

| ID | Sev | Location | Finding | Minimal fix |
|---|---|---|---|---|
| F1 | **M** | `S:580` (clear) vs `S:514-524` (buffer), `S:716-739` (flush) | `CreatePeerConnection()` calls `_pendingRemoteCandidates.Clear()`. In `AnswerAsync` it runs **after** the Ringing window, so every candidate buffered while the phone was ringing is silently discarded before `setRemoteDescription` and the flush can never see them. Probe E2 (`v1 6000 1200`) shows **2 buffered → 2 cleared → 0 added**. | Delete `S:580`. The list is already cleared by `CleanupCallAsync` (`S:832`) and is empty when the caller creates its pc, so no stale candidates can leak. |
| F2 | **M** | `S:509-512`, `S:492-534` | ICE candidate received while there is no pc and no pending offer is silently thrown away. Because SIPSorcery gathers during `setLocalDescription` and `SendOffer` is invoked *after* that (probe: both host and srflx candidates emitted before the invoke), the callee **always** loses the caller's first candidates — typically the host candidate that makes a same-LAN call direct. No log line at all, so this is undebuggable on a phone. | Keep a small bounded "pre-call" list (`_orphanRemoteCandidates`, cap e.g. 32): on candidate with no call/pending offer, buffer it instead of `return`; in `HandleOfferReceivedAsync` move it into `_pendingRemoteCandidates` (optionally filter by `candidateInit.usernameFragment` against the offer's `a=ice-ufrag`); clear it in `CleanupCallAsync` and on busy/reject. Add a log line. |
| F3 | **M** | `S:467-480` | If `setRemoteDescription(answer)` returns non-`OK`, the handler only logs and returns. The pc stays open, audio never starts, `State` stays `Connecting` forever and the peer is never told; the only way out is manual Hang Up (and the callee also stays in its own call). `AnswerAsync` handles the equivalent failure correctly (`S:314-320`). | In the non-OK branch: log, `await CleanupCallAsync(notifyPeer: true)`, `RaiseState(CallState.Ended)`. |
| F4 | m | `S:551-561`, `S:380-403` | `RunGuarded` is not really detached: it returns the `Task.Run(...)` task of the *whole action*, and the SignalR client awaits that task before processing the next incoming message. Probe E2 demonstrated this: while the OfferReceived handler was busy/waiting, subsequently arriving ICE messages were not processed for 8 s. Any handler waiting on `_callGate` therefore stalls all later hub messages on that connection (e.g. up to the 10 s `HubInvokeTimeout`, or the SignalR server timeout for the un-timed HangUp invokes at `S:424`/`S:844`). No loss, but delayed answer/ICE/hangup processing. | Make the handler return immediately: `hub.On(... , () => { _ = RunGuarded(...); return Task.CompletedTask; })` (RunGuarded already catches), or change `RunGuarded` to start the task and return `Task.CompletedTask`. |
| F5 | m (plan gap) | `S:674-714` | Only `pc.onconnectionstatechange` is subscribed/logged. Plan Step 5 explicitly asks the log to show **ICE states (`checking`, `connected`)**; the log never shows `checking`, `gathering`, or ICE errors, which is exactly what you need when a two-phone call fails to connect. | Subscribe `pc.oniceconnectionstatechange` (`RTCIceConnectionState.checking/connected/failed`), optionally `onicegatheringstatechange` and `onicecandidateerror`, and log them with the existing `LogLine`. |
| F6 | m | `S:251-254`, `S:279-284` | "Already in a call" guard throws inside the `try`, whose `catch` unconditionally calls `CleanupCallAsync(notifyPeer: false)`. If an incoming call wins the `_callGate` race while the user presses Call, the pending incoming offer is destroyed silently and the caller keeps ringing with no HangUp. | Perform the busy check before entering `try`, or use a separate exception/flag so the catch only tears down what this call created. |
| F7 | m | `S:102-186`, `U:50-64` | `ConnectAsync` is not serialized (no gate/in-flight flag) and `_hub` is assigned before `StartAsync`; two overlapping calls (possible when the button is only disabled *after* the permission `await`, `U:53-61`) create two hubs — the first can stay connected but unregistered/leaked (server `RegistrationLost`/displaced mapping). | Disable the button before `await Permissions…`, add an `_isConnecting` flag or a `_hubGate`; check `hub.State` before creating a new connection. |
| F8 | m | `U:39-75`, `S:189-229` | No Disconnect in the UI; `DisconnectAsync` is never called from `MainPage`. Because Connect stays enabled during a call (`ApplyState` never disables it), pressing "Подключиться" mid-call silently drops the call (`ConnectAsync` → `DisconnectAsync` → `CleanupCallAsync(notifyPeer: true)`) and reconnects. | Disable Connect while `State != Idle`, or add an explicit Disconnect button / confirm dialog; simplest: guard `ConnectAsync` with "now is not Idle → ignore". |
| F9 | m | `S:536-549`, `S:419-428` | Events carry no sender id (`SignalingHub.cs:151,213`: `AnswerReceived(sdp)`, `PeerHungUp()`), and the service does not correlate them with `_peerUserId`. A stale/foreign `PeerHungUp` or `AnswerReceived` (delayed delivery, third client, rejected call that was already torn down) can finish or corrupt a *new* call; similarly candidates from a third caller accepted during the busy path end up in the shared buffer (F1 list) of the accepted call. | At minimum ignore `PeerHungUp`/`AnswerReceived` when `State == Idle/Ended` or when no pc/pending offer; clear `_pendingRemoteCandidates` when entering Ringing and on the busy/reject path. (Per-peer routing would need a server contract change — note as MVP limitation.) |
| F10 | m | `S:696-711`, `S:678` | The `failed/closed` handler is queued behind `_callGate`; after it acquires the gate it re-runs `CleanupCallAsync` and unconditionally `RaiseState(CallState.Ended)` without re-checking whether a new call has started meanwhile. `_isCleaningUp` (`S:60`) is a non-volatile bool read cross-thread, so the guard can also be stale. | Re-check `_peerConnection`/state inside the queued lambda (skip if `State is Ended or Connecting for a different pc`), capture the pc instance and compare, and mark `_isCleaningUp` volatile / use `Interlocked`. |
| F11 | m | `S:234-290`, `S:360-374` | No ring/answer timeout. If the callee never answers (phone locked, app backgrounded, call ignored), the caller sits in `Connecting` forever; the only escape is pressing Hang Up. | Cheap: start a 30–45 s `CancellationTokenSource` in `StartCallAsync` after a successful `SendOffer`; on timeout clean up + notify peer + `RaiseState(Ended)` (the same path as `HangUpAsync`). |
| F12 | m | `S:743-765`, `S:685-688` | If `AndroidAudioEndPoint.Start()` throws (permission denied, mic busy, 8 kHz unsupported), the failure is only logged; `State` stays `InCall` and the UI says "В звонке" while no audio flows. There is no retry and no user-visible error beyond the log. | Keep the call, but raise a dedicated `AudioFailed` event / set a `CallState.InCall` + warning line visible in `StatusLabel`, and allow Hang Up; optionally retry `Start()` once on `disconnected→connected`. |
| F13 | m | `S:392-403` | `RegistrationLost` only logs. The hub stays connected but unregistered, so every later call fails with `HubException "Сначала вызовите Register(userId)"` and the UI still shows "Подключено". | Auto re-`Register` on `RegistrationLost` (mirror `Reconnected`, `S:132-144`), or force `RaiseState(Idle)`/disconnect and tell the user to Connect again. |
| F14 | m (jank) | `S:259-262`, `S:312-326` | `StartCallAsync`/`AnswerAsync` run `CreatePeerConnection()`, `createOffer()`, `setRemoteDescription()` **synchronously on the UI thread** (the first `await` is the semaphore, which usually completes synchronously), so tapping Call/Answer can freeze the UI for a few hundred ms (sockets, SDP, STUN/ICE init). | Move call setup into `Task.Run(...)`/`ConfigureAwait(false)` region, or wrap the synchronous block in `await Task.Run(() => { … })`. |
| F15 | nit | `S:588-600` | `OnAudioFormatsNegotiated` takes `formats[0]` blindly and silently ignores the rest; correct today because the track is PCMU-only, but a PCMA-only negotiation would end up with a silent call (`AndroidAudioEndPoint.SetAudioSourceFormat` only raises an error event). | Log all negotiated formats and select `formats.FirstOrDefault(f => f.Codec == AudioCodecsEnum.PCMU)`; raise an error state if none. |
| F16 | nit | `S:632-638`, `S:916-934`, `S:60/300/579` | Small polish: end-of-candidates (`null`/empty candidate) is not forwarded (fine with 10.0.17 trickle — verified in probe, candidates are applied without it); `BuildHubUrl` appends `/signaling` after an arbitrary path and mishandles IPv6/query strings; `_isCleaningUp` non-volatile; `_isAudioStarted=false` written outside `_audioGate` (`S:579`); `AnswerAsync` lacks a defensive `_peerConnection is null` check (double-subscribe risk if state ever gets inconsistent). | Documentation comments + `Any(IPAddress.TryParse…)`/`UriBuilder` for the URL; `volatile`/lock flags; add the defensive check. |

### Verified non-issues — do NOT "fix" these

- **Hub contract**: names, argument order and `bool` return handling all match `SignalingHub.cs`
  (`Register(userId)`, `SendOffer(target,callerId,sdp)`, `SendAnswer(target,sdp)`,
  `SendIceCandidate(target,json)`, `HangUp(target)`; server→client event names/arity exact) — proven by E2.
- **SIPSorcery 10.0.17 usage**: `createOffer(null)`, `await setLocalDescription(...)`,
  `createAnswer(null)`, **sync** `setRemoteDescription` + `SetDescriptionResultEnum.OK` check (done in
  both answer paths), `addIceCandidate(RTCIceCandidateInit)`, `candidate.toJSON()`,
  `RTCIceCandidateInit.TryParse`, `MediaStreamTrack(List<AudioFormat>, SendRecv)`,
  `OnAudioFormatsNegotiated → SetAudioSourceFormat/SetAudioSinkFormat`,
  `OnAudioSourceEncodedSample → SendAudio`, `OnAudioFrameReceived → GotEncodedMediaFrame`,
  `onicecandidate`, `onconnectionstatechange` — all compile and were exercised end-to-end in E2.
- **Single audio subscription** (previous review point 6): only `OnAudioSourceEncodedSample` (`S:615`)
  and only `OnAudioFrameReceived` (`S:619`); no `OnAudioSourceEncodedFrameReady`, no
  `OnRtpPacketReceived` → no double audio/playback.
- **Handler detachment**: all five saved delegates are unsubscribed in `DetachHandlers` (`S:859-891`);
  `pc.close()` + `pc.Dispose()` are both called (`S:806-826`), endpoint `Close()` runs via
  `StopAudioAsync` — no UDP/socket leak per call.
- **Flush ordering** (`OnRemoteDescriptionSet` before `createAnswer` at `S:322`): SIPSorcery accepts
  `addIceCandidate` after `setRemoteDescription` but before `setLocalDescription` — probe `v2 6000 1200`
  flushed 2 candidates there and connected. No change needed.
- **No deadlock**: lock order is always `_callGate → _audioGate` (`CleanupCallAsync` is the only place
  both are held sequentially; `Start/StopAudioAsync` never take `_callGate`); `_stateLock` is a leaf;
  SIPSorcery callbacks that could re-enter are deferred via `RunGuarded`. `_isCleaningUp` prevents
  recursive cleanup on the `close()`-triggered state change.
- **DI/startup**: `App(MainPage)` constructor injection is the documented MAUI pattern (Microsoft
  Learn "Dependency injection" shows exactly `App(MyFirstAppPage page)` + `CreateWindow`); it resolves
  because `UseMauiApp<App>()` registers the app in DI and the container injects `MainPage`, which is
  explicitly registered (`MauiProgram.cs:22-24`). The documented caveat (a page injected into `App`
  cannot use `StaticResource` from `App.xaml`) does **not** apply: `MainPage.xaml` uses no
  `StaticResource`, only literals/`AppThemeBinding`. No Shell; `CreateWindow` returning
  `new Window(_mainPage)` is the correct .NET 10 single-window pattern.
- **URL normalization** (`S:916-934`): accepts `host:port`, `http(s)://…`, trailing `/`, and appends
  `/signaling` — correct for the documented inputs (`http://10.0.2.2:5000` default in `U:32`,
  LAN IPs, full hub URL).
- **Permissions**: `RECORD_AUDIO` requested before Connect (`U:53`), all four permissions +
  `usesCleartextTraffic` in the manifest (Step 2 verified); the endpoint also fails with a clear
  `InvalidOperationException` mentioning RECORD_AUDIO. Connect-failure cleanup disposes the hub and
  restores Idle (`S:170-185`); reconnect re-registers (`S:132-144`).
- **Plan deviations are correct/acceptable**: plan's `stun:://google.com` is invalid → two real STUN
  servers used (`S:38-39`); plan's `OnRtpPacketReceived → playback` replaced by the recommended
  `OnAudioFrameReceived → GotEncodedMediaFrame` (avoids double playback, verified in E2); manual
  "Ответить" instead of auto-answer is explicitly allowed by the plan (Step 4.3) and needed by
  Step 5.4. Step 5.2 default URL `http://192.168.1` is nonsense in the plan — the emulator default
  `http://10.0.2.2:5000` is a sane replacement.

---

## Prioritized must-fix list

1. **F1 (Major)** — delete `_pendingRemoteCandidates.Clear()` in `CreatePeerConnection` (`S:580`);
   cleanup at `S:832` already handles the reset. ~1 line.
2. **F2 (Major)** — buffer ICE candidates that arrive before `OfferReceived` instead of dropping them
   (`S:509-512`), and merge them into `_pendingRemoteCandidates` when the offer arrives; clear the
   orphan list in cleanup/busy/reject. ~15 lines. Without this the callee never learns the caller's
   host candidate (proven by E2).
3. **F3 (Major)** — on `setRemoteDescription(answer) != OK` (`S:473-477`) clean up, notify the peer and
   go to `Ended`; otherwise the caller hangs in `Connecting` forever.
4. **F4 (minor, cheap)** — make `RunGuarded` truly non-blocking for the SignalR receive loop
   (return `Task.CompletedTask` after starting the task); also add `.WaitAsync(HubInvokeTimeout)` to
   the two HangUp invokes (`S:424`, `S:844`) so a stalled hub cannot hold `_callGate`.
5. **F5 (plan gap)** — log `oniceconnectionstatechange` (checking/connected/failed) and gathering
   state; this is the single most useful diagnostic for the two-phone test.
6. **F9/F10/F12** — cheap robustness: ignore stale signalling events when not in a call; re-check the
   pc in the queued `failed/closed` handler; surface audio-start failure to the UI.
7. Remaining minor/nit items can be scheduled after the two-phone test; none affect the MVP call path.

---

## Two-phone manual test plan (foreground apps only — plan assumption)

**Prereqs.** Server on the PC: `./tools/dotnet.sh run --project src/CallServer` → listens on
`0.0.0.0:5000` (if `dotnet run` cannot find the apphost in this workspace, the equivalent observed to
work is `./tools/dotnet.sh exec src/CallServer/bin/Debug/net10.0/CallServer.dll`). PC LAN IP e.g.
`192.168.1.50`; open TCP 5000 in the PC firewall. Both phones on the same Wi-Fi. Build a *sideloadable* APK (Debug fast-deploy APK is not self-contained — see
`notes/review-step2-3.md` F14): `./tools/dotnet.sh build src/CallClient/CallClient.csproj
-f net10.0-android -c Release` (or add `-p:EmbedAssembliesIntoApk=true`), then `adb install -r …apk`.
Verify server reachability from each phone's browser: `http://192.168.1.50:5000/health` → JSON `ok`,
`/api/users` → registered users.

**Sequence.**

1. Phone A: server `http://192.168.1.50:5000`, My ID `user1`, no Target ID needed yet → **Подключиться**;
   allow the microphone permission. Expected A log:
   `Разрешение на микрофон выдано.` → `SignalR: подключение к http://192.168.1.50:5000/signaling...` →
   `SignalR: подключено, ID 'user1' зарегистрирован (True).`; status "Подключено к серверу, не в звонке".
2. Phone B: same URL, My ID `user2` → **Подключиться**. Server console: two `Registered user '…'` lines;
   `/api/users` shows both.
3. Phone A: Target ID `user2` → **Позвонить**. Expected A: `Offer создан (N символов), установка
   локального описания...` → `SignalR: отправка Offer -> 'user2'...` → `Offer доставлен 'user2', ждём
   Answer и ICE...` → `ICE: кандидат отправлен 'user2'.` (several); status "Установка соединения...";
   B: `Входящий звонок от 'user1'.`, status "Входящий звонок от user1", **Ответить** enabled.
4. Phone B: **Ответить**. Expected B: `Answer доставлен 'user1', ждём установки ICE...` →
   `Согласован кодек: PCMU, 8000 Гц, каналов 1.` → `Состояние соединения: connected.` →
   `Аудио запущено: PCMU 8 кГц, микрофон -> RTP, RTP -> динамик.`
   Expected A: `Answer применён — ICE-соединение устанавливается...` → `Состояние соединения: connected.`
   → `Аудио запущено: …`. On the *callee* expect the F1/F2 fix log lines when it answers, e.g.
   `ICE: кандидат буферизован до применения remote SDP (в очереди N)` and
   `ICE: применяю N буферизованных кандидатов...` with **N > 0** — if N is always 0, F1/F2 are not fixed.
5. Speak both ways for ~30 s (status "В звонке (PCMU, 8 кГц)"). Check logcat on each phone:
   `adb logcat -s VoiceBy2k.AudioEndPoint` → `Захват микрофона запущен.`, `AudioTrack создан: buffer=… B.`
6. Phone A: **Сбросить**. Expected A (order from `CleanupCallAsync`): `RTCPeerConnection закрыт.` →
   `Аудио остановлено.` → `Собеседнику 'user2' отправлен сигнал завершения.` → `Звонок завершён.`;
   B: `Собеседник завершил звонок.` → `RTCPeerConnection закрыт.` → `Аудио остановлено.`; status
   "Звонок завершён" on both.
7. Server console expected: `Offer routed 'user1' -> 'user2' (N chars)`, `Answer routed 'user2' -> 'user1'
   (N chars)`, `HangUp routed 'user1' -> 'user2'` (ICE routing is `LogDebug` → hidden at the configured
   `Information` level — don't expect per-candidate lines server-side).
8. Negative cases: (a) B is busy in a call with a third client (a third phone, or the
   `probe/review45` console app registered as `probe-user1`) and A calls B → **B** logs `Уже идёт
   звонок — отправляем занято (HangUp) вызывающему.` and A gets `Собеседник завершил звонок.`;
   (b) reject while ringing: B **Сбросить** → A `Собеседник завершил звонок.`; (c) call an offline ID →
   `'userX' не в сети — звонок отменить.`; (d) wrong server IP → clear connect error message;
   (e) kill the server or enable airplane mode mid-call → `Состояние соединения: disconnected.` then
   `Соединение закрыто — звонок завершён.`; (f) press **Позвонить** twice/quickly, answer twice —
   no crash, no duplicated audio.
9. Acceptance: two-way audio with normal latency; log shows `connected`, `PCMU, 8000 Гц`, `Аудио
   запущено`; no crash on A→B/B→A hangup; after hangup `RTCPeerConnection закрыт.` and mic is released
   (Android status bar microphone indicator off).

**Expected real-phone caveats (reasoned, not executed here).** Same-Wi-Fi should connect (host
candidates); across NAT without TURN it may fail (plan has no TURN) — the F1/F2 fixes matter most on
mobile networks/slow STUN. No foreground service/ConnectionService/notification by design: both apps
must stay foreground with the screen on; without `KeepScreenOn`/audio focus the OS may pause/mute the
call when the screen locks, and Bluetooth/wired routing is not handled (endpoint forces the
speakerphone). Expect wideband-quality limits (G.711 8 kHz) and possible echo on devices where hardware
AEC is unavailable with `AudioSource.Mic` fallback (Step-3 review F11).


---

## Fixes applied after review (lead, 2026-11-25)

Все Major и дешёвые robustness-пункты исправлены в `src/CallClient/Services/WebRtcCallService.cs`
(и `MainPage.xaml.cs`); сборка после правок: **0 warnings / 0 errors**.

| ID | Что сделано |
|----|-------------|
| F1 (M) | `_pendingRemoteCandidates.Clear()` удалён из `CreatePeerConnection`; очередь чистится только в `CleanupCallAsync` и в начале нового звонка. |
| F2 (M) | Добавлен ограниченный буфер `_orphanRemoteCandidates` (cap 32): кандидаты без активного звонка не отбрасываются, а при `OfferReceived` переносятся в `_pendingRemoteCandidates` этого звонка (с логом). Чистится при cleanup/busy/новом звонке. |
| F3 (M) | Не-`OK` `setRemoteDescription(answer)` → `CleanupCallAsync(notifyPeer: true)` + `RaiseState(Ended)` (как в `AnswerAsync`). |
| F4 | `Fire()` вместо `RunGuarded`: обработчик SignalR запускает фоновую задачу и сразу возвращает `Task.CompletedTask`; все `HangUp`/`Register`/`Send*` invokes ограничены `WaitAsync(10s)`. |
| F5 | Логируются `oniceconnectionstatechange`, `onicegatheringstatechange`, `onicecandidateerror` (`ICE-состояние: checking/connected/failed`). |
| F6 | Проверка «звонок уже идёт» вынесена ДО `try` (catch больше не сносит чужой входящий звонок). |
| F7 | `ConnectAsync` защищён `Interlocked`-флагом; UI блокирует кнопку Connect до `await Permissions…`. |
| F8 | Connect недоступен во время звонка (guard в сервисе + `ConnectButton.IsEnabled` по состояниям). |
| F9 | `PeerHungUp`/`AnswerReceived` без активного звонка игнорируются; очереди кандидатов чистятся при busy/reject/новом звонке. |
| F10 | `_isCleaningUp` → `volatile`; отложенная обработка `failed/closed` сверяет экземпляр `RTCPeerConnection`, чтобы не снести новый звонок. |
| F11 | Таймаут «нет ответа» 45 с после доставки Offer → cleanup + уведомление собеседника + `Ended`. |
| F12 | Событие `AudioFailed` → UI показывает «В звонке, но аудио не запущено» + запись в лог. |
| F13 | `RegistrationLost` → автоматическая повторная `Register`, при неудаче — сообщение пользователю. |
| F14 | Создание `RTCPeerConnection`/`createOffer`/`setRemoteDescription`/`createAnswer` уведено в `Task.Run` — UI не подвисает. |
| F15 | Из согласованных форматов выбирается именно PCMU (логируются все форматы), иначе предупреждение. |

Не исправлялось (осознанно, после двухфонального теста): F16-ниты (end-of-candidates, IPv6-нормализация
URL, `any`-фильтрация); F11 применяется только к исходящему звонку; per-peer корреляция событий
требует изменения контракта сервера и оставлена как MVP-ограничение.
