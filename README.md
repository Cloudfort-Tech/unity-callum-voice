# Callum — Voice Chat SDK for Unity

Callum is the CloudFort voice SDK vendored in this project. A game drops a
`CallemBehaviour` in a scene (or drives `VoiceClient` directly), joins a named
room on the Callum voice server (`callem.cloudfort.ir`), and the players in
that room hear each other with echo cancellation, on Editor, Android and iOS.

> **Persian:** راهنمای فارسی در `README.fa.md` همین پوشه است.

## Contents

- [Layout](#layout)
- [Quick start](#quick-start)
- [Configuration](#configuration)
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
│   ├── VoiceConfig.cs            # server, key, sample rate, AEC/NS/AGC flags
│   ├── VoiceClientState.cs       # Disconnected → … → InRoom enum
│   ├── IAudioEngine.cs           # engine contract the client talks to
│   ├── UnityAudioEngine.cs       # default engine: peer ring buffers, mixing, resampling
│   └── MobileVoiceBackend.cs     # native mobile audio bridge + MobileAudioPump
├── CallemBehaviour.cs            # MonoBehaviour wrapper with UnityEvents (the easy door)
├── Callem*.cs, WsTransport.cs, UdpTransport.cs, CallemAudioHelper.cs
│                                 # legacy Callem realtime layer (older netcode, kept
│                                 # for reference; new work goes through Callum.Voice)
├── Plugins/
│   ├── Android/CallumVoice.androidlib/   # MobileVoiceAudio.java (compiled by Unity Gradle)
│   └── iOS/CallumVoice.mm, CallumVoiceRing.h   # VoiceProcessingIO backend
├── Editor/CallumVoiceIosBuild.cs # post-process: injects the mic permission into Info.plist
├── Examples/                     # CallemExample, GameController, VoiceChatUI
└── TestMinimal*.cs, TestRef.cs   # dev scratch files (not compiled into gameplay paths)
```

No asmdefs — everything compiles into `Assembly-CSharp`.

## Quick start

Inspector route (what the game uses):

1. Add an empty GameObject → **Add Component → Callem Client** (`CallemBehaviour`).
2. Set **Server** (`callem.cloudfort.ir`), **Api Key** (`vc_live_…` — a Callum
   account key; bound to one game), **Room Id**, and tick **Connect On Start**
   or drive it from code.
3. Wire the UnityEvents (`OnConnected`, `PeerJoined`, `PeerSpeaking`, …) in the
   Inspector or subscribe to `VoiceClient` events in code.
4. Mute controls map 1:1: `StartMicrophone()/StopMicrophone()` and
   `EnableSpeaker()/DisableSpeaker()`.

Code route: create a `VoiceClient(new VoiceConfig{ … })`, subscribe to events,
`await ConnectAsync()`, `JoinRoomAsync(room)`, `EnableMicAsync()`. All lifecycle
calls must run on the Unity main thread (the client asserts it).

## Configuration

`VoiceConfig` fields and defaults:

| Field | Default | Notes |
| --- | --- | --- |
| `Server` | — | host only; scheme resolved by `UseTls` |
| `ApiKey` | — | Callum account key (`vc_live_…`); also sent on the lobby handshake URL |
| `PeerId` | — | identity shown to the room |
| `UseTls` | `null` | null = auto (`ws` unless secure is requested) |
| `SampleRate` | 48000 | capture, wire and playback rate |
| `AutoReconnect` / `MaxReconnectAttempts` / `ReconnectDelay` | true / 5 / 2s | |
| `EchoCancellation`, `NoiseSuppression`, `AutoGainControl` | true | AEC is mandatory on mobile; AGC is disabled natively |

`CallemBehaviour` exposes the same knobs in the Inspector plus
`peerTimeoutSeconds` (default 5 — stale peers are pruned) and a credential
lookup via `Cloudfort.Platform.SecureStore` so dev keys need not be hard-coded.

## How audio flows

```
capture ──► PCM16 frames ──► WebSocket binary ──► server room fan-out
                                                        │
peer ring buffer (jitter) ◄── receive ◄─────────────────┘
        │
   mix + resample ──► playback device
```

- **Capture:** 20 ms worth of PCM per send tick on desktop; on mobile the
  native capture queue is polled once per render frame (up to a 100 ms drain
  budget).
- **Send path:** captured frames go through a bounded FIFO send queue
  (`PendingAudio`, 4 frames ≈ 80 ms) drained by one sender loop per session.
  A stalled socket delays audio instead of deleting it; past the margin the
  *stalest* frame is dropped so live speech stays continuous. `StopMic` and
  session teardown drain the queue so muted speech never arrives late.
- **Receive path:** every peer gets a ring buffer (`UnityAudioEngine`);
  playback starts after a jitter prebuffer (~`receiveBufferMilliseconds`,
  default 80 ms) and a brief starvation resumes at half that threshold instead
  of re-prebuffering from zero.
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
| Choppy remote voice | Enable `logDiagnostics` on `UnityAudioEngine`; watch the counters — sender drops (`PendingAudio` overflow), receiver underruns, queued depth |
| "Must be in a room" errors right after join | `JoinRoom` is async; wait for `IsInRoom`/`RoomJoined` before configuring mic/speaker (VoiceChatManager polls up to 5 s) |
| No mic after backgrounding | check the Java stall watchdog logs (`AudioTrack stalled…`) and reconnect |
| Echo on speaker | AEC runs only on `VOICE_COMMUNICATION`/`USAGE_VOICE_COMMUNICATION`; ensure `SetSpeakerphoneOn(true)` was called |
| Silently no peers | verify Api Key binds to the same game/room; the lobby handshake is `/ws?room=__lobby__…` |

Console tags: `[VoiceChat]` (game layer), Unity `Debug` from the engine.

## Recent changes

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
