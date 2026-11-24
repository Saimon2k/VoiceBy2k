# Review — Steps 2–3 (MAUI Android project + `AndroidAudioEndPoint`)

- Reviewer: `step23-reviewer` (independent review, task-3 on the team board)
- Date: 2026-11-24
- Reviewed snapshot: `src/CallClient/Platforms/Android/AndroidAudioEndPoint.cs`,
  876 lines, mtime 2026-11-24 23:23:43, **sha256 `352cf80b10373f7750f83e8acf63ad90008b396255ef22f010389e5f817fdea9`**
  (the file changed once during the review — the earlier 859-line version was superseded by a
  `_playbackLock` fix; the review below is of this hash and the `AudioTrack` Write/Close race is
  confirmed fixed in it, see F0).
- Read for the review: `docs/plan.md` (Steps 2–3), `notes/sipsorcery-api.md`,
  `notes/android-audio-api.md`, `src/CallClient/CallClient.csproj`,
  `src/CallClient/Platforms/Android/AndroidManifest.xml`, `AndroidAudioEndPoint.cs`,
  plus context: `MauiProgram.cs`, `App.xaml(.cs)`, `AppShell.xaml`, `MainPage.xaml(.cs)`,
  `MainActivity.cs`, `MainApplication.cs`, package assets and merged manifest.
- API ground truth used: reflection/compile-verified notes + the actual NuGet XML docs +
  upstream SIPSorceryMedia.Windows `WindowsAudioEndPoint.cs` as the canonical `IAudioEndPoint` shape.
- **Limitation:** no device/emulator is attached. Runtime claims below are reasoned from the
  AOSP/`notes/android-audio-api.md` semantics, not executed. Nothing here was tested on hardware.

---

## Verdict: **FIX-THEN-SHIP**

Step 2 is complete and correct (Android-only TFM, exact packages, merged manifest with all
required permissions + `usesCleartextTraffic`, sane app id/title, no leftover non-Android platform
files) and Step 3 gets the hard parts right (160-sample/20 ms frame math, µ-law/A-law calls, RTP
timestamp units, event raising, singleton guards). Build is clean (0 warnings / 0 errors) and a
signed APK is produced.

However, the Step-3 artifact has **1 Critical** and **3 Major** defects in the close/exception
paths that will bite on a real phone once Step 4 wires it to the peer connection. They are all
localized to `AndroidAudioEndPoint.cs` and are small fixes. Nothing found contradicts the plan or
requires redesign, so: fix the must-fix list, then ship.

The Critical/Major issues are currently *latent* only because nothing instantiates the endpoint
yet — no Step-4 code exists in `src/CallClient` at the reviewed snapshot (`WebRtcCallService` not
present), which matches the plan's step ordering.

---

## Evidence (commands actually run in this workspace)

### E1 — build command (required verification)

```
$ ./tools/dotnet.sh build src/CallClient/CallClient.csproj -f net10.0-android
  Determining projects to restore...
  All projects are up-to-date for restore.
  XAML source generation is enabled (MauiXamlInflator=SourceGen). ...
  CallClient -> /home/saimon2k/VoiceBy2k/src/CallClient/bin/Debug/net10.0-android/CallClient.dll

Build succeeded.
    0 Warning(s)
    0 Error(s)

Time Elapsed 00:00:04.03
```

The reviewed endpoint snapshot (23:23:43) was compiled into `CallClient.dll` at 23:24 and packaged
at 23:26, so the signed APK below corresponds to the reviewed source (the incremental build above
has nothing to recompile). Full log: `.tmp/build-step23-final.log`.

Note on a `-t:Rebuild` attempt: it failed with
`error XACRF7024: ... cannot access obj/.../android-arm64/wrapped/libarc.bin.so ... used by another
process`, because another build (the lead's) was running concurrently in the shared workspace. That
is an environment/file-lock artifact, **not** a source error; the normal build target requested by
the task succeeds as shown.

### E2 — signed APK

```
$ ls -la src/CallClient/bin/Debug/net10.0-android/*.apk
-rw-r--r-- 1 saimon2k saimon2k 16272454 Nov 24 23:26 com.voiceby2k.callclient-Signed.apk
-rw-r--r-- 1 saimon2k saimon2k 16161283 Nov 24 23:26 com.voiceby2k.callclient.apk
$ sha256sum com.voiceby2k.callclient-Signed.apk
e68d5e73246bdc3902689003443eb7c5fed8e6a6c7ea35126587c847a839707f  ...-Signed.apk
```

APK path: `src/CallClient/bin/Debug/net10.0-android/com.voiceby2k.callclient-Signed.apk`
(16,272,454 B; unsigned variant + `.idsig` also present).

### E3 — merged manifest inside the APK (`aapt2`, build-tools 36.0.0)

```
$ ./android-sdk/build-tools/36.0.0/aapt2 dump permissions <signed apk>
package: com.voiceby2k.callclient
uses-permission: name='android.permission.INTERNET'
uses-permission: name='android.permission.ACCESS_NETWORK_STATE'
uses-permission: name='android.permission.RECORD_AUDIO'
uses-permission: name='android.permission.MODIFY_AUDIO_SETTINGS'
permission: com.voiceby2k.callclient.DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION
uses-permission: name='com.voiceby2k.callclient.DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION'

$ ./android-sdk/build-tools/36.0.0/aapt2 dump badging <signed apk> | head
package: name='com.voiceby2k.callclient' versionCode='1' versionName='0.1'
         platformBuildVersionName='16' platformBuildVersionCode='36' compileSdkVersion='36'
targetSdkVersion:'36'
application-label:'VoiceBy2k'
launchable-activity: name='crc64d340e16902dec26a.MainActivity' ...

$ ./android-sdk/build-tools/36.0.0/aapt2 dump xmltree --file AndroidManifest.xml <signed apk>
  E: uses-sdk (line=9)
    A: android:minSdkVersion=24
    A: android:targetSdkVersion=36
  ... 4 expected uses-permission entries ...
  E: application (line=21)
    A: android:label="VoiceBy2k"
    A: android:usesCleartextTraffic=true
```

All four plan-required permissions are in the *final merged* manifest (INTERNET, RECORD_AUDIO,
MODIFY_AUDIO_SETTINGS, plus only-needed-for-connectivity ACCESS_NETWORK_STATE), cleartext is
enabled, `minSdkVersion=24`, `targetSdkVersion=36`, label `VoiceBy2k`. The merged source manifest
(`src/CallClient/obj/Debug/net10.0-android/android/AndroidManifest.xml`) confirms the same.

### E4 — resolved packages / TFM (from `obj/project.assets.json`)

```
SIPSorcery/10.0.17, SIPSorceryMedia.Abstractions/10.0.17
Microsoft.AspNetCore.SignalR.Client/10.0.15 (+ .Core/10.0.15)
Microsoft.Extensions.Logging.Debug/10.0.0
Microsoft.Maui.Controls/10.0.110
targets: net10.0-android, net10.0-android/android-arm64, net10.0-android/android-x64
```

Matches the plan (SIPSorcery + SignalR client + Logging.Debug; Android-only single TFM;
`Microsoft.Extensions.Logging.Debug` actually used under `#if DEBUG` in `MauiProgram.cs:18-20`).

### E5 — API spot-checks used for the findings

- `MuLawEncoder.LinearToMuLawSample(Int16) -> byte`, `MuLawDecoder.MuLawToLinearSample(Byte) -> Int16`,
  `ALawDecoder.ALawToLinearSample(Byte) -> Int16` — confirmed in
  `.nuget-packages/sipsorcery/10.0.17/lib/net10.0/SIPSorcery.xml` (members at lines 1939/1989/1970).
- Nullable event declarations (`event ...?` against nullable-oblivious
  `SIPSorceryMedia.Abstractions` events) compile with zero warnings — acceptable, not a problem.
- Canonical behaviour cross-check (`SIPSorceryMedia.Windows/WindowsAudioEndPoint.cs` upstream):
  `HasEncodedAudioSubscribers() => OnAudioSourceEncodedSample != null` (same as ours),
  raises `OnAudioSourceEncodedSample` **and** `OnAudioSourceEncodedFrameReady` for one frame
  (same as ours), single `RestrictFormats` filter (same as ours). So those are correct by design.
- Debug packaging: the signed APK contains **no embedded managed assemblies** (APK `assets/` has
  only fonts + `AboutAssets.txt`; `.dll`s are staged in `src/CallClient/obj/.../android/assets/`).
  `EmbedAssembliesIntoApk` defaults to `False` for Debug when fast deployment is supported
  (`Microsoft.Android.Sdk.Linux/36.1.118/tools/Xamarin.Android.Common.targets:166`). Operational
  note only — see F14.

---

## 1. Interface compliance vs verified `SIPSorceryMedia.Abstractions` 10.0.17 — PASS

`IAudioEndPoint = IAudioSink + IAudioSource + Start/Pause/Resume/Close`. Build with 0 errors proves
the whole surface is implemented; semantics were checked member by member:

| Member | Status | Notes |
|---|---|---|
| `OnAudioSourceEncodedSample` (`EncodedSampleDelegate(uint,byte[])`) | OK | raised with `160` RTP units and a 160-byte µ-law payload per 20 ms (`AndroidAudioEndPoint.cs:296`) — exact per verified API note |
| `OnAudioSourceEncodedFrameReady` (`Action<EncodedAudioFrame>`) | OK | same frame, `durationMilliSeconds=20`, stream index 0 (`:297-298`); matches canonical Windows endpoint |
| `OnAudioSourceError` / `OnAudioSinkError` (`SourceErrorDelegate(string)`) | OK | `RaiseSourceError`/`RaiseSinkError` |
| `OnAudioSourceRawSample` (`RawAudioSampleDelegate`) | OK decl, minor semantics | see F8 |
| `StartAudio/PauseAudio/ResumeAudio/CloseAudio` | OK | guards + idempotency work for double Start/Close |
| `IsAudioSourcePaused()` | OK | volatile flag |
| `HasEncodedAudioSubscribers()` | OK | identical to canonical Windows implementation (`OnAudioSourceEncodedSample != null`) |
| `GetAudioSourceFormats()` / `SetAudioSourceFormat()` | OK | PCMU only (offered) |
| `GetAudioSinkFormats()` / `SetAudioSinkFormat()` | OK but inconsistent | PCMA offered for sink while source is PCMU-only — F3 |
| `RestrictFormats(Func<AudioFormat,bool>)` | OK shape, minor | single shared filter = canonical; fallback-to-unfiltered is wrong — F7 |
| `GotEncodedMediaFrame(EncodedAudioFrame)` | OK | primary path, codec-aware PCMU/PCMA decode (`:495-561`) |
| `[Obsolete] GotAudioRtp(...)` | OK | implemented via `GotEncodedMediaFrame`; uses `_sinkFormat`, acceptable for dead path — F12 |
| `Start/Pause/Resume/Close` (`IAudioEndPoint`) | OK | `Start = sink then source`, `Close` also restores audio mode |

Nullable event declarations: **acceptable** (abstractions assembly is nullable-oblivious; using `?`
+ `?.Invoke` is the modern, warning-free pattern here).

## 2. Audio correctness — PASS (math/codec), minor issues only

Verified correct:
- 20 ms @ 8 kHz = **160 samples = 320 B PCM16 = 160 RTP units** (`:26-32`); short reads are
  zero-padded before encoding so RTP timestamps never drift (`:282-294`).
- PCM16→µ-law via `MuLawEncoder.LinearToMuLawSample` (`:293`); µ-law and A-law decode via
  `MuLawDecoder.MuLawToLinearSample` / `ALawDecoder.ALawToLinearSample` (`:538-551`) — all three
  call shapes match the shipped SIPSorcery XML docs; PCM16 little-endian path is consistent.
- Capture uses **input** channel mask `(ChannelOut)(int)ChannelIn.Mono == 0x10` and playback uses
  `ChannelOut.Mono == 0x4` — the #1 runtime trap in `notes/android-audio-api.md` is avoided
  (`:343`, `:606`).
- `AudioRecord.GetMinBufferSize` / `AudioTrack.GetMinBufferSize` checked `<= 0`
  (`:321-326`, `:594-599`); `AudioRecord` state checked after `Build` with
  `VoiceCommunication`→`Mic` fallback (`:333-369`); `AudioTrack` state checked (`:623-627`).
- Audio mode/AEC: `Mode.InCommunication` + `SpeakerphoneOn=true` before opening devices
  (`:692-721`), restored in `Close()` (`:656-661`, `:723-742`). Android-14 deprecation is handled
  only cosmetically (pragma) — see F9 for the routing/deprecation note.

## 3–4. Lifecycle / thread-safety — **FAIL: 1 Critical + 3 Major**

F0 (verified fixed in reviewed snapshot): the previously obvious `AudioTrack.Write` vs
`CloseAudioSink`/`Release` race is now closed — decode+Write happen under `_playbackLock`
(`:43-44`, `:511-561`) and the release sequence also runs under that same lock
(`:454-484`). I re-checked the interleavings: writer-first and closer-first are both safe,
no lock-order inversion exists (`_sinkLock` is released before `_playbackLock` is taken), and
`_playbackLock` is only ever a leaf. Good.

F1 (Critical) — see findings table. F2/F3/F4 (Major) — see findings table.

`lock` re-entrancy in `StartAudio`: `_sourceLock` is entered at `:140` and again inside
`EnsureCaptureInitialized` at `:314` — C# `lock` is re-entrant, so **no deadlock**; confirmed fine.
`_sourceLock` and `_sinkLock` are never held simultaneously; no lock-order hazard. Verified.
`_isSourcePaused`/`_isSinkPaused` are `volatile` — fine.

---

## Findings

Severity: **C**ritical / **M**ajor / **m**inor / **nit**. Locations are current-snapshot line numbers.

| ID | Sev | Location | Finding | Minimal fix |
|---|---|---|---|---|
| F1 | **C** | `AndroidAudioEndPoint.cs:187-233` (CloseAudio), `:235-310` (CaptureLoop) | `CloseAudio` nulls `_captureTask`/`_audioRecord` at `:199-201` **before** the capture loop has finished, then only `await Task.WhenAny(captureTask, Task.Delay(1s))` (`:217-227`) — result ignored — and then unconditionally `SafeRelease(record)` + `cts.Dispose()` (`:229-230`). If `record.Stop()` (`:208-215`) fails to unblock a blocked `AudioRecord.Read` (dead/invalid native object, JNI error), the native `AudioRecord` is released/disposed **while the loop is still inside Read** → native use-after-release (hard crash possible, not catchable). Additionally, because `_captureTask = null` is set early, a concurrent/subsequent `StartAudio()` can start a second capture loop while the first is still winding down, and the old loop can still fire one encoded frame after Close. | Let the loop own the native lifetime: move `SafeRelease(record)` + `cts` disposal into `CaptureLoop`'s `finally` (or in `CloseAudio` use `await captureTask.WaitAsync(TimeSpan.FromSeconds(2))` and only release when `IsCompleted`). Null `_captureTask`/`_captureCts` only after the task completed (under `_sourceLock`), and make the loop re-check `token.IsCancellationRequested` right after `Read` returns, before raising events. |
| F2 | **M** | `:637-641` (Start), `:379-405` (StartAudioSink), `:136-173` (StartAudio), `:692-742` | **No rollback on start failure.** `Start()` starts the sink (sets `Mode.InCommunication` + `SpeakerphoneOn=true`, creates/plays `AudioTrack`), then starts capture. If `StartAudioSink`/`StartAudio` throws (`EnsurePlaybackInitialized` failure, `Play()` throwing `Java.Lang.IllegalStateException` — unguarded at `:393`, missing `RECORD_AUDIO` → `AudioRecord.Builder.Build()`/`StartRecording()` `SecurityException` at `:351`/`:150`, `RecordingState` check at `:151-156`), the audio mode/speakerphone and any half-open `AudioTrack` stay dirty, and the caller gets a raw Android exception rather than a clean "no microphone permission" error. Only `Close()` restores the mode. | Wrap `Start()` in `try { ... } catch { try { await Close(); } catch {} throw; }`; wrap `StartRecording()`/`Play()` in try/catch → release the partially built object under the right lock, restore mode, and rethrow `InvalidOperationException("...RECORD_AUDIO...", ex)`. Also make `StartAudio`'s existing `RecordingState != Recording` path restore the mode. |
| F3 | **M** | `:82-107` (GetAudioSourceFormats vs GetAudioSinkFormats), `:88-98`, `:109-119` | **Source/sink format offer is inconsistent:** we advertise PCMA for the sink (`:103-107`) but the source can only *encode* PCMU (`:82-86`, capture always µ-law at `:290-296`). Today's planned Step-4 wiring (track built from `GetAudioSourceFormats()`) hides it, but any wiring that builds the track from sink formats / accepts a PCMA answer would result in µ-law bytes sent under a PCMA payload type (garbled audio), or a silently ignored `SetAudioSourceFormat` error (`:90-94` raises an event but returns). The plan says "PCMU (or PCMA)" — pick one consistently. | Either (a) drop `PcmaFormat` from `GetAudioSinkFormats()`/`SetAudioSinkFormat` (keep decode-only PCMA optional and note it), or (b) offer both in `GetAudioSourceFormats()` and encode according to `_sourceFormat.Codec` (add `ALawEncoder.LinearToALawSample`, `:681` path). Also make `SetAudioSourceFormat` fail loudly for an un-encodable codec. |
| F4 | **M** | `:136-145` (StartAudio guard), `:235-310` (CaptureLoop error exits) | **Capture death leaves state desynchronized and is unrecoverable.** On any `Read` error / exception / `RecordStatus.ErrorDeadObject` (`:252-268`) the loop `break`s and only logs (`:306-309`); `_captureTask` stays non-null and `_audioRecord`/`_captureCts` stay set. A later `StartAudio()` therefore returns `Task.CompletedTask` at `:142-145` forever — the mic is silently dead for the rest of the call and there is no re-init on `ErrorDeadObject` (documented real-device event on HAL/route changes). | In the loop's `finally`, under `_sourceLock`, clear `_captureTask`/`_captureCts` when they refer to this loop (and release the record there or flag it for `CloseAudio`); change the `StartAudio` guard to `_captureTask is { IsCompleted: false }`; optionally recreate `AudioRecord` once on `ErrorDeadObject` (documented Android requirement) or surface a recoverable error state. |
| F5 | m | `:290-299` | ~50 allocations/s on the capture hot path: `new byte[FrameSamples]` + `new EncodedAudioFrame(...)` per 20 ms frame; `notes/android-audio-api.md` trap #4 explicitly says avoid per-frame allocations (GC pause → audio glitch). | Reuse a preallocated encoded buffer and only construct/raise `EncodedAudioFrame` when it has subscribers; `pc.SendAudio` copies the payload synchronously into the RTP packet, so reuse is safe for the sample event. |
| F6 | m | `:553-560` (`track.Write` result ignored) | Short/negative `AudioTrack.Write` results are silently discarded → audio drop-outs with no signal; `TrackStatus.ErrorDeadObject` is never handled (track should be recreated). | Check the return: `< 0` → `RaiseSinkError` + mark sink dead (or recreate); `< count` → log underrun. |
| F7 | m | `:124-128`, `:746-757` (`ApplyFilter`) | If a `RestrictFormats` filter rejects every format, the method returns the **unfiltered** list (`:756`). That violates the restriction contract and can re-negotiate a format the endpoint cannot emit. | Return the empty filtered list (SIPSorcery will surface `AudioIncompatible`) or keep only the supported intersection; dropping the fallback is the minimal fix. |
| F8 | m | `:276-280`, `:299` (`OnAudioSourceRawSample`) | The raw-sample event is only ever raised when `OnAudioSourceEncodedSample` has a subscriber (`if (handler is null) continue;`), so a consumer that subscribes only to `OnAudioSourceRawSample` never gets a sample; and the rate passed is hardcoded `Rate8KHz` even after `SetAudioSourceFormat`. | Compute `hasEncodedSub`/`hasRawSub` separately before encoding and raise each event only if it has subscribers; derive the rate from `_sourceFormat.ClockRate` (or guard to 8 kHz). |
| F9 | m | `:394-398`, `:768-772` (`ReleasePlaybackLocked`) | Residual sink race: on the `Play()`-state failure path the track is released via `ReleasePlaybackLocked()` **without** `_playbackLock`, while the RTP thread can be inside `PlayFrameLocked` writing to it (same native use-after-release class as the now-fixed close path). Also `_audioTrack.Play()` at `:393` is unguarded. Narrow path, but cheap to close. | Wrap `Play()` in try/catch and do the failure cleanup under `lock (_playbackLock) { ReleasePlaybackLocked(); }` (or set `_audioTrack` only after a successful `Play`, publishing it under both relevant locks). |
| F10 | m | `:34-35`, `:328`, `:601` | 8-frame device buffers = 160 ms ring per direction. `GetMinBufferSize` is a floor, not a latency target; `AudioTrack.Write` in `PlayFrameLocked` is **blocking** and runs on the RTP receive thread, so a full playback buffer can stall RTP processing for up to ~160 ms (jitter/loss under load). | Use 2–4 frames for the MVP, optionally clamp `AudioTrack.BufferSizeInFrames`; consider non-blocking write + drop-oldest when full. Measure end-to-end latency on the two phones before tuning. |
| F11 | m | `:711-713`, `:706`, `:333-369` | Routing/AEC caveats: `SpeakerphoneOn=true` is forced on every start (ignores Bluetooth/wired headset routing) and is deprecated since Android 14 (pragma only silences the warning; it still works today). If `AudioSource.VoiceCommunication` fails, the fallback `AudioSource.Mic` silently loses hardware AEC/NS (`:333` loop) → open-speaker echo on such devices. | Prefer `AudioManager.SetCommunicationDevice(...)`/`ClearCommunicationDevice()` on API 31+ (available, verified in `notes/android-audio-api.md` §5.3) and only force the builtin speaker; keep `SpeakerphoneOn` as the <31 fallback. For the Mic fallback, surface a warning/`OnAudioSourceError` explicitly ("AEC unavailable"). |
| F12 | m | `:858-876` (`Dispose`), `:217-227` | `Dispose()` does `Close().GetAwaiter().GetResult()` and `Close` may wait up to 1 s (`Task.Delay(1s)`); called from the UI thread on hang-up it can freeze the UI for a second (no deadlock, `ConfigureAwait(false)` everywhere). `_isDisposed` check/set (`:860-865`) is not atomic, so a concurrent `Start` can pass `ThrowIfDisposed` and start after disposal began. | After F1's restructure the wait is short; still, don't block the UI thread — expose/await an async close from the caller, or keep Dispose fire-and-forget + log. Use `Interlocked.Exchange` for `_isDisposed`. |
| F13 | m | `:656-661`, `:723-742` | `Close()` always forces `SpeakerphoneOn=false` + `Mode.Normal`, even if the endpoint was never started; it will stomp audio routing chosen by another app/call. Low impact for this MVP but surprising. | Only restore if `EnterCallAudioMode` actually ran (track a `_audioModeEntered` flag). |
| F14 | m (operational) | packaging | The signed Debug APK is a **fast-deployment** APK: it contains no embedded managed assemblies (verified: no `.dll`/assembly-store entries in the APK; `.dll`s sit in `obj/.../android/assets/`, and `EmbedAssembliesIntoApk` defaults to `False` for Debug). `adb install` of the signed APK alone on the second phone will not start correctly — deployment must use `dotnet build -t:Install`/the deploy tooling that pushes the fast-dev assets, or build with `-p:EmbedAssembliesIntoApk=true` (or Release) for a self-contained APK. | For two-phone testing, build the sideload artifact with `-p:EmbedAssembliesIntoApk=true` (or `-c Release`); document this in README/notes. Not a code defect. |
| n1 | nit | `CallClient.csproj:26-28` | The comment says minSdk 24 is "needed for AudioRecord/AudioTrack.Builder and RecordStatus.ErrorDeadObject". The builders need **API 23**, and `RecordStatus`/`TrackStatus` are .NET binding enums, not OS-gated. 24 is still a fine safe choice (and the APK really has `minSdkVersion=24`), the justification is just inaccurate. | Reword to "API 23 is the real floor; 24 chosen as a safety margin", or lower to 23 if broader device support is wanted. |
| n2 | nit | `:664-688` `ExternalAudioSourceRawSample` | Ignores `samplingRate` and `_sourceFormat` (always µ-law, uses raw sample count as frame length), and `durationMilliseconds * (uint)samplingRate` can overflow for large durations. Upstream Windows endpoint just throws `NotImplementedException` for this member. Not used by the MVP. | Keep as-is with a `// not used by the call path` note, or reject non-8 kHz input and use `checked`/`ulong` math. |
| n3 | nit | `:567-583` `GotAudioRtp` | Obsolete path decodes with `_sinkFormat` (defaults PCMU) instead of deriving the format from `payloadID`; wrong if it is ever used with A-law. Dead path for our wiring. | Use `SetAudioSinkFormat`-updated format or map `payloadID` (0→PCMU, 8→PCMA) before constructing the frame. |
| n4 | nit | `:147`/`:390` → `:692-721` `RaiseSourceError` | Error events are raised while `_sourceLock`/`_sinkLock` is held; an error handler that re-enters the endpoint (e.g. synchronous `Close()`) works only because `lock` is re-entrant and is fragile (handler runs under a held Monitor). | Capture the message, leave the lock, then raise. |
| n5 | nit | whole file | No audio focus request (`AudioFocusRequest`); callers' music will keep playing under the call. `notes/android-audio-api.md` §7.11 lists this as production-only; plan does not require it for the MVP. | Note for Step 5+; not needed now. |
| n6 | nit | `:298` | `EncodedAudioFrame` stream index hardcoded `0` — correct for the single-stream MVP, just documents the assumption. | Keep; note if multi-track is ever added. |

### Verified non-issues (do not "fix" these)

- Frame math, zero-padding of short reads, RTP units (`160`), µ-law/A-law call signatures — correct.
- `HasEncodedAudioSubscribers`, raising both `OnAudioSourceEncodedSample` and
  `OnAudioSourceEncodedFrameReady`, and the shared `RestrictFormats` filter match the canonical
  upstream `WindowsAudioEndPoint` shape.
- Nullable event declarations are fine (no CS8612 because the abstractions package is
  nullable-oblivious; build is 0 warnings).
- Double `Start()`/`Close()`/`Dispose()` are idempotent (guards at `:142`, `:385`, `:860`;
  nulling fields in close paths); re-initialisation after `Close()` works because
  `_audioRecord`/`_audioTrack` are nulled and `Ensure*Initialized` recreates them.
- Lock re-entrancy (`_sourceLock` from `StartAudio` → `EnsureCaptureInitialized`) is safe; no
  `_sourceLock`↔`_sinkLock` nesting, `_playbackLock` is a leaf, no deadlock.
- `_isSourcePaused`/`_isSinkPaused` `volatile` usage and pause-drops-frames behaviour are fine.
- Step 2 package/manifest/csproj choices match the plan; no leftover iOS/Windows/MacCatalyst
  platform folders or dead profiles (only `Platforms/Android`, plus normal Resources).
- `ApplicationTitle=VoiceBy2k`, `ApplicationId=com.voiceby2k.callclient` are sane.

---

## Must-fix list (prioritized)

1. **F1 (Critical)** — capture close/release lifetime: never release `AudioRecord` while the
   capture loop may still be blocked in `Read`; don't null `_captureTask` before completion;
   re-check cancellation after `Read` returns. (~20 lines, `CloseAudio` + `CaptureLoop`.)
2. **F2 (Major)** — `Start()` rollback: on any failure close both sides, restore
   `Mode.Normal`/speaker off, rethrow a clear `InvalidOperationException` (esp. missing
   `RECORD_AUDIO`); guard `Play()`/`StartRecording()`.
3. **F4 (Major)** — capture loop death: clear task/cts state in the loop `finally`, make
   `StartAudio` see a completed task, and plan re-init for `ErrorDeadObject`.
4. **F3 (Major)** — source/sink format consistency (PCMA offered but not encodable): drop PCMA
   from the sink formats for now, or implement A-law encode and offer both source formats.
5. **F9 + F6** (cheap, same area) — release track under `_playbackLock` on start-failure path;
   check `AudioTrack.Write` return value.
6. Before Step 4 wiring: build the `MediaStreamTrack` from `GetAudioSourceFormats()` (PCMU only),
   subscribe **one** of `OnAudioSourceEncodedSample`/`OnAudioSourceEncodedFrameReady` to
   `pc.SendAudio` (not both — duplicate audio) and **one** of `pc.OnAudioFrameReceived` /
   `pc.OnRtpPacketReceived` → `GotEncodedMediaFrame` (not both — double playback). Also request
   `Permissions.Microphone` (Step 5) before `Start()`.

## Real-device caveats to keep in mind (no hardware available here)

- 8 kHz mono capture is not guaranteed on every Android device; `EnsureCaptureInitialized` throws a
  clear error with no resampling fallback (acceptable per plan, but the two test phones must both
  accept 8 kHz — most do).
- `RECORD_AUDIO` is not requested anywhere until Step 5: the endpoint itself fails clearly-ish
  (wrapped `InvalidOperationException` mentioning RECORD_AUDIO), but a failed `Start()` currently
  leaves the audio mode dirty (F2) — fix before Step 5 wires the UI.
- Android 14+ `SpeakerphoneOn` deprecation: still functional, but routing ignores Bluetooth/wired
  headsets because the speaker is forced (F11). Use `SetCommunicationDevice` on API 31+ if routing
  matters.
- AEC only exists if the device/HAL supports it with `AudioSource.VoiceCommunication`; on the
  `Mic` fallback expect loud echo with the speakerphone on. G.711 8 kHz is narrowband by design.
- No jitter handling inside the endpoint (SIPSorcery delivers decoded-in-arrival-order frames); on
  Wi-Fi with reordering expect occasional clicks. Blocking `AudioTrack.Write` on the RTP thread
  (F10) can amplify this if the playback buffer fills.
- Background mic capture is blocked on Android 9+ without a foreground service; the plan assumes
  both app screens stay foreground — fine for MVP.
- Fast-deployment Debug APK is not self-contained (F14) — build a sideloadable APK before the
  two-phone test.
