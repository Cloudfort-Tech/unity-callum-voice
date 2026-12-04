using System.Collections.Generic;
using UnityEngine;
using Callum;

/// <summary>
/// Example script demonstrating how to use the Callem voice SDK in Unity.
/// Attach to a GameObject alongside CallemBehaviour.
/// </summary>
public class CallemExample : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private CallemBehaviour callem;

    [Header("Playback Settings")]
    [Tooltip("Audio source template for peer playback")]
    [SerializeField] private int playbackSampleRate = 48000;

    // Per-peer audio sources for playback
    private readonly Dictionary<string, AudioSource> _peerAudioSources = new Dictionary<string, AudioSource>();

    // Ring buffers for smooth playback
    private readonly Dictionary<string, float[]> _peerBuffers = new Dictionary<string, float[]>();
    private readonly Dictionary<string, int> _peerBufferWrite = new Dictionary<string, int>();
    private readonly Dictionary<string, int> _peerBufferRead = new Dictionary<string, int>();
    private readonly Dictionary<string, int> _peerBufferLen = new Dictionary<string, int>();

    private const int PlaybackBufferCapacity = 96000; // ~2 seconds at 48kHz
    private const float SpeakingThreshold = 0.012f;

    private void Start()
    {
        if (callem == null)
            callem = GetComponent<CallemBehaviour>();

        // Subscribe to CallemBehaviour events
        callem.OnConnected.AddListener(OnCallemConnected);
        callem.OnDisconnected.AddListener(OnCallemDisconnected);
        callem.OnPeerJoined.AddListener(OnCallemPeerJoined);
        callem.OnPeerLeft.AddListener(OnCallemPeerLeft);
        callem.OnAudioReceived.AddListener(OnCallemAudioReceived);
        callem.OnError.AddListener(OnCallemError);
    }

    private void Update()
    {
        // Play back audio from peer buffers
        foreach (var kvp in _peerAudioSources)
        {
            string peerId = kvp.Key;
            AudioSource source = kvp.Value;

            if (!source.isPlaying && (_peerBufferLen.TryGetValue(peerId, out int len) && len > 0))
            {
                source.Play();
            }
        }
    }

    // ── Event handlers ──────────────────────────────────────────

    private void OnCallemConnected()
    {
        Debug.Log("[Example] Connected to server!");

        // Start microphone capture
        callem.StartMicrophone();
    }

    private void OnCallemDisconnected(string reason)
    {
        Debug.Log($"[Example] Disconnected: {reason}");
        callem.StopMicrophone();
        ClearAllPeerAudio();
    }

    private void OnCallemPeerJoined(string peerId)
    {
        Debug.Log($"[Example] Peer joined: {peerId}");
        CreatePeerPlayback(peerId);
    }

    private void OnCallemPeerLeft(string peerId)
    {
        Debug.Log($"[Example] Peer left: {peerId}");
        RemovePeerPlayback(peerId);
    }

    private void OnCallemAudioReceived(string peerId, byte[] pcm16)
    {
        // Ensure we have a playback buffer for this peer
        if (!_peerBuffers.ContainsKey(peerId))
            CreatePeerPlayback(peerId);

        // Convert PCM16 to float
        float[] samples = CallemAudioHelper.Pcm16ToFloat(pcm16);

        // Resample if needed
        if (playbackSampleRate != callem.Client.Config.SampleRate)
        {
            samples = CallemAudioHelper.Resample(samples,
                callem.Client.Config.SampleRate, playbackSampleRate);
        }

        // Enqueue samples into the ring buffer
        EnqueueSamples(peerId, samples);

        // Compute speaking indicator
        float rms = CallemAudioHelper.ComputeRms(samples);
        bool isSpeaking = rms > SpeakingThreshold;
        Debug.Log($"[Example] Audio from {peerId}: {samples.Length} samples, RMS={rms:F4}, speaking={isSpeaking}");
    }

    private void OnCallemError(string error)
    {
        Debug.LogWarning($"[Example] Error: {error}");
    }

    // ── Peer playback management ────────────────────────────────

    private void CreatePeerPlayback(string peerId)
    {
        if (_peerAudioSources.ContainsKey(peerId)) return;

        // Create an AudioSource for this peer
        GameObject peerObj = new GameObject($"Peer_{peerId}");
        peerObj.transform.SetParent(transform);
        AudioSource source = peerObj.AddComponent<AudioSource>();
        source.spatialBlend = 0f; // 2D audio
        source.loop = false;
        source.playOnAwake = false;

        _peerAudioSources[peerId] = source;
        _peerBuffers[peerId] = new float[PlaybackBufferCapacity];
        _peerBufferWrite[peerId] = 0;
        _peerBufferRead[peerId] = 0;
        _peerBufferLen[peerId] = 0;
    }

    private void RemovePeerPlayback(string peerId)
    {
        if (_peerAudioSources.TryGetValue(peerId, out AudioSource source))
        {
            source.Stop();
            Destroy(source.gameObject);
            _peerAudioSources.Remove(peerId);
        }

        _peerBuffers.Remove(peerId);
        _peerBufferWrite.Remove(peerId);
        _peerBufferRead.Remove(peerId);
        _peerBufferLen.Remove(peerId);
    }

    private void ClearAllPeerAudio()
    {
        foreach (var kvp in _peerAudioSources)
        {
            kvp.Value.Stop();
            Destroy(kvp.Value.gameObject);
        }
        _peerAudioSources.Clear();
        _peerBuffers.Clear();
        _peerBufferWrite.Clear();
        _peerBufferRead.Clear();
        _peerBufferLen.Clear();
    }

    private void EnqueueSamples(string peerId, float[] samples)
    {
        if (!_peerBuffers.TryGetValue(peerId, out float[] buffer)) return;

        int write = _peerBufferWrite[peerId];
        int len = _peerBufferLen[peerId];
        int cap = buffer.Length;

        // Drop oldest if about to overflow
        if (len + samples.Length > cap)
        {
            int drop = len + samples.Length - cap;
            _peerBufferRead[peerId] += drop;
            len -= drop;
        }

        for (int i = 0; i < samples.Length; i++)
        {
            buffer[write++ % cap] = samples[i];
        }

        _peerBufferWrite[peerId] = write;
        _peerBufferLen[peerId] = len + samples.Length;
    }

    // ── Public helpers ──────────────────────────────────────────

    /// <summary>Get the number of active peers.</summary>
    public int GetPeerCount()
    {
        return callem?.GetPeers().Count ?? 0;
    }

    /// <summary>Check if a specific peer is currently active.</summary>
    public bool IsPeerActive(string peerId)
    {
        return _peerAudioSources.ContainsKey(peerId);
    }

    /// <summary>Toggle microphone on/off.</summary>
    public void ToggleMicrophone()
    {
        if (callem.IsRecording)
            callem.StopMicrophone();
        else
            callem.StartMicrophone();
    }

    /// <summary>Switch to a different room.</summary>
    public void SwitchRoom(string newRoom)
    {
        callem.JoinRoom(newRoom);
        ClearAllPeerAudio();
        Debug.Log($"[Example] Switched to room: {newRoom}");
    }
}
