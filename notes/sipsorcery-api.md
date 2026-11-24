# SIPSorcery public API — verified for the VoiceBy2k MVP (net10.0 / MAUI Android)

Status: **all signatures below were dumped by reflection from the actual NuGet binaries** — not from memory
or documentation. The exact snippet at the end was **compiled and executed** against these packages.

- Verified on: 2026-11-24
- SDK: local .NET 10.0.404 at `VoiceBy2k/.dotnet` (through `./tools/dotnet.sh`)
- Probe project: `probe/sipsorcery/Probe` (reflection dumper, net10.0), full raw output:
  **`probe/sipsorcery/reflection-dump.txt`** (2 374 lines, 92 type sections, 465 exported types in SIPSorcery scanned)
- Compile/runtime verification project: `probe/sipsorcery/SnippetVerify` (net10.0)
- Upstream examples cross-check: `probe/sipsorcery/upstream-examples/` (fetched from
  `https://raw.githubusercontent.com/sipsorcery-org/sipsorcery/master/examples/...`)

Reproduce:
```
cd /home/saimon2k/VoiceBy2k
./tools/dotnet.sh run --project probe/sipsorcery/Probe/Probe.csproj          # writes reflection-dump.txt
./tools/dotnet.sh build probe/sipsorcery/SnippetVerify/SnippetVerify.csproj # snippet compile check
./tools/dotnet.sh run   --project probe/sipsorcery/SnippetVerify/SnippetVerify.csproj  # prints SNIPPET_OK
```

---

## 1. Package facts

Latest **stable** on nuget.org at verification time: `10.0.17`
(`10.0.18-pre`/`10.0.19-pre` exist but are prerelease; the 8.x line is superseded).

| Package | Resolved version | Notes |
|---|---|---|
| `SIPSorcery` | **10.0.17** | WebRTC/SIP/RTP core |
| `SIPSorceryMedia.Abstractions` | **10.0.17** | pulled in as an exact dependency; audio/video endpoint interfaces + `AudioFormat` |
| `BouncyCastle.Cryptography` | 2.7.0 | managed-only |
| `Concentus` | 2.2.2 | managed Opus |
| `DnsClient` | 1.8.0 | managed |
| `Makaretu.Dns.Multicast` | 0.27.0 | managed (mDNS) |
| `SIPSorcery.WebSocketSharp` | 0.0.1 | managed |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.11 | managed |
| `IPNetwork2` | 2.1.2 | managed (transitive) |

- **No native libraries** are required ("No wrappers and no native libraries required" — nuspec description).
  Everything is managed, so it is usable from `net10.0-android`.
- `SIPSorcery` ships `lib/`: **net10.0**, net462, net5.0, net6.0, net8.0, net9.0, netcoreapp3.1,
  netstandard2.0, netstandard2.1. **`net10.0` is a first-class TFM** (added in 10.0.1).
- `SIPSorceryMedia.Abstractions` ships `lib/`: **net10.0**, net5.0, net8.0, netcoreapp3.1,
  netstandard2.0, netstandard2.1.
- XML docs **are** shipped next to the DLLs, e.g.
  `.nuget-packages/sipsorcery/10.0.17/lib/net10.0/SIPSorcery.xml` and
  `.nuget-packages/sipsorcerymedia.abstractions/10.0.17/lib/net10.0/SIPSorceryMedia.Abstractions.xml`
  (SIPSorcery docs are ~1 MB; useful for `<summary>` hints, cf. §4).

Namespaces used for audio WebRTC:

```csharp
using SIPSorcery.Net;                // RTCPeerConnection, MediaStreamTrack, RTC*, RTPPacket
using SIPSorceryMedia.Abstractions;  // IAudioSource, IAudioSink, IAudioEndPoint, AudioFormat, AudioCodecsEnum
using SIPSorcery.Media;              // AudioEncoder, AudioExtrasSource (optional helpers)
```

---

## 2. `SIPSorceryMedia.Abstractions` — verbatim API

### 2.1 `IAudioSource` (interface)

```csharp
public interface IAudioSource
{
    event SIPSorceryMedia.Abstractions.EncodedSampleDelegate OnAudioSourceEncodedSample;
    event Action<SIPSorceryMedia.Abstractions.EncodedAudioFrame> OnAudioSourceEncodedFrameReady;
    event SIPSorceryMedia.Abstractions.SourceErrorDelegate OnAudioSourceError;
    event SIPSorceryMedia.Abstractions.RawAudioSampleDelegate OnAudioSourceRawSample;

    System.Threading.Tasks.Task StartAudio();
    System.Threading.Tasks.Task PauseAudio();
    System.Threading.Tasks.Task ResumeAudio();
    System.Threading.Tasks.Task CloseAudio();
    bool IsAudioSourcePaused();
    bool HasEncodedAudioSubscribers();
    List<SIPSorceryMedia.Abstractions.AudioFormat> GetAudioSourceFormats();
    void SetAudioSourceFormat(SIPSorceryMedia.Abstractions.AudioFormat audioFormat);
    void RestrictFormats(Func<SIPSorceryMedia.Abstractions.AudioFormat, bool> filter);
    void ExternalAudioSourceRawSample(SIPSorceryMedia.Abstractions.AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample);
}
```

Delegate types (verbatim `Invoke` signatures):

```csharp
public delegate void EncodedSampleDelegate(uint durationRtpUnits, byte[] sample);
public delegate void RawAudioSampleDelegate(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample);
public delegate void SourceErrorDelegate(string errorMessage);
```

`durationRtpUnits` is in **RTP timestamp units**, i.e. `ms * clockRate / 1000`
(20 ms @ 8 kHz → 160).

### 2.2 `IAudioSink` (interface)

```csharp
public interface IAudioSink
{
    event SIPSorceryMedia.Abstractions.SourceErrorDelegate OnAudioSinkError;

    System.Threading.Tasks.Task StartAudioSink();
    System.Threading.Tasks.Task PauseAudioSink();
    System.Threading.Tasks.Task ResumeAudioSink();
    System.Threading.Tasks.Task CloseAudioSink();
    List<SIPSorceryMedia.Abstractions.AudioFormat> GetAudioSinkFormats();
    void SetAudioSinkFormat(SIPSorceryMedia.Abstractions.AudioFormat audioFormat);
    void RestrictFormats(Func<SIPSorceryMedia.Abstractions.AudioFormat, bool> filter);

    // PRIMARY receive path in 10.0.17:
    void GotEncodedMediaFrame(SIPSorceryMedia.Abstractions.EncodedAudioFrame encodedMediaFrame);

    // OBSOLETE (kept for compatibility):
    [Obsolete("Use GotEncodedMediaFrame instead.")]
    void GotAudioRtp(System.Net.IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload);
}
```

### 2.3 `IAudioEndPoint`

```csharp
public interface IAudioEndPoint : SIPSorceryMedia.Abstractions.IAudioSink, SIPSorceryMedia.Abstractions.IAudioSource
{
    System.Threading.Tasks.Task Start();
    System.Threading.Tasks.Task Pause();
    System.Threading.Tasks.Task Resume();
    System.Threading.Tasks.Task Close();
}
```

`IAudioEndPoint` adds only the four lifecycle methods; **all formats/events/methods come from
`IAudioSink` + `IAudioSource`**. There is no `GetFormats()` on the endpoint itself — use
`GetAudioSourceFormats()` / `GetAudioSinkFormats()`.

### 2.4 `EncodedAudioFrame` (what `GotEncodedMediaFrame` takes)

```csharp
public class EncodedAudioFrame
{
    public EncodedAudioFrame(int mediaStreamIndex, AudioFormat mediaformat, uint durationMilliSeconds, byte[] encodedMedia);
    public int MediaStreamIndex { get; }
    public AudioFormat AudioFormat { get; }
    public uint DurationMilliSeconds { get; }
    public byte[] EncodedAudio { get; }
}
```

### 2.5 `AudioFormat` (**struct**)

```csharp
public struct AudioFormat
{
    public AudioFormat(SIPSorceryMedia.Abstractions.SDPWellKnownMediaFormatsEnum wellKnown);
    public AudioFormat(SIPSorceryMedia.Abstractions.AudioFormat format);
    public AudioFormat(SIPSorceryMedia.Abstractions.AudioCodecsEnum codec, int formatID, int clockRate = 8000, int channelCount = 1, string parameters = null);
    public AudioFormat(int formatID, string formatName, int clockRate = 8000, int channelCount = 1, string parameters = null);
    public AudioFormat(SIPSorceryMedia.Abstractions.AudioCodecsEnum codec, int formatID, int clockRate, int rtpClockRate, int channelCount, string parameters);
    public AudioFormat(int formatID, string formatName, int clockRate, int rtpClockRate, int channelCount, string parameters);

    public static readonly AudioFormat Empty;
    public const int DEFAULT_CHANNEL_COUNT = 1;
    public const int DEFAULT_CLOCK_RATE = 8000;
    public const int DYNAMIC_ID_MAX = 127;
    public const int DYNAMIC_ID_MIN = 96;

    public AudioCodecsEnum Codec { get; set; }
    public int FormatID { get; set; }
    public string FormatName { get; set; }
    public int ClockRate { get; set; }
    public int RtpClockRate { get; set; }
    public int ChannelCount { get; set; }
    public string Parameters { get; set; }

    public bool IsEmpty();
}
```

Typical PCMU: `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)` → FormatID **0**, ClockRate **8000**,
ChannelCount **1**, FormatName `"PCMU"`. PCMA: `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA)` → ID 8.

### 2.6 Codec / rate enums

```csharp
public enum AudioCodecsEnum          // ← replaces plan-era "AudioFormatEnum"
{
    Unknown = 0, PCMU = 1, GSM = 2, G723 = 3, DVI4 = 4, LPC = 5, PCMA = 6,
    G722 = 7, L16 = 8, QCELP = 9, CN = 10, MPA = 11, G728 = 12, G729 = 13,
    OPUS = 14, PCM_S16LE = 15
}

public enum AudioSamplingRatesEnum
{
    Rate8KHz = 8000, Rate16KHz = 16000, Rate24kHz = 24000, Rate44_1kHz = 44100, Rate48kHz = 48000
}

public enum SDPWellKnownMediaFormatsEnum   // namespace: SIPSorceryMedia.Abstractions (NOT SIPSorcery.SDP)
{
    PCMU = 0, GSM = 3, G723 = 4, DVI4 = 5, DVI4_16K = 6, LPC = 7, PCMA = 8, G722 = 9,
    L16_2 = 10, L16 = 11, QCELP = 12, CN = 13, MPA = 14, G728 = 15, DVI4_11K = 16,
    DVI4_22K = 17, G729 = 18, CELB = 24, JPEG = 26, NV = 28, H261 = 31, MPV = 32,
    MP2T = 33, H263 = 34
}
```

### 2.7 Encoder helper (PCM16 ⇄ PCMU/PCMA) — in the **SIPSorcery** package, `SIPSorcery.Media`

```csharp
public class AudioEncoder : SIPSorceryMedia.Abstractions.IAudioEncoder, System.IDisposable
{
    public AudioEncoder(bool includeLinearFormats = false, bool includeOpus = false);
    public AudioEncoder(SIPSorceryMedia.Abstractions.AudioFormat[] supportedFormats);
    public List<AudioFormat> SupportedFormats { get; }
    public byte[] EncodeAudio(short[] pcm, AudioFormat format);
    public short[] DecodeAudio(byte[] encodedSample, AudioFormat format);
    public virtual void Dispose();
    [Obsolete("No longer used. Use SIPSorcery.Media.PcmResampler.Resample instead.")]
    public short[] Resample(short[] pcm, int inRate, int outRate);
}
```

`IAudioEncoder`:
```csharp
public interface IAudioEncoder
{
    List<AudioFormat> SupportedFormats { get; }
    byte[] EncodeAudio(short[] pcm, AudioFormat format);
    short[] DecodeAudio(byte[] encodedSample, AudioFormat format);
}
```
Also available (same namespace/package, all managed): `MuLawEncoder`, `MuLawDecoder`, `ALawEncoder`,
`ALawDecoder`, `PcmResampler`, `G722Codec`, `G729Encoder/Decoder`.

`MediaEndPoints` (plain container of the four endpoints):
```csharp
public class MediaEndPoints
{
    public IAudioSource AudioSource { get; set; }
    public IAudioSink AudioSink { get; set; }
    public IVideoSource VideoSource { get; set; }
    public IVideoSink VideoSink { get; set; }
    public ITextSource TextSource { get; set; }
    public ITextSink TextSink { get; set; }
}
```

---

## 3. `SIPSorcery.Net` (SIPSorcery package) — verbatim API

### 3.1 `MediaStreamTrack` — constructors (all 8 public)

```csharp
public class MediaStreamTrack
{
    public MediaStreamTrack(SIPSorceryMedia.Abstractions.SDPWellKnownMediaFormatsEnum[] wellKnownAudioFormats);
    public MediaStreamTrack(AudioFormat format, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv);
    public MediaStreamTrack(List<AudioFormat> formats, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv);
    public MediaStreamTrack(VideoFormat format, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv);
    public MediaStreamTrack(List<VideoFormat> formats, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv);
    public MediaStreamTrack(TextFormat format, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv);
    public MediaStreamTrack(SIPSorcery.Net.SDPMediaTypesEnum kind, bool isRemote, List<SDPAudioVideoMediaFormat> capabilities, MediaStreamStatusEnum streamStatus = MediaStreamStatusEnum.SendRecv, List<SDPSsrcAttribute> ssrcAttributes = null, Dictionary<int, RTPHeaderExtension> headerExtensions = null);

    // Properties of interest
    public List<SDPAudioVideoMediaFormat> Capabilities { get; }     // setter non-public
    public MediaStreamStatusEnum DefaultStreamStatus { get; }       // setter non-public
    public MediaStreamStatusEnum StreamStatus { get; }              // setter non-public
    public SDPMediaTypesEnum Kind { get; }                          // setter non-public
    public bool IsRemote { get; set; }
    public uint Ssrc { get; set; }                                  // setter public!
    public ushort SeqNum { get; }                                   // setter non-public
    public uint Timestamp { get; }                                  // setter non-public
    public bool NoDtmfSupport { get; set; }
    public uint MaximumBandwidth { get; set; }
    public Dictionary<uint, SDPSsrcAttribute> SdpSsrc { get; set; }

    public SDPAudioVideoMediaFormat? GetFormatForPayloadID(int payloadID);
    public ushort GetNextSeqNum();
    public bool IsPayloadIDMatch(int payloadID);
    public bool IsSsrcMatch(uint ssrc);
    public bool RestrictCapabilities(SDPAudioVideoMediaFormat sdpAudioVideoMediaFormat);
    public bool RestrictCapabilities(AudioFormat audioFormat);
    public bool RestrictCapabilities(VideoFormat videoFormat);
}
```

**There are NO `SendAudio` / `SendEncodedSample` methods on `MediaStreamTrack`.** Sending happens on
`RTPSession`/`RTCPeerConnection` (below). (`MediaStream`, the runtime RTP stream class, does have
`SendRtpRaw(byte[] data, uint timestamp, int markerBit, int payloadType)`, but that is internal plumbing.)

```csharp
public enum MediaStreamStatusEnum { SendRecv = 0, SendOnly = 1, RecvOnly = 2, Inactive = 3 }
```

### 3.2 `RTCPeerConnection` — constructors & own members

```csharp
public class RTCPeerConnection : RTPSession, IRTCPeerConnection, SIPSorcery.SIP.App.IMediaSession, System.IDisposable
{
    public RTCPeerConnection();
    public RTCPeerConnection(RTCConfiguration configuration, int bindPort = 0, SIPSorcery.Sys.PortRange portRange = null, bool videoAsPrimary = false);

    // Properties (all public getters; setters mostly non-public)
    public RTCPeerConnectionState connectionState { get; }
    public RTCIceConnectionState iceConnectionState { get; }
    public RTCIceGatheringState iceGatheringState { get; }
    public RTCSignalingState signalingState { get; }
    public RTCSessionDescription localDescription { get; }
    public RTCSessionDescription remoteDescription { get; }
    public RTCSessionDescription currentLocalDescription { get; }
    public RTCSessionDescription currentRemoteDescription { get; }
    public RTCSessionDescription pendingLocalDescription { get; }
    public RTCSessionDescription pendingRemoteDescription { get; }
    public bool canTrickleIceCandidates { get; }
    public RTCDtlsFingerprint DtlsCertificateFingerprint { get; }
    public SIPSorcery.Net.RTCSctpTransport sctp { get; }
    public IReadOnlyCollection<RTCDataChannel> DataChannels { get; }
    public SIPSorcery.Net.IceRolesEnum IceRole { get; set; }
    public Func<System.Net.IPEndPoint, System.Net.IPEndPoint> RemoteEndpointTranslator { get; set; }

    // Negotiation (ALL of these exist with these exact names/casing)
    public virtual RTCSessionDescriptionInit createOffer(RTCOfferOptions options = null);
    public virtual RTCSessionDescriptionInit createAnswer(RTCAnswerOptions options = null);
    public virtual System.Threading.Tasks.Task setLocalDescription(RTCSessionDescriptionInit init);
    public virtual SIPSorcery.Net.SetDescriptionResultEnum setRemoteDescription(RTCSessionDescriptionInit init);   // SYNC, returns enum
    public virtual void addIceCandidate(RTCIceCandidateInit candidateInit);
    public virtual void addLocalIceCandidate(RTCIceCandidate candidate);
    public void SetRemoteCredentials(string remoteIceUser, string remoteIcePassword);
    public virtual RTCConfiguration getConfiguration();
    public virtual void setConfiguration(RTCConfiguration configuration = null);
    public virtual void restartIce();

    // DTLS / lifecycle
    public virtual void Close(string reason);
    public virtual void close();
    public virtual void Dispose();
    public SIPSorcery.Net.RtpIceChannel GetRtpChannel();

    // Legacy SDP-object API (still present)
    public virtual SDP CreateOffer(System.Net.IPAddress connectionAddress);
    public virtual SDP CreateAnswer(System.Net.IPAddress connectionAddress);
    public virtual SIPSorcery.Net.SetDescriptionResultEnum SetRemoteDescription(SIPSorcery.SIP.App.SdpType sdpType, SIPSorcery.Net.SDP sessionDescription);
    public Task<RTCDataChannel> createDataChannel(string label, RTCDataChannelInit init = null);

    // Events declared ON the peer connection (lowercase = WebRTC-style names)
    public event Action<RTCIceCandidate> onicecandidate;
    public event Action<RTCIceCandidate, string> onicecandidateerror;
    public event Action<RTCPeerConnectionState> onconnectionstatechange;
    public event Action<RTCIceConnectionState> oniceconnectionstatechange;
    public event Action<RTCIceGatheringState> onicegatheringstatechange;
    public event Action onnegotiationneeded;
    public event Action onsignalingstatechange;
    public event Action<RTCDataChannel> ondatachannel;
}
```

`RTCOfferOptions` / `RTCAnswerOptions` (plain classes, public fields):
```csharp
public class RTCOfferOptions { public bool X_ExcludeIceCandidates; public bool X_WaitForIceGatheringToComplete; }
public class RTCAnswerOptions { public bool X_ExcludeIceCandidates; public bool X_WaitForIceGatheringToComplete; }
```

### 3.3 IMPORTANT: audio send/receive members are **inherited from `RTPSession`**, not declared on `RTCPeerConnection`

This is the #1 thing the plan got structurally wrong/ambiguous: `SendAudio`, `OnAudioFormatsNegotiated`,
`OnRtpPacketReceived` etc. are declared on the base class `SIPSorcery.Net.RTPSession`. Because
`RTCPeerConnection : RTPSession`, they are all usable **on the `pc` instance** with the same syntax.

```csharp
public class RTPSession : SIPSorcery.SIP.App.IMediaSession, System.IDisposable
{
    public RTPSession(RtpSessionConfig config);
    public RTPSession(bool isMediaMultiplexed, bool isRtcpMultiplexed, bool isSecure, System.Net.IPAddress bindAddress = null, int bindPort = 0, SIPSorcery.Sys.PortRange portRange = null);

    // ---- sending ----
    public void SendAudio(uint durationRtpUnits, byte[] sample);                       // ← the audio send method
    public void SendVideo(uint durationRtpUnits, byte[] sample);
    public void SendText(byte[] sample);
    public virtual System.Threading.Tasks.Task SendDtmf(byte key, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task SendDtmfEvent(RTPEvent rtpEvent, System.Threading.CancellationToken cancellationToken, int clockRate = 8000, int samplePeriod = 50);
    public void SendRtpRaw(SDPMediaTypesEnum mediaType, byte[] payload, uint timestamp, int markerBit, int payloadTypeID);
    public void SendRtpRaw(SDPMediaTypesEnum mediaType, byte[] payload, uint timestamp, int markerBit, int payloadTypeID, ushort seqNum);
    public void SendRtcpFeedback(SDPMediaTypesEnum mediaType, RTCPFeedback feedback);
    public void SendRtcpRaw(SDPMediaTypesEnum mediaType, byte[] payload);
    public void SendRtcpReport(SDPMediaTypesEnum mediaType, RTCPCompoundPacket report);
    public void SendRtcpTWCCFeedback(SDPMediaTypesEnum mediaType, RTCPTWCCFeedback feedback);

    // ---- tracks / negotiation ----
    public virtual void addTrack(MediaStreamTrack track);
    public virtual bool removeTrack(MediaStreamTrack track);
    public virtual System.Threading.Tasks.Task Start();
    public virtual void SetMediaStreamStatus(SDPMediaTypesEnum kind, MediaStreamStatusEnum status);
    public virtual void SetDestination(SDPMediaTypesEnum mediaType, System.Net.IPEndPoint rtpEndPoint, System.Net.IPEndPoint rtcpEndPoint);

    // ---- audio stream accessors ----
    public bool HasAudio { get; }
    public bool IsAudioStarted { get; }
    public AudioStream AudioStream { get; }
    public List<AudioStream> AudioStreamList { get; }
    public MediaStreamTrack AudioLocalTrack { get; }
    public MediaStreamTrack AudioRemoteTrack { get; }
    public System.Net.IPEndPoint AudioDestinationEndPoint { get; }
    public System.Net.IPEndPoint AudioControlDestinationEndPoint { get; }
    public RTCPSession AudioRtcpSession { get; }
    public bool AcceptRtpFromAny { get; set; }

    // ---- audio events (declared on RTPSession; inherited by RTCPeerConnection) ----
    public event Action<List<AudioFormat>> OnAudioFormatsNegotiated;                              // primary stream
    public event Action<int, List<AudioFormat>> OnAudioFormatsNegotiatedByIndex;
    public event Action<EncodedAudioFrame> OnAudioFrameReceived;                                  // aggregated encoded frames (recommended)
    public event Action<System.Net.IPEndPoint, SDPMediaTypesEnum, RTPPacket> OnRtpPacketReceived; // low-level, primary stream
    public event Action<int, System.Net.IPEndPoint, SDPMediaTypesEnum, RTPPacket> OnRtpPacketReceivedByIndex;
    public event Action<System.Net.IPEndPoint, SDPMediaTypesEnum, System.String, System.Object> OnRtpHeaderReceived;
    public event Action<System.Net.IPEndPoint, RTPEvent, RTPHeader> OnRtpEvent;                   // DTMF
    public event Action<System.Net.IPEndPoint, SDPMediaTypesEnum, RTCPCompoundPacket> OnReceiveReport;
    public event Action<SDPMediaTypesEnum, RTCPCompoundPacket> OnSendReport;
    public event Action<SDPMediaTypesEnum> OnTimeout;                                             // arg is the media type that timed out
    public event Action<int, SDPMediaTypesEnum> OnTimeoutByIndex;
    public event Action<SDP> OnRemoteDescriptionChanged;
    public event Action<string> OnRtcpBye;
    public event Action<string> OnRtpClosed;
    public event Action OnStarted;
    public event Action OnClosed;
    public event Action<List<VideoFormat>> OnVideoFormatsNegotiated;
    public event Action<List<TextFormat>> OnTextFormatsNegotiated;
}
```

> The reflection dump is authoritative if any line above is ever in doubt:
> `grep -n "TYPE: SIPSorcery.Net.RTPSession" -A 120 probe/sipsorcery/reflection-dump.txt`.

### 3.4 `RTCConfiguration`, `RTCIceServer`

```csharp
public class RTCConfiguration
{
    public RTCConfiguration();
    public List<RTCIceServer> iceServers;                 // ← property name is "iceServers" (list of RTCIceServer)
    public RTCIceTransportPolicy iceTransportPolicy;
    public RTCBundlePolicy bundlePolicy;
    public RTCRtcpMuxPolicy rtcpMuxPolicy;
    public int iceCandidatePoolSize;
    public List<RTCCertificate2> certificates2;
    // X_* escape hatches:
    public System.Net.IPAddress X_BindAddress;
    public int X_GatherTimeoutMs;
    public bool X_ICEIncludeAllInterfaceAddresses;
    public bool X_DisableExtendedMasterSecretKey;
    public bool X_UseRsaForDtlsCertificate;
    public bool X_UseRtpFeedbackProfile;
}

public class RTCIceServer
{
    public RTCIceServer();
    public string urls;                                   // e.g. "stun:host:3478" / "turn:host:3478?transport=udp"
    public string username;
    public string credential;
    public RTCIceCredentialType credentialType;
    public static RTCIceServer Parse(string iceServer);
}

public enum RTCIceTransportPolicy { all = 0, relay = 1 }
public enum RTCBundlePolicy { balanced = 0, max_compat = 1, max_bundle = 2 }
public enum RTCRtcpMuxPolicy { require = 0 }
public enum RTCIceCredentialType { password = 0 }
```

### 3.5 SDP / candidate DTOs

```csharp
public class RTCSessionDescriptionInit
{
    public RTCSessionDescriptionInit();
    public RTCSdpType type { get; set; }
    public string sdp { get; set; }
    public string toJSON();
    public static bool TryParse(string json, out RTCSessionDescriptionInit init);
}

public class RTCSessionDescription
{
    public RTCSessionDescription();
    public RTCSdpType type;      // public field
    public SDP sdp;              // public field (SDP object, not string!) — use .ToString() for wire format
}

public enum RTCSdpType { answer = 0, offer = 1, pranswer = 2, rollback = 3 }

public class RTCIceCandidateInit
{
    public RTCIceCandidateInit();
    public string candidate { get; set; }
    public string sdpMid { get; set; }
    public ushort sdpMLineIndex { get; set; }
    public string usernameFragment { get; set; }
    public string toJSON();
    public static bool TryParse(string json, out RTCIceCandidateInit init);
}

public class RTCIceCandidate : IRTCIceCandidate
{
    public RTCIceCandidate(RTCIceCandidateInit init);
    public RTCIceCandidate(RTCIceProtocol cProtocol, System.Net.IPAddress cAddress, ushort cPort, RTCIceCandidateType cType);

    public string candidate { get; }
    public string foundation { get; set; }
    public RTCIceComponent component { get; set; }
    public RTCIceProtocol protocol { get; set; }
    public uint priority { get; set; }
    public string address { get; set; }
    public ushort port { get; set; }
    public RTCIceCandidateType type { get; set; }
    public RTCIceTcpCandidateType tcpType { get; set; }
    public string relatedAddress { get; set; }
    public ushort relatedPort { get; set; }
    public string sdpMid { get; set; }
    public ushort sdpMLineIndex { get; set; }
    public string usernameFragment { get; set; }

    public string toJSON();          // NOTE: lowercase 'toJSON', not ToJson
    public override string ToString();
    public string ToShortString();
    public static RTCIceCandidate Parse(string candidateLine);
    public bool IsEquivalent(IRTCIceCandidate other);
    public bool IsEquivalentEndPoint(RTCIceProtocol epPotocol, System.Net.IPEndPoint ep);
    public void SetDestinationEndPoint(System.Net.IPEndPoint destinationEP);
    public void SetAddressProperties(RTCIceProtocol cProtocol, System.Net.IPAddress cAddress, ushort cPort, RTCIceCandidateType cType, System.Net.IPAddress cRelatedAddress, ushort cRelatedPort);
}

public enum RTCIceComponent { rtp = 1, rtcp = 2 }
public enum RTCIceProtocol { udp = 0, tcp = 1 }
public enum RTCIceCandidateType { host = 0, prflx = 1, srflx = 2, relay = 3 }
public enum RTCIceTcpCandidateType { active = 0, passive = 1, so = 2 }
```

### 3.6 State enums

```csharp
public enum RTCPeerConnectionState { closed = 0, failed = 1, disconnected = 2, new = 3, connecting = 4, connected = 5 }
public enum RTCIceConnectionState  { closed = 0, failed = 1, disconnected = 2, new = 3, checking = 4, connected = 5 }
public enum RTCIceGatheringState   { new = 0, gathering = 1, complete = 2 }
public enum RTCSignalingState      { stable = 0, have_local_offer = 1, have_remote_offer = 2, have_local_pranswer = 3, have_remote_pranswer = 4, closed = 5 }
public enum SDPMediaTypesEnum      { invalid = 0, audio = 1, video = 2, application = 3, data = 4, control = 5, image = 6, message = 7, text = 8 }
public enum IceRolesEnum           { actpass = 0, passive = 1, active = 2 }

public enum SetDescriptionResultEnum
{
    OK = 0, AudioIncompatible = 1, VideoIncompatible = 2, TextIncompatible = 3,
    NoLocalMedia = 4, NoRemoteMedia = 5, NoMatchingMediaType = 6, Error = 7,
    DtlsFingerprintMissing = 8, DtlsFingerprintInvalid = 9, DtlsFingerprintDigestNotSupported = 10,
    DataChannelTransportNotSupported = 11, WrongSdpTypeOfferAfterOffer = 12,
    CryptoNegotiationFailed = 13, DtlsFingerprintChanged = 14, DtlsFingerprintConflict = 15
}
```

### 3.7 `RTPPacket` / `RTPHeader` (receive path)

`RTPPacket` **is not** an `RTPHeader` subclass; it **has a public field** `Header`:

```csharp
public class RTPPacket
{
    public RTPPacket();
    public RTPPacket(int payloadSize);
    public RTPPacket(byte[] packet);
    public RTPPacket(ArraySegment<byte> packet, int srtpProtectionLength);

    public RTPHeader Header;               // public FIELD (not a property) — e.g. rtpPkt.Header.SyncSource
    public byte[] Payload { get; set; }    // encoded media payload only (RTP header stripped)

    public byte[] GetBytes();
    public byte GetPayloadByteAt(int index);
    public byte[] GetPayloadBytes();
    public uint GetPayloadLength();
    public ArraySegment<byte> GetPayloadSegment(int offset, int length);
}

public class RTPHeader
{
    public RTPHeader();
    public RTPHeader(byte[] packet);

    public int Version;
    public int PaddingFlag;
    public byte PaddingCount;
    public int HeaderExtensionFlag;
    public int CSRCCount;
    public int[] CSRCList;
    public int MarkerBit;              // 0/1 — compare to 1 to get bool
    public int PayloadType;            // RTP payload type id
    public ushort SequenceNumber;
    public uint Timestamp;
    public uint SyncSource;            // SSRC
    public ushort ExtensionProfile;
    public ushort ExtensionLength;
    public byte[] ExtensionPayload;
    public int PayloadSize;
    public System.DateTime ReceivedTime;
    public int Length { get; }
    public byte[] GetBytes();
    public uint GetTimestampDelta(uint previousTs);
    public List<RTPHeaderExtensionData> GetHeaderExtensions();
}
```

### 3.8 `SDPAudioVideoMediaFormat` (capability items in `MediaStreamTrack.Capabilities`)

```csharp
public struct SDPAudioVideoMediaFormat
{
    public SDPAudioVideoMediaFormat(SDPWellKnownMediaFormatsEnum knownFormat);
    public SDPAudioVideoMediaFormat(AudioFormat audioFormat);
    public SDPAudioVideoMediaFormat(VideoFormat videoFormat);
    public SDPAudioVideoMediaFormat(TextFormat textFormat);
    public SDPAudioVideoMediaFormat(SDPMediaTypesEnum kind, int id, string rtpmap, string fmtp = null);
    public SDPAudioVideoMediaFormat(SDPMediaTypesEnum kind, int id, string name, int clockRate, int channels = 1, string fmtp = null);
    public int ID { get; }
    public string Rtpmap { get; }
    public string Fmtp { get; }
    public SDPMediaTypesEnum Kind { get; }
    public AudioFormat ToAudioFormat();
    public string Name();
    public int ClockRate();
    public int Channels();
    public bool CheckCompatible();
    public bool IsEmpty();
}
```

---

## 4. How audio actually flows in 10.0.17

### 4.1 Outgoing (encoded): source event → `pc.SendAudio`

The canonical wiring (from the official `examples/WebRTCExamples/WebRTCSendAudio/Program.cs`,
fetched into `probe/sipsorcery/upstream-examples/`):

```csharp
AudioExtrasSource audioSource = new AudioExtrasSource(new AudioEncoder(includeOpus: false),
    new AudioSourceOptions { AudioSource = AudioSourcesEnum.SineWave });
audioSource.OnAudioSourceEncodedSample += pc.SendAudio;              // delegate match is exact

MediaStreamTrack audioTrack = new MediaStreamTrack(audioSource.GetAudioSourceFormats(), MediaStreamStatusEnum.SendOnly);
pc.addTrack(audioTrack);

pc.OnAudioFormatsNegotiated += (audioFormats) => audioSource.SetAudioSourceFormat(audioFormats.First());
pc.onconnectionstatechange += async (state) => { if (state == RTCPeerConnectionState.connected) await audioSource.StartAudio(); };
```

So for our own `IAudioSource`/`IAudioEndPoint` implementation: raise
`OnAudioSourceEncodedSample(durationRtpUnits, encodedSample)` with one 20 ms PCMU frame
(160 bytes @ 8 kHz) and the peer connection sends it. Or call `pc.SendAudio(160, encodedPcmu)` directly
per frame after negotiation. `durationRtpUnits` = `ms * clockRate / 1000` (20 ms @ 8 kHz = 160).

### 4.2 Incoming: `pc.OnRtpPacketReceived` (low level) or `pc.OnAudioFrameReceived` (recommended)

Low-level (official `WebRTCReceiveAudio` example):
```csharp
peerConnection.OnRtpPacketReceived += (IPEndPoint rep, SDPMediaTypesEnum media, RTPPacket rtpPkt) =>
{
    if (media == SDPMediaTypesEnum.audio)
    {
        // rtpPkt.Header.SequenceNumber / .Timestamp / .SyncSource / .PayloadType / .MarkerBit
        // rtpPkt.Payload = encoded audio bytes (e.g. PCMU payload)
        audioSink.GotEncodedMediaFrame(new EncodedAudioFrame(0, negotiatedFormat, 20, rtpPkt.Payload));
        // (obsolete alternative: audioSink.GotAudioRtp(rep, rtpPkt.Header.SyncSource, ...))
    }
};
```
High-level, aggregated, inserted in 8.0.x for exactly this purpose: `pc.OnAudioFrameReceived +=
(EncodedAudioFrame frame) => sink.GotEncodedMediaFrame(frame);` — the frame already carries
`MediaStreamIndex`, `AudioFormat`, `DurationMilliSeconds`, `EncodedAudio`.

Playback: decode with `new SIPSorcery.Media.AudioEncoder().DecodeAudio(frame.EncodedAudio, frame.AudioFormat)`
→ `short[]` PCM16 for Android `AudioTrack`, or use `MuLawDecoder`/`ALawDecoder` directly.

### 4.3 Negotiated formats

`pc.OnAudioFormatsNegotiated` is `Action<List<AudioFormat>>` (primary stream). It fires when the remote SDP
is set and common formats are determined. Use it to `SetAudioSourceFormat` / `SetAudioSinkFormat`.
Also available: `OnAudioFormatsNegotiatedByIndex` (`Action<int, List<AudioFormat>>`) for multi-stream.
XML doc (from SIPSorcery.xml): "Gets fired when the remote SDP is received and the set of common audio
formats is set. (on the primary one)".

### 4.4 `IAudioEndPoint` on Android

No Android audio endpoint ships in the packages. **`SIPSorceryMedia.Android` does not exist on NuGet and
no type named `AndroidAudioEndPoint` exists in either assembly** (verified: exported-type search for
"Android" → NONE). The MVP must implement `IAudioEndPoint` itself over `AudioRecord` (mic) and
`AudioTrack` (speaker):

- `GetAudioSourceFormats()` → list containing e.g. `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)`;
- raise `OnAudioSourceEncodedSample(160, pcmuBytes)` every 20 ms (encode raw PCM16 from `AudioRecord`
  via `AudioEncoder.EncodeAudio(pcm, format)`);
- implement `GotEncodedMediaFrame(EncodedAudioFrame)` to push decoded PCM to `AudioTrack`;
- honour `StartAudio/PauseAudio/ResumeAudio/CloseAudio/HasEncodedAudioSubscribers`.

This is the same shape as `WindowsAudioEndPoint`/`AudioExtrasSource` in the examples. Tip:
`AudioExtrasSource` (SIPSorcery package) is a ready-made `IAudioSource` that can validate the
`SendAudio` path before Android audio exists, and `GetAudioSourceFormats()`/`OnAudioSourceEncodedSample`
are directly reusable patterns.

---

## 5. Plan-era assumption audit (the requested list)

| Plan assumption | Verdict | Reality in 10.0.17 / correct alternative |
|---|---|---|
| `AndroidAudioEndPoint.OnAudioSourceEncodedSample` — event name on `IAudioSource` | **Event name TRUE, type FALSE** | `OnAudioSourceEncodedSample` **is** a real `IAudioSource` event of type `EncodedSampleDelegate(uint durationRtpUnits, byte[] sample)`. But `AndroidAudioEndPoint` does not exist in the packages (no `SIPSorceryMedia.Android` NuGet; type-name search "Android" → NONE). You must write your own `IAudioEndPoint`. Also newer event `OnAudioSourceEncodedFrameReady` (`Action<EncodedAudioFrame>`) exists. |
| `RTCPeerConnection.SendAudio(...)` | **TRUE (inherited)** | Declared on base `RTPSession`, not `RTCPeerConnection`: `public void SendAudio(uint durationRtpUnits, byte[] sample);`. Available on `pc` unchanged. `durationRtpUnits` = RTP ts units (20 ms @ 8 kHz = 160). |
| `RTCPeerConnection.OnAudioFormatsNegotiated` | **TRUE (inherited)** | `RTPSession.OnAudioFormatsNegotiated` is `event Action<List<AudioFormat>>`. Usable as `pc.OnAudioFormatsNegotiated += formats => ...`. |
| `RTCPeerConnection.OnRtpPacketReceived` | **TRUE (inherited)** | `event Action<IPEndPoint, SDPMediaTypesEnum, RTPPacket>` on `RTPSession`. Payload at `rtpPkt.Payload`; header fields at `rtpPkt.Header` (a public **field**): `SequenceNumber`, `Timestamp`, `SyncSource` (SSRC), `PayloadType`, `MarkerBit`. |
| `RTCPeerConnection.onicecandidate` | **TRUE** | `event Action<RTCIceCandidate> onicecandidate` (lowercase). The candidate JSON is `candidate.toJSON()` (lowercase `toJSON`, not `ToJson`); `candidate.candidate` is the SDP candidate string. |
| `pc.createOffer()` | **TRUE** | `RTCSessionDescriptionInit createOffer(RTCOfferOptions options = null)`. (Sync, returns init object with `.sdp` string and `.type`.) |
| `pc.setLocalDescription()` | **TRUE** | `Task setLocalDescription(RTCSessionDescriptionInit init)` — await it. |
| `pc.createAnswer()` | **TRUE** | `RTCSessionDescriptionInit createAnswer(RTCAnswerOptions options = null)`. |
| `pc.addIceCandidate()` | **TRUE** | `void addIceCandidate(RTCIceCandidateInit candidateInit)` — build `new RTCIceCandidateInit { candidate = remoteCandidateJson, sdpMid = "0", sdpMLineIndex = 0 }`. |
| `pc.setRemoteDescription()` (implied) | **TRUE, but sync/typed** | `SetDescriptionResultEnum setRemoteDescription(RTCSessionDescriptionInit init)` — **not** a Task; check the returned enum (`OK == 0`). |
| `AudioFormatEnum.PCMU / .PCMA` | **FALSE** | No `AudioFormatEnum` type. Use `SIPSorceryMedia.Abstractions.AudioCodecsEnum` (`PCMU = 1`, `PCMA = 6`, `OPUS = 14`, `PCM_S16LE = 15`) or `SDPWellKnownMediaFormatsEnum` (`PCMU = 0`, `PCMA = 8`). Recommendation: `new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)` or `new AudioFormat(AudioCodecsEnum.PCMU, 0)`. |
| `Encoding.Pcm16bit` (an `Encoding` type) | **FALSE** | No `Encoding` type (search "Encoding" → NONE). `AudioFormat` describes codec via `AudioCodecsEnum`; raw PCM16 is `AudioCodecsEnum.PCM_S16LE`, but on the wire the endpoint sends **encoded** samples. PCM16→PCMU/PCMA conversion is `new SIPSorcery.Media.AudioEncoder().EncodeAudio(short[] pcm, AudioFormat format)`, decode via `DecodeAudio`. Raw capture uses `RawAudioSampleDelegate(AudioSamplingRatesEnum, uint, short[])`. |
| `ChannelIn` / `ChannelOut` | **FALSE** | No such types (`ChannelOut` NONE; only `RTCDataChannelInit` matched substring "ChannelIn"). Channel count is `AudioFormat.ChannelCount` (int, 1 = mono). |
| `AudioSinkErrorDelegate` / `RawSampleDelegate` | **FALSE names** | Actual delegate names: `SourceErrorDelegate(string errorMessage)` (used by BOTH `IAudioSource.OnAudioSourceError` and `IAudioSink.OnAudioSinkError`) and `RawAudioSampleDelegate(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample)`. |
| `MediaEndPointStatus`, `MediaStreamType`, `RTCPeerConnectionIceErrorEvent` | **FALSE** | None exist (search → NONE). Use `RTCPeerConnectionState` / `RTCIceConnectionState` and the `Action<RTCIceCandidate, string> onicecandidateerror` event for ICE errors. |
| `MediaStreamTrack.SendAudio(...)` (if assumed) | **FALSE** | `MediaStreamTrack` has no send methods; sending is `pc.SendAudio(uint, byte[])` (or `pc.SendRtpRaw(...)` for full control). |
| `SDPWellKnownMediaFormatsEnum` namespace | **Differs** | It lives in `SIPSorceryMedia.Abstractions`, **not** `SIPSorcery.SDP`/`SIPSorcery.Net`. |
| `RTCIceCandidate.ToJson()` | **Casing differs** | Method is `toJSON()` (lowercase t), plus `ToString()`. |

---

## 6. Compile-verified wiring snippet (net10.0, `PackageReference SIPSorcery 10.0.17`)

This exact file is `probe/sipsorcery/SnippetVerify/Snippet.cs`. It **compiled with 0 warnings/0 errors**
and was **executed successfully** (`SNIPPET_OK`; it created a pc, added the PCMU track, wired all events,
encoded and sent one sample, and a host ICE candidate was emitted).

```csharp
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using SIPSorcery.Media;                // AudioEncoder (PCM16 <-> PCMU/PCMA)
using SIPSorcery.Net;                  // RTCPeerConnection, MediaStreamTrack, RTC*
using SIPSorceryMedia.Abstractions;    // AudioFormat, AudioCodecsEnum, IAudioSource/IAudioSink

public static class PeerAudioSnippet
{
    /// <summary>Builds a peer connection that advertises PCMU for a 20 ms audio call.</summary>
    public static async Task<RTCPeerConnection> CreateWiredPeerConnectionAsync()
    {
        // 1) Peer connection with a STUN server.
        var config = new RTCConfiguration
        {
            iceServers = new List<RTCIceServer>
            {
                new RTCIceServer { urls = "stun:stun.cloudflare.com:3478" }
            }
        };
        var pc = new RTCPeerConnection(config);

        // 2) Local audio track from a List<AudioFormat>: PCMU, RTP payload type 0, 8 kHz, mono.
        var formats = new List<AudioFormat>
        {
            new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)   // FormatID=0, ClockRate=8000, ChannelCount=1
        };
        var track = new MediaStreamTrack(formats, MediaStreamStatusEnum.SendRecv);
        pc.addTrack(track);                                      // inherited from RTPSession

        // 3) Subscribe to the events needed for a 1:1 audio call.
        pc.OnAudioFormatsNegotiated += (List<AudioFormat> negotiated) =>
            Console.WriteLine($"negotiated: {negotiated[0].Codec} id={negotiated[0].FormatID}");

        pc.OnRtpPacketReceived += (IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTPPacket rtpPacket) =>
        {
            if (mediaType != SDPMediaTypesEnum.audio) return;
            // rtpPacket.Payload is the encoded audio payload; rtpPacket.Header holds seq/ts/ssrc/pt.
            Console.WriteLine($"rx {rtpPacket.Payload.Length} B seq={rtpPacket.Header.SequenceNumber} ts={rtpPacket.Header.Timestamp}");
        };

        pc.onicecandidate += (RTCIceCandidate candidate) => Console.WriteLine("local candidate: " + candidate.candidate);
        pc.onconnectionstatechange += (RTCPeerConnectionState state) => Console.WriteLine("pc state: " + state);

        // 4) Encoding path: 20 ms of 8 kHz mono PCM16 == 160 samples -> one 160-byte PCMU payload.
        using var encoder = new AudioEncoder();                 // SIPSorcery.Media.AudioEncoder : IAudioEncoder
        short[] pcm16 = new short[160];
        byte[] encoded = encoder.EncodeAudio(pcm16, formats[0]);

        // 5) Send one encoded sample: duration is RTP timestamp units (160 units == 20 ms @ 8 kHz).
        pc.SendAudio((uint)160, encoded);                       // inherited from RTPSession

        // 6) Optional: start an offer (same calls exist for the answerer: createAnswer/setLocalDescription).
        RTCSessionDescriptionInit offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);
        // Answerer side, once the offer has arrived:
        // pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offerSdp });
        // RTCSessionDescriptionInit answer = pc.createAnswer(null);
        // await pc.setLocalDescription(answer);
        // pc.addIceCandidate(new RTCIceCandidateInit { candidate = candidateJson, sdpMid = "0", sdpMLineIndex = 0 });

        return pc;
    }
}
```

> Note: calling `SendAudio` before negotiation completes is a no-op (it logs a warning); in the real call
> flow you start sending after `RTCPeerConnectionState.connected` and after
> `OnAudioFormatsNegotiated` has set the source format. The call above is compile/runtime-verified
> on purpose (safe pre-negotiation behaviour included).

---

## 7. Practical gotchas for the MAUI Android MVP

1. **All of §5's "FALSE" names will break compilation** — use the corrected names from the tables.
2. `SIPSorcery` + `SIPSorceryMedia.Abstractions` are **managed-only**; they work on `net10.0-android`
   without `AndroidAudioEndPoint` existing anywhere. Write your own `IAudioEndPoint` (§4.4).
3. `RTCPeerConnection` events use **lowercase WebRTC names** for `onicecandidate`,
   `onconnectionstatechange`, `oniceconnectionstatechange`, `onicegatheringstatechange`,
   `onnegotiationneeded`, `onsignalingstatechange`; but **PascalCase** for media events
   (`OnAudioFormatsNegotiated`, `OnRtpPacketReceived`, `OnAudioFrameReceived`, `OnSendReport`, ...).
4. `setRemoteDescription` returns a `SetDescriptionResultEnum` **synchronously** — check for `OK`
   (and specifically `DtlsFingerprintMissing/Invalid` in WebRTC).
5. `RTCPeerConnection.Close(string reason)` requires an argument; the no-arg variant is `close()`.
   Always `Dispose()` (or `using`) to release RTP sockets/UDP receivers.
6. `createOffer()`/`createAnswer()` are synchronous; `setLocalDescription()` is a `Task`.
7. ICE trickle: subscribe to `pc.onicecandidate` and forward `candidate.toJSON()` to the signalling
   channel; on the remote side call `pc.addIceCandidate(RTCIceCandidateInit)` (or
   `RTCIceCandidate.TryParse`/`Parse` if you receive the SDP candidate line directly).
8. For DTMF: `pc.SendDtmf(byte key, CancellationToken)` or `SendDtmfEvent(RTPEvent, ...)`; incoming DTMF is
   `pc.OnRtpEvent` / `OnRtpEventByIndex`.
9. Logging: `SIPSorcery.LogFactory.Set(ILoggerFactory)`; without it you get no diagnostics.
10. Re-verify after any package bump: re-run the probe (`reflection-dump.txt` diff) — the API has churned
    between 8.x and 10.x (e.g. `GotAudioRtp` became obsolete in favour of
    `GotEncodedMediaFrame`/`OnAudioFrameReceived`).

---

## 8. Artifact index

| Path | Purpose |
|---|---|
| `notes/sipsorcery-api.md` | this document (verified signatures + audit + snippet) |
| `probe/sipsorcery/reflection-dump.txt` | raw 2 374-line reflection dump of all types in §2–§3 (regenerate any time) |
| `probe/sipsorcery/Probe/` | reflection dumper project (`Program.cs`), regenerates the dump |
| `probe/sipsorcery/SnippetVerify/` | compile+runtime verification of the §6 snippet (`SNIPPET_OK`) |
| `probe/sipsorcery/upstream-examples/` | official SIPSorcery WebRTCSendAudio / WebRTCReceiveAudio / WebRTCGetStarted examples used for cross-check |
