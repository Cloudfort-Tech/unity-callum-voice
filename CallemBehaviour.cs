using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Callum.Voice;

namespace Callum
{
    /// <summary>
    /// Unity MonoBehaviour wrapper for <see cref="VoiceClient"/>.
    /// Uses <see cref="UnityAudioEngine"/> for cross-platform audio (all Unity targets).
    /// <para>
    /// Attach to a GameObject in your scene. Configure via Inspector.
    /// Events are dispatched on Unity's main thread.
    /// </para>
    /// </summary>
    [AddComponentMenu("Callem/Callem Client")]
    [DisallowMultipleComponent]
    public class CallemBehaviour : MonoBehaviour
    {
        // ── Credential source ───────────────────────────────────

        /// <summary>
        /// Optional lookup the Inspector entries below are resolved through. The
        /// package must compile on its own, so it never references a game's
        /// storage type: the host project assigns this (KasoSher wires its
        /// <c>Cloudfort.Platform.SecureStore</c>) and dev keys stay out of scenes
        /// and version control. Left null, only the Inspector values are used.
        /// Return null or empty for "not stored here".
        /// </summary>
        public static System.Func<string, string> CredentialSource;

        /// <summary>Storage entry names, matching the Cloudfort platform keys.</summary>
        public const string DefaultHostEntry = "callum.host";
        public const string DefaultApiKeyEntry = "callum.api_key";

        // ── Inspector fields ────────────────────────────────────

        [Header("Server")]
        [Tooltip("Server hostname (e.g. callem.cloudfort.ir). Do NOT include scheme.")]
        [SerializeField] private string serverAddress = "callem.cloudfort.ir";

        [Tooltip("Storage entry holding the server the app server pointed at; empty = use the value above only")]
        [SerializeField] private string storedServerAddress = DefaultHostEntry;

        [Tooltip("Peer display name (auto-generated if empty)")]
        [SerializeField] private string peerId = "";

        [Tooltip("Room to join on connect (empty = lobby only)")]
        [SerializeField] private string roomId = "";

        [Tooltip("Development API key (vc_live_...). Used only when this device holds none.")]
        [SerializeField] private string apiKey = "";

        [Tooltip("Storage entry holding the key the app server delivered after login; empty = use the value above only")]
        [SerializeField] private string storedApiKey = DefaultApiKeyEntry;

        [Header("Audio")]
        [Tooltip("Audio sample rate in Hz")]
        [SerializeField] private int sampleRate = 48000;

        [Tooltip("Platform echo cancellation (mandatory on mobile)")]
        [SerializeField] private bool echoCancellation = true;

        [Tooltip("Platform noise suppression (native voice processor)")]
        [SerializeField] private bool noiseSuppression = true;

        [Tooltip("Platform automatic gain control")]
        [SerializeField] private bool autoGainControl = true;

        [Tooltip("Jitter prebuffer each peer waits for before playback starts (ms)")]
        [Range(20, 200)]
        [SerializeField] private int receiveBufferMilliseconds = 80;

        [Tooltip("Log the per-second audio counters — turn this on when remote voice is choppy")]
        [SerializeField] private bool logAudioDiagnostics = false;

        [Header("Protocol v2")]
        [Tooltip("Negotiate protocol v2 (Opus over an authenticated UDP plane, WebSocket fallback). Off = legacy PCM framing only")]
        [SerializeField] private bool useProtocolV2 = true;

        [Tooltip("Which carrier the audio rides: Auto = UDP when the relay offers a token, silent WebSocket fallback. WebSocket = never open a UDP socket (same v2 framing over TCP). Udp = UDP required: audio is not carried over the control connection and a missing plane raises OnTransportDegraded instead of going quiet")]
        [SerializeField] private TransportMode transportMode = TransportMode.Auto;

        [Tooltip("Pin the UDP host instead of the advertised one — use the raw public IP (e.g. 194.62.43.188) when the control plane sits behind a domain/reverse proxy. Empty = advertised value")]
        [SerializeField] private string udpHostOverride = "";

        [Tooltip("Pin the UDP port instead of the advertised one. 0 = advertised value")]
        [SerializeField] private int udpPortOverride = 0;

        [Tooltip("Encode with Opus instead of raw Int16 PCM")]
        [SerializeField] private bool useOpus = true;

        [Tooltip("Opus frame size in ms — 2.5/5/10/20/40/60. Also announced so the room pins it")]
        [SerializeField] private int opusFrameMilliseconds = 20;

        [Tooltip("Opus target bitrate in bits/s")]
        [SerializeField] private int opusBitrate = 24000;

        [Tooltip("Opus encoder complexity 0-10 (costs CPU, not latency)")]
        [SerializeField] private int opusComplexity = 10;

        [Tooltip("In-band FEC: embed redundancy so one lost datagram is recoverable")]
        [SerializeField] private bool enableOpusFec = true;

        [Tooltip("Packet loss assumed by the encoder, in percent — drives FEC redundancy")]
        [SerializeField] private int expectedPacketLossPercent = 15;

        [Tooltip("DTX: silence compresses to near nothing (the noise gate runs before it)")]
        [SerializeField] private bool enableOpusDtx = true;

        [Tooltip("Seconds to wait for the UDP handshake before staying on WebSocket")]
        [SerializeField] private int udpHandshakeTimeoutSeconds = 5;

        [Header("Noise gate")]
        [Tooltip("Gate the microphone before the encoder when the room is quiet")]
        [SerializeField] private bool enableNoiseGate = true;

        [Tooltip("RMS level (0-1) at which the gate opens. 0 = adaptive noise floor")]
        [SerializeField] private float noiseGateThreshold = 0.012f;

        [Tooltip("How long the gate stays open after speech stops, in ms")]
        [SerializeField] private float noiseGateHangoverMilliseconds = 220f;

        [Header("Spatial audio")]
        [Tooltip("Send and honour per-peer positions so peers are placed by distance and azimuth")]
        [SerializeField] private bool enableSpatialAudio = true;

        [Tooltip("Within this distance a peer is heard at full level (metres)")]
        [SerializeField] private float spatialMinDistance = 1f;

        [Tooltip("Beyond this distance a peer is fully attenuated (metres)")]
        [SerializeField] private float spatialMaxDistance = 60f;

        [Tooltip("Publish this GameObject's position as the listener while in a room")]
        [SerializeField] private bool trackTransformPosition = false;

        [Tooltip("How often the listener position is republished, in seconds")]
        [SerializeField] private float positionPublishInterval = 0.1f;

        [Header("Connection")]
        [Tooltip("Use secure WebSocket (wss://)")]
        [SerializeField] private bool useSecureWebSocket = true;

        [Tooltip("Auto-reconnect on unexpected disconnect")]
        [SerializeField] private bool autoReconnect = true;

        [Tooltip("Maximum reconnection attempts")]
        [SerializeField] private int maxReconnectAttempts = 5;

        [Tooltip("Seconds of silence before a peer is considered gone")]
        [SerializeField] private float peerTimeoutSeconds = 5f;

        [Header("Auto-connect")]
        [Tooltip("Connect automatically on Start()")]
        [SerializeField] private bool connectOnStart = false;

        // ── Events (Unity-serializable) ─────────────────────────

        [Header("Events")]
        public CallemConnectedEvent OnConnected;
        public CallemDisconnectedEvent OnDisconnected;
        public CallemPeerEvent OnPeerJoined;
        public CallemPeerEvent OnPeerLeft;
        public CallemPeerEvent OnPeerSpeaking;
        public CallemPeerEvent OnPeerStopped;
        public CallemAudioEvent OnAudioReceived;
        public CallemErrorEvent OnError;
        public CallemStateEvent OnStateChanged;
        [Tooltip("Raised when the relay refuses v2 or UDP never binds. On Auto/WebSocket audio keeps flowing over WebSocket; on Udp nothing is sent and FramesRefused counts what was withheld")]
        public CallemErrorEvent OnTransportDegraded;
        [Tooltip("Raised when a remote peer reports a new position")]
        public CallemPeerMoveEvent OnPeerMoved;

        // ── Runtime ─────────────────────────────────────────────

        private VoiceClient _client;
        private UnityAudioEngine _audioEngine;
        private string _assignedApiKey;
        private string _assignedServer;
        private float _nextPositionPublish;
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        // ── Credentials ─────────────────────────────────────────

        /// <summary>
        /// What to authenticate with: a key set on this component at runtime
        /// wins, then the key the app server delivered and this device stored,
        /// then the development key wired into the Inspector. A build that
        /// carries a key stops using it as soon as it has logged in once.
        /// </summary>
        private string EffectiveApiKey
        {
            get
            {
                if (!string.IsNullOrEmpty(_assignedApiKey)) return _assignedApiKey;
                return Resolve(storedApiKey, apiKey);
            }
        }

        /// <summary>
        /// The voice host the app server named, or the Inspector value, or
        /// whatever was set on this component at runtime.
        /// </summary>
        private string EffectiveServer
        {
            get
            {
                if (!string.IsNullOrEmpty(_assignedServer)) return _assignedServer.Trim();
                return Resolve(storedServerAddress, serverAddress).Trim();
            }
        }

        private static string Resolve(string storageEntry, string fallback)
        {
            if (!string.IsNullOrEmpty(storageEntry) && CredentialSource != null)
            {
                var stored = CredentialSource(storageEntry);
                if (!string.IsNullOrEmpty(stored)) return stored;
            }

            return fallback ?? string.Empty;
        }

        /// <summary>Access the underlying VoiceClient.</summary>
        public VoiceClient Client => _client;

        /// <summary>Whether currently connected to the server.</summary>
        public bool IsConnected => _client != null && _client.IsConnected;

        /// <summary>Whether currently in a room.</summary>
        public bool IsInRoom => _client != null && _client.IsInRoom;

        /// <summary>Whether the microphone is enabled.</summary>
        public bool IsRecording => _client != null && _client.IsMicEnabled;

        /// <summary>Current room ID.</summary>
        public string CurrentRoom => _client != null ? (_client.CurrentRoom ?? "") : "";

        /// <summary>Current connection state.</summary>
        public VoiceClientState State => _client != null ? _client.State : VoiceClientState.Disconnected;

        /// <summary>"udp" once the authenticated data plane is bound, otherwise "websocket".</summary>
        public string Transport => _client != null ? _client.Transport : "websocket";

        /// <summary>Whether voice currently rides the UDP data plane.</summary>
        public bool IsUsingUdp => _client != null && _client.IsUsingUdp;

        /// <summary>The transport mode in force: the Inspector dropdown, or the last <see cref="SetTransportMode"/> call.</summary>
        public TransportMode ActiveTransportMode => _client != null ? _client.Config.TransportMode : transportMode;

        /// <summary>
        /// Audio frames refused because <see cref="TransportMode.Udp"/> was required while no
        /// UDP plane was up. Non-zero means the transport, not the microphone, is why the room
        /// hears nothing; <see cref="OnTransportDegraded"/> carries the reason.
        /// </summary>
        public long FramesRefused => _client != null ? _client.FramesRefused : 0L;

        /// <summary>"opus" or "pcm16" — the codec the room actually pinned.</summary>
        public string AudioCodec => _client != null ? _client.AudioCodec : "pcm16";

        /// <summary>Measured round-trip time, in ms, on whichever plane carries audio.</summary>
        public float LatencyMilliseconds => _client != null ? (float)_client.Latency.TotalMilliseconds : 0f;

        /// <summary>Last captured microphone level (0-1), as the noise gate saw it.</summary>
        public double MicrophoneLevel => _client != null ? _client.MicrophoneLevel : 0d;

        /// <summary>Get list of active peer IDs.</summary>
        public List<string> GetPeers()
        {
            if (_client == null) return new List<string>();
            var peers = _client.Peers;
            var list = new List<string>(peers.Length);
            for (int i = 0; i < peers.Length; i++) list.Add(peers[i]);
            return list;
        }

        // ── Unity lifecycle ─────────────────────────────────────

        private void Awake()
        {
            if (string.IsNullOrEmpty(peerId))
                peerId = "user-" + Guid.NewGuid().ToString("N").Substring(0, 8);

            // Create audio engine (Unity-specific IAudioEngine implementation)
            _audioEngine = UnityAudioEngine.GetOrCreate(gameObject, sampleRate);
            _audioEngine.SetReceiveBufferMilliseconds(receiveBufferMilliseconds);
            _audioEngine.SetDiagnosticsEnabled(logAudioDiagnostics);

            // Create config
            var config = new VoiceConfig
            {
                Server = EffectiveServer,
                PeerId = peerId,
                ApiKey = EffectiveApiKey,
                UseTls = useSecureWebSocket ? (bool?)true : (bool?)false,
                SampleRate = sampleRate,
                AutoReconnect = autoReconnect,
                MaxReconnectAttempts = maxReconnectAttempts,
                EchoCancellation = echoCancellation,
                NoiseSuppression = noiseSuppression,
                AutoGainControl = autoGainControl,
                UseProtocolV2 = useProtocolV2,
                TransportMode = transportMode,
                UdpHostOverride = string.IsNullOrEmpty(udpHostOverride) ? "" : udpHostOverride.Trim(),
                UdpPortOverride = udpPortOverride > 0 ? udpPortOverride : 0,
                UseOpus = useOpus,
                OpusFrameMilliseconds = opusFrameMilliseconds,
                OpusBitrate = opusBitrate,
                OpusComplexity = opusComplexity,
                EnableOpusFec = enableOpusFec,
                ExpectedPacketLossPercent = expectedPacketLossPercent,
                EnableOpusDtx = enableOpusDtx,
                UdpHandshakeTimeoutSeconds = udpHandshakeTimeoutSeconds,
                EnableNoiseGate = enableNoiseGate,
                NoiseGateThreshold = noiseGateThreshold,
                NoiseGateHangover = TimeSpan.FromMilliseconds(Mathf.Max(0f, noiseGateHangoverMilliseconds)),
                EnableSpatialAudio = enableSpatialAudio,
                SpatialMinDistance = spatialMinDistance,
                SpatialMaxDistance = spatialMaxDistance,
            };

            // Create voice client
            _client = new VoiceClient(config, _audioEngine);

            // Queue public UnityEvents for dispatch in Update.
            _client.Connected += () => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Connected to server");
                if (OnConnected != null) OnConnected.Invoke();
                // The Inspector room is a promise, not a hint: joining it is what
                // "Room Id" has to mean. After a reconnect the client itself goes back to
                // the room the player was in, which may be another one.
                if (!string.IsNullOrEmpty(roomId) && _client != null && !_client.HasRoom)
                    JoinRoom(roomId);
            });

            _client.Disconnected += () => _mainThreadQueue.Enqueue(() =>
            {
                var reason = _client != null ? _client.LastDisconnectReason : null;
                Debug.Log(string.Format("[Callem] Disconnected from server. Reason: {0}", reason ?? "unknown"));
                if (OnDisconnected != null) OnDisconnected.Invoke(reason ?? "Disconnected");
            });

            _client.Reconnecting += (attempt) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log(string.Format("[Callem] Reconnecting attempt {0}", attempt));
            });

            _client.AuthFailed += (reason) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.LogError("[Callem] Auth failed: " + reason);
                if (OnError != null) OnError.Invoke("Auth failed: " + reason);
            });

            _client.RoomJoined += (room) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Joined room: " + room);
            });

            _client.RoomLeft += (room) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Left room: " + room);
            });

            _client.PeerJoined += (pid) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Peer joined: " + pid);
                if (OnPeerJoined != null) OnPeerJoined.Invoke(pid);
            });

            _client.PeerLeft += (pid) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Peer left: " + pid);
                if (OnPeerLeft != null) OnPeerLeft.Invoke(pid);
            });

            _client.PeerSpeaking += (pid) => _mainThreadQueue.Enqueue(() =>
            {
                if (OnPeerSpeaking != null) OnPeerSpeaking.Invoke(pid);
            });

            _client.PeerStopped += (pid) => _mainThreadQueue.Enqueue(() =>
            {
                if (OnPeerStopped != null) OnPeerStopped.Invoke(pid);
            });

            _client.MicEnabled += () => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Microphone enabled");
            });

            _client.MicDisabled += () => _mainThreadQueue.Enqueue(() =>
            {
                Debug.Log("[Callem] Microphone disabled");
            });

            _client.Error += (ex) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.LogError("[Callem] Error: " + ex.Message);
                if (OnError != null) OnError.Invoke(ex.Message);
            });

            _client.StateChanged += (state) => _mainThreadQueue.Enqueue(() =>
            {
                if (OnStateChanged != null) OnStateChanged.Invoke((int)state);
            });

            _client.TransportDegraded += (reason) => _mainThreadQueue.Enqueue(() =>
            {
                Debug.LogWarning("[Callem] Transport degraded: " + reason);
                if (OnTransportDegraded != null) OnTransportDegraded.Invoke(reason);
            });

            _client.PeerMoved += (pid, px, py, pz) => _mainThreadQueue.Enqueue(() =>
            {
                if (OnPeerMoved != null) OnPeerMoved.Invoke(pid, px, py, pz);
            });
        }

        private void Start()
        {
            if (connectOnStart)
                Connect();
        }

        private void Update()
        {
            if (_client == null) return;

            // Dispatch queued events on Unity's main thread
            Action action;
            while (_mainThreadQueue.TryDequeue(out action))
            {
                if (action != null) action();
            }

            // Track peer activity for timeout
            CheckPeerTimeout();

            // Spatial placement only works if the listener keeps moving with the
            // player; every frame would spend the send budget on position frames.
            if (trackTransformPosition && enableSpatialAudio && _client.IsInRoom
                && Time.unscaledTime >= _nextPositionPublish)
            {
                _nextPositionPublish = Time.unscaledTime + Mathf.Max(0.02f, positionPublishInterval);
                var p = transform.position;
                _ = _client.SetLocalPositionAsync(p.x, p.y, p.z);
            }
        }

        private void OnDestroy()
        {
            if (_client != null)
            {
                _client.Dispose();
                _client = null;
            }
        }

        // ── Public API ──────────────────────────────────────────

        /// <summary>Connect to the server (lobby first, then JoinRoom to enter a room).</summary>
        public void Connect()
        {
            if (_client == null) return;

            // The browser player has no System.Net sockets, no capture threads and an
            // inert Microphone API, so voice cannot work here at all. Say it once,
            // with the reason, instead of failing opaquely inside ConnectAsync.
            if (Application.platform == RuntimePlatform.WebGLPlayer)
            {
                Debug.LogError("[Callem] " + Cloudfort.Callum.CallumClient.UnsupportedPlatformMessage);
                return;
            }

            if (_client.IsConnected || _client.State == VoiceClientState.Connecting || _client.State == VoiceClientState.Reconnecting)
            {
                Debug.Log("[Callem] Connect() ignored — connection already active (state=" + _client.State + ")");
                return;
            }
            // A sign-in after Awake may have stored a credential worth more
            // than the one this component was created with.
            _client.Config.Server = EffectiveServer;
            _client.Config.ApiKey = EffectiveApiKey;

            Debug.Log("[Callem] Connect() called. Current state: " + _client.State);
            _client.ConnectAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception != null ? (t.Exception.InnerException ?? t.Exception) : new Exception("Connect failed");
                    _mainThreadQueue.Enqueue(() =>
                    {
                        Debug.LogError("[Callem] Connect failed: " + ex.Message);
                        if (OnError != null) OnError.Invoke(ex.Message);
                    });
                }
            });
        }

        /// <summary>Disconnect from the server.</summary>
        public void Disconnect()
        {
            if (_client == null) return;
            _client.Disconnect();
        }

        /// <summary>Join (or switch to) a room.</summary>
        public void JoinRoom(string room)
        {
            if (_client == null) return;
            _client.JoinRoomAsync(room).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception != null ? (t.Exception.InnerException ?? t.Exception) : new Exception("JoinRoom failed");
                    _mainThreadQueue.Enqueue(() =>
                    {
                        Debug.LogError("[Callem] JoinRoom failed: " + ex.Message);
                        if (OnError != null) OnError.Invoke(ex.Message);
                    });
                }
            });
        }

        /// <summary>Leave the current room without disconnecting.</summary>
        public void LeaveRoom()
        {
            if (_client == null) return;
            _client.LeaveRoomAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception != null ? (t.Exception.InnerException ?? t.Exception) : new Exception("LeaveRoom failed");
                    _mainThreadQueue.Enqueue(() => Debug.LogError("[Callem] LeaveRoom failed: " + ex.Message));
                }
            });
        }

        /// <summary>Enable the microphone (starts capturing audio).</summary>
        public void StartMicrophone(string deviceName = null)
        {
            if (_client == null) return;
            _client.EnableMicAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception != null ? (t.Exception.InnerException ?? t.Exception) : new Exception("EnableMic failed");
                    _mainThreadQueue.Enqueue(() =>
                    {
                        Debug.LogWarning("[Callem] EnableMic failed: " + ex.Message);
                        if (OnError != null) OnError.Invoke(ex.Message);
                    });
                }
            });
        }

        /// <summary>Disable the microphone (stops capturing audio).</summary>
        public void StopMicrophone()
        {
            if (_client == null) return;
            _client.DisableMic();
        }

        /// <summary>Enable speaker output.</summary>
        public void EnableSpeaker()
        {
            if (_client != null) _client.EnableSpeaker();
        }

        /// <summary>Disable speaker output.</summary>
        public void DisableSpeaker()
        {
            if (_client != null) _client.DisableSpeaker();
        }

        /// <summary>Set playback volume (0.0 = silent, 1.0 = full, up to 2.0 for boost).</summary>
        public void SetVolume(float volume)
        {
            if (_audioEngine != null) _audioEngine.SetPlaybackVolume(volume);
        }

        /// <summary>Get available microphone devices.</summary>
        public static string[] GetMicrophoneDevices()
        {
            return Microphone.devices;
        }

        /// <summary>
        /// Publish where this listener sits so remote peers are placed by distance
        /// and azimuth. Only meaningful while <see cref="enableSpatialAudio"/> is on.
        /// </summary>
        public void SetLocalPosition(float x, float y, float z, float gain = 1f)
        {
            if (_client != null) _ = _client.SetLocalPositionAsync(x, y, z, gain);
        }

        /// <summary>Refresh <see cref="LatencyMilliseconds"/> with a real round trip.</summary>
        public void MeasureLatency()
        {
            if (_client != null) _ = _client.MeasureLatencyAsync();
        }

        /// <summary>
        /// Open or close the transmit-side noise gate: mute-equivalent for the
        /// encoder, without touching the capture device.
        /// </summary>
        public void SetNoiseGateEnabled(bool enabled)
        {
            if (_client != null) _client.SetNoiseGateEnabled(enabled);
        }

        /// <summary>
        /// Flip the audio data plane between UDP and WebSocket/TCP from a script — the same
        /// enum the Inspector's <b>Transport Mode</b> dropdown shows. It writes the live
        /// configuration, so the change takes hold on the next join (and on the relay's next
        /// token renewal) and never tears a running session down by itself: the plane already
        /// carrying audio keeps carrying it until the channel is rebuilt.
        /// </summary>
        /// <param name="mode">
        /// <c>Auto</c> — UDP when the relay offers a token, silent WebSocket fallback;
        /// <c>WebSocket</c> — never open a UDP socket; <c>Udp</c> — UDP required, no audio over
        /// the control connection, and a missing plane raises <see cref="OnTransportDegraded"/>.
        /// </param>
        /// <param name="newUdpHostOverride">
        /// Pin the UDP host (the raw public IP, when the control plane is proxied). Null or
        /// empty = the host the relay advertises.
        /// </param>
        /// <param name="newUdpPortOverride">Pin the UDP port; 0 = the advertised port.</param>
        public void SetTransportMode(TransportMode mode, string newUdpHostOverride = null, int newUdpPortOverride = 0)
        {
            transportMode = mode;
            udpHostOverride = newUdpHostOverride ?? "";
            udpPortOverride = newUdpPortOverride > 0 ? newUdpPortOverride : 0;

            if (_client == null) return;
            _client.Config.TransportMode = mode;
            _client.Config.UdpHostOverride = string.IsNullOrEmpty(udpHostOverride) ? "" : udpHostOverride.Trim();
            _client.Config.UdpPortOverride = udpPortOverride;
        }

        /// <summary>Set the peer ID at runtime.</summary>
        public void SetPeerId(string newPeerId)
        {
            peerId = newPeerId;
            if (_client != null) _client.Config.PeerId = newPeerId;
        }

        /// <summary>Set the server address at runtime, overriding storage.</summary>
        public void SetServerAddress(string address)
        {
            _assignedServer = address;
            if (_client != null) _client.Config.Server = EffectiveServer;
        }

        /// <summary>
        /// Set the API key at runtime, overriding storage and the Inspector.
        /// Normal play should let the app server deliver the key instead: it is
        /// then absent from the build and rotatable without shipping one.
        /// </summary>
        public void SetApiKey(string key)
        {
            _assignedApiKey = key;
            if (_client != null) _client.Config.ApiKey = EffectiveApiKey;
        }

        // ── Internal ────────────────────────────────────────────

        private void CheckPeerTimeout()
        {
            // Accepted packets update the client's monotonic clock directly, without per-packet events.
            // The client removes membership, speaking state, and playback together on this thread.
            if (_client != null) _client.PruneInactivePeers(peerTimeoutSeconds);
        }
    }

    // ── UnityEvent definitions ──────────────────────────────────

    [System.Serializable] public class CallemConnectedEvent : UnityEngine.Events.UnityEvent { }
    [System.Serializable] public class CallemDisconnectedEvent : UnityEngine.Events.UnityEvent<string> { }
    [System.Serializable] public class CallemPeerEvent : UnityEngine.Events.UnityEvent<string> { }
    [System.Serializable] public class CallemAudioEvent : UnityEngine.Events.UnityEvent<string, byte[]> { }
    [System.Serializable] public class CallemErrorEvent : UnityEngine.Events.UnityEvent<string> { }
    [System.Serializable] public class CallemStateEvent : UnityEngine.Events.UnityEvent<int> { }
    [System.Serializable] public class CallemPeerMoveEvent : UnityEngine.Events.UnityEvent<string, float, float, float> { }

    // ── Enums ───────────────────────────────────────────────────

    public enum TransportType
    {
        WebSocket = 0,
        UDP = 1
    }
}
