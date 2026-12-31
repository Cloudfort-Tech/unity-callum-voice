using System;
using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Callum.Voice.Wire;

namespace Callum.Voice
{
    /// <summary>
    /// Cross-platform voice-chat client.
    /// Connects to the Go voice service over WebSocket, captures microphone audio
    /// via a platform-specific <see cref="IAudioEngine"/>, and plays back remote peer audio.
    /// </summary>
    public sealed class VoiceClient : IDisposable
    {
        // ── Constants ───────────────────────────────────────────────
        private const int SpeakingThresholdCheckMs = 80;
        private const double SpeakingRmsThreshold = 0.012;
        private const int PeerRingCapacity = 96_000; // ~2 s at 48 kHz

        // ── Config & state ──────────────────────────────────────────
        private readonly VoiceConfig _config;
        private readonly IAudioEngine _audio;
        private readonly SynchronizationContext _context;
        private readonly int _ownerThread;
        private readonly object _peerLock = new object();
        private volatile Session _session;
        private CancellationTokenSource _lifetime;
        private Task _connectTask;
        private volatile VoiceClientState _state = VoiceClientState.Disconnected;
        private string _currentRoom;
        private string _desiredRoom;
        private int _roomVersion;
        private int _micVersion;
        private int _generation;
        private volatile bool _disposed;
        private volatile bool _micEnabled;
        // The mic was live when the connection dropped, so it comes back with the room.
        private bool _restoreMic;
        // UnityAudioEngine builds its mobile backend with the loudspeaker already chosen
        // (_speakerphoneOn = true), so the client starts in that state: a false default made
        // IsSpeakerEnabled() contradict what the user hears, and the first ToggleSpeaker() tap
        // enabled a route the phone was already on — nothing changed audibly.
        private bool _speakerEnabled = true;
        private string _lastDisconnectReason;
        private int _speakingCheckPending;
        private VoiceChannelV2 _v2;                                // v2 data plane of the current session (accessed via Volatile)
        private readonly ConcurrentDictionary<string, PeerPosition> _peerPositions = new ConcurrentDictionary<string, PeerPosition>();
        private const int OperationTimeoutMs = 15000;
        private const int SendTimeoutMs = 5000;
        // ~60-80 ms of captured voice (four 15-20 ms frames) that a send stall may
        // delay before the oldest frame is replaced. Bounded so a long outage cannot
        // pile up stale audio ahead of live speech.
        private const int PendingAudioFrames = 4;
        private const int MaxMessageBytes = 256 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // ── Peer tracking ───────────────────────────────────────────
        private readonly ConcurrentDictionary<string, PeerState> _peers = new ConcurrentDictionary<string, PeerState>();
        private Timer _speakingTimer;

        // ── Events ──────────────────────────────────────────────────
        public event Action Connected;
        public event Action Disconnected;
        public event Action<int> Reconnecting;
        public event Action<string> AuthFailed;
        public event Action<string> RoomJoined;
        public event Action<string> RoomLeft;
        public event Action<string> PeerJoined;
        public event Action<string> PeerLeft;
        public event Action<string> PeerSpeaking;
        public event Action<string> PeerStopped;
        public event Action MicEnabled;
        public event Action MicDisabled;
        public event Action SpeakerEnabled;
        public event Action SpeakerDisabled;
        public event Action<Exception> Error;
        public event Action<VoiceClientState> StateChanged;
        /// <summary>The v2 upgrade or the UDP data plane did not come up; audio continues over WebSocket.</summary>
        public event Action<string> TransportDegraded;
        /// <summary>A remote peer reported a new position in the spatial field.</summary>
        public event Action<string, float, float, float> PeerMoved;

        // ── Properties ──────────────────────────────────────────────
        public VoiceClientState State => _state;
        public bool IsConnected => _state == VoiceClientState.Connected || _state == VoiceClientState.InRoom;
        /// <summary>A room is joined, being joined, or will be rejoined after a reconnect.</summary>
        internal bool HasRoom => _desiredRoom != null;
        public bool IsInRoom => _state == VoiceClientState.InRoom;
        public bool IsMicEnabled => _micEnabled;
        public bool IsSpeakerEnabled => _speakerEnabled;
        public string CurrentRoom => _currentRoom;
        public VoiceConfig Config => _config;
        public string LastDisconnectReason => _lastDisconnectReason;

        /// <summary>"udp" once the authenticated data plane is bound, otherwise "websocket".</summary>
        public string Transport => _v2 != null ? _v2.TransportName : "websocket";

        /// <summary>The codec the room pinned us to: "opus" or "pcm16".</summary>
        public string AudioCodec => _v2 != null ? _v2.CodecName : "pcm16";

        /// <summary>Round-trip time measured on whichever plane carries audio.</summary>
        public TimeSpan Latency => _v2 != null ? _v2.Latency : TimeSpan.Zero;

        /// <summary>True while voice datagrams flow over the authenticated UDP channel.</summary>
        public bool IsUsingUdp => _v2 != null && _v2.HasUdp;

        /// <summary>
        /// Audio frames the client refused to put on the WebSocket control connection because
        /// <see cref="VoiceConfig.TransportMode"/> required UDP and none was up. Non-zero on a
        /// UDP-only session means "the transport, not the microphone" — see
        /// <see cref="TransportDegraded"/> for the reason.
        /// </summary>
        public long FramesRefused => _v2 != null ? _v2.FramesRefused : 0;

        /// <summary>Last captured microphone level (0–1) as seen by the noise gate.</summary>
        public double MicrophoneLevel => _v2 != null ? _v2.Gate.LastLevel : 0;

        /// <summary>Audio frames the sequence numbers say never arrived, across all peers.</summary>
        public long PacketsLost => _v2 != null ? _v2.PacketsLost : 0;

        /// <summary>Gap frames the decoder filled, from in-band FEC where the sender carried it.</summary>
        public long FramesConcealed => _v2 != null ? _v2.FramesConcealed : 0;

        /// <summary>Arriving packets the codec could not read at all — counted, never fatal to the stream.</summary>
        public long CorruptFrames => _v2 != null ? _v2.CorruptFrames : 0;

        private long _framesReceived;
        private long _lastFrameTicks;

        /// <summary>
        /// Audio frames handed to playback since this client was created, on whichever
        /// carrier is running. Counted at the one funnel every inbound path passes
        /// through, so a frame that failed to decode is not silently included.
        /// </summary>
        public long FramesReceived { get { return Interlocked.Read(ref _framesReceived); } }

        /// <summary>
        /// When the last inbound audio frame arrived, or null if none ever did. Compared
        /// against a timer this separates a dead receive path from an idle room — the two
        /// are indistinguishable from the speaking events alone.
        /// </summary>
        public DateTime? LastFrameAt
        {
            get
            {
                long ticks = Interlocked.Read(ref _lastFrameTicks);
                return ticks == 0 ? (DateTime?)null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        /// <summary>Thread-safe snapshot of current peer IDs.</summary>
        public string[] Peers
        {
            get
            {
                var keys = _peers.Keys;
                var arr = new string[keys.Count];
                keys.CopyTo(arr, 0);
                return arr;
            }
        }

        // ────────────────────────────────────────────────────────────
        // Constructor
        // ────────────────────────────────────────────────────────────

        public VoiceClient(VoiceConfig config, IAudioEngine audioEngine)
        {
            _config = config ?? throw new ArgumentNullException("config");
            _audio = audioEngine ?? throw new ArgumentNullException("audioEngine");
            _context = SynchronizationContext.Current
                ?? throw new InvalidOperationException("Create VoiceClient on the Unity main thread with an active SynchronizationContext.");
            _ownerThread = Thread.CurrentThread.ManagedThreadId;
            _audio.AudioCaptured += OnAudioCaptured;
            _audio.ErrorOccurred += OnAudioError;
        }

        // ────────────────────────────────────────────────────────────
        // Connection
        // ────────────────────────────────────────────────────────────

        public Task ConnectAsync(CancellationToken ct = default)
        {
            EnsureOwnerThread();
            if (IsConnected) return Task.CompletedTask;
            if (_lifetime != null) return _connectTask;
            ct.ThrowIfCancellationRequested();

            ++_generation;
            _restoreMic = false;
            var lifetime = new CancellationTokenSource();
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _lifetime = lifetime;
            _connectTask = connected.Task;
            SetState(VoiceClientState.Connecting);
            _ = RunConnectionAsync(lifetime, connected, ct);
            return _connectTask;
        }

        private async Task RunConnectionAsync(CancellationTokenSource lifetime, TaskCompletionSource<bool> connected, CancellationToken connectToken)
        {
            var ct = lifetime.Token;
            // The caller's token limits this connect, not the life of the connection it opens.
            var connectLimit = connectToken.Register(lifetime.Cancel);
            bool everConnected = false;
            int attempt = 0;
            int maxAttempts = Math.Max(0, _config.MaxReconnectAttempts);
            var delay = TimeSpan.FromMilliseconds(Math.Max(0, Math.Min(int.MaxValue, _config.ReconnectDelay.TotalMilliseconds)));
            try
            {
                while (ReferenceEquals(_lifetime, lifetime) && !ct.IsCancellationRequested)
                {
                    if (attempt > 0)
                    {
                        if (!_config.AutoReconnect) break;
                        SetState(VoiceClientState.Reconnecting);
                        int announcedAttempt = attempt;
                        Post(() => Reconnecting?.Invoke(announcedAttempt));
                        await Task.Delay(delay, ct);
                        if (!ReferenceEquals(_lifetime, lifetime) || !_config.AutoReconnect) break;
                    }

                    var session = new Session(ct);
                    lock (_peerLock) _session = session;
                    if (_config.UseProtocolV2) AttachChannel(session);
                    ReceiveExit exit = null;
                    try
                    {
                        var channel = session.Channel;
                        var url = string.Format("{0}://{1}/ws?room=__lobby__&peer={2}&api_key={3}{4}",
                            ResolveScheme(), _config.Server, Uri.EscapeDataString(_config.PeerId), Uri.EscapeDataString(_config.ApiKey),
                            channel == null ? string.Empty : channel.QueryParams);
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                        {
                            timeout.CancelAfter(OperationTimeoutMs);
                            await session.Socket.ConnectAsync(new Uri(url), timeout.Token);
                        }
                        if (!IsCurrent(session)) break;
                        everConnected = true;
                        connectLimit.Dispose();
                        SetState(VoiceClientState.Connected);
                        Post(() => { if (IsCurrent(session)) Connected?.Invoke(); });
                        connected.TrySetResult(true);
                        session.ReceiveTask = Task.Run(() => ReceiveLoopAsync(session));
                        if (_desiredRoom != null)
                            await ApplyRoomAsync(session, _desiredRoom, _roomVersion);
                        exit = await session.ReceiveTask;
                    }
                    catch (Exception ex)
                    {
                        if (!ct.IsCancellationRequested && ReferenceEquals(_lifetime, lifetime))
                        {
                            exit = new ReceiveExit { Reason = "Connection failed: " + ex.GetType().Name, Error = ex };
                            if (!everConnected) connected.TrySetException(ex);
                        }
                    }
                    finally
                    {
                        // Only the owning lifecycle may detach playback or the active session.
                        if (ReferenceEquals(_session, session))
                        {
                            if (_micEnabled) _restoreMic = true;
                            Cleanup(session);
                        }
                        else session.Stop();
                    }

                    // Teardown may still be draining receive; room choices must remain deferred, not target a null socket.
                    if (ReferenceEquals(_lifetime, lifetime) && everConnected && !ct.IsCancellationRequested
                        && _config.AutoReconnect && attempt < maxAttempts && !IsRefusedKey(exit))
                        SetState(VoiceClientState.Reconnecting);
                    if (session.ReceiveTask != null)
                    {
                        var received = await session.ReceiveTask;
                        if (received.Status.HasValue || exit == null) exit = received;
                    }
                    if (!ReferenceEquals(_lifetime, lifetime)) return;
                    if (session.SendFailure != null && !IsRefusedKey(exit))
                        exit = new ReceiveExit { Reason = "Send failed: " + session.SendFailure.GetType().Name, Error = session.SendFailure };
                    _lastDisconnectReason = ct.IsCancellationRequested ? "cancelled" : exit?.Reason ?? "connection ended";
                    if (everConnected) Post(() => Disconnected?.Invoke());
                    if (exit?.Error != null) RaiseError(exit.Error);
                    if (IsRefusedKey(exit))
                    {
                        string reason = exit.Reason;
                        Post(() => AuthFailed?.Invoke(reason));
                        break;
                    }
                    // A reconnect budget belongs to this explicit Connect, not each handshake.
                    if (!everConnected || ct.IsCancellationRequested || !_config.AutoReconnect || attempt >= maxAttempts) break;
                    ++attempt;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ReferenceEquals(_lifetime, lifetime)) RaiseError(ex);
                connected.TrySetException(ex);
            }
            finally
            {
                connectLimit.Dispose();
                connected.TrySetCanceled();
                if (ReferenceEquals(_lifetime, lifetime))
                {
                    _lifetime = null;
                    SetState(VoiceClientState.Disconnected);
                }
                lifetime.Dispose();
            }
        }

        // The relay refuses a key either in the upgrade (401 or 403, which ClientWebSocket
        // reports only in words) or by closing with a policy violation. Retrying cannot help.
        private static bool IsRefusedKey(ReceiveExit exit)
        {
            if (exit == null) return false;
            if (exit.Status == WebSocketCloseStatus.PolicyViolation) return true;
            return exit.Error is WebSocketException
                && (exit.Error.Message.Contains("'401'") || exit.Error.Message.Contains("'403'"));
        }

        public void Disconnect()
        {
            EnsureOwnerThread();
            ++_generation;
            _restoreMic = false;
            _desiredRoom = null;
            ++_roomVersion;
            var lifetime = _lifetime;
            _lifetime = null;
            lifetime?.Cancel();
            Cleanup(_session);
            _lastDisconnectReason = "manual disconnect";
            SetState(VoiceClientState.Disconnected);
            Post(() => Disconnected?.Invoke());
        }

        // ────────────────────────────────────────────────────────────
        // Room management
        // ────────────────────────────────────────────────────────────

        public async Task JoinRoomAsync(string roomId)
        {
            EnsureOwnerThread();
            if (string.IsNullOrEmpty(roomId) || StrictUtf8.GetByteCount(roomId) > 255)
                throw new ArgumentException("Room ID must contain 1 to 255 UTF-8 bytes.", nameof(roomId));
            if (!IsConnected && _state != VoiceClientState.Reconnecting)
                throw new InvalidOperationException("Not connected");
            if (roomId != _desiredRoom) _restoreMic = false;
            _desiredRoom = roomId;
            int version = ++_roomVersion;
            ClearRoom();
            if (IsConnected) await ApplyRoomAsync(_session, roomId, version);
        }

        private async Task ApplyRoomAsync(Session session, string roomId, int version)
        {
            await session.RoomGate.WaitAsync(session.Token);
            try
            {
                if (!IsCurrent(session) || version != _roomVersion) return;
                // Start playback engine so we can receive audio
                _audio.StartPlayback();

                // Tell the server we are joining (JSON text message)
                var channel = session.Channel;
                if (channel != null) { channel.SetRoom(roomId); channel.ClearPeers(); }
                string json = "{\"type\":\"join\",\"room\":\"" + EscapeJson(roomId)
                            + "\",\"peer\":\"" + EscapeJson(_config.PeerId)
                            + "\",\"sampleRate\":" + _audio.SampleRate
                            + (channel == null ? string.Empty
                                : ",\"proto\":2"
                                + ",\"codec\":\"" + channel.WantedCodecName + "\""
                                + ",\"frame_ms\":" + _config.OpusFrameMilliseconds
                                + ",\"spatial\":" + (_config.EnableSpatialAudio ? "true" : "false"))
                            + "}";
                await SendTextAsync(session, json);
                if (channel != null)
                {
                    // Declares v2 intent so the relay pins the room codec and hands
                    // out the UDP token; a refusal leaves us on legacy PCM.
                    try { await channel.AnnounceAsync(text => SendTextAsync(session, text)); }
                    catch (Exception ex) { ReportSendFailure(session, ex); }
                    _ = WatchV2HandshakeAsync(session, channel);
                }
                if (!IsCurrent(session) || version != _roomVersion) return;
                lock (_peerLock) _currentRoom = roomId;
                SetState(VoiceClientState.InRoom);
                _speakingTimer?.Dispose();
                _speakingTimer = new Timer(CheckSpeaking, session, SpeakingThresholdCheckMs, SpeakingThresholdCheckMs);
                Post(() => { if (IsCurrent(session) && version == _roomVersion) RoomJoined?.Invoke(roomId); });
                if (_restoreMic) _ = RestoreMicAsync();
            }
            catch
            {
                if (IsCurrent(session) && version == _roomVersion) ClearRoom();
                throw;
            }
            finally { session.RoomGate.Release(); }
        }

        private async Task RestoreMicAsync()
        {
            _restoreMic = false;
            try { await EnableMicAsync(); }
            catch (Exception ex) { RaiseError(ex); }
        }

        public Task LeaveRoomAsync()
        {
            EnsureOwnerThread();
            _restoreMic = false;
            _desiredRoom = null;
            int version = ++_roomVersion;
            bool wasInRoom = IsInRoom;
            ClearRoom();
            return wasInRoom && IsConnected ? SendLeaveAsync(_session, version) : Task.CompletedTask;
        }

        // Without this the relay keeps the seat and goes on sending the room's audio.
        private async Task SendLeaveAsync(Session session, int version)
        {
            try
            {
                await session.RoomGate.WaitAsync(session.Token);
                try
                {
                    // A newer join already moved this peer on the relay.
                    if (IsCurrent(session) && version == _roomVersion)
                        await SendTextAsync(session, "{\"type\":\"leave\"}");
                }
                finally { session.RoomGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ReportSendFailure(session, ex); }
        }

        /// <summary>
        /// The relay refused a join (room full, room limit of the plan). The client is already
        /// "in" that room locally, so undo it instead of leaving the game in a silent room.
        /// </summary>
        private bool HandleJoinRefused(Session session, string json)
        {
            if (json.IndexOf("\"error\"", StringComparison.Ordinal) < 0) return false;
            var msg = JsonFlat.Parse(json);
            if (!msg.IsValid || msg.GetString("type") != "error" || msg.GetString("request") != "join") return false;

            string room = msg.GetString("room");
            string reason = msg.GetString("error") ?? "refused";
            Post(() =>
            {
                if (!IsCurrent(session)) return;
                if (room == _desiredRoom) _ = LeaveRoomAsync();
                RaiseError(new InvalidOperationException("Could not join room '" + room + "': " + reason));
            });
            return true;
        }

        // ────────────────────────────────────────────────────────────
        // Microphone control
        // ────────────────────────────────────────────────────────────

        public async Task EnableMicAsync()
        {
            EnsureOwnerThread();
            if (_micEnabled) return;
            if (!IsInRoom) throw new InvalidOperationException("Must be in a room to enable mic");
            var session = _session;
            int roomVersion = _roomVersion;
            int micVersion = ++_micVersion;
            var granted = await _audio.RequestMicrophonePermission();
            if (!IsCurrent(session) || !IsInRoom || roomVersion != _roomVersion || micVersion != _micVersion) return;
            if (!granted) throw new UnauthorizedAccessException("Microphone permission denied");
            _audio.StartCapture();
            _micEnabled = true;
            Post(() => MicEnabled?.Invoke());
        }

        public void DisableMic()
        {
            EnsureOwnerThread();
            _restoreMic = false;
            StopMic();
        }

        public async Task<bool> ToggleMicAsync()
        {
            if (_micEnabled) { DisableMic(); return false; }
            await EnableMicAsync();
            return _micEnabled;
        }

        // ────────────────────────────────────────────────────────────
        // Speaker control
        // ────────────────────────────────────────────────────────────

        public void EnableSpeaker()
        {
            EnsureOwnerThread();
            if (_speakerEnabled) return;
            _speakerEnabled = true;
            _audio.SetSpeakerphoneOn(true);
            Post(() => SpeakerEnabled?.Invoke());
        }

        public void DisableSpeaker()
        {
            EnsureOwnerThread();
            if (!_speakerEnabled) return;
            _speakerEnabled = false;
            _audio.SetSpeakerphoneOn(false);
            Post(() => SpeakerDisabled?.Invoke());
        }

        public bool ToggleSpeaker()
        {
            if (_speakerEnabled) { DisableSpeaker(); return false; }
            EnableSpeaker();
            return true;
        }

        // ────────────────────────────────────────────────────────────
        // WebSocket receive loop
        // ────────────────────────────────────────────────────────────

        private async Task<ReceiveExit> ReceiveLoopAsync(Session session)
        {
            // One bounded assembly buffer per socket, reused for binary and ignored text messages.
            var buffer = new byte[MaxMessageBytes + 1];
            try
            {
                while (!session.Token.IsCancellationRequested && session.Socket.State == WebSocketState.Open)
                {
                    int length = 0;
                    WebSocketMessageType? messageType = null;
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await session.Socket.ReceiveAsync(
                            new ArraySegment<byte>(buffer, length, buffer.Length - length), session.Token).ConfigureAwait(false);
                        // A close can interrupt any fragmented message, including text.
                        if (result.MessageType == WebSocketMessageType.Close)
                            return new ReceiveExit
                            {
                                Status = result.CloseStatus,
                                Reason = string.Format("server close: code={0} reason={1}", result.CloseStatus, result.CloseStatusDescription ?? "(none)")
                            };
                        if (messageType.HasValue && messageType.Value != result.MessageType)
                            throw new InvalidDataException("Message type changed within a fragmented voice message.");
                        messageType = result.MessageType;
                        length += result.Count;
                        if (length > MaxMessageBytes) throw new InvalidDataException("Voice message exceeds the receive limit.");
                    } while (!result.EndOfMessage);
                    if (messageType == WebSocketMessageType.Binary) HandleBinaryMessage(session, buffer, length);
                    else if (messageType == WebSocketMessageType.Text) HandleControlText(session, buffer, length);
                }
                return new ReceiveExit { Reason = "socket closed" };
            }
            catch (OperationCanceledException) { return new ReceiveExit { Reason = "cancelled" }; }
            catch (Exception ex)
            {
                return new ReceiveExit { Reason = "Receive failed: " + ex.GetType().Name, Error = ex };
            }
        }

        // ────────────────────────────────────────────────────────────
        // Control (text) messages
        // ────────────────────────────────────────────────────────────

        private void HandleControlText(Session session, byte[] buffer, int length)
        {
            if (!IsCurrent(session) || length <= 0 || length > MaxMessageBytes) return;
            string json;
            try { json = StrictUtf8.GetString(buffer, 0, length); }
            catch (DecoderFallbackException) { return; }

            // The v2 channel owns udp_token / hello_ack / pong / error frames.
            if (HandleJoinRefused(session, json)) return;
            var channel = session.Channel;
            if (channel != null && channel.OnControlText(json)) return;

            var msg = JsonFlat.Parse(json);
            if (!msg.IsValid) return;
            string type = msg.GetString("type");
            if (type != "peer_left" && type != "leave") return;

            string gone = msg.GetString("peer");
            if (string.IsNullOrEmpty(gone)) return;
            bool removed;
            lock (_peerLock)
            {
                if (!IsCurrent(session)) return;
                removed = RemovePeerLocked(gone);
            }
            if (removed) Post(() => PeerLeft?.Invoke(gone));
        }

        // Caller holds _peerLock. Returns false when the peer was already gone.
        private bool RemovePeerLocked(string peerId)
        {
            PeerState removed;
            if (!_peers.TryRemove(peerId, out removed)) return false;
            _audio.RemovePeer(peerId);
            PeerPosition stale;
            _peerPositions.TryRemove(peerId, out stale);
            if (_v2 != null) _v2.ForgetPeer(peerId);
            if (removed.JoinNotified) QueuePeerLeft(removed);
            return true;
        }

        // ────────────────────────────────────────────────────────────
        // Packet parsing – matches Go server format
        // [1B RoomLen][RoomID][1B PeerLen][PeerID][AudioData]
        // ────────────────────────────────────────────────────────────

        private void HandleBinaryMessage(Session session, byte[] data, int length)
        {
            // v2 frames are self-describing; anything else is a legacy v1 PCM packet.
            var channel = session.Channel;
            if (channel != null && channel.TryHandleBinary(data, 0, length)) return;

            if (length < 6) return;
            int roomLen = data[0];
            if (roomLen == 0 || length < 2 + roomLen) return;
            int peerLen = data[1 + roomLen];
            int audioOffset = 2 + roomLen + peerLen;
            int audioLen = length - audioOffset;
            if (peerLen == 0 || audioLen <= 0 || (audioLen & 1) != 0) return;

            string room;
            string peerId;
            try
            {
                room = StrictUtf8.GetString(data, 1, roomLen);
                peerId = StrictUtf8.GetString(data, 2 + roomLen, peerLen);
            }
            catch (DecoderFallbackException) { return; }

            lock (_peerLock)
            {
                if (!IsCurrent(session) || !IsInRoom || room != _currentRoom || peerId == _config.PeerId) return;
                // Convert PCM bytes → short[]
                var samples = new short[audioLen / 2];
                for (int i = 0; i < samples.Length; ++i)
                    samples[i] = unchecked((short)(data[audioOffset + i * 2] | (data[audioOffset + i * 2 + 1] << 8)));
                HandlePeerAudio(session, peerId, samples);
            }
        }

        private void HandlePeerAudio(Session session, string peerId, short[] samples)
        {
            // Caller holds _peerLock: playback removal and receive acceptance are atomic together.
            // Stamped first: this is the one funnel both inbound paths pass through (v1 PCM
            // and v2 Opus, over WebSocket or UDP), so a caller can tell "audio stopped
            // arriving" apart from "nobody is talking".
            Interlocked.Increment(ref _framesReceived);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            _audio.EnqueuePeerAudio(peerId, samples);
            PeerState peer;
            if (!_peers.TryGetValue(peerId, out peer))
            {
                peer = new PeerState(peerId);
                _peers[peerId] = peer;
                QueuePeerJoined(session, peer);
            }
            peer.Enqueue(samples);
            peer.LastHeardTicks = Stopwatch.GetTimestamp();
        }

        // ────────────────────────────────────────────────────────────
        // Protocol v2 (Opus + UDP + spatial)
        // ────────────────────────────────────────────────────────────

        private void AttachChannel(Session session)
        {
            var channel = new VoiceChannelV2(_config);
            channel.PcmReady += (peer, samples) => OnChannelAudio(session, peer, samples);
            channel.PeerPositionChanged += (peer, x, y, z) => OnPeerPosition(session, peer, x, y, z);
            channel.ChannelDegraded += reason => Post(() =>
            {
                if (IsCurrent(session)) TransportDegraded?.Invoke(reason);
            });
            channel.PeersAnnounced += peers => AnnouncePeers(session, peers);
            session.Channel = channel;
            Volatile.Write(ref _v2, channel);
            _peerPositions.Clear();
        }

        // Fires on the UDP or WebSocket receive thread; _peerLock keeps playback
        // removal and acceptance atomic, exactly as the v1 path does.
        private void OnChannelAudio(Session session, string peerId, short[] samples)
        {
            if (samples == null || samples.Length == 0) return;
            lock (_peerLock)
            {
                if (!IsCurrent(session) || !IsInRoom || peerId == _config.PeerId) return;
                HandlePeerAudio(session, peerId, ApplySpatialMix(peerId, samples));
            }
        }

        private void OnPeerPosition(Session session, string peerId, float x, float y, float z)
        {
            if (!IsCurrent(session) || string.IsNullOrEmpty(peerId)) return;
            _peerPositions[peerId] = new PeerPosition(x, y, z);
            Post(() => { if (IsCurrent(session)) PeerMoved?.Invoke(peerId, x, y, z); });
        }

        /// <summary>
        /// Place a peer's mono stream in the spatial field: distance decides the
        /// level, and the channel's field turns the published position into gains.
        /// </summary>
        private short[] ApplySpatialMix(string peerId, short[] samples)
        {
            var channel = Volatile.Read(ref _v2);
            if (!_config.EnableSpatialAudio || channel == null) return samples;

            PeerPosition pos;
            if (!_peerPositions.TryGetValue(peerId, out pos)) return samples;

            var gains = channel.GainsFor(pos.X, pos.Y, pos.Z);

            // An engine that mixes its own peers pans the stream in stereo; one that
            // hands output to a native voice session gets a software level instead.
            if (_audio is IPeerSpatialAudio panner && panner.TrySetPeerGains(peerId, gains.Left, gains.Right))
                return samples;

            float level = (gains.Left + gains.Right) * 0.5f;
            if (level >= 0.999f) return samples;

            var mixed = new short[samples.Length];
            if (level <= 0.001f) return mixed;
            for (int i = 0; i < samples.Length; ++i)
            {
                int v = (int)Math.Round(samples[i] * level);
                mixed[i] = (short)(v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v);
            }
            return mixed;
        }

        /// <summary>
        /// Publish where this listener sits in the room. Remote peers mix their
        /// voice against it, and peers closer than SpatialMinDistance are full level.
        /// </summary>
        public Task SetLocalPositionAsync(float x, float y, float z, float gain = 1f)
        {
            EnsureOwnerThread();
            var session = _session;
            var channel = session == null ? null : session.Channel;
            if (channel == null) return Task.CompletedTask;
            return channel.PublishPositionAsync(x, y, z, gain, bytes => SendBinaryAsync(session, bytes));
        }

        /// <summary>Measure round-trip time on whichever plane currently carries audio.</summary>
        public Task MeasureLatencyAsync()
        {
            EnsureOwnerThread();
            var session = _session;
            var channel = session == null ? null : session.Channel;
            if (channel == null) return Task.CompletedTask;
            return channel.MeasureLatencyAsync(text => SendTextAsync(session, text));
        }

        /// <summary>Turn the transmit-side noise gate on or off at runtime.</summary>
        public void SetNoiseGateEnabled(bool enabled)
        {
            var channel = Volatile.Read(ref _v2);
            if (channel != null) channel.Gate.Enabled = enabled;
        }

        // A relay that predates v2 answers nothing — no hello_ack, no udp token —
        // and the capture path silently stays on the legacy framing. Raise the
        // event once so a game can say why it is showing pcm16.
        async Task WatchV2HandshakeAsync(Session session, VoiceChannelV2 channel)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _config.UdpHandshakeTimeoutSeconds)), session.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            if (!IsCurrent(session) || channel.Active) return;
            Post(() =>
            {
                if (IsCurrent(session))
                    TransportDegraded?.Invoke("relay did not answer protocol v2 — voice uses legacy PCM framing");
            });
        }

        private struct PeerPosition
        {
            public readonly float X;
            public readonly float Y;
            public readonly float Z;
            public PeerPosition(float x, float y, float z) { X = x; Y = y; Z = z; }
        }

        /// <summary>
        /// Register the room members the relay named in its handshake or room-switch answer.
        /// A peer that has not spoken yet is still in the room, and a client that only lists
        /// the streams it can hear tells the player the call never connected.
        /// </summary>
        private void AnnouncePeers(Session session, string[] peerIds)
        {
            if (peerIds == null || peerIds.Length == 0) return;
            lock (_peerLock)
            {
                if (!IsCurrent(session)) return;
                foreach (var peerId in peerIds)
                {
                    if (string.IsNullOrEmpty(peerId) || peerId == _config.PeerId) continue;
                    PeerState known;
                    if (_peers.TryGetValue(peerId, out known)) continue;
                    var peer = new PeerState(peerId);
                    // Stamped as heard now: the relay never announces a departure, so an
                    // idle-peer timeout is the only eviction, and an announced peer that has
                    // not spoken yet must not be pruned the instant the game checks.
                    peer.LastHeardTicks = Stopwatch.GetTimestamp();
                    _peers[peerId] = peer;
                    QueuePeerJoined(session, peer);
                }
            }
        }

        private void QueuePeerJoined(Session session, PeerState peer)
        {
            // Isolated from the packet hot path so existing peers allocate no event closure.
            Post(() =>
            {
                PeerState current;
                if (!IsCurrent(session) || !_peers.TryGetValue(peer.PeerId, out current) || !ReferenceEquals(current, peer)) return;
                peer.JoinNotified = true;
                PeerJoined?.Invoke(peer.PeerId);
            });
        }

        // ────────────────────────────────────────────────────────────
        // Speaking detection
        // ────────────────────────────────────────────────────────────

        private void CheckSpeaking(object state)
        {
            var session = (Session)state;
            if (!IsCurrent(session) || Interlocked.CompareExchange(ref _speakingCheckPending, 1, 0) != 0) return;
            _context.Post(_ =>
            {
                try
                {
                    lock (_peerLock)
                    {
                        if (!IsCurrent(session) || !IsInRoom) return;
                        long now = Stopwatch.GetTimestamp();
                        foreach (var pair in _peers)
                        {
                            var peer = pair.Value;
                            double rms = SecondsSince(now, peer.LastHeardTicks) < 0.25 ? peer.ComputeRms() : 0;
                            bool speaking = rms > SpeakingRmsThreshold;
                            peer.RmsLevel = rms;
                            if (speaking == peer.IsSpeaking) continue;
                            peer.IsSpeaking = speaking;
                            Post(() =>
                            {
                                PeerState current;
                                if (!peer.JoinNotified || !_peers.TryGetValue(peer.PeerId, out current) || !ReferenceEquals(current, peer)) return;
                                if (peer.SpeakingNotified == speaking) return;
                                peer.SpeakingNotified = speaking;
                                if (speaking) PeerSpeaking?.Invoke(peer.PeerId);
                                else PeerStopped?.Invoke(peer.PeerId);
                            });
                        }
                    }
                }
                finally { Interlocked.Exchange(ref _speakingCheckPending, 0); }
            }, null);
        }

        internal void PruneInactivePeers(double timeoutSeconds)
        {
            EnsureOwnerThread();
            if (timeoutSeconds <= 0 || double.IsNaN(timeoutSeconds)) return;
            lock (_peerLock)
            {
                long now = Stopwatch.GetTimestamp();
                foreach (var pair in _peers)
                {
                    if (SecondsSince(now, pair.Value.LastHeardTicks) <= timeoutSeconds) continue;
                    RemovePeerLocked(pair.Key);
                }
            }
        }

        private static double SecondsSince(long now, long then) { return (now - then) / (double)Stopwatch.Frequency; }

        public bool IsPeerSpeaking(string peerId)
        {
            double level;
            return IsPeerSpeaking(peerId, out level);
        }

        public bool IsPeerSpeaking(string peerId, out double level)
        {
            lock (_peerLock)
            {
                PeerState peer;
                if (_peers.TryGetValue(peerId, out peer) && SecondsSince(Stopwatch.GetTimestamp(), peer.LastHeardTicks) < 0.25)
                {
                    level = peer.RmsLevel;
                    return peer.IsSpeaking;
                }
                level = 0;
                return false;
            }
        }

        // ────────────────────────────────────────────────────────────
        // Audio capture → WebSocket
        // ────────────────────────────────────────────────────────────

        private void OnAudioCaptured(short[] samples)
        {
            var session = _session;
            if (!_micEnabled || !IsInRoom || !IsCurrent(session) || session.SendFailure != null
                || samples == null || samples.Length == 0 || samples.Length > MaxMessageBytes / 2) return;

            // v2 owns the frame: the encoder turns one capture into one or more
            // packets, and each packet joins the same bounded queue as legacy PCM.
            var channel = session.Channel;
            if (channel != null && channel.Active)
            {
                _ = channel.SendCapturedAsync(samples,
                    bytes => { EnqueueCaptured(session, bytes); return Task.CompletedTask; });
                return;
            }

            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; ++i)
            {
                pcm[i * 2] = unchecked((byte)samples[i]);
                pcm[i * 2 + 1] = unchecked((byte)(samples[i] >> 8));
            }
            EnqueueCaptured(session, pcm);
        }

        private void EnqueueCaptured(Session session, byte[] packet)
        {
            if (packet.Length > MaxMessageBytes) return;
            // Keep a short send queue instead of deleting any frame that arrives while a
            // send is still in flight: one mobile network stall would otherwise chop the
            // talker's speech into pieces before the receiver ever sees it.
            session.PendingAudio.Enqueue(packet);
            // Past the margin, keep the newest speech and drop the stalest; live voice
            // outranks audio that has already fallen behind the conversation.
            byte[] stale;
            while (session.PendingAudio.Count > PendingAudioFrames && session.PendingAudio.TryDequeue(out stale)) { }
            if (Interlocked.Exchange(ref session.SenderActive, 1) == 0)
            {
                _ = SendCapturedLoopAsync(session);
            }
        }

        // ────────────────────────────────────────────────────────────
        // Send helpers
        // ────────────────────────────────────────────────────────────

        private async Task SendTextAsync(Session session, string text)
        {
            bool entered = false;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                {
                    timeout.CancelAfter(SendTimeoutMs);
                    await session.SendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                    entered = true;
                    if (!IsCurrent(session) || session.Socket.State != WebSocketState.Open)
                        throw new OperationCanceledException(session.Token);
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await session.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                ReportSendFailure(session, ex);
                throw;
            }
            finally { if (entered) session.SendGate.Release(); }
        }

        // Drains session.PendingAudio one packet at a time. The socket write is
        // serialised by SendGate, so the several packets of one capture stay in
        // order and never overlap a control write.
        private async Task SendCapturedLoopAsync(Session session)
        {
            try
            {
                while (true)
                {
                    byte[] bytes;
                    if (!session.PendingAudio.TryDequeue(out bytes)) break;
                    if (!IsCurrent(session) || session.SendFailure != null) break;
                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                        {
                            timeout.CancelAfter(SendTimeoutMs);
                            await session.SendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                            try
                            {
                                if (!IsCurrent(session) || session.Socket.State != WebSocketState.Open)
                                    throw new OperationCanceledException(session.Token);
                                await session.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
                            }
                            finally { session.SendGate.Release(); }
                        }
                    }
                    catch (Exception ex)
                    {
                        ReportSendFailure(session, ex);
                        break;
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref session.SenderActive, 0);
                // Audio captured while this loop was exiting needs a new owner; once the
                // session is gone there is nothing left to deliver the frames to.
                if (IsCurrent(session) && session.SendFailure == null
                    && session.PendingAudio.Count > 0 && Interlocked.Exchange(ref session.SenderActive, 1) == 0)
                {
                    _ = SendCapturedLoopAsync(session);
                }
                else
                {
                    byte[] discarded;
                    while (session.PendingAudio.TryDequeue(out discarded)) { }
                }
            }
        }

        private async Task SendBinaryAsync(Session session, byte[] bytes)
        {
            if (bytes.Length > MaxMessageBytes) return;
            bool entered = false;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                {
                    timeout.CancelAfter(SendTimeoutMs);
                    await session.SendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                    entered = true;
                    if (!IsCurrent(session) || session.Socket.State != WebSocketState.Open)
                        throw new OperationCanceledException(session.Token);
                    await session.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { ReportSendFailure(session, ex); }
            finally { if (entered) session.SendGate.Release(); }
        }

        private void ReportSendFailure(Session session, Exception error)
        {
            if (!IsCurrent(session) || Interlocked.CompareExchange(ref session.SendFailure, error, null) != null) return;
            Post(() => { if (ReferenceEquals(_session, session)) session.Stop(); });
        }

        // ────────────────────────────────────────────────────────────
        // Disconnect / reconnect handling
        // ────────────────────────────────────────────────────────────

        private bool IsCurrent(Session session)
        {
            return !_disposed && session != null && ReferenceEquals(_session, session) && !session.Token.IsCancellationRequested;
        }

        // ────────────────────────────────────────────────────────────
        // Cleanup
        // ────────────────────────────────────────────────────────────

        private void Cleanup(Session session)
        {
            lock (_peerLock)
            {
                if (!ReferenceEquals(_session, session)) return;
                _session = null;
            }
            if (session != null && ReferenceEquals(_v2, session.Channel)) Volatile.Write(ref _v2, null);
            session?.Stop();
            SetState(VoiceClientState.Disconnected);
            ClearRoom();
        }

        private void ClearRoom()
        {
            StopMic();
            _speakingTimer?.Dispose();
            _speakingTimer = null;
            string room;
            lock (_peerLock)
            {
                room = _currentRoom;
                _currentRoom = null;
                foreach (var pair in _peers) QueuePeerLeft(pair.Value);
                _peers.Clear();
                _audio.ClearPeers();
                _audio.StopPlayback();
                _peerPositions.Clear();
                var channel = Volatile.Read(ref _v2);
                if (channel != null) { channel.ClearPeers(); channel.SetRoom(string.Empty); }
            }
            if (IsConnected) SetState(VoiceClientState.Connected);
            if (room != null) Post(() => RoomLeft?.Invoke(room));
        }

        private void QueuePeerLeft(PeerState peer)
        {
            Post(() =>
            {
                if (!peer.JoinNotified) return;
                if (peer.SpeakingNotified)
                {
                    peer.SpeakingNotified = false;
                    PeerStopped?.Invoke(peer.PeerId);
                }
                PeerLeft?.Invoke(peer.PeerId);
            });
        }

        private void StopMic()
        {
            ++_micVersion;
            if (!_micEnabled) return;
            _micEnabled = false;
            _audio.StopCapture();
            // Muting must not leave queued speech to arrive afterwards.
            var session = _session;
            if (session != null)
            {
                byte[] discarded;
                while (session.PendingAudio.TryDequeue(out discarded)) { }
            }
            Post(() => MicDisabled?.Invoke());
        }

        // ────────────────────────────────────────────────────────────
        // Helpers
        // ────────────────────────────────────────────────────────────

        private string ResolveScheme()
        {
            // TLS is the default, not an afterthought: the advertised relay is served over
            // wss, and a client that silently tried ws:// first loses the connection to a
            // redirect or a handshake error that reads like a network outage.
            if (_config.UseTls == true) return "wss";
            if (_config.UseTls == false) return "ws";
            return DefaultsToTls(_config.Server) ? "wss" : "ws";
        }

        /// <summary>
        /// TLS unless the relay is local or a bare IP address, which cannot have a public
        /// certificate. The API key travels in the URL, so a named host must not default
        /// to plain text.
        /// </summary>
        internal static bool DefaultsToTls(string server)
        {
            string host = (server ?? string.Empty).Trim().ToLowerInvariant();
            int slash = host.IndexOf('/');
            if (slash >= 0) host = host.Substring(0, slash);
            if (host.StartsWith("[", StringComparison.Ordinal)) return false; // IPv6 literal
            int colon = host.IndexOf(':');
            if (colon >= 0) host = host.Substring(0, colon);
            return !(host.Length == 0 || host == "localhost" || host.EndsWith(".local", StringComparison.Ordinal)
                || System.Net.IPAddress.TryParse(host, out _));
        }

        private void SetState(VoiceClientState newState)
        {
            if (_state == newState) return;
            _state = newState;
            Post(() => StateChanged?.Invoke(newState));
        }

        private void EnsureOwnerThread()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoiceClient));
            if (Thread.CurrentThread.ManagedThreadId != _ownerThread || SynchronizationContext.Current != _context)
                throw new InvalidOperationException("Voice lifecycle methods must run on the creating Unity main thread.");
        }

        private void Post(Action action)
        {
            int generation = Volatile.Read(ref _generation);
            _context.Post(_ =>
            {
                if (!_disposed && generation == _generation) action();
            }, null);
        }

        private void OnAudioError(string message)
        {
            var session = _session;
            int micVersion = _micVersion;
            Post(() =>
            {
                // Native AEC/device failure stops capture. Keep the UI and retry state
                // consistent, without allowing an old callback to mute a new session.
                if (ReferenceEquals(_session, session) && micVersion == _micVersion) { _restoreMic = false; StopMic(); }
                Error?.Invoke(new Exception(message));
            });
        }

        private void RaiseError(Exception ex) { Post(() => Error?.Invoke(ex)); }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var escaped = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == '\\' || c == '"') escaped.Append('\\').Append(c);
                else if (c < ' ') escaped.Append("\\u").Append(((int)c).ToString("x4"));
                else escaped.Append(c);
            }
            return escaped.ToString();
        }

        public void Dispose()
        {
            if (_disposed) return;
            EnsureOwnerThread();
            Disconnect();
            _disposed = true;
            _audio.AudioCaptured -= OnAudioCaptured;
            _audio.ErrorOccurred -= OnAudioError;
        }

        private sealed class ReceiveExit
        {
            public string Reason;
            public WebSocketCloseStatus? Status;
            public Exception Error;
        }

        private sealed class Session
        {
            public readonly ClientWebSocket Socket = new ClientWebSocket();
            public readonly SemaphoreSlim SendGate = new SemaphoreSlim(1, 1);
            public readonly SemaphoreSlim RoomGate = new SemaphoreSlim(1, 1);
            public readonly CancellationToken Token;
            public Task<ReceiveExit> ReceiveTask;
            public Exception SendFailure;
            public VoiceChannelV2 Channel;   // v2 data plane, null when the config opts out
            // Captured packets waiting for the WebSocket, oldest first, bounded by
            // VoiceClient.PendingAudioFrames.
            public readonly ConcurrentQueue<byte[]> PendingAudio = new ConcurrentQueue<byte[]>();
            public int SenderActive;
            private readonly CancellationTokenSource _cancel;
            private int _stopped;

            public Session(CancellationToken lifetime)
            {
                Socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                // Bypass the system proxy: a VPN proxy can break the WebSocket upgrade.
                Socket.Options.Proxy = null;
                _cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                Token = _cancel.Token;
            }

            public void Stop()
            {
                if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
                _cancel.Cancel();
                byte[] discarded;
                while (PendingAudio.TryDequeue(out discarded)) { }
                Socket.Abort();
                Socket.Dispose();
                _cancel.Dispose();
                // The data plane dies with the connection: UDP socket, encoder and
                // per-peer decoders are all tied to this session's negotiation.
                var channel = Interlocked.Exchange(ref Channel, null);
                channel?.Dispose();
                // Gates are not disposed while old send/room continuations can still release them.
            }
        }

        // ────────────────────────────────────────────────────────────
        // Peer state (ring buffer + speaking detection)
        // ────────────────────────────────────────────────────────────

        private sealed class PeerState
        {
            private readonly short[] _ring = new short[PeerRingCapacity];
            private int _write;
            private int _length;
            private readonly object _lock = new object();

            public string PeerId { get; private set; }
            public bool IsSpeaking { get; set; }
            public double RmsLevel { get; set; }
            public long LastHeardTicks { get; set; }
            public bool JoinNotified { get; set; }
            public bool SpeakingNotified { get; set; }

            public PeerState(string peerId) { PeerId = peerId; }

            public void Enqueue(short[] samples)
            {
                lock (_lock)
                {
                    if (_length + samples.Length > PeerRingCapacity)
                    {
                        int drop = _length + samples.Length - PeerRingCapacity;
                        _length -= drop;
                    }
                    for (int i = 0; i < samples.Length; i++)
                    {
                        _ring[(_write + i) % PeerRingCapacity] = samples[i];
                    }
                    _write = (_write + samples.Length) % PeerRingCapacity;
                    _length += samples.Length;
                }
            }

            public double ComputeRms()
            {
                lock (_lock)
                {
                    int count = Math.Min(_length, 480); // ~10 ms at 48 kHz
                    if (count == 0) return 0;

                    double sum = 0;
                    int start = (_write - count + PeerRingCapacity) % PeerRingCapacity;
                    for (int i = 0; i < count; i++)
                    {
                        double v = _ring[(start + i) % PeerRingCapacity] / 32768.0;
                        sum += v * v;
                    }
                    return Math.Sqrt(sum / count);
                }
            }

            public void Clear()
            {
                lock (_lock) { _write = 0; _length = 0; IsSpeaking = false; RmsLevel = 0; }
            }
        }
    }
}
