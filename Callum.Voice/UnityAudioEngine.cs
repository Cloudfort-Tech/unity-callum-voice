using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Callum.Voice
{
    /// <summary>
    /// Unity audio engine implementing <see cref="IAudioEngine"/>.
    /// Android/iOS players use native full-duplex voice processing with mandatory AEC.
    /// Other supported Unity targets use raw Microphone capture (headphones recommended).
    /// <para>
    /// Mobile capture and playback share the native communication audio path.<br/>
    /// Desktop/editor playback uses an <see cref="AudioSource"/> and OnAudioFilterRead.
    /// Remote audio must never also play through Unity on mobile: VPIO needs its render reference.
    /// </para>
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(AudioSource))]
    public class UnityAudioEngine : MonoBehaviour, IAudioEngine, IPeerSpatialAudio
    {
        // ── Constants ─────────────────────────────────────────────

        private const int PeerRingCapacity = 96_000; // ~2 s at 48 kHz
        private const int SilentClipLength = 256;     // samples in the looped silent clip

        /// <summary>The one Update-sized ceiling described on <see cref="MobileCaptureBudgetSamples"/>.</summary>
        private const int MobileCaptureBudgetMilliseconds = 100;

        /// <summary>
        /// Samples one Update may pull from the native capture queue. The ceiling is half
        /// the platform queue, so a healthy frame takes only what actually arrived and
        /// only a stall longer than this skips speech instead of losing a slice every frame.
        /// </summary>
        internal static int MobileCaptureBudgetSamples(int sampleRate)
        {
            return sampleRate * MobileCaptureBudgetMilliseconds / 1000;
        }

        // ── Peer ring buffer (lock-based, safe for audio thread) ──

        private sealed class PeerRing
        {
            private readonly short[] _buf = new short[PeerRingCapacity];
            private readonly object _lock = new object();
            private readonly int _sampleRate, _prebufferSamples, _maxBufferedSamples;
            private int _read, _length, _underruns, _droppedSamples;
            private double _phase;
            private bool _playing, _discontinuity, _primed;
            private long _lastEnqueue;
            private float _fade, _fadeFrom, _lastOutput, _tailStart;
            private int _tailRemaining;
            // Per-peer placement in the listener's stereo image. Written from the
            // main thread, read by the audio thread; plain floats are atomic here.
            private float _gainL = 1f, _gainR = 1f;

            public PeerRing(int sampleRate, int bufferMilliseconds)
            {
                _sampleRate = sampleRate;
                _prebufferSamples = Math.Max(1, sampleRate * bufferMilliseconds / 1000);
                _maxBufferedSamples = Math.Min(PeerRingCapacity, sampleRate * 300 / 1000);
            }

            public void Enqueue(short[] samples)
            {
                lock (_lock)
                {
                    int count = Math.Min(samples.Length, _maxBufferedSamples);
                    int drop = Math.Max(0, _length + count - _maxBufferedSamples);
                    if (drop > 0 || count < samples.Length)
                    {
                        _read = (_read + drop) % PeerRingCapacity;
                        _length -= drop;
                        _droppedSamples += drop + samples.Length - count;
                        _phase = 0;
                        _discontinuity = true;
                    }
                    int write = (_read + _length) % PeerRingCapacity;
                    int first = Math.Min(count, PeerRingCapacity - write);
                    Array.Copy(samples, samples.Length - count, _buf, write, first);
                    Array.Copy(samples, samples.Length - count + first, _buf, 0, count - first);
                    _length += count;
                    _lastEnqueue = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }

            public int MixInto(float[] output, int channels, int outputRate, float volume)
            {
                lock (_lock)
                {
                    int frames = output.Length / channels;
                    double step = (double)_sampleRate / outputRate;
                    int fadeSamples = Math.Max(1, outputRate / 200);
                    // Once primed, restarting after a brief starvation needs only half the
                    // prebuffer; demanding a full one again turns every short gap into an
                    // audible pause, which is what a choppy remote voice sounds like.
                    int resumeFloor = _primed ? _prebufferSamples / 2 : _prebufferSamples;
                    int threshold = Math.Min(_maxBufferedSamples,
                        Math.Max(resumeFloor, (int)Math.Ceiling(frames * step) + 2));
                    // Drain a short final syllable even if it never fills the prebuffer.
                    double idleSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - _lastEnqueue)
                        / (double)System.Diagnostics.Stopwatch.Frequency;
                    bool drainTail = idleSeconds >= (double)_prebufferSamples / _sampleRate;
                    if (!_playing && _length > 0 && (_length >= threshold || drainTail))
                    {
                        _playing = true;
                        _primed = true;
                        _fade = 0f;
                        _fadeFrom = _lastOutput;
                        _tailRemaining = 0;
                    }
                    if (_discontinuity)
                    {
                        _fade = 0f;
                        _fadeFrom = _lastOutput;
                        _discontinuity = false;
                    }

                    int written = 0;
                    float gainL = _gainL, gainR = _gainR;
                    for (int frame = 0; frame < frames; frame++)
                    {
                        float sample = 0f;
                        if (_playing)
                        {
                            int advance = (int)(_phase + step);
                            int needed = Math.Max(_phase > 0.000001 ? 2 : 1, advance);
                            if (_length >= needed || (drainTail && _length > 0))
                            {
                                float a = _buf[_read] / 32768f;
                                float b = _length > 1 ? _buf[(_read + 1) % PeerRingCapacity] / 32768f : a;
                                sample = a + (b - a) * (float)_phase;
                                _phase += step;
                                advance = Math.Min((int)_phase, _length);
                                _read = (_read + advance) % PeerRingCapacity;
                                _length -= advance;
                                _phase -= Math.Floor(_phase);
                                _fade = Math.Min(1f, _fade + 1f / fadeSamples);
                                sample = _fadeFrom + (sample - _fadeFrom) * _fade;
                                written++;
                            }
                            else
                            {
                                _playing = false;
                                _phase = 0;
                                _underruns++;
                                _tailStart = _lastOutput;
                                _tailRemaining = fadeSamples;
                            }
                        }
                        if (!_playing && _tailRemaining > 0)
                            sample = _tailStart * (--_tailRemaining / (float)fadeSamples);
                        _lastOutput = sample;
                        if (channels == 1)
                            output[frame] += sample * volume * (gainL + gainR) * 0.5f;
                        else
                            for (int channel = 0; channel < channels; channel++)
                                output[frame * channels + channel] += sample * volume * ChannelGain(channel, gainL, gainR);
                    }
                    return written;
                }
            }

            static float ChannelGain(int channel, float left, float right)
            {
                if (channel == 0) return left;
                if (channel == 1) return right;
                return (left + right) * 0.5f;   // 5.1 and friends get the mono level
            }

            public void SetGains(float left, float right) { _gainL = left; _gainR = right; }

            public int Available { get { lock (_lock) return _length; } }
            public int Underruns { get { lock (_lock) return _underruns; } }
            public int DroppedSamples { get { lock (_lock) return _droppedSamples; } }
            public void Clear()
            {
                lock (_lock)
                {
                    _read = _length = _tailRemaining = 0;
                    _phase = 0;
                    _playing = _discontinuity = _primed = false;
                    _lastOutput = _fade = _fadeFrom = 0f;
                }
            }
        }

        // ── Fields ────────────────────────────────────────────────

        [SerializeField, Range(20, 200)] private int receiveBufferMilliseconds = 80;
        [SerializeField] private bool logDiagnostics;
        private int _targetSampleRate = 48000;
        private readonly Dictionary<string, PeerRing> _peerQueues = new Dictionary<string, PeerRing>();
        private readonly object _peersLock = new object();
        private volatile PeerRing[] _peerSnapshot = Array.Empty<PeerRing>();

        // Native mobile state (owned and polled exclusively on the Unity main thread).
        private IMobileVoiceBackend _mobile;
        private MobileAudioPump _mobilePump;
        private bool _speakerphoneOn = true;
        private bool _suspended;
        private System.Threading.Tasks.TaskCompletionSource<bool> _permissionRequest;

        // Capture state
        private AudioClip _micClip;
        private int _lastSamplePos;
        private int _actualMicRate;
        private bool _captureRunning;
        private string _micDevice;

        // Playback state
        private volatile bool _playbackRunning;
        private volatile float _volume = 1.0f;
        private volatile int _outputSampleRate = 48000;
        private float _limiterGain = 1f;
        private AudioSource _audioSource;
        private AudioClip _silentClip;

        // Diagnostics (read on main thread, written on audio/websocket threads)
        private volatile int _diagEnqueued;     // total samples enqueued
        private volatile int _diagFilterCalls;  // total OnAudioFilterRead calls
        private volatile int _diagSamplesWritten; // total samples written to output
        private int _lastDiagEnqueued;
        private float _diagTimer;

        // ── Events ────────────────────────────────────────────────

        public event Action<short[]> AudioCaptured;
        public event Action<string> ErrorOccurred;

        // ── Properties ────────────────────────────────────────────

        /// <summary>Actual sample rate (matches Unity's output rate for zero-resample playback).</summary>
        // The wire rate stays fixed; microphone capture and device playback are resampled independently.
        public int SampleRate { get { return _targetSampleRate; } }

        // ────────────────────────────────────────────────────────────
        // Constructor (factory method since this is a MonoBehaviour)
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Create or get the UnityAudioEngine on the given GameObject.
        /// Automatically adds an AudioSource and silent looping clip so
        /// OnAudioFilterRead is invoked by Unity's audio DSP.
        /// </summary>
        public static UnityAudioEngine GetOrCreate(GameObject go, int sampleRate = 48000)
        {
            var engine = go.GetComponent<UnityAudioEngine>();
            if (engine == null)
                engine = go.AddComponent<UnityAudioEngine>();
            if (sampleRate < 8000 || sampleRate > 96000)
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "PCM rate must be between 8000 and 96000 Hz.");
            if (engine._targetSampleRate != sampleRate)
            {
                if (engine._playbackRunning || engine._captureRunning)
                    throw new InvalidOperationException("Cannot change the PCM rate while audio is running.");
                engine.ReleaseMobile();
                engine.ClearPeers();
            }
            engine._targetSampleRate = sampleRate;
            return engine;
        }

        private void Awake()
        {
            // Ensure AudioSource exists and plays a silent looping clip.
            // This guarantees Unity's audio DSP calls OnAudioFilterRead.
            _audioSource = GetComponent<AudioSource>();
            if (_audioSource == null)
                _audioSource = gameObject.AddComponent<AudioSource>();

            _audioSource.playOnAwake = false;
            _audioSource.loop = true;
            // 2D on purpose: peers arrive mono and are placed by the spatial field
            // (UnityAudioEngine.TrySetPeerGains), not by Unity's distance attenuation.
            _audioSource.spatialBlend = 0f;
            _audioSource.dopplerLevel = 0f;
            _audioSource.volume = 1f;
            _audioSource.priority = 0;
            _audioSource.mute = false;
            _outputSampleRate = Math.Max(8000, AudioSettings.outputSampleRate);

            // Native mobile output replaces this source, preventing duplicate playback.
            if (!MobileVoiceBackend.IsRequired) CreateSilentClip();
        }

        private void OnEnable()
        {
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
            if (_suspended) ResumeMobile();
        }

        private void OnDisable()
        {
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            CancelPermissionRequest();
            SuspendMobile();
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) SuspendMobile();
            else if (isActiveAndEnabled) ResumeMobile();
        }

        private void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            // Native backends own route changes and their AEC session. Restarting a
            // Unity source here would both duplicate output and bypass the reference.
            if (MobileVoiceBackend.IsRequired || _audioSource == null) return;
            _audioSource.Stop();
            _outputSampleRate = Math.Max(8000, AudioSettings.outputSampleRate);
            CreateSilentClip();
            ClearPeers();
            if (_playbackRunning && isActiveAndEnabled) _audioSource.Play();
        }

        private void CreateSilentClip()
        {
            var previous = _silentClip;
            _silentClip = AudioClip.Create("SilentVoice", SilentClipLength, 1, _outputSampleRate, false);
            _audioSource.clip = _silentClip;
            if (previous != null) Destroy(previous);
        }

        private void OnDestroy()
        {
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            Dispose();
            if (_silentClip != null) Destroy(_silentClip);
        }

        // ────────────────────────────────────────────────────────────
        // Permissions
        // ────────────────────────────────────────────────────────────

        public System.Threading.Tasks.Task<bool> RequestMicrophonePermission()
        {
            if (_permissionRequest != null) return _permissionRequest.Task;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
                return System.Threading.Tasks.Task.FromResult(true);
            var pending = NewPermissionRequest();
            var callbacks = new UnityEngine.Android.PermissionCallbacks();
            callbacks.PermissionGranted += _ => CompletePermission(pending, true);
            callbacks.PermissionDenied += _ => CompletePermission(pending, false);
            callbacks.PermissionDeniedAndDontAskAgain += _ => CompletePermission(pending, false);
            try { UnityEngine.Android.Permission.RequestUserPermission(UnityEngine.Android.Permission.Microphone, callbacks); }
            catch { CompletePermission(pending, false); throw; }
            return pending.Task;
#elif UNITY_IOS && !UNITY_EDITOR
            if (Application.HasUserAuthorization(UserAuthorization.Microphone))
                return System.Threading.Tasks.Task.FromResult(true);
            var pending = NewPermissionRequest();
            StartCoroutine(RequestIosPermission(pending));
            return pending.Task;
#else
            return System.Threading.Tasks.Task.FromResult(true);
#endif
        }

        private System.Threading.Tasks.TaskCompletionSource<bool> NewPermissionRequest()
        {
            _permissionRequest = new System.Threading.Tasks.TaskCompletionSource<bool>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            return _permissionRequest;
        }

        private void CompletePermission(System.Threading.Tasks.TaskCompletionSource<bool> pending, bool granted)
        {
            if (!ReferenceEquals(_permissionRequest, pending)) return;
            _permissionRequest = null;
            pending.TrySetResult(granted);
        }

        private void CancelPermissionRequest()
        {
            var pending = _permissionRequest;
            _permissionRequest = null;
            pending?.TrySetResult(false);
        }

#if UNITY_IOS && !UNITY_EDITOR
        private System.Collections.IEnumerator RequestIosPermission(System.Threading.Tasks.TaskCompletionSource<bool> pending)
        {
            yield return Application.RequestUserAuthorization(UserAuthorization.Microphone);
            CompletePermission(pending, Application.HasUserAuthorization(UserAuthorization.Microphone));
        }
#endif

        // ────────────────────────────────────────────────────────────
        // Capture
        // ────────────────────────────────────────────────────────────

        public void StartCapture()
        {
            if (_captureRunning) return;
            if (!isActiveAndEnabled || _suspended)
                throw new InvalidOperationException("Cannot start microphone capture while the audio component is inactive.");
            if (MobileVoiceBackend.IsRequired)
            {
                // Never fall back to Unity Microphone on a phone if native AEC fails.
                try
                {
                    EnsureMobile();
                    if (!_playbackRunning) StartPlayback();
                    _mobile.StartCapture();
                    _captureRunning = true;
                }
                catch (Exception ex) { FailMobile(ex.Message); throw; }
                return;
            }

            // Find a microphone device
            string device = null;
            if (Microphone.devices != null && Microphone.devices.Length > 0)
                device = Microphone.devices[0];

            if (string.IsNullOrEmpty(device))
            {
                // Try to get default device
                device = null; // null = default in Unity
                if (Microphone.devices == null || Microphone.devices.Length == 0)
                {
                    if (ErrorOccurred != null) ErrorOccurred("No microphone device found");
                    return;
                }
            }

            _micDevice = device;

            // Detect mic capabilities
            int minFreq, maxFreq;
            Microphone.GetDeviceCaps(_micDevice, out minFreq, out maxFreq);

            // Use target sample rate if supported, otherwise clamp
            int micRate = _targetSampleRate;
            if (minFreq > 0 && maxFreq > 0)
            {
                if (_targetSampleRate < minFreq) micRate = minFreq;
                else if (_targetSampleRate > maxFreq) micRate = maxFreq;
            }
            _actualMicRate = micRate;

            // Start recording (1-second looping clip)
            _micClip = Microphone.Start(_micDevice, true, 1, micRate);
            _lastSamplePos = Microphone.GetPosition(_micDevice);
            _captureRunning = true;

            Debug.Log(string.Format("[UnityAudioEngine] Capture started: {0} @ {1}Hz (target: {2}Hz)",
                _micDevice ?? "default", micRate, _targetSampleRate));
        }

        public void StopCapture()
        {
            if (!_captureRunning) return;
            _captureRunning = false;
            if (MobileVoiceBackend.IsRequired)
            {
                _mobile?.StopCapture();
                return;
            }

            if (!string.IsNullOrEmpty(_micDevice) || Microphone.IsRecording(null))
            {
                try { Microphone.End(_micDevice); } catch { }
            }
            _micClip = null;

            Debug.Log("[UnityAudioEngine] Capture stopped");
        }

        // ────────────────────────────────────────────────────────────
        // Playback
        // ────────────────────────────────────────────────────────────

        public void StartPlayback()
        {
            if (_playbackRunning) return;
            if (!isActiveAndEnabled || _suspended)
                throw new InvalidOperationException("Cannot start playback while the audio component is inactive.");
            if (MobileVoiceBackend.IsRequired)
            {
                try
                {
                    EnsureMobile();
                    _audioSource.Stop();
                    _mobile.StartPlayback();
                    _playbackRunning = true;
                    _limiterGain = 1f;
                }
                catch (Exception ex) { FailMobile(ex.Message); throw; }
                return;
            }
            _outputSampleRate = Math.Max(8000, AudioSettings.outputSampleRate);
            _playbackRunning = true;
            // Play the silent clip so OnAudioFilterRead is invoked
            if (_audioSource != null && !_audioSource.isPlaying)
            {
                _audioSource.Play();
            }
            Debug.Log(string.Format("[UnityAudioEngine] Playback started (Unity output rate: {0}Hz)", AudioSettings.outputSampleRate));

            // Warn if no AudioListener exists (required for any audio output)
            if (UnityEngine.Object.FindObjectOfType<AudioListener>() == null)
                Debug.LogWarning("[UnityAudioEngine] No AudioListener found in scene! Add one (e.g. on Main Camera) to hear audio.");
        }

        public void StopPlayback()
        {
            _playbackRunning = false;
            _mobile?.StopPlayback();
            if (!_captureRunning) ReleaseMobile();
            if (_audioSource != null && _audioSource.isPlaying)
                _audioSource.Stop();
            ClearPeers();
            Debug.Log("[UnityAudioEngine] Playback stopped");
        }

        public void EnqueuePeerAudio(string peerId, short[] samples)
        {
            if (string.IsNullOrEmpty(peerId) || samples == null || samples.Length == 0) return;
            lock (_peersLock)
            {
                if (!_peerQueues.TryGetValue(peerId, out var ring))
                {
                    ring = new PeerRing(_targetSampleRate, Math.Max(20, Math.Min(200, receiveBufferMilliseconds)));
                    _peerQueues.Add(peerId, ring);
                    PublishPeers();
                }
                ring.Enqueue(samples);
            }
            Interlocked.Add(ref _diagEnqueued, samples.Length);
        }

        public bool TrySetPeerGains(string peerId, float leftGain, float rightGain)
        {
            // A native voice session mixes its own output, so the spatial field is
            // applied in software by the caller instead of here.
            if (MobileVoiceBackend.IsRequired) return false;
            lock (_peersLock)
            {
                if (!_peerQueues.TryGetValue(peerId, out var ring)) return false;
                ring.SetGains(leftGain, rightGain);
                return true;
            }
        }

        public void RemovePeer(string peerId)
        {
            lock (_peersLock)
            {
                if (!_peerQueues.TryGetValue(peerId, out var ring)) return;
                ring.Clear();
                _peerQueues.Remove(peerId);
                PublishPeers();
            }
        }

        public void ClearPeers()
        {
            lock (_peersLock)
            {
                foreach (var ring in _peerQueues.Values) ring.Clear();
                _peerQueues.Clear();
                _peerSnapshot = Array.Empty<PeerRing>();
            }
        }

        private void PublishPeers()
        {
            var snapshot = new PeerRing[_peerQueues.Count];
            _peerQueues.Values.CopyTo(snapshot, 0);
            _peerSnapshot = snapshot;
        }

        public void SetPlaybackVolume(float volume)
        {
            _volume = Mathf.Clamp(volume, 0f, 2f);
        }

        /// <summary>
        /// Jitter prebuffer (ms, clamped 20–200) a peer ring waits for before it
        /// starts playing. Rings opened after this call pick it up; a peer already
        /// running keeps the buffer it was created with.
        /// </summary>
        public void SetReceiveBufferMilliseconds(int milliseconds)
        {
            receiveBufferMilliseconds = Mathf.Clamp(milliseconds, 20, 200);
        }

        /// <summary>
        /// Log the per-second engine counters — sender drops, receiver underruns,
        /// queue depth. This is the switch for a choppy remote voice.
        /// </summary>
        public void SetDiagnosticsEnabled(bool enabled)
        {
            logDiagnostics = enabled;
        }

        public void SetSpeakerphoneOn(bool on)
        {
            _speakerphoneOn = on;
            try { _mobile?.SetSpeakerphoneOn(on); }
            catch (Exception ex) { FailMobile(ex.Message); throw; }
        }

        private void EnsureMobile()
        {
            if (_mobile != null) return;
            var backend = MobileVoiceBackend.Create(_targetSampleRate);
            try
            {
                backend.SetSpeakerphoneOn(_speakerphoneOn);
                _mobilePump = new MobileAudioPump(backend, _targetSampleRate, MixPeerAudio);
                _mobile = backend;
            }
            catch { backend.Dispose(); throw; }
        }

        private void ReleaseMobile()
        {
            var backend = _mobile;
            _mobile = null;
            _mobilePump = null;
            backend?.Dispose();
        }

        private void SuspendMobile()
        {
            if (!MobileVoiceBackend.IsRequired || _suspended) return;
            _suspended = true;
            // Keep user intent, but close the microphone while Unity cannot poll it.
            ReleaseMobile();
            ClearPeers();
        }

        private void ResumeMobile()
        {
            if (!MobileVoiceBackend.IsRequired || !_suspended) return;
            _suspended = false;
            if (!_playbackRunning && !_captureRunning) return;
            try
            {
                EnsureMobile();
                if (_playbackRunning || _captureRunning) _mobile.StartPlayback();
                if (_captureRunning) _mobile.StartCapture();
            }
            catch (Exception ex) { FailMobile(ex.Message); }
        }

        private void FailMobile(string message)
        {
            // No stale capture is sent after a native processing or routing failure.
            _captureRunning = false;
            _playbackRunning = false;
            try { ReleaseMobile(); }
            catch (Exception ex) { message += "; cleanup: " + ex.Message; }
            ClearPeers();
            ErrorOccurred?.Invoke("Mobile voice processing stopped: " + message);
        }

        // ────────────────────────────────────────────────────────────
        // Power management
        // ────────────────────────────────────────────────────────────

        public void KeepScreenAwake()
        {
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
        }

        public void ReleaseScreenAwake()
        {
            Screen.sleepTimeout = SleepTimeout.SystemSetting;
        }

        // ────────────────────────────────────────────────────────────
        // Unity callbacks
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Called every frame on the main thread.
        /// Polls the microphone for new audio data and prints diagnostics.
        /// </summary>
        private void Update()
        {
            if (_mobile != null && !_suspended)
            {
                try
                {
                    string error = _mobile.GetError();
                    if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
                    if (_playbackRunning) _mobilePump.Playback();
                    if (_captureRunning)
                    {
                        // One send per Update, but drained of everything the mic produced
                        // since the last one, so the read keeps the device's clock at any
                        // frame rate instead of falling a little further behind each frame.
                        short[] samples = _mobile.ReadCapture(MobileCaptureBudgetSamples(_targetSampleRate));
                        if (samples != null && samples.Length > 0) AudioCaptured?.Invoke(samples);
                    }
                }
                catch (Exception ex) { FailMobile(ex.Message); }
            }

            // ── Mic polling (desktop/editor only) ──
            if (_captureRunning && _micClip != null && AudioCaptured != null)
            {
                int currentPos = Microphone.GetPosition(_micDevice);
                if (currentPos >= 0 && currentPos < _micClip.samples && currentPos != _lastSamplePos)
                {
                    int samplesToRead;
                    if (currentPos > _lastSamplePos)
                        samplesToRead = currentPos - _lastSamplePos;
                    else
                        samplesToRead = _micClip.samples - _lastSamplePos + currentPos;

                    if (samplesToRead > 0 && samplesToRead <= _micClip.samples)
                    {
                        float[] floatSamples = new float[samplesToRead];

                        if (currentPos > _lastSamplePos)
                        {
                            _micClip.GetData(floatSamples, _lastSamplePos);
                        }
                        else
                        {
                            if (_lastSamplePos >= 0 && _lastSamplePos < _micClip.samples)
                            {
                                int firstPart = _micClip.samples - _lastSamplePos;
                                if (firstPart > 0 && firstPart <= floatSamples.Length)
                                {
                                    float[] first = new float[firstPart];
                                    _micClip.GetData(first, _lastSamplePos);
                                    Buffer.BlockCopy(first, 0, floatSamples, 0, firstPart * sizeof(float));
                                }
                                if (currentPos > 0 && firstPart + currentPos <= floatSamples.Length)
                                {
                                    float[] second = new float[currentPos];
                                    _micClip.GetData(second, 0);
                                    Buffer.BlockCopy(second, 0, floatSamples, firstPart * sizeof(float), currentPos * sizeof(float));
                                }
                            }
                        }

                        // Resample if mic rate differs from target rate
                        if (_actualMicRate != _targetSampleRate && _actualMicRate > 0)
                            floatSamples = Resample(floatSamples, _actualMicRate, _targetSampleRate);

                        AudioCaptured(FloatToPcm16(floatSamples));
                    }
                    _lastSamplePos = currentPos;
                }
            }

            // ── Diagnostics (every 2 seconds) ──
            _diagTimer += Time.unscaledDeltaTime;
            if (logDiagnostics && _playbackRunning && _diagTimer >= 2f)
            {
                _diagTimer = 0f;
                int newEnq = _diagEnqueued;
                int enqDelta = newEnq - _lastDiagEnqueued;
                _lastDiagEnqueued = newEnq;

                int totalAvailable = 0, underruns = 0, dropped = 0;
                var peers = _peerSnapshot;
                foreach (var ring in peers)
                {
                    totalAvailable += ring.Available;
                    underruns += ring.Underruns;
                    dropped += ring.DroppedSamples;
                }

                Debug.Log(string.Format(
                    "[UnityAudioEngine] DIAG: filterCalls={0}, written={1}, enqueued(2s)={2}, peers={3}, buffered={4}, underruns={5}, dropped={6}, wireHz={7}, outputHz={8}",
                    _diagFilterCalls, _diagSamplesWritten, enqDelta, peers.Length, totalAvailable,
                    underruns, dropped, _targetSampleRate, _outputSampleRate));
            }
        }

        /// <summary>
        /// Called on the audio thread for low-latency playback.
        /// Mixes all peer audio rings into the output buffer.
        /// The AudioSource with a silent looping clip ensures this is called.
        /// </summary>
        private void OnAudioFilterRead(float[] data, int channels)
        {
            _diagFilterCalls++;

            // Clear output to silence
            for (int i = 0; i < data.Length; i++) data[i] = 0f;

            if (MobileVoiceBackend.IsRequired || !_playbackRunning || channels <= 0) return;
            MixPeerAudio(data, channels, _outputSampleRate);
        }

        private void MixPeerAudio(float[] data, int channels, int outputRate)
        {
            int frameCount = data.Length / channels;
            if (frameCount <= 0) return;
            var peers = _peerSnapshot;
            float volume = _volume;
            int written = 0;
            foreach (var ring in peers)
                written += ring.MixInto(data, channels, outputRate, volume);
            _diagSamplesWritten += written;

            // Scale down when mixing multiple peers to prevent clipping
            float peak = 0f;
            for (int i = 0; i < data.Length; i++)
                peak = Math.Max(peak, Math.Abs(data[i]));
            float requiredGain = peak > 0.98f ? 0.98f / peak : 1f;
            if (requiredGain < _limiterGain) _limiterGain = requiredGain;
            float release = 1f - (float)Math.Exp(-1.0 / (outputRate * 0.1));

            // Soft-clip to prevent harsh distortion
            for (int frame = 0; frame < frameCount; frame++)
            {
                _limiterGain += (requiredGain - _limiterGain) * release;
                for (int channel = 0; channel < channels; channel++)
                    data[frame * channels + channel] *= _limiterGain;
            }
        }

        // ────────────────────────────────────────────────────────────
        // Helpers
        // ────────────────────────────────────────────────────────────

        private static short[] FloatToPcm16(float[] samples)
        {
            var pcm = new short[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                float s = Mathf.Clamp(samples[i], -1f, 1f);
                pcm[i] = (short)(s < 0 ? s * 0x8000 : s * 0x7FFF);
            }
            return pcm;
        }

        private static float[] Resample(float[] input, int fromRate, int toRate)
        {
            if (fromRate == toRate || input == null || input.Length == 0) return input;
            double ratio = (double)fromRate / toRate;
            int outputLength = (int)Math.Round(input.Length / ratio);
            if (outputLength <= 0) return input;
            float[] output = new float[outputLength];
            for (int i = 0; i < outputLength; i++)
            {
                double srcIdx = i * ratio;
                int lo = (int)srcIdx;
                int hi = Math.Min(lo + 1, input.Length - 1);
                float frac = (float)(srcIdx - lo);
                output[i] = input[lo] * (1f - frac) + input[hi] * frac;
            }
            return output;
        }

        // ────────────────────────────────────────────────────────────
        // Dispose
        // ────────────────────────────────────────────────────────────

        public void Dispose()
        {
            CancelPermissionRequest();
            try { StopCapture(); }
            finally
            {
                try { StopPlayback(); }
                finally { ReleaseMobile(); ReleaseScreenAwake(); }
            }
        }
    }
}
