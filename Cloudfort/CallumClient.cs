// Copyright Cloudfort. All Rights Reserved.
//
// The entry point the online docs advertise for Unity:
//
//   using Cloudfort.Callum;
//
//   var client = new CallumClient("your-api-key");
//   await client.JoinRoomAsync("game-lobby");
//
// It works with no other setup: the audio host is created on demand, protocol v2
// is on by default, and the codec/latency values the docs mention are measured
// per session instead of asserted.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Cloudfort.Callum
{
    /// <summary>Documented Unity façade over <see cref="global::Callum.Voice.VoiceClient"/>.</summary>
    public sealed class CallumClient : IDisposable
    {
        /// <summary>Relay host the docs advertise.</summary>
        public const string DefaultServer = "callem.cloudfort.ir";

        /// <summary>
        /// False on WebGL builds. A browser player has no <c>System.Net</c> sockets
        /// (<c>ClientWebSocket</c> throws), no threads for the send loop, and
        /// <c>Microphone.Start</c> is inert there, so this SDK cannot carry voice
        /// without a jslib WebAudio/WebSocket bridge — which is not implemented.
        /// Checked at construction so the caller gets one clear error instead of a
        /// platform exception halfway through a session.
        /// </summary>
        public static bool IsSupportedPlatform
            => Application.platform != RuntimePlatform.WebGLPlayer;

        public const string UnsupportedPlatformMessage =
            "Callum voice is not available in a WebGL build: the transport needs System.Net "
            + "sockets and capture needs Microphone/native audio, neither of which exists in the "
            + "browser player. Build for standalone/Android/iOS, or add a jslib WebAudio+WebSocket "
            + "IAudioEngine and use Callum.Voice.VoiceClient directly.";

        readonly global::Callum.Voice.VoiceClient _client;
        readonly global::Callum.Voice.VoiceConfig _config;
        readonly global::Callum.Voice.UnityAudioEngine _engine;
        readonly GameObject _host;

        /// <summary>
        /// Create a client for an API key. Must run on the Unity main thread.
        /// </summary>
        /// <param name="apiKey">Account API key (<c>vc_live_...</c>).</param>
        /// <param name="server">Relay host without scheme; defaults to <see cref="DefaultServer"/>.</param>
        /// <param name="peerId">Peer id; generated when omitted. Pass a stable one to survive reconnects.</param>
        /// <param name="config">Full configuration to use instead of building one from the arguments.</param>
        /// <param name="transportMode">
        /// The UDP/TCP switch: <c>Auto</c> (default) binds UDP when the relay offers a token
        /// and falls back silently, <c>WebSocket</c> never opens a UDP socket, <c>Udp</c>
        /// requires one and carries no audio over the control connection. An explicit value
        /// here overrides a <paramref name="config"/> that says otherwise; <c>Auto</c> leaves
        /// the config's own choice in place. The Inspector route is the same enum as a
        /// dropdown on <c>CallemBehaviour</c>.
        /// </param>
        public CallumClient(string apiKey, string server = null, string peerId = null,
                            global::Callum.Voice.VoiceConfig config = null,
                            global::Callum.Voice.TransportMode transportMode = global::Callum.Voice.TransportMode.Auto)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("Callum API key is required (vc_live_...).", "apiKey");

            if (!IsSupportedPlatform)
                throw new PlatformNotSupportedException(UnsupportedPlatformMessage);

            _config = config ?? new global::Callum.Voice.VoiceConfig
            {
                Server = string.IsNullOrEmpty(server) ? DefaultServer : server,
                ApiKey = apiKey.Trim(),
                PeerId = string.IsNullOrEmpty(peerId) ? "peer-" + Guid.NewGuid().ToString("N").Substring(0, 12) : peerId,
            };

            // One assignment decides the data plane. Auto is the field default, so it only
            // overrides a config that was left in a stricter mode by mistake.
            if (transportMode != global::Callum.Voice.TransportMode.Auto)
                _config.TransportMode = transportMode;

            // The capture/playback component drives Unity's audio DSP from
            // OnAudioFilterRead, so it needs a GameObject that outlives scenes.
            _host = new GameObject("[Callum]");
            GameObject.DontDestroyOnLoad(_host);
            _engine = global::Callum.Voice.UnityAudioEngine.GetOrCreate(_host, _config.SampleRate);

            _client = new global::Callum.Voice.VoiceClient(_config, _engine);
        }

        // ── Connection ────────────────────────────────────────────

        public Task ConnectAsync(CancellationToken cancellationToken = default)
            => _client.IsConnected ? Task.CompletedTask : _client.ConnectAsync(cancellationToken);

        /// <summary>Join a room, connecting first if needed.</summary>
        public async Task JoinRoomAsync(string roomId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(roomId))
                throw new ArgumentException("Room id is required.", "roomId");

            if (!_client.IsConnected) await ConnectAsync(cancellationToken); // stay on the main thread: joining requires it
            await _client.JoinRoomAsync(roomId);
        }

        public Task LeaveRoomAsync() => _client.LeaveRoomAsync();
        public void Disconnect() => _client.Disconnect();

        // ── Microphone ────────────────────────────────────────────

        public Task EnableMicAsync() => _client.EnableMicAsync();
        public void DisableMic() => _client.DisableMic();
        public Task<bool> ToggleMicAsync() => _client.ToggleMicAsync();
        public bool IsMicEnabled => _client.IsMicEnabled;

        public void EnableSpeaker() => _client.EnableSpeaker();
        public void DisableSpeaker() => _client.DisableSpeaker();
        public bool ToggleSpeaker() => _client.ToggleSpeaker();

        public void SetVolume(float volume)
        {
            if (_engine != null) _engine.SetPlaybackVolume(volume);
        }

        // ── Room state ────────────────────────────────────────────

        public IReadOnlyCollection<string> GetPeers() => _client.Peers;
        public string[] Peers => _client.Peers;
        public string GetCurrentRoom() => _client.CurrentRoom;
        public bool IsPeerSpeaking(string peerId) => _client.IsPeerSpeaking(peerId);
        public bool IsPeerSpeaking(string peerId, out double level) => _client.IsPeerSpeaking(peerId, out level);
        public bool IsConnected => _client.IsConnected;
        public bool IsInRoom => _client.IsInRoom;
        public global::Callum.Voice.VoiceClientState State => _client.State;

        // ── Protocol v2 (measured, never estimated) ───────────────

        /// <summary>"udp" or "websocket" — the plane the audio is actually on.</summary>
        public string Transport => _client.Transport;

        /// <summary>"opus" or "pcm16" — the codec the room pinned.</summary>
        public string AudioCodec => _client.AudioCodec;

        /// <summary>Round trip to the relay from real traffic.</summary>
        public TimeSpan Latency => _client.Latency;

        /// <summary>Round trip in milliseconds (0 until the first sample).</summary>
        public double LatencyMs => _client.Latency.TotalMilliseconds;

        /// <summary>True once the v2 UDP data plane is authenticated and carrying audio.</summary>
        public bool IsUsingUdp => _client.IsUsingUdp;

        /// <summary>
        /// Audio frames refused because UDP was required and no UDP plane was up. The
        /// explanation for a UDP-required room nobody hears you in; see
        /// <see cref="TransportDegraded"/> for the reason it happened.
        /// </summary>
        public long FramesRefused => _client.FramesRefused;

        /// <summary>
        /// Flip the audio data plane between UDP and WebSocket/TCP. This writes the
        /// configuration, so it takes hold on the next join (and on the relay's next token
        /// renewal) and never tears down a live session by itself: the plane already
        /// carrying audio keeps carrying it until the channel is rebuilt.
        /// </summary>
        /// <param name="mode">
        /// <c>Auto</c> — UDP when the relay offers a token, silent WebSocket fallback;
        /// <c>WebSocket</c> — never open a UDP socket; <c>Udp</c> — UDP required, no audio
        /// over the control connection, and a missing plane is reported instead of hidden.
        /// </param>
        /// <param name="udpHostOverride">
        /// Pin the UDP host regardless of what the relay advertises — the shape a proxied
        /// control plane needs, where UDP only answers on the raw public IP. Empty = the
        /// advertised host.
        /// </param>
        /// <param name="udpPortOverride">Pin the UDP port; 0 = the advertised port.</param>
        public void SetTransportMode(global::Callum.Voice.TransportMode mode,
                                     string udpHostOverride = "", int udpPortOverride = 0)
        {
            _config.TransportMode = mode;
            _config.UdpHostOverride = string.IsNullOrEmpty(udpHostOverride) ? string.Empty : udpHostOverride.Trim();
            _config.UdpPortOverride = udpPortOverride > 0 ? udpPortOverride : 0;
        }

        /// <summary>Microphone RMS after the noise gate (0-1).</summary>
        public double MicrophoneLevel => _client.MicrophoneLevel;

        /// <summary>Audio packets missing from a peer's sequence numbers.</summary>
        public long PacketsLost => _client.PacketsLost;

        /// <summary>Frames filled by Opus packet-loss concealment.</summary>
        public long FramesConcealed => _client.FramesConcealed;

        /// <summary>Move the local listener; remote audio is panned against this.</summary>
        public Task SetPositionAsync(Vector3 position, float gain = 1f)
            => _client.SetLocalPositionAsync(position.x, position.y, position.z, gain);

        public Task SetPositionAsync(float x, float y, float z, float gain = 1f)
            => _client.SetLocalPositionAsync(x, y, z, gain);

        /// <summary>Force an immediate RTT probe instead of waiting for the timer.</summary>
        public Task MeasureLatencyAsync() => _client.MeasureLatencyAsync();

        public void SetNoiseGateEnabled(bool enabled) => _client.SetNoiseGateEnabled(enabled);

        // ── Events ────────────────────────────────────────────────

        public event Action Connected { add { _client.Connected += value; } remove { _client.Connected -= value; } }
        public event Action Disconnected { add { _client.Disconnected += value; } remove { _client.Disconnected -= value; } }
        public event Action<int> Reconnecting { add { _client.Reconnecting += value; } remove { _client.Reconnecting -= value; } }
        public event Action<string> AuthFailed { add { _client.AuthFailed += value; } remove { _client.AuthFailed -= value; } }
        public event Action<string> RoomJoined { add { _client.RoomJoined += value; } remove { _client.RoomJoined -= value; } }
        public event Action<string> RoomLeft { add { _client.RoomLeft += value; } remove { _client.RoomLeft -= value; } }
        public event Action<string> PeerJoined { add { _client.PeerJoined += value; } remove { _client.PeerJoined -= value; } }
        public event Action<string> PeerLeft { add { _client.PeerLeft += value; } remove { _client.PeerLeft -= value; } }
        public event Action<string> PeerSpeaking { add { _client.PeerSpeaking += value; } remove { _client.PeerSpeaking -= value; } }
        public event Action<string> PeerStopped { add { _client.PeerStopped += value; } remove { _client.PeerStopped -= value; } }
        public event Action<string, float, float, float> PeerMoved { add { _client.PeerMoved += value; } remove { _client.PeerMoved -= value; } }
        public event Action<string> TransportDegraded { add { _client.TransportDegraded += value; } remove { _client.TransportDegraded -= value; } }
        public event Action MicEnabled { add { _client.MicEnabled += value; } remove { _client.MicEnabled -= value; } }
        public event Action MicDisabled { add { _client.MicDisabled += value; } remove { _client.MicDisabled -= value; } }
        public event Action<Exception> Error { add { _client.Error += value; } remove { _client.Error -= value; } }

        /// <summary>The underlying client, for the settings this façade does not project.</summary>
        public global::Callum.Voice.VoiceClient Inner => _client;

        /// <summary>Configuration in use (server, codec, gate and spatial settings).</summary>
        public global::Callum.Voice.VoiceConfig Config => _config;

        public void Dispose()
        {
            _client.Dispose();
            if (_host != null) GameObject.Destroy(_host);
        }
    }
}
