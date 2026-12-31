# Callum — Voice Chat SDK for Unity

Callum is the CloudFort voice SDK vendored in this project. A game drops a
`CallemBehaviour` in a scene (or drives `VoiceClient` directly), joins a named
room on the Callum voice server (`callem.cloudfort.ir`), and the players in
that room hear each other with echo cancellation, on Editor, Android and iOS.

Voice rides **protocol v2**: Opus-encoded frames (Concentus), an authenticated
UDP data plane when the network allows it, spatial placement of remote peers, a
noise gate ahead of the encoder, and a measured round-trip time. A server that
predates v2 is still served: the client falls back to the legacy PCM framing on
the same WebSocket, and the room keeps working.

Which socket carries that audio is a switch, not a guess: `TransportMode` picks
UDP or WebSocket/TCP from one config value, the `CallumClient` constructor, or the
Unity Inspector dropdown — see [Choosing UDP or WebSocket](#choosing-udp-or-websocket).

> **Persian:** راهنمای فارسی در `README.fa.md` همین پوشه است.

## Contents

- [Layout](#layout)
- [Quick start](#quick-start)
- [Configuration](#configuration)
- [Choosing UDP or WebSocket](#choosing-udp-or-websocket)
- [Protocol v2 surface](#protocol-v2-surface)
- [How audio flows](#how-audio-flows)
- [Mobile audio architecture](#mobile-audio-architecture)
- [Latency and jitter policy](#latency-and-jitter-policy)
- [Permissions and build setup](#permissions-and-build-setup)
- [Using it from game code (KasoSher example)](#using-it-from-game-code)
- [Troubleshooting](#troubleshooting)
- [Recent changes](#recent-changes)

## Layout

```
Assets/Callum/
├── Callum.Voice/                 # the current voice SDK (namespace Callum.Voice)
│   ├── VoiceClient.cs            # WebSocket client: rooms, peers, send queue
│   ├── VoiceChannelV2.cs         # v2 data plane: gate → Opus → UDP/WebSocket, spatial, RTT
│   ├── VoiceConfig.cs            # server, key, sample rate, AEC/NS/AGC + v2 knobs
│   ├── TransportMode.cs          # the UDP ⇄ WebSocket/TCP switch (Auto / WebSocket / Udp)
│   ├── VoiceClientState.cs       # Disconnected → … → InRoom enum
│   ├── IAudioEngine.cs           # engine contract the client talks to (+ IPeerSpatialAudio)
│   ├── UnityAudioEngine.cs       # default engine: peer ring buffers, mixing, resampling
│   ├── MobileVoiceBackend.cs     # native mobile audio bridge + MobileAudioPump
│   ├── Wire/CallumPacket.cs      # 0xCF framing shared with the Go relay and other SDKs
│   ├── Wire/JsonFlat.cs          # allocation-light JSON reader/writer (no System.Text.Json, Unity-safe)
│   ├── Codec/OpusAudioCodec.cs   # Concentus encoder/decoder pipeline + in-band FEC
│   ├── Audio/NoiseGate.cs        # adaptive gate + the spatial field (falloff, equal-power pan)
│   └── Transport/UdpDataChannel.cs # token-authenticated UDP plane with keepalive and RTT
├── CallemBehaviour.cs            # MonoBehaviour wrapper with UnityEvents (the easy door)
├── CallemAudioHelper.cs          # PCM helpers
├── Plugins/
│   ├── Concentus/Concentus.dll   # pure-managed Opus (see its README for version/source)
│   ├── Android/CallumVoice.androidlib/   # MobileVoiceAudio.java (compiled by Unity Gradle)
│   └── iOS/CallumVoice.mm, CallumVoiceRing.h   # VoiceProcessingIO backend
├── Editor/CallumVoiceIosBuild.cs # post-process: injects the mic permission into Info.plist
├── Cloudfort/CallumClient.cs     # the documented `using Cloudfort.Callum;` façade
├── package.json                  # UPM manifest (name `ir.cloudfort.callum-voice`)
├── Examples/CallemExample.cs     # the demo the sample scene actually uses
├── Examples~/GameController.cs, VoiceChatUI.cs
│                                 # TextMeshPro demo UI; the `~` keeps it out of
│                                 # the compiled assembly so TMP stays optional
└── Tests~/                       # connection tests, run with `dotnet test Tests~/Callum.Voice.Tests`
```

`Callum.Voice.asmdef` is auto-referenced, so game code in `Assembly-CSharp` sees the
types without setup. Unity ignores scripts of a UPM package that has no asmdef. If your
own code has an asmdef, add `Callum.Voice` to its references.

## Installation

Two published routes, both from this folder:

- **`.unitypackage`** — import into `Assets/`. This folder is the package
  content, so exporting it is the whole job.
- **UPM, "Add package from git URL"** — Unity resolves a git repo by the
  `package.json` at its **root**, so the published repo
  (`Cloudfort-Tech/unity-callum-voice`) must have *this folder as the repo
  root*: `package.json`, `Callum.Voice/`, `Cloudfort/`, `Plugins/`, `Editor/`
  at the top level. `package.json` is committed here for exactly that reason;
  it is inert inside `Assets/`.

`package.json` declares `"unity": "2021.3"`. That floor is a static reading of
the code, not a tested install («تخمین»): the wire codec uses `Span<T>` and
`System.Buffers.Binary.BinaryPrimitives`, so the project's **API Compatibility
Level must be .NET Standard 2.1** (Unity 2021.2+ default) — it will not resolve
under the old .NET Standard 2.0 profile. Everything here has actually been
compiled and run against Unity **6000.5.8f1** (the KasoSher editor version),
and the Android/iOS paths need a real device build.

**Nothing in the package references the game.** It used to: `CallemBehaviour`
read `Cloudfort.Platform.SecureStore` directly, a type that lives in KasoSher's
`Assets/Top`, and two demo scripts imported TextMeshPro. Both are gone —
`CallemBehaviour.CredentialSource` is a hook the host assigns (KasoSher wires it
in `Assets/Scripts/PlatformCredentials.cs`, before scene load), and the TMP demo
UI sits in `Examples~/`. Install the package anywhere and it compiles on its own;
the entry names it looks up are `callum.host` and `callum.api_key`.

### Platform support

Standalone (Windows/macOS/Linux), Android and iOS — under both Mono and IL2CPP:
`UnityAudioEngine` captures with `Microphone.Start` and mixes in
`OnAudioFilterRead`, and protocol v2's UDP plane works there.

**WebGL is not supported.** The browser player has no `System.Net` sockets (so
`ClientWebSocket` throws), no capture threads, and an inert `Microphone` API;
carrying voice there needs a jslib WebAudio/WebSocket bridge this package does not
ship. `CallumClient.IsSupportedPlatform` tells you before you try, the constructor
throws `PlatformNotSupportedException` with that reason, and
`CallemBehaviour.Connect()` logs one explicit error instead of failing opaquely in
the middle of a session.

## Quick start

Documented API route (the snippet on cloudfort.ir/docs/unity, no setup beyond the key):

```csharp
using Cloudfort.Callum;

var client = new CallumClient("your-api-key");
await client.JoinRoomAsync("game-lobby");
await client.EnableMicAsync();

Debug.Log($"{client.Transport} | {client.AudioCodec} | {client.LatencyMs:F1} ms");
```

`CallumClient` (in `Cloudfort/CallumClient.cs`) creates its own `[Callum]`
GameObject and `UnityAudioEngine`, defaults the server to `callem.cloudfort.ir`,
generates a peer id and speaks protocol v2 — so `Transport`, `AudioCodec` and
`Latency` are what the session actually negotiated and measured, not constants.
Construct and drive it on the Unity main thread; `Dispose()` tears the host down.

Inspector route (what the game uses):

1. Add an empty GameObject → **Add Component → Callem Client** (`CallemBehaviour`).
2. Set **Server** (`callem.cloudfort.ir`), **Api Key** (`vc_live_…` — a Callum
   account key; bound to one game), **Room Id**, and tick **Connect On Start**
   or drive it from code.
3. Wire the UnityEvents (`OnConnected`, `PeerJoined`, `PeerSpeaking`, …) in the
   Inspector or subscribe to `VoiceClient` events in code.
4. Mute controls map 1:1: `StartMicrophone()/StopMicrophone()` and
   `EnableSpeaker()/DisableSpeaker()`.

Code route (the full surface): `new VoiceClient(config, UnityAudioEngine.GetOrCreate(host))`,
subscribe to events, `await ConnectAsync()`, `JoinRoomAsync(room)`, `EnableMicAsync()`.
All lifecycle calls must run on the Unity main thread (the client asserts it).

## Configuration

`VoiceConfig` fields and defaults:

| Field | Default | Notes |
| --- | --- | --- |
| `Server` | — | host only; scheme resolved by `UseTls` |
| `ApiKey` | — | Callum account key (`vc_live_…`); also sent on the lobby handshake URL |
| `PeerId` | — | identity shown to the room |
| `UseTls` | `null` | null = WSS, except for `localhost`, `*.local` and bare IP addresses; set `false` for a plain relay behind a domain name |
| `SampleRate` | 48000 | capture, wire and playback rate |
| `AutoReconnect` / `MaxReconnectAttempts` / `ReconnectDelay` | true / 5 / 2s | |
| `EchoCancellation`, `NoiseSuppression`, `AutoGainControl` | true | AEC is mandatory on mobile; AGC is disabled natively |
| `UseProtocolV2` | true | set false to speak the legacy PCM/WebSocket framing only |
| `UseOpus` | true | compression off ⇒ Int16 PCM inside the same v2 framing |
| `OpusFrameMilliseconds` | 20 | 2.5/5/10/20/40/60; also announced to the relay so the room pins it |
| `OpusBitrate` / `OpusComplexity` | 24 000 / 10 | measured ≈28 kbps on the wire vs 768 kbps for PCM |
| `EnableOpusFec` / `ExpectedPacketLossPercent` | true / 15 | in-band redundancy so one lost datagram is recoverable |
| `EnableOpusDtx` | true | silence compresses to near nothing (the gate runs before it) |
| `EnableNoiseGate` / `NoiseGateThreshold` / `NoiseGateHangover` | true / 0.012 / 220 ms | threshold 0 keeps the adaptive noise floor |
| `EnableSpatialAudio` / `SpatialMinDistance` / `SpatialMaxDistance` | true / 1 m / 60 m | per-peer gain from positions, not Unity's 3D sound |
| `UdpHandshakeTimeoutSeconds` | 5 | after this the client stays on WebSocket without erroring |
| `TransportMode` | `Auto` | the UDP/TCP switch: `Auto` / `WebSocket` / `Udp` — see [Choosing UDP or WebSocket](#choosing-udp-or-websocket) |
| `UdpHostOverride` | `""` | pin the UDP host (e.g. `194.62.43.188`) instead of the advertised one; empty = advertised |
| `UdpPortOverride` | 0 | pin the UDP port; 0 = advertised |

## Choosing UDP or WebSocket

`TransportMode` (`Callum.Voice.TransportMode`, in `Callum.Voice/TransportMode.cs`)
is the single knob that decides which socket carries the audio. Flipping it never
changes the wire: the `0xCF` v2 framing is byte-identical on both carriers, which
is what lets a UDP peer and a WebSocket peer share a room.

| Mode | What it does | When to use it |
| --- | --- | --- |
| `Auto` | Today's behaviour. Binds UDP as soon as the relay offers a `udp_token`; if the token never arrives or the handshake does not complete, audio keeps flowing over the WebSocket data plane **silently**. | Default. You want voice to work on every network and `Transport` tells you which plane won. |
| `WebSocket` | Never opens a UDP socket, even when a token is issued: the token is remembered (renewals stay cheap) and discarded. Audio, spatial updates and `ping`/`pong` RTT all travel over the control connection in the same v2 framing. | Networks that block or meter UDP, a deployment that must traverse a proxy, or one port for everything. The cost is TCP head-of-line blocking. |
| `Udp` | The UDP plane is **required**. Audio frames are not carried over the WebSocket control connection: while UDP is not up, nothing is transmitted, `FramesRefused` counts what was withheld, and `TransportDegraded` fires once with a reason naming the mode. | When a silent fall back to TCP is worse than an obvious failure — a call that must not degrade, or a test that UDP really works. |

Three doors, same semantics:

```csharp
// (a) one config assignment
var config = new VoiceConfig { Server = "callem.cloudfort.ir", ApiKey = key, PeerId = peer,
                               TransportMode = TransportMode.Udp };

// (b) the documented façade: a constructor argument, or flipped at runtime
var client = new CallumClient("vc_live_…", transportMode: TransportMode.WebSocket);
client.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);   // next join, no teardown
```

```csharp
// (c) Unity Inspector → Callem Client → "Protocol v2" → **Transport Mode** dropdown,
//     with Udp Host Override / Udp Port Override next to it; or from a script:
callemBehaviour.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);
```

`SetTransportMode` writes the configuration, so it takes hold on the **next join**
(and on the relay's next token renewal) — by itself it never tears down a live
session; the plane already carrying audio keeps carrying it until the channel is
rebuilt. An explicit `transportMode` on the constructor overrides a `config` that
says otherwise; `Auto` leaves the config's own choice in place.

**Why the overrides exist:** in the measured deployment the control plane is served
behind a domain and reverse proxy while UDP only answers on the raw public IP
(`194.62.43.188:1111`). `UdpHostOverride` / `UdpPortOverride` pin that endpoint
whatever the relay advertises — empty/`0` means "trust the advertised value". The
pin applies whenever a bind is allowed (`Auto` and `Udp`); in `WebSocket` mode no
socket is opened at all.

**Reading a UDP-required session:** `Transport` still answers `"websocket"` while no
UDP plane is up, because that is the only socket that exists — so `Transport` alone
does not prove audio is flowing. Check `FramesRefused` (non-zero = the transport, not
the microphone) and the `TransportDegraded` reason, which names the mode and the
endpoint it could not establish.

## Protocol v2 surface

`VoiceClient` exposes what the negotiation actually settled on, so UI and
telemetry never have to guess:

| Member | Meaning |
| --- | --- |
| `Transport` | `"udp"` once the authenticated data plane is bound, else `"websocket"` |
| `AudioCodec` | `"opus"` or `"pcm16"` — the codec the room pinned |
| `Latency` | round-trip time measured on whichever plane carries audio |
| `IsUsingUdp` | same as `Transport == "udp"` |
| `MicrophoneLevel` | last captured RMS (0–1) as the noise gate saw it |
| `SetLocalPositionAsync(x, y, z, gain)` | publish where the listener is; remote peers are mixed against it |
| `MeasureLatencyAsync()` | refresh `Latency` (UDP keepalive also feeds it) |
| `SetNoiseGateEnabled(bool)` | mute-equivalent for the encoder, without touching the device |
| `TransportDegraded` | the relay refused v2 or UDP never bound — audio continues over WebSocket, unless `TransportMode.Udp` was required (then nothing is sent) |
| `FramesRefused` | audio frames withheld from the control connection because `TransportMode.Udp` had no UDP plane |
| `SetTransportMode(mode, host, port)` (on `CallumClient`) | flip UDP ⇄ WebSocket for the next join; never tears down a live session |
| `PeerMoved` | a remote peer reported a new position |

`UnityAudioEngine` implements `IPeerSpatialAudio`: it places each peer's mono
stream in the stereo image with the gains the spatial field computed. On a
native mobile voice session the engine declines (`false`) and the client applies
the same gains in software, because that output is mixed by the platform.

`CallemBehaviour` exposes the same knobs in the Inspector (protocol v2, the
**Transport Mode** dropdown — `Auto` / `WebSocket` / `Udp` — with **Udp Host
Override** and **Udp Port Override** beside it, all in the *Protocol v2* group right
under the server/key block's follow-up toggles, Opus frame size/bitrate/complexity,
FEC + expected loss, DTX, the noise gate, the spatial field and its distances, the
UDP handshake timeout, `receiveBufferMilliseconds`)
plus `peerTimeoutSeconds` (default 5 — stale peers are pruned), a credential
lookup through the static `CallemBehaviour.CredentialSource` hook so dev keys
need not be hard-coded, and **Room Id** which is joined on connect and after a
reconnect. Its readouts
(`Transport`, `AudioCodec`, `LatencyMilliseconds`, `MicrophoneLevel`,
`IsUsingUdp`, `FramesRefused`, `ActiveTransportMode`) and events
(`OnTransportDegraded`, `OnPeerMoved`) mirror the
table above, and `SetLocalPosition`, `MeasureLatency`, `SetNoiseGateEnabled`,
`SetTransportMode` need no async in game code.

## How audio flows

```
capture ──► noise gate ──► Opus 20 ms ──► UDP datagram ──► server room fan-out
                                        │ (token-authenticated)
                                        └► WebSocket binary frame, same 0xCF
                                            framing, when UDP is unavailable
                                                        │
peer ring buffer (jitter) ◄── decode ◄──────────────────┘
        │
   spatial gains + mix + resample ──► playback device
```

- **Wire format:** `[0xCF][ver 2][type][roomLen][room][peerLen][peer][payload]`,
  audio payload `[4B seq][opus|pcm]` — `Wire/CallumPacket.cs`. The identical
  framing on both carriers is what lets a UDP peer and a WebSocket peer talk.
- **Frame size:** header ≤ 515 B, payload ≤ `CallumProtocol.MaxPayloadBytes` (8192 B),
  so a frame is at most 8707 B. The cap follows the **fallback** codec, not the
  preferred one: an Opus packet never exceeds 1275 B, but a 60 ms PCM frame inside the
  same framing is 5764 B. Payloads over the cap are refused, never truncated — half a
  PCM frame plays as noise.
- **Negotiation:** the handshake URL and `hello` announce
  `proto=2&codec=&frame_ms=&spatial=`; the relay pins the room codec (first
  joiner decides) and answers with `hello_ack` plus a `udp_token`. A refusal
  raises `TransportDegraded` and the client keeps talking v1.
- **Token renewal is server-side:** the UDP token lives one hour and the relay pushes a
  fresh `udp_token` at the halfway mark, so a long call never expires and no client has to
  send `udp_token_refresh`. `VoiceChannelV2` binds UDP only while no socket is open, so a
  renewal push cannot interrupt live audio; the endpoint only changes if the relay advertises
  a different host — or if `UdpHostOverride` / `UdpPortOverride` pin it (see
  [Choosing UDP or WebSocket](#choosing-udp-or-websocket)).
- **Carrier choice:** `TransportMode` decides whether the WebSocket branch of the diagram
  above exists at all. `WebSocket` never binds a socket, `Udp` never puts an audio frame on
  the control connection (those frames are counted in `FramesRefused` and one degrade event
  names the mode), and `Auto` — the default — uses both paths as it always has.
- **Room switch:** `JoinRoom` sends `{"type":"join","room":…,"codec":…}` and the relay
  answers `join_ack` — same fields as `hello_ack` (`proto`, `room`, the **pinned** room
  codec, `spatial`, `peers`, `server_ts_ns`, echoed `client_ts_ns`) — then re-pins the
  UDP session on the new room and confirms it with a UDP `ack`. The room's existing
  pin wins over what the newcomer asked for, so treat the ack's codec as the answer
  rather than your request. Without that reply a switch is silent: the codec-pinning
  await burns its whole timeout and every UDP frame is dropped until the idle janitor
  closes the stale session 30 s later.
- **Capture:** 20 ms worth of PCM per send tick on desktop; on mobile the
  native capture queue is polled once per render frame (up to a 100 ms drain
  budget).
- **Send path:** gated and encoded frames go through a bounded FIFO send queue
  (`PendingAudio`, 4 frames ≈ 80 ms) drained by one sender loop per session.
  A stalled socket delays audio instead of deleting it; past the margin the
  *stalest* frame is dropped so live speech stays continuous. `StopMic` and
  session teardown drain the queue so muted speech never arrives late. Audio
  bound for UDP bypasses that queue — datagrams are already unordered.
- **Receive path:** every peer gets a decoder plus a ring buffer
  (`UnityAudioEngine`); the sequence number orders packets and counts loss, so
  PLC/FEC have a real gap to work on. Playback starts after a jitter prebuffer
  (~`receiveBufferMilliseconds`, default 80 ms) and a brief starvation resumes
  at half that threshold instead of re-prebuffering from zero.
- **Spatial:** peers send `0x03` position frames; the local field turns
  distance into attenuation and azimuth into an equal-power stereo pan.
- **Speaking detection:** an RMS check per peer fires
  `PeerSpeaking`/`PeerStopped`, used for avatar indicators.

## Mobile audio architecture

On Android/iOS the engine swaps out Unity's audio callback and talks to the
platform communication stack directly, so hardware echo cancellation sees the
actual far-end signal:

- **Android** — `Plugins/Android/CallumVoice.androidlib/src/…/MobileVoiceAudio.java`:
  `AudioRecord` (`VOICE_COMMUNICATION`, AEC mandatory) and `AudioTrack`
  (`USAGE_VOICE_COMMUNICATION`), both on dedicated Java threads with bounded
  non-blocking sample queues. `MobileAudioPump` (main thread, once per
  `Update`) keeps ~100 ms queued into it and is clamped by
  `getPlaybackHeadroomSamples()` so a catch-up burst never overflows the queue.
- **iOS** — `Plugins/iOS/CallumVoice.mm`: VoiceProcessingIO AudioUnit with a
  lock-free SPSC ring (`CallumVoiceRing.h`, 65 536 samples). Raw mic I/O is
  deliberately not allowed; AEC comes from the platform.
- **Editor/desktop** — plain `OnAudioFilterRead`, no native code.

`IMobileVoiceBackend` is the seam; `SetSpeakerphoneOn` routes between earpiece
and loudspeaker.

## Latency and jitter policy

Deliberate buffer choices, newest first:

- AudioTrack driver buffer ≈ 120 ms total / 40 ms burst (Android). A phone's
  frame hitch easily exceeds 20 ms; the driver must outlast it or every hitch
  plays as a gap.
- Send queue ≤ 4 frames; stale-first drop order.
- Playback prebuffer 80 ms with half-threshold resume (`_primed`), 300 ms trim
  cap per peer ring.
- Native capture drain ≤ 100 ms per `Update` (protects against long stalls
  flooding the encoder path).
- Opus at 20 ms frames + in-band FEC, so one lost datagram is recovered from
  the next frame instead of becoming a hole; DTX keeps silence off the wire.
- `Latency` is a measured round trip, never an estimate: UDP keepalive RTT on
  the data plane, `ping`/`pong` RTT over the control connection. Refresh it
  with `MeasureLatencyAsync()` when a number is shown to players.

## Permissions and build setup

- **Android**: `AndroidManifest.xml` in the androidlib declares
  `RECORD_AUDIO` + `MODIFY_AUDIO_SETTINGS` (minSdk 23, compileSdk 33). Runtime
  permission is requested via `IAudioEngine.RequestMicrophonePermission()`.
- **iOS**: `Editor/CallumVoiceIosBuild.cs` post-processes the Xcode project to
  add the microphone usage description.
- The Gradle `build/` outputs and `Verification~/` under the androidlib are
  build caches; Unity regenerates them — don't edit by hand.

## Using it from game code

`Assets/Scripts/Networking/VoiceChatManager.cs` is the in-project example:

- Room name = `"match-" + matchCode`, where `matchCode` comes from **Top**
  matchmaking, so only the paired players share a room.
- Policy: speaker on / mic muted by default; the mic can only be live while
  the speaker is live (toggling speaker off force-mutes the mic).
- Ducking: music volume drops to 5 % while both mic and speaker are active.

## Troubleshooting

| Symptom | Where to look |
| --- | --- |
| Choppy remote voice | Tick **Log Audio Diagnostics** on `CallemBehaviour` (or `SetDiagnosticsEnabled(true)` on `UnityAudioEngine`); watch the counters — sender drops (`PendingAudio` overflow), receiver underruns, queued depth |
| "Must be in a room" errors right after join | `JoinRoom` is async; wait for `IsInRoom`/`RoomJoined` before configuring mic/speaker (VoiceChatManager polls up to 5 s) |
| No mic after backgrounding | check the Java stall watchdog logs (`AudioTrack stalled…`) and reconnect |
| Echo on speaker | AEC runs only on `VOICE_COMMUNICATION`/`USAGE_VOICE_COMMUNICATION`; ensure `SetSpeakerphoneOn(true)` was called |
| Silently no peers | verify Api Key binds to the same game/room; the lobby handshake is `/ws?room=__lobby__…` |
| Nobody hears you, mic is fine | `FramesRefused` climbing while `Transport` stays `"websocket"` means **Transport Mode = Udp** and the data plane never came up — `OnTransportDegraded` names the endpoint. Pin `Udp Host Override`/`Udp Port Override` to the raw UDP address, or set the mode back to `Auto`. See [Choosing UDP or WebSocket](#choosing-udp-or-websocket) |

Console tags: `[VoiceChat]` (game layer), Unity `Debug` from the engine.

## Recent changes

- **2026-12-04** — **the UDP/TCP switch.** `Callum.Voice/TransportMode.cs` adds one enum
  (`Auto` / `WebSocket` / `Udp`) that decides which socket carries the audio, and three
  doors to set it: `VoiceConfig.TransportMode` (with `UdpHostOverride` /
  `UdpPortOverride` for the proxied-control-plane deployment, where UDP only answers on the
  raw public IP), `new CallumClient(…, transportMode: …)` /
  `client.SetTransportMode(mode, host, port)` — applied on the next join, never tearing a
  live session down — and the **Transport Mode** Inspector dropdown on `CallemBehaviour`
  plus its `SetTransportMode`. `WebSocket` mode keeps the relay's token and never opens a
  socket; `Udp` mode refuses to carry audio on the control connection, so `FramesRefused`
  counts what was withheld and `TransportDegraded` fires with a reason naming the mode and
  endpoint. The `0xCF` v2 framing is byte-identical in all three modes, which is what the
  Unity harness now pins alongside the switch itself (54 executed cases).
- **2026-12-04** — **the package now installs on its own.** Two hidden
  dependencies on this game were removed: `CallemBehaviour` referenced
  `Cloudfort.Platform.SecureStore` (a type in `Assets/Top`, not in the package)
  for its credential lookup — that became the `CallemBehaviour.CredentialSource`
  hook, wired game-side in `Assets/Scripts/PlatformCredentials.cs` — and the
  TextMeshPro demo scripts moved to `Examples~/` so a project without TMP still
  compiles. Also: `Cloudfort/CallumClient.cs` added (the `using Cloudfort.Callum;`
  snippet on the site), `package.json` added for the git-URL install route, and
  `callem/Assets/Callum` re-synced (it was months behind, including
  `MobileVoiceAudio.java`, whose `getPlaybackHeadroomSamples` the synced C#
  backend calls).
- **2026-12-04** — **protocol v2** (the transport behind the Opus/UDP/spatial
  claims), ported from the reference SDK and merged over the mobile fixes:
  - `Wire/CallumPacket.cs` — the `0xCF` framing shared with the Go relay and
    the other SDKs; `Codec/OpusAudioCodec.cs` — Concentus encode/decode with
    in-band FEC and DTX; `Audio/NoiseGate.cs` — gate + spatial field;
    `Transport/UdpDataChannel.cs` — token-authenticated UDP with keepalive RTT;
    `VoiceChannelV2.cs` — the data plane that ties them together.
  - `VoiceConfig` gained the v2 knobs (all default to the v2 path);
    `UnityAudioEngine` implements `IPeerSpatialAudio`; `VoiceClient` exposes
    `Transport` / `AudioCodec` / `Latency` / `MicrophoneLevel` and raises
    `TransportDegraded` instead of failing a call.
  - A relay that predates v2, or a network that never binds UDP, still works:
    the client keeps the legacy PCM framing and the same bounded send queue.
- **2026-12-03** — mobile stutter fix, part 2 (root causes found by diffing the
  MAUI reference engine):
  - Sender: replaced the "drop frame if a send is in flight" policy with the
    bounded FIFO send queue described above; stale frames are dropped, live
    speech survives a network stall.
  - Android: AudioTrack driver buffer raised from one 20 ms burst to ≈120 ms
    (burst 40 ms), and `nativePlaybackCapacity` now tracks the total driver
    buffer so headroom accounting matches what `WRITE_NON_BLOCKING` accepts.
- **2026-11 (earlier this quarter)** — playback pump keeps ~100 ms queued with
  headroom clamp (`getPlaybackHeadroomSamples`), and the peer ring resumes after
  a starvation gap at half the prebuffer instead of pausing to refill fully.
- **iOS backend + permission injection** (Sep 2026); **Android native backend**
  with mandatory AEC; `CallemBehaviour` credential store hookup (Nov 2026).
