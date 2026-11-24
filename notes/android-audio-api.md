# .NET for Android audio API — exact surface for 8 kHz / mono / PCM16 capture + playback

Target: `net10.0-android` (.NET MAUI Android app), for `VoiceBy2k` P2P audio-call MVP
(`Android.Media.*` C# bindings of `android.media.*`). All names/signatures below were read
from the **installed** .NET for Android reference assemblies, not from memory.

**Verified stack**

| Item | Value |
|---|---|
| Local SDK | .NET `10.0.404` (`/home/saimon2k/VoiceBy2k/.dotnet`) via `./tools/dotnet.sh` |
| Workload | `maui-android 10.0.110/10.0.100` (installed) |
| Android ref pack | `Microsoft.Android.Ref.36` **36.1.118** → `Mono.Android.dll` (API 36 / Android 16) |
| MAUI Essentials ref | `Microsoft.Maui.Essentials` **10.0.110** (`lib/net10.0-android36.0`) |
| Build host | JDK 17 at `jdk/`, Android SDK (platform 36, build-tools 36.0.0) at `android-sdk/` |

**Verification legend**

- ✅ **COMPILED** — the exact call appears in a scratch `net10.0-android` project under
  `probe/android/` and the project built with 0 errors (see §10 for commands/artifacts).
- 🔎 **DOC** — verified from the reference-assembly XML docs/metadata (`Mono.Android.xml`,
  Cecil dump `probe/android/api-dump*.txt`) and/or the AOSP Java source, but not executed.
- ⚠️ **GOTCHA** — a place where naive/old sample code will fail at compile time or, worse,
  at runtime with `IllegalArgumentException`.

> Runtime behaviour on a real device (init success, latency, echo cancellation) was **not**
> tested here — no device/emulator in this environment. Everything marked ✅ is compile-proven;
> the runtime notes are derived from the AOSP source (`AudioRecord.java`, `AudioTrack.java`,
> `AudioFormat.java`, `AudioManager.java`, `android-16`/main branch) quoted in §11.

---

## 0. TL;DR — the error-prone exact names

| What you might write from old Xamarin memory | Correct in `net10.0-android` (this SDK) |
|---|---|
| `AudioFormat.Encoding.Pcm16Bit` / `ENCODING_PCM_16BIT` | **`Android.Media.Encoding.Pcm16bit`** (lower-case `b`); `Enum` member value `2` ✅ |
| `AudioRecord.ModeStream` / `AudioTrack.ModeStream`, `ModeStatic` | **do not exist** in this binding — use **`AudioTrackMode.Stream`** / **`AudioTrackMode.Static`** ✅ |
| `ChannelIn.Mono` everywhere | `ChannelIn.Mono` for `AudioRecord` ctor / `GetMinBufferSize`; `ChannelOut.Mono` for `AudioTrack`/playback format; **capture `AudioFormat` mask needs a cast** (see §2) ⚠️ |
| `new AudioRecord(...)` with `ChannelIn` | ctor still exists and is **not** `[Obsolete]` ✅; `AudioTrack(Stream, …)` ctor is *obsoleted on API 26+* (CA1422) — prefer `AudioTrack.Builder` |
| `AudioManager.Mode.InCommunication` | `AudioManager.Mode` property has type **`Android.Media.Mode`**; value **`Mode.InCommunication`** (3) ✅. `Android.Media.Mode` is a *separate* enum from `AudioManager.Mode*` constants (those are `[Obsolete(error:true)]`). |
| `SetChannelMask(ChannelIn.Mono)` on `AudioFormat.Builder` | **does not compile** — parameter is `ChannelOut`. For capture: `SetChannelMask((ChannelOut)(int)ChannelIn.Mono)` ⚠️ |
| `AudioRecord.ERROR_DEAD_OBJECT` etc. | not bound as constants. Compare `int` result with `(int)RecordStatus.ErrorDeadObject` (−6) / `TrackStatus` |
| `Xamarin.Essentials.Permissions.Microphone` | **`Microsoft.Maui.ApplicationModel.Permissions.Microphone`**; `await Permissions.RequestAsync<Permissions.Microphone>()` ✅ |
| `AudioManager Application.Context.GetSystemService(...)` returns Object | cast required: `(AudioManager)Application.Context.GetSystemService(Context.AudioService)` ✅ |
| `AudioTrack.Write(float[], int, int)` | only the **4-arg** float overload exists: `Write(float[], int, int, WriteMode)` ✅ |
| `AudioFormat.GetMinBufferSize(...)` | **no such method** — it is `AudioRecord.GetMinBufferSize(...)` and `AudioTrack.GetMinBufferSize(...)` ✅ |
| `AudioRecord.Read(byte[], int, int)` return = frames | returns **bytes** for `byte[]`, **shorts** for `short[]`, can be short/0/negative ✅ |

---

## 1. `Android.Media.AudioRecord` — microphone capture

Namespace `Android.Media`, assembly `Mono.Android`. Implements `Java.Lang.Object` →
`IDisposable`, `IAudioRecordingMonitor`, `IAudioRouting`, `IMicrophoneDirection`.

### 1.1 Constructors (✅ COMPILED)

```csharp
// Legacy ctor — API 21+, present and NOT [Obsolete] in Microsoft.Android.Ref.36 36.1.118.
[Android.Runtime.Register] // JNI binding detail
public AudioRecord(
    Android.Media.AudioSource audioSource,
    int sampleRateInHz,
    Android.Media.ChannelIn channelConfig,
    Android.Media.Encoding audioFormat,
    int bufferSizeInBytes);

// This is the only public constructor. For the API 23+ path use AudioRecord.Builder (below).
// Binding-infrastructure ctor: nonpublic AudioRecord(IntPtr javaReference, JniHandleOwnership transfer)
```

```csharp
AudioRecord record = new AudioRecord(
    AudioSource.VoiceCommunication, // AudioSource enum
    8000,
    ChannelIn.Mono,                 // 16 == AudioFormat.CHANNEL_IN_MONO
    Encoding.Pcm16bit,
    bufferSizeInBytes);             // >= AudioRecord.GetMinBufferSize(...)
```

### 1.2 `AudioRecord.Builder` (✅ COMPILED; builder itself is API 23+)

```csharp
public sealed class AudioRecord.Builder : Java.Lang.Object
{
    public Builder();                                              // ✅
    public AudioRecord.Builder SetAudioSource(AudioSource source); // ✅
    public AudioRecord.Builder SetAudioFormat(AudioFormat format); // ✅
    public AudioRecord.Builder SetBufferSizeInBytes(int bufferSizeInBytes); // ✅ REQUIRED
    public AudioRecord.Builder SetContext(Android.Content.Context context); // API 31+
    public AudioRecord.Builder SetPrivacySensitive(bool privacySensitive);  // API 30+
    public AudioRecord.Builder SetAudioPlaybackCaptureConfig(
        AudioPlaybackCaptureConfiguration config);                 // API 29+
    public AudioRecord Build();                                    // ✅
}
```

Compiled construction (8 kHz / mono / PCM16):

```csharp
int minBytes = AudioRecord.GetMinBufferSize(8000, ChannelIn.Mono, Encoding.Pcm16bit);
if (minBytes <= 0)
    throw new InvalidOperationException($"AudioRecord.GetMinBufferSize failed: {minBytes}");

AudioFormat recordFormat = new AudioFormat.Builder()
    .SetEncoding(Encoding.Pcm16bit)
    .SetSampleRate(8000)
    // ⚠️ MUST be the INPUT mask 0x10; see §2.3. (ChannelOut) cast is required by the binding.
    .SetChannelMask((ChannelOut)(int)ChannelIn.Mono)
    .Build();

AudioRecord record = new AudioRecord.Builder()
    .SetAudioSource(AudioSource.VoiceCommunication)
    .SetAudioFormat(recordFormat)
    .SetBufferSizeInBytes(Math.Max(minBytes, 4 * 320)) // >= min, multiple of frame size (2 bytes)
    .Build();

if (record.State != State.Initialized) // Android.Media.State
    throw new InvalidOperationException("AudioRecord failed to initialize.");
```

### 1.3 `AudioSource` enum (✅ COMPILED — exact members and values)

`Android.Media.AudioSource` (`[IntDefinition]`; values are Android `MediaRecorder.AudioSource`):

| Member | Value | Note |
|---|---|---|
| `Default` | 0 | |
| `Mic` | 1 | raw microphone |
| `VoiceUplink` | 2 | |
| `VoiceDownlink` | 3 | |
| `VoiceCall` | 4 | telephony downlink+uplink mix |
| `Camcorder` | 5 | |
| `VoiceRecognition` | 6 | tuned for ASR, no AGC/NS |
| **`VoiceCommunication`** | **7** | **use this for VoIP** — voice processing (AGC/NS/echo) enabled |
| `RemoteSubmix` | 8 | |
| `Unprocessed` | 9 | API 24+ |
| `VoicePerformance` | 10 | API 29+ |

### 1.4 Start / read / stop / release (✅ COMPILED)

```csharp
public void StartRecording();                                  // ✅
public void StartRecording(MediaSyncEvent syncEvent);          // ✅ (API 23+)
public void Stop();                                            // ✅
public void Release();                                         // ✅ (native resource release)
public int  GetTimestamp(AudioTimestamp outTimestamp, AudioTimebase timebase); // API 24+
// Inherited from Java.Lang.Object: public void Dispose(); (IDisposable)
```

Read overloads (all ✅ COMPILED against the ref assembly):

```csharp
public int Read(byte[]  audioData, int offsetInBytes,  int sizeInBytes);                    // blocking
public int Read(short[] audioData, int offsetInShorts, int sizeInShorts);                  // blocking
public int Read(byte[]  audioData, int offsetInBytes,  int sizeInBytes,  int readMode);    // API 23+, readMode 0=BLOCKING 1=NON_BLOCKING
public int Read(short[] audioData, int offsetInShorts, int sizeInShorts, int readMode);    // API 23+
public int Read(float[] audioData, int offsetInFloats, int sizeInFloats, int readMode);    // API 23+ (float needs 4-arg form)
public int Read(Java.Nio.ByteBuffer audioBuffer, int sizeInBytes);
public int Read(Java.Nio.ByteBuffer audioBuffer, int sizeInBytes, int readMode);           // API 23+
```

Return semantics (🔎 DOC — AOSP `AudioRecord.read()`, replicated in `Mono.Android.xml`):

- `byte[]` overloads: return **number of bytes** read; `short[]`: **number of shorts**;
  `float[]`: number of floats. Count may be **less than requested**; never more.
- Blocking (`READ_BLOCKING`, default for 3-arg overloads): blocks until all requested data
  is read (or an error/stop). This is what paces a 20 ms loop — no `Task.Delay` needed.
- `0` can be returned (e.g. non-blocking mode, or no data yet). Negative = error:
  - `-3` `ERROR_INVALID_OPERATION` — not properly initialized (or `stop()`/`release()` raced).
  - `-2` `ERROR_BAD_VALUE` — offset/size out of bounds.
  - `-6` `ERROR_DEAD_OBJECT` — native object died; must recreate `AudioRecord`.
  - `-1` `ERROR` — other.
  This binding does **not** expose `AudioRecord.Error*` constants; use
  `(int)Android.Media.RecordStatus.ErrorDeadObject` / `…ErrorBadValue` / `…ErrorInvalidOperation`
  (enum `RecordStatus`: `Error=-1, ErrorBadValue=-2, ErrorInvalidOperation=-3, ErrorDeadObject=-6, Success=0` ✅).
- Async variants also exist: `Task<int> ReadAsync(byte[], int, int)`, `ReadAsync(short[], int, int)`,
  `ReadAsync(…, int readMode)` — generated `Task` wrappers (🔎 DOC). A dedicated thread with the
  blocking overload gives the same result with fewer allocations (§8).

`GetMinBufferSize` (static, on `AudioRecord`, **not** on `AudioFormat`) (✅ COMPILED):

```csharp
public static int GetMinBufferSize(int sampleRateInHz, ChannelIn channelConfig, Encoding audioFormat);
// returns minimum buffer size in BYTES; <= 0 is an error (-1 ERROR / -2 ERROR_BAD_VALUE)
```

### 1.5 State enums (✅ COMPILED — values verified)

- `record.State` → `Android.Media.State`: `Uninitialized = 0`, `Initialized = 1`.
- `record.RecordingState` → `Android.Media.RecordState`: `Stopped = 1`, `Recording = 3`.
- `record.ChannelConfiguration` → `ChannelIn`; `record.AudioFormat` → `Encoding`;
  `record.Format` → `AudioFormat` (API 23+); `record.AudioSource`, `record.SampleRate`,
  `record.ChannelCount`, `record.AudioSessionId`, `record.BufferSizeInFrames` (API 23+).

---

## 2. `Android.Media.AudioFormat` — format description

### 2.1 Builder (✅ COMPILED)

```csharp
public sealed class AudioFormat.Builder : Java.Lang.Object
{
    public Builder();                          // ✅
    public Builder(AudioFormat af);            // ✅ copy ctor
    public AudioFormat.Builder SetEncoding(Encoding encoding);         // ✅
    public AudioFormat.Builder SetSampleRate(int sampleRate);          // ✅
    public AudioFormat.Builder SetChannelMask(ChannelOut channelMask); // ✅  ← typed ChannelOut, see 2.3
    public AudioFormat.Builder SetChannelIndexMask(int channelIndexMask); // API 23+
    public AudioFormat Build();                // ✅
}
```

Properties on the built `AudioFormat` (✅ COMPILED): `Encoding` (`Encoding`), `SampleRate` (`int`),
`ChannelMask` (`ChannelOut` — even for a capture format!), `ChannelIndexMask` (`int`),
`ChannelCount` (`int`), `FrameSizeInBytes` (`int`, API 29+). Note: a public parameterless
`AudioFormat()` ctor is bound (binding artifact) but is **not usable** — always use the Builder.

### 2.2 Exact enum names/values (✅ COMPILED)

`Android.Media.Encoding` (partial): `Invalid = 0`, `Default = 1`, **`Pcm16bit = 2`**,
`Pcm8bit = 3`, `PcmFloat = 4`, `Mp3 = 9`, `Opus = 20`, `Pcm24bitPacked = 21`, `Pcm32bit = 22`.

`Android.Media.ChannelIn`: `None = 0`, `Default = 1`, `Left = 4`, `Right = 8`, `Front = 16`,
**`Mono = 16`** (same as `Front`), `Stereo = 12`, `VoiceUplink = 16384`, `VoiceDnlink = 32768`, …

`Android.Media.ChannelOut`: `None = 0`, `Default = 1`, **`Mono = 4`**, `Stereo = 12`,
`FrontLeft = 4`, `FrontRight = 8`, `FrontCenter = 16`, `FivePointOne = 252`, …
(`ChannelOut.Mono == ChannelOut.FrontLeft == 4`.)

`AudioFormat.CHANNEL_IN_MONO`-style constants still exist as fields but are now
`[Obsolete(..., error=true)]` — **they are compile errors**; use the enums. ✅ (metadata dump)

### 2.3 ⚠️ Capture vs playback channel mask — the #1 runtime trap

The binding types `AudioFormat.Builder.SetChannelMask` as `ChannelOut` for **both** inputs and
outputs (Java takes a plain `int`). The native values differ:

| Use | Native mask | How to express in C# |
|---|---|---|
| `AudioRecord` (input) | `CHANNEL_IN_MONO = 0x10 = 16` | `SetChannelMask((ChannelOut)(int)ChannelIn.Mono)` |
| `AudioTrack` (output) | `CHANNEL_OUT_MONO = 0x4 = 4` | `SetChannelMask(ChannelOut.Mono)` |

- `SetChannelMask(ChannelIn.Mono)` — **does not compile** (CS1503: `ChannelIn` → `ChannelOut`).
- `SetChannelMask(ChannelOut.Mono)` (=4) in a **capture** format compiles, but on the device
  `new AudioRecord(...)`/`Builder.Build()` throws
  `Java.Lang.IllegalArgumentException: Unsupported channel configuration.`
  Verified in AOSP `AudioRecord.getChannelMaskFromLegacyConfig()`: for the `AudioAttributes`+
  `AudioFormat` constructor (`allowLegacyConfig=false`) the only accepted masks are
  `CHANNEL_IN_DEFAULT(1)`, `CHANNEL_IN_MONO(16)`, `CHANNEL_IN_STEREO(12)`, `(IN_FRONT|IN_BACK)`;
  value `4` falls into `default: throw new IllegalArgumentException("Unsupported channel configuration.")`.
  (`ChannelOut.Stereo` happens to be 12 so it "works" by coincidence; do not rely on it.)
- Therefore **use two different `AudioFormat` instances**: one built with the input mask for
  `AudioRecord.Builder.SetAudioFormat`, one with `ChannelOut.Mono` for
  `AudioTrack.Builder.SetAudioFormat`/the `AudioTrack` ctor. Sharing one object breaks one side.
- `AudioFormat.ChannelMask` on a capture format reads back as `(ChannelOut)16`
  (`ChannelOut.FrontCenter`) — do not `switch` on it expecting `ChannelOut.Mono`.

### 2.4 No `AudioFormat.GetMinBufferSize`

`GetMinBufferSize` lives on the streams: ✅
`AudioRecord.GetMinBufferSize(int, ChannelIn, Encoding)` and
`AudioTrack.GetMinBufferSize(int, ChannelOut, Encoding)`. Both return **bytes**.

---

## 3. `Android.Media.AudioTrack` — playback

### 3.1 Constructors (✅ all COMPILED; obsolete status from metadata + build warnings)

```csharp
// Recommended (API 21+): AudioAttributes + AudioFormat
public AudioTrack(
    AudioAttributes attributes, AudioFormat format,
    int bufferSizeInBytes, AudioTrackMode mode, int sessionId);   // sessionId 0 == AudioManager.AudioSessionIdGenerate

// Legacy stream-type ctors: ChannelOut preferred
public AudioTrack(Stream streamType, int sampleRateInHz, ChannelOut channelConfig,
                  Encoding audioFormat, int bufferSizeInBytes, AudioTrackMode mode);
public AudioTrack(Stream streamType, int sampleRateInHz, ChannelOut channelConfig,
                  Encoding audioFormat, int bufferSizeInBytes, AudioTrackMode mode, int sessionId);

// Legacy ChannelConfiguration overloads still exist but are marked:
// [Obsolete("ChannelConfiguration is obsolete. Please use another overload with ChannelOut instead")]
public AudioTrack(Stream, int, ChannelConfiguration, Encoding, int, AudioTrackMode);
public AudioTrack(Stream, int, ChannelConfiguration, Encoding, int, AudioTrackMode, int);
```

Build warning seen on this SDK for the `Stream` ctors: **CA1422 `AudioTrack` is obsoleted on
Android 26.0+** — use `AudioTrack.Builder` for modern apps. `Stream` here is
`Android.Media.Stream` (⚠️ ambiguous with `System.IO.Stream` when `ImplicitUsings` is on —
alias `using Stream = Android.Media.Stream;`). `Stream.VoiceCall = 0`, `Music = 3`.

### 3.2 `AudioTrack.Builder` (✅ COMPILED; API 23+)

```csharp
public sealed class AudioTrack.Builder : Java.Lang.Object
{
    public Builder();
    public AudioTrack.Builder SetAudioAttributes(AudioAttributes attributes); // ✅
    public AudioTrack.Builder SetAudioFormat(AudioFormat format);             // ✅
    public AudioTrack.Builder SetBufferSizeInBytes(int bufferSizeInBytes);    // ✅
    public AudioTrack.Builder SetTransferMode(AudioTrackMode mode);           // ✅
    public AudioTrack.Builder SetSessionId(int sessionId);                    // API 23+
    public AudioTrack.Builder SetOffloadedPlayback(bool offload);             // API 29+
    public AudioTrack.Builder SetPerformanceMode(AudioTrackPerformanceMode performanceMode); // API 26+
    public AudioTrack.Builder SetEncapsulationMode(int encapsulationMode);    // API 30+
    public AudioTrack.Builder SetContext(Android.Content.Context context);    // API 34+
    public AudioTrack Build();                                                // ✅
}
```

Compiled construction (8 kHz / mono / PCM16):

```csharp
AudioAttributes attributes = new AudioAttributes.Builder()
    .SetUsage(AudioUsageKind.VoiceCommunication) // 2
    .SetContentType(AudioContentType.Speech)      // 1
    .Build();

AudioFormat trackFormat = new AudioFormat.Builder()
    .SetEncoding(Encoding.Pcm16bit)
    .SetSampleRate(8000)
    .SetChannelMask(ChannelOut.Mono)              // 0x4 == CHANNEL_OUT_MONO
    .Build();

int minBytes = AudioTrack.GetMinBufferSize(8000, ChannelOut.Mono, Encoding.Pcm16bit);
if (minBytes <= 0) throw new InvalidOperationException($"AudioTrack.GetMinBufferSize failed: {minBytes}");

AudioTrack track = new AudioTrack.Builder()
    .SetAudioAttributes(attributes)
    .SetAudioFormat(trackFormat)
    .SetBufferSizeInBytes(Math.Max(minBytes, 4 * 320)) // multiple of frame size (2 bytes)
    .SetTransferMode(AudioTrackMode.Stream)            // NOT AudioTrack.ModeStream
    .Build();

if (track.State != AudioTrackState.Initialized)        // note: AudioTrackState, not State
    throw new InvalidOperationException("AudioTrack failed to initialize.");
```

### 3.3 Transfer mode

`Android.Media.AudioTrackMode`: **`Static = 0`**, **`Stream = 1`** (✅). Use `Stream` for calls.
`AudioTrack.ModeStream` / `AudioTrack.ModeStatic` **do not exist** in this binding (✅ metadata
dump of all static fields) — old Xamarin snippets using them will not compile.

### 3.4 Write overloads (✅ all COMPILED)

```csharp
public int Write(byte[]  audioData, int offsetInBytes,  int sizeInBytes);                    // blocking byte[]; returns bytes
public int Write(short[] audioData, int offsetInShorts, int sizeInShorts);                  // blocking short[]; returns shorts
public int Write(byte[]  audioData, int offsetInBytes,  int sizeInBytes,  WriteMode writeMode);   // API 23+
public int Write(short[] audioData, int offsetInShorts, int sizeInShorts, WriteMode writeMode);   // API 23+
public int Write(float[] audioData, int offsetInFloats, int sizeInFloats, WriteMode writeMode);   // ⚠️ only 4-arg float overload
public int Write(Java.Nio.ByteBuffer audioData, int sizeInBytes, WriteMode writeMode);
public int Write(Java.Nio.ByteBuffer audioData, int sizeInBytes, WriteMode writeMode, long timestamp); // API 23+
// Task<int> WriteAsync(...) mirrors every overload (generated Task wrapper)
```

`WriteMode`: `Blocking = 0`, `NonBlocking = 1` (✅).

Return semantics (🔎 DOC, AOSP `AudioTrack.write()`; identical text in `Mono.Android.xml`):

- `byte[]`/`ByteBuffer` overloads return **number of bytes** written, `short[]` **number of
  shorts**, `float[]` floats. Count is a multiple of the frame size and never exceeds the
  requested size.
- Streaming + `WRITE_BLOCKING` normally blocks until all data is enqueued and returns the full
  count; may return a **short count** if the track is stopped/paused, another thread interrupts,
  or an I/O error occurs. Non-blocking returns after queueing as much as possible.
- Negative = error: `-3 ERROR_INVALID_OPERATION`, `-2 ERROR_BAD_VALUE`, `-6 ERROR_DEAD_OBJECT`
  (recreate track), `-1 ERROR`. Old constant fields `AudioTrack.Error*` are
  `[Obsolete(error:true)]`; use `(int)TrackStatus.Error…` or literals
  (`TrackStatus`: `Success=0, Error=-1, ErrorBadValue=-2, ErrorInvalidOperation=-3, ErrorDeadObject=-6` ✅).
- `sizeInBytes` must be a **multiple of the frame size** (2 bytes for mono PCM16) — otherwise
  `ERROR_BAD_VALUE` / `IllegalArgumentException`. In `MODE_STATIC`, data is copied to offset 0.

### 3.5 Lifecycle / state (✅ COMPILED)

```csharp
track.Play();          // starts playback; throws Java.Lang.IllegalStateException if not initialized
track.Pause();
track.Flush();         // discard queued data (streaming)
track.Stop();          // streaming: plays out the last written buffer, then stops
track.Release();       // native release; track unusable afterwards
track.Dispose();       // Java.Lang.Object / IDisposable (call after Release)

track.PlayState        // Android.Media.PlayState: Stopped = 1, Paused = 2, Playing = 3
track.State            // Android.Media.AudioTrackState: Uninitialized = 0, Initialized = 1, NoStaticData = 2
track.SampleRate, track.ChannelCount, track.BufferSizeInFrames, track.UnderrunCount,
track.PlaybackHeadPosition, track.AudioSessionId, track.SetVolume(float gain /*0..1*/)
```

⚠️ Start order: `Play()` then keep writing is fine for `MODE_STREAM`, but expect an initial
"underrun fill" delay; Android docs recommend priming the data path with a few frames before
`Play()` (or just write 2–3 frames right after `Play()`). `GetMinBufferSize` is a floor, not a
latency guarantee — 4–8 × 320-byte frames is a sane MVP buffer.

---

## 4. `Android.Media.AudioAttributes`

```csharp
public sealed class AudioAttributes.Builder : Java.Lang.Object
{
    public Builder();
    public Builder(AudioAttributes aa);
    public AudioAttributes.Builder SetUsage(AudioUsageKind usage);              // ✅
    public AudioAttributes.Builder SetContentType(AudioContentType contentType); // ✅
    public AudioAttributes.Builder SetFlags(AudioFlags flags);
    public AudioAttributes.Builder SetLegacyStreamType(Stream streamType);
    public AudioAttributes.Builder SetAllowedCapturePolicy(CapturePolicies capturePolicy); // API 29+
    public AudioAttributes Build();                                             // ✅
}
```

✅ COMPILED for the VoIP call cases:

```csharp
new AudioAttributes.Builder()
    .SetUsage(AudioUsageKind.VoiceCommunication)  // enum value 2
    .SetContentType(AudioContentType.Speech)      // enum value 1
    .Build();
```

`AudioUsageKind` (values ✅): `Unknown=0`, `Media=1`, **`VoiceCommunication=2`**,
`VoiceCommunicationSignalling=3`, `Alarm=4`, `Notification=5`, `NotificationRingtone=6`,
`NotificationCommunicationRequest=7`, `NotificationCommunicationInstant=8`,
`NotificationCommunicationDelayed=9`, `NotificationEvent=10`, `AssistanceAccessibility=11`,
`AssistanceNavigationGuidance=12`, `AssistanceSonification=13`, `Game=14`, `Assistant=16`.

`AudioContentType` (✅): `Unknown=0`, **`Speech=1`**, `Music=2`, `Movie=3`, `Sonification=4`.

For capture, the usage/content type are not set on `AudioRecord` — they come from
`AudioSource` (and the framework maps it to capture attributes). Only playback needs
`AudioAttributes`.

---

## 5. `Android.Media.AudioManager` — mode + routing

### 5.1 Getting it (✅ COMPILED)

```csharp
using Android.Content;
using Android.Media;

Android.Content.Context context = Android.App.Application.Context;   // static Context property
AudioManager audioManager = (AudioManager)context.GetSystemService(Context.AudioService)!;
// Context.AudioService is the String const "audio".

// .NET for Android also ships a typed helper (no Xamarin equivalent needed):
AudioManager audioManager2 = AudioManager.FromContext(Android.App.Application.Context)!;
```

`GetSystemService` returns `Java.Lang.Object` (and `GetSystemService(Java.Lang.Class)` exists
too) — **the cast is required**.

### 5.2 `Mode` property + `Android.Media.Mode` enum (✅ COMPILED)

```csharp
public Android.Media.Mode Mode { get; set; }        // property on AudioManager
audioManager.Mode = Mode.InCommunication;           // enter VoIP mode
AudioManager.Mode current = audioManager.Mode;
```

`Android.Media.Mode` (exact namespace `Android.Media`, values ✅):

| Member | Value |
|---|---|
| `Normal` | 0 |
| `Ringtone` | 1 |
| `InCall` | 2 |
| **`InCommunication`** | **3** — use for VoIP/two-way calls |
| `CallScreening` | 4 (API 30+) |
| `CallRedirect` | 5 (API 33+) |
| `CommunicationRedirect` | 6 (API 33+) |
| `Current` | -1 |
| `Invalid` | -2 |

Do **not** use `InCall` for a VoIP app — `InCall` is for the telephony stack; `InCommunication`
is the documented mode for VoIP. The old public `AudioManager.ModeNormal` / `ModeInCall` /
`ModeInCommunication` constants exist only as `[Obsolete(..., error=true)]` field variants of
the enum (compile error if referenced).

### 5.3 `SpeakerphoneOn` (✅ COMPILED, but obsoleted on API 34)

```csharp
public bool SpeakerphoneOn { get; set; }
audioManager.SpeakerphoneOn = true;   // loudspeaker
```

Build warning on this SDK: **CA1422 — `AudioManager.SpeakerphoneOn` is obsoleted on
Android 34.0+** (AOSP `@Deprecated`, replaced by `setCommunicationDevice`). On API 31+ use
the communication-device API instead:

```csharp
public Java.Util.IList<AudioDeviceInfo> AvailableCommunicationDevices { get; } // API 31+
public bool SetCommunicationDevice(AudioDeviceInfo device);                    // API 31+
public void ClearCommunicationDevice();                                        // API 31+
```

✅ COMPILED example (with legacy fallback):

```csharp
if (OperatingSystem.IsAndroidVersionAtLeast(31))
{
    if (speakerOn)
    {
        AudioDeviceInfo? speaker = null;
        foreach (AudioDeviceInfo device in audioManager.AvailableCommunicationDevices)
            if (device.Type == AudioDeviceType.BuiltinSpeaker) { speaker = device; break; }
        if (speaker is not null) audioManager.SetCommunicationDevice(speaker);
    }
    else audioManager.ClearCommunicationDevice();
}
else
{
#pragma warning disable CA1422, CA1416
    audioManager.SpeakerphoneOn = speakerOn;
#pragma warning restore CA1422, CA1416
}
```

Relevant enums (✅ values): `AudioDeviceType.BuiltinEarpiece = 1`, `BuiltinSpeaker = 2`,
`BuiltinMic = 15`, `BluetoothSco = 7`, `BluetoothA2dp = 8`, `WiredHeadset = 3`…; and
`GetDevicesTargets.All = 3`, `Inputs = 1`, `Outputs = 2` for
`AudioManager.GetDevices(GetDevicesTargets)` → `AudioDeviceInfo[]` (API 23+).

Typical call flow: request `RECORD_AUDIO` → `audioManager.Mode = Mode.InCommunication` →
route speaker (optional) → create `AudioRecord`/`AudioTrack` → talk → in `finally`:
`Stop/Release/Dispose` both, restore `Mode = Mode.Normal`, restore speaker off.

### 5.4 Permissions for AudioManager

Manifest-only (install-time, "normal" permissions — no runtime prompt):
`android.permission.MODIFY_AUDIO_SETTINGS` (needed for mode/routing control on many builds;
declare it, it is free) and `android.permission.INTERNET` + `ACCESS_NETWORK_STATE` for the
signalling/RTP transport. `RECORD_AUDIO` is a **dangerous** permission and does require the
runtime prompt (§7).

---

## 6. AndroidManifest.xml + MAUI microphone permission

### 6.1 Exact permission strings (✅ BUILD-VERIFIED via a real Android app build)

`Platforms/Android/AndroidManifest.xml` in a MAUI project (root `AndroidManifest.xml` also works
for a plain `net10.0-android` project):

```xml
<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <uses-permission android:name="android.permission.RECORD_AUDIO" />
  <uses-permission android:name="android.permission.MODIFY_AUDIO_SETTINGS" />
  <uses-permission android:name="android.permission.INTERNET" />
  <uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />

  <application android:usesCleartextTraffic="true" ... />
</manifest>
```

- `RECORD_AUDIO` — `android.permission.RECORD_AUDIO` (dangerous → runtime request).
- `MODIFY_AUDIO_SETTINGS` — `android.permission.MODIFY_AUDIO_SETTINGS` (normal).
- `INTERNET` — `android.permission.INTERNET`; `ACCESS_NETWORK_STATE` for connectivity checks.
- `android:usesCleartextTraffic="true"` on `<application>` is required for plain-HTTP/WS
  signalling on Android 9+ (cleartext is blocked by default). Prefer HTTPS/WSS in production.
- Optional for background calls: `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_MICROPHONE` (API 34+),
  `POST_NOTIFICATIONS` — not needed for a foreground call MVP.

The same permissions can be declared from C# with assembly attributes (✅ COMPILED):

```csharp
using Android.App;

[assembly: UsesPermission(Android.Manifest.Permission.RecordAudio)]        // "android.permission.RECORD_AUDIO"
[assembly: UsesPermission(Android.Manifest.Permission.ModifyAudioSettings)] // "android.permission.MODIFY_AUDIO_SETTINGS"
[assembly: UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: UsesPermission(Android.Manifest.Permission.AccessNetworkState)]
```

`Android.Manifest.Permission.RecordAudio` etc. are `const string` fields (✅ verified values).

### 6.2 MAUI runtime request (✅ COMPILED in a real `net10.0-android` MAUI project)

`Microsoft.Maui.ApplicationModel.Permissions` (from `Microsoft.Maui.Essentials`, MAUI workload
10.0.110):

```csharp
using Microsoft.Maui.ApplicationModel;

PermissionStatus status = await Permissions.RequestAsync<Permissions.Microphone>();
if (status != PermissionStatus.Granted)
    throw new InvalidOperationException($"Microphone permission: {status}");
```

- Method: `public static Task<PermissionStatus> Permissions.RequestAsync<TPermission>() where TPermission : Permissions.BasePermission, new();` ✅
- Also: `Permissions.CheckStatusAsync<Permissions.Microphone>()` (check without prompting) and
  `Permissions.ShouldShowRationale<Permissions.Microphone>()` (Android only) ✅.
- `Permissions.Microphone` is a nested class `Microsoft.Maui.ApplicationModel.Permissions.Microphone` ✅.
- `PermissionStatus` members ✅: `Unknown`, `Denied`, `Disabled`, `Restricted`, `Granted`,
  `Limited`. (Note: MAUI's enum has no `DeniedForever`.)
- `RequestAsync` **throws `PermissionException` if the manifest lacks the permission** — declare
  `RECORD_AUDIO` first.
- It uses the current `Activity`; call it from the main thread (in MAUI normally from a button
  handler / `MainThread.InvokeOnMainThreadAsync`). Result must be `Granted` before creating
  `AudioRecord`, otherwise the ctor throws `Java.Lang.SecurityException` (or init fails → `State.Uninitialized`).

MAUI-path check: this was compile-verified with
`probe/android/MauiProbe` (`net10.0-android`, `UseMaui=true`) — `Permissions.RequestAsync<Permissions.Microphone>()`
and `CheckStatusAsync` compiled against the real workload assemblies.

---

## 7. 20 ms frame-loop gotchas (8 kHz / mono / PCM16)

Frame math (✅ compiled constants): 8000 Hz × 0.02 s = **160 samples**; PCM16 = 2 bytes/sample →
**320 bytes/frame**; frame size = 2 bytes (mono); all buffer sizes/offsets must be multiples of 2.

1. **8 kHz may not be supported by every device.** `GetMinBufferSize(8000, …)` (or the ctor/Build)
   returns ≤ 0 / fails on some hardware. Handle failure and optionally fall back to 16000/44100
   then resample. Always check `record.State == State.Initialized` right after construction (the
   ctor does not throw for all invalid configs; per Java docs you must check `getState()`).
2. **Read returns fewer bytes than requested** (and `short[]` fewer shorts), even for blocking
   reads after stop/error; 0 is legal in non-blocking mode. Use the returned `n` to bound the
   data you forward — never assume 320. Accumulate a jitter/ring buffer if downstream needs
   fixed 20 ms frames.
3. **`short[]` vs `byte[]`**: with `Encoding.Pcm16bit`, use `short[]` for DSP/encoding
   (return = number of shorts). The Java docs say `byte[]` read/write is "intended for PCM8"
   (stale wording) but it does give raw bytes and is the most convenient for network transport;
   if you need both, read into `short[]` and `Buffer.BlockCopy(shorts, 0, bytes, 0, n * 2)`.
   Android PCM16 is **little-endian**; PCMU/PCMA/Opus encoders expect that too (check what the
   SIPSorcery codec path expects).
4. **Do not allocate per frame.** Reuse `byte[]`/`short[]` buffers (one per direction), avoid
   `new`/LINQ/`ToArray()`/string formatting inside the loop; `ArrayPool<byte>` only if buffer
   sizes vary. Allocations at 50 frames/s cause GC pauses/audio glitches.
5. **Separate capture and playback `AudioFormat` objects** — input mask must be `0x10`, output
   mask `0x4` (§2.3). One shared format will make one side throw at runtime.
6. **Sizing**: `bufferSizeInBytes = max(GetMinBufferSize(...), 4 × 320)` for capture and
   playback is a safe MVP start; it must be a multiple of the frame size (2) — 320-byte
   multiples satisfy that. Bigger internal buffers = fewer overruns but more latency; don't go
   far above ~8 frames for a call. For `AudioTrack`, also call `SetBufferSizeInFrames`/
   `BufferSizeInFrames` if you need to shrink latency (optional).
7. **Blocking I/O is your clock.** One blocking `Read` (or `Write`) per frame paces the loop; do
   not add `Task.Delay(20)`. Use `Task.Run(() => Loop(token), token)` for capture (never on the
   UI thread; `AudioRecord` calls block for 20 ms each) and an `async`/dedicated task for
   playback writes. `CancellationToken` is checked at loop top; blocking Read may not return
   immediately on cancel — call `Stop()` after cancelling to unblock, then `Release()`.
8. **Cleanup must be in `finally`**: `Stop()` (can throw `IllegalStateException` if never
   started — swallow), then `Release()`, then `Dispose()` (or `using`). Release the record and
   track *after* the loop task has stopped to avoid native use-after-release. Restore
   `AudioManager.Mode = Mode.Normal` and speaker state in the same `finally`.
9. **Dead object (`-6`)** from `Read`/`Write`: native audio server died (route change, HAL crash).
   Recreate the `AudioRecord`/`AudioTrack`; do not keep retrying the same instance.
10. **Set mode before opening the streams** (`Mode.InCommunication`, routing) so the audio
    policy picks the call path; set `AudioSource.VoiceCommunication` (AGC/NS/echo processing)
    or `AudioSource.Mic`/`VoiceRecognition` depending on whether you want voice processing.
11. **Audio focus** (production): request `AudioFocus.Gain` via
    `AudioManager.RequestAudioFocus`/`AudioFocusRequestClass` so music pauses during calls;
    not required for a first MVP, but callers' Spotify will keep playing otherwise.
12. **Lifecycle**: cancel/release in `OnSleep`/`OnDisappearing`/`OnDestroy`; Android 9+ blocks
    background mic capture unless a foreground service of type `microphone` is running (API 34:
    also `FOREGROUND_SERVICE_MICROPHONE` permission). A foreground-call MVP is fine, background
    calls need the service.
13. **Thread safety**: only one thread should `Read` a given `AudioRecord` and one thread should
    `Write` a given `AudioTrack`; touch `AudioManager` from the UI/main thread where possible.
14. **No `Task.Delay`/`Thread.Sleep` in write loop**, and don't mix `WriteAsync` and `Write` on
    the same track concurrently.

---

## 8. Copy-paste skeleton (compiled, 8 kHz/mono/PCM16, 20 ms)

Full sources that were compiled: `probe/android/AudioProbe/Minimal.cs`,
`probe/android/AudioProbe/CapturePlaybackProbe.cs`,
`probe/android/AudioProbe/AudioManagerProbe.cs` (net10.0-android, ✅ 0 errors). Condensed:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using Stream = Android.Media.Stream; // avoid clash with System.IO.Stream

public sealed class AndroidAudioEndPoint : IDisposable
{
    private const int SampleRate = 8000;
    private const int SamplesPerFrame = 160;               // 20 ms @ 8 kHz
    private const int BytesPerFrame = SamplesPerFrame * 2; // 320 bytes PCM16
    private const int FramesInBuffer = 4;

    private readonly AudioRecord _record;
    private readonly AudioTrack _track;
    private readonly byte[] _capture = new byte[BytesPerFrame];
    private readonly byte[] _playback = new byte[BytesPerFrame];
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public AndroidAudioEndPoint(Android.Content.Context context)
    {
        var audioManager = (AudioManager)context.GetSystemService(Android.Content.Context.AudioService)!;
        audioManager.Mode = Mode.InCommunication;

        int recMin = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        int trkMin = AudioTrack.GetMinBufferSize(SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        if (recMin <= 0 || trkMin <= 0) throw new InvalidOperationException("8 kHz not supported");

        var recFormat = new AudioFormat.Builder()
            .SetEncoding(Encoding.Pcm16bit).SetSampleRate(SampleRate)
            .SetChannelMask((ChannelOut)(int)ChannelIn.Mono)   // INPUT mask 0x10
            .Build();
        var trkFormat = new AudioFormat.Builder()
            .SetEncoding(Encoding.Pcm16bit).SetSampleRate(SampleRate)
            .SetChannelMask(ChannelOut.Mono)                    // OUTPUT mask 0x4
            .Build();

        _record = new AudioRecord.Builder()
            .SetAudioSource(AudioSource.VoiceCommunication)
            .SetAudioFormat(recFormat)
            .SetBufferSizeInBytes(Math.Max(recMin, BytesPerFrame * FramesInBuffer))
            .Build();

        var attrs = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.VoiceCommunication)
            .SetContentType(AudioContentType.Speech)
            .Build();

        _track = new AudioTrack.Builder()
            .SetAudioAttributes(attrs)
            .SetAudioFormat(trkFormat)
            .SetBufferSizeInBytes(Math.Max(trkMin, BytesPerFrame * FramesInBuffer))
            .SetTransferMode(AudioTrackMode.Stream)
            .Build();

        if (_record.State != State.Initialized || _track.State != AudioTrackState.Initialized)
            throw new InvalidOperationException("Audio init failed");
    }

    public void Start(CancellationToken outerToken)
    {
        _record.StartRecording();
        _track.Play();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        _loop = Task.Run(() => CaptureLoop(_cts.Token), _cts.Token);
    }

    // Runs on a worker thread; forward `n` bytes to the codec, enqueue received audio via WriteFrame.
    private void CaptureLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                int n = _record.Read(_capture, 0, _capture.Length); // blocks ~20 ms; n bytes
                if (n < 0)
                {
                    if (n == (int)RecordStatus.ErrorDeadObject) break; // recreate needed
                    continue;
                }
                if (n == 0) continue;
                OnCaptureFrame(_capture, 0, n); // -> PCMU encode -> RTP
            }
        }
        finally { /* caller stops/releases */ }
    }

    public void WriteFrame(byte[] pcm16, int count)
    {
        int written = _track.Write(pcm16, 0, count); // blocks until enqueued; returns bytes
        if (written < 0 && written == (int)TrackStatus.ErrorDeadObject) { /* recreate */ }
    }

    private void OnCaptureFrame(byte[] data, int offset, int count) { /* TODO: PCMU encode, RTP send */ }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _loop?.Wait(500); } catch { }
        try { _record.Stop(); } catch (Java.Lang.IllegalStateException) { }
        try { _track.Stop(); } catch (Java.Lang.IllegalStateException) { }
        try { _track.Flush(); } catch (Java.Lang.IllegalStateException) { }
        _record.Release();
        _track.Release();
        _record.Dispose();
        _track.Dispose();
        _cts?.Dispose();
    }
}
```

Runtime permission + mode from MAUI page code-behind:

```csharp
using Microsoft.Maui.ApplicationModel;

private async Task<bool> EnsureMicAsync()
{
    PermissionStatus s = await Permissions.CheckStatusAsync<Permissions.Microphone>();
    if (s != PermissionStatus.Granted) s = await Permissions.RequestAsync<Permissions.Microphone>();
    return s == PermissionStatus.Granted;
}
```

---

## 9. Differences vs old Xamarin.Android / internet samples

1. `AudioTrack.ModeStream` / `ModeStatic` — **removed**; `AudioTrackMode.Stream` / `.Static` only. ✅
2. `Encoding.Pcm16bit` (not `Pcm16Bit`, not `ENCODING_PCM_16BIT`). ✅
3. `AudioFormat.CHANNEL_IN_MONO`, `CHANNEL_OUT_MONO`, `ENCODING_PCM_16BIT` fields are
   `[Obsolete(error:true)]`; referencing them is a **compile error**. Use enums. ✅
4. `AudioTrack(Stream, int, ChannelConfiguration, …)` ctors are `[Obsolete]`; the
   `Stream`-based ctors are also CA1422-obsoleted on API 26+ → **use `AudioTrack.Builder`.** ✅
5. `AudioRecord` legacy ctor is *not* obsolete and remains the simplest safe option for
   `ChannelIn.Mono` capture (no mask cast needed).
6. `AudioFormat.Builder.SetChannelMask` is `ChannelOut`-typed for input formats too — old samples
   that pass `(ChannelOut)AudioFormat.CHANNEL_IN_MONO` ints still work, but the enum-typed cast
   `(ChannelOut)(int)ChannelIn.Mono` is the clean equivalent. ⚠️
7. `AudioRecord.Error*` / `AudioTrack.Error*` constants are gone or obsolete-error; new
   `RecordStatus` / `TrackStatus` enums exist (but Read/Write still return `int`). ✅
8. `GetMinBufferSize` is on `AudioRecord`/`AudioTrack` (never `AudioFormat`); signatures take
   `ChannelIn`/`ChannelOut` — not raw ints. ✅
9. MAUI: `Microsoft.Maui.ApplicationModel.Permissions` (not `Xamarin.Essentials`), and the
   manifest lives at `Platforms/Android/AndroidManifest.xml`. ✅
10. `AudioManager` has a typed helper `AudioManager.FromContext(context)`; `GetSystemService`
    still needs an explicit cast. `AudioManager.SpeakerphoneOn` is obsoleted on API 34+ —
    migrate to `SetCommunicationDevice`/`ClearCommunicationDevice` (API 31+). ✅
11. `AudioRecord.Read(byte[], …)` is documented as "should be PCM8" (legacy text) but is used
    for raw PCM16 bytes; the *intended* PCM16 API is `Read(short[], …)`. 🔎
12. Generated `Task<int> ReadAsync/WriteAsync` wrappers exist (Java.Interop async); classic
    Xamarin samples never had them. 🔎
13. `Java.Lang.IllegalStateException` is the exception type thrown by `Stop()`/`Play()` misuse —
    catch it around teardown. 🔎

---

## 10. Verification evidence (what was actually compiled / inspected)

Workload/packs (installed by the lead during this research):

```
$ ./tools/dotnet.sh workload list
maui-android               10.0.110/10.0.100      SDK 10.0.400
$ ls .dotnet/packs | grep Android
Microsoft.Android.Ref.36/36.1.118
Microsoft.Android.Sdk.Linux/36.1.118
```

Reference surface source: `Microsoft.Android.Ref.36` **36.1.118** nupkg →
`.refpack/ref/net10.0/Mono.Android.dll` + `Mono.Android.xml` (161 MB API docs),
dumped with Mono.Cecil into `probe/android/api-dump*.txt` (constructors, methods incl. return
types, properties, enum literal values, `[Obsolete]`/`[Register]` attributes).

**Compile verification (all ✅, 0 errors):**

```
# net10.0-android (real Android SDK 36 + JDK 17), library with all capture/playback/manager calls
probe/android/AudioProbe   -> dotnet build                   => Build succeeded (log: probe/android/logs/audio-probe-build.log)
# same sources against the exact ref assembly from a plain net10.0 project (second opinion)
probe/android/AudioProbe.Ref -> dotnet build                 => Build succeeded
# net10.0-android + UseMaui=true: Permissions.RequestAsync<Permissions.Microphone>() etc.
probe/android/MauiProbe    -> dotnet build -t:Compile        => Build succeeded (log: probe/android/logs/maui-probe-build.log)
# real Android app (aapt2/d8/sign) with the exact AndroidManifest.xml snippet
probe/android/ManifestProbe -> dotnet build                  => Build succeeded; merged manifest kept
   <uses-permission android:name="android.permission.RECORD_AUDIO"/>,
   ...MODIFY_AUDIO_SETTINGS, INTERNET, ACCESS_NETWORK_STATE and android:usesCleartextTraffic="true"
```

Commands used (SDK/JDK paths in this workspace):

```bash
cd probe/android/AudioProbe && \
  ../../../tools/dotnet.sh build \
    -p:AndroidSdkDirectory=/home/saimon2k/VoiceBy2k/android-sdk \
    -p:JavaSdkDirectory=/home/saimon2k/VoiceBy2k/jdk
```

Build warnings seen are informative, not errors:
`CA1422 AudioManager.SpeakerphoneOn obsoleted on Android 34`,
`CA1422 AudioTrack Stream ctor obsoleted on Android 26`,
`CA1416` for API 23+ Builder APIs when `SupportedOSPlatformVersion < 23`
(the probe uses 33.0), and nullable warnings because the binding's builder methods are
annotated non-null in a way Roslyn still flags under `Nullable=enable`.

**Runtime semantics (not compiled, 🔎):** AOSP `AudioRecord.java`/`AudioTrack.java`/
`AudioFormat.java`/`AudioManager.java` (main branch, fetched to
`probe/android/.scratch/*.java`) — read/write return codes and blocking behaviour,
`getChannelMaskFromLegacyConfig()` capture-mask validation (§2.3), `audioBuffSizeCheck()`
multiple-of-frame-size requirement, `SpeakerphoneOn` deprecation. No device/emulator here, so
8 kHz hardware support, latency and echo behaviour remain to be tested on hardware.

---

## 11. Quick reference: enums and their numeric values (✅ from metadata)

```
Encoding:        Invalid=0 Default=1 Pcm16bit=2 Pcm8bit=3 PcmFloat=4 ...
ChannelIn:       None=0 Default=1 Left=4 Right=8 Front=16 Mono=16 Stereo=12 VoiceUplink=16384 VoiceDnlink=32768
ChannelOut:      None=0 Default=1 Mono=4 Stereo=12 FrontLeft=4 FrontRight=8 FrontCenter=16 FivePointOne=252 ...
AudioSource:     Default=0 Mic=1 VoiceUplink=2 VoiceDownlink=3 VoiceCall=4 Camcorder=5 VoiceRecognition=6 VoiceCommunication=7 RemoteSubmix=8 Unprocessed=9 VoicePerformance=10
AudioUsageKind:  Unknown=0 Media=1 VoiceCommunication=2 VoiceCommunicationSignalling=3 Alarm=4 Notification=5 ...
AudioContentType:Unknown=0 Speech=1 Music=2 Movie=3 Sonification=4
AudioTrackMode:  Static=0 Stream=1
WriteMode:       Blocking=0 NonBlocking=1
PlayState:       Stopped=1 Paused=2 Playing=3
AudioTrackState: Uninitialized=0 Initialized=1 NoStaticData=2
RecordState:     Stopped=1 Recording=3
State:           Uninitialized=0 Initialized=1
TrackStatus:     Success=0 Error=-1 ErrorBadValue=-2 ErrorInvalidOperation=-3 ErrorDeadObject=-6
RecordStatus:    same values as TrackStatus
Mode:            Normal=0 Ringtone=1 InCall=2 InCommunication=3 CallScreening=4 CallRedirect=5 CommunicationRedirect=6 Current=-1 Invalid=-2
AudioDeviceType: Unknown=0 BuiltinEarpiece=1 BuiltinSpeaker=2 BuiltinMic=15 BluetoothSco=7 BluetoothA2dp=8 ...
GetDevicesTargets: Inputs=1 Outputs=2 All=3
```
