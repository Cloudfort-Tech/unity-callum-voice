# Changelog
All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](http://keepachangelog.com/en/1.0.0/)
and this project adheres to [Semantic Versioning](http://semver.org/spec/v2.0.0.html).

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
