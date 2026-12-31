# Changelog
All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](http://keepachangelog.com/en/1.0.0/)
and this project adheres to [Semantic Versioning](http://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.1] - 2026-12-31

### Fixed

- The microphone comes back with the room after a reconnect.
- A reconnect returns to the room the player was in, not to the Inspector room.
- A relay that answers 401 or 403 raises `AuthFailed` and is not retried.
- `CallumClient.JoinRoomAsync` threw when it had to connect first, because it
  went on from another thread.
- The token passed to `ConnectAsync` limits the attempt, not the connection.
- UDP starts on join with the token received in the lobby, resends its
  handshake, and is rebuilt when a working path goes silent.
- The join message asks for Opus; it used to pin new rooms to `pcm16`.
- A join the relay refuses is undone and reported through `Error`.
- Peers already in the room are listed on join, before they speak.
- A packet Opus cannot decode costs one frame, not the receive path. It is
  counted in `CorruptFrames`.
- `IsSpeakerEnabled()` starts as `true`, which matches the mobile audio route.

### Added

- `FramesReceived` and `LastFrameAt` tell a dead receive path from a quiet room.

### Changed

- `LeaveRoomAsync` tells the relay with a `leave` message.
- The WebSocket ignores the system proxy, and sends a keep-alive every 20
  seconds.
- `UseTls = null` means WSS, except for localhost, `*.local` and bare IP
  addresses.
- The package has assembly definitions, which Unity needs to compile it when it
  is installed from a git URL. If your own code has an asmdef, reference
  `Callum.Voice`.

### Removed

- Empty leftovers of the old Callem layer (`WsTransport.cs`, `CallemTypes.cs` and
  the like). They held no code.

## [0.1.0]

### Transport mode: one switch between UDP and WebSocket

- `Callum.Voice.TransportMode` (`Auto`, `WebSocket`, `Udp`) decides the audio
  carrier, set three ways so no calling style is forced to change:
  `VoiceConfig.TransportMode`, a `transportMode` constructor argument, and
  `CallumClient.SetTransportMode(mode)` for a change made from an Inspector, a
  settings menu or a runtime toggle. A runtime change applies on the next join
  and never tears down a live session.
- `WebSocket` never opens a UDP socket even when the relay issues a token;
  `Udp` refuses to carry audio over the WebSocket and reports the failure
  instead of going quiet, counted in `VoiceClient.FramesRefused`. `Auto` keeps
  the previous behaviour: bind UDP on a token, fall back silently.
- `UdpHostOverride` / `UdpPortOverride` point the data plane at an address the
  relay cannot advertise itself, which is the case behind a reverse proxy or a
  NAT (an HTTP proxy carries TCP only, so the advertised endpoint can be the
  wrong one). The two overrides are inert unless UDP is used, and say so.
- Readouts: `VoiceClient.Transport` (`"udp"` / `"websocket"`), `FramesRefused`,
  `BindAttempts`, `LastBindHost` and `LastBindPort`, so a client can show which
  plane is actually carrying audio rather than which one was asked for.

### Version

- Unified release number across the eight Callum SDKs.

## [0.0.1]

### Protocol v2

- Wire framing `0xCF 0x02` (magic, version, type, room id, peer id, payload) is
  byte-identical to the Go relay, on UDP datagrams and inside WebSocket binary
  frames alike, so a UDP peer talks to a WebSocket peer in the same room.
- Token-authenticated UDP data plane: the control channel issues `udp_token` and
  the client handshakes on UDP; the room codec is pinned by the relay.
- Opus (Concentus) with in-band FEC and DTX, with a PCM16-in-v2 fallback when a
  room pins it; gap filling reports `PacketsLost` and `FramesConcealed`.
- Per-peer spatial audio (position, yaw, distance falloff) and an adaptive noise
  gate ahead of the encoder.
- Measured round-trip time, reported back to the relay as
  `{"type":"stats","rtt_us":N}` so the admin dashboard latency column is real.
- Room and peer ids are UTF-8 bytes on a code-point boundary, so non-ASCII
  (Persian) ids match across every Callum SDK; frames over the 8707-byte cap are
  refused, never truncated.
- `Cloudfort.Callum.CallumClient` matches the documented entry point
  (`new CallumClient(apiKey)` + `await JoinRoomAsync(room)`).
- Switching rooms is acknowledged: the relay answers `join` with `join_ack` (the
  `hello_ack` fields, carrying the codec the room is pinned to) and re-pins the
  UDP session on the new room, so a switch lands in one round trip instead of
  waiting out the codec-pin timeout while UDP audio is dropped.
- The package no longer depends on anything outside itself: game-side
  credentials reach it through `CallemBehaviour.CredentialSource`, and the
  TextMeshPro sample scripts live in `Examples~/` (not compiled).

### Platform support

- Windows, macOS, Linux, Android and iOS carry capture and playback. WebGL is
  detected and refused with an explicit message rather than a mid-session
  exception (see the README "Platform support" section).
