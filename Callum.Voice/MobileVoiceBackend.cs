using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Callum.Voice
{
    // Main-thread bridge. Native workers only touch bounded PCM queues, never Unity or networking.
    internal interface IMobileVoiceBackend : IDisposable
    {
        void StartPlayback();
        void StopPlayback();
        void StartCapture();
        void StopCapture();
        int PlaybackQueuedSamples { get; }

        /// <summary>
        /// Samples that may still be written before the native queue reaches its
        /// limit and starts dropping the oldest audio. The pump stays inside this
        /// headroom so a catch-up burst cannot consume the samples still queued.
        /// </summary>
        int PlaybackHeadroomSamples { get; }

        void WritePlayback(short[] samples);

        /// <summary>
        /// Everything captured since the last call, up to <paramref name="maxSamples"/>.
        /// The caller asks in samples, not in frames, because the microphone runs on the
        /// device clock while this is polled once per render frame.
        /// </summary>
        short[] ReadCapture(int maxSamples);
        void SetSpeakerphoneOn(bool on);
        string GetError();
    }

    internal static class MobileVoiceBackend
    {
        internal static bool IsRequired
        {
            get
            {
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
                return true;
#else
                return false;
#endif
            }
        }

        internal static IMobileVoiceBackend Create(int sampleRate)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return new AndroidVoiceBackend(sampleRate);
#elif UNITY_IOS && !UNITY_EDITOR
            return new IosVoiceBackend(sampleRate);
#else
            throw new PlatformNotSupportedException("Native mobile voice processing is only available in Android/iOS players.");
#endif
        }
    }

    // Keeps the existing jitter mixer, but sends its output exclusively through the
    // native communication device so AEC sees the actual far-end render signal.
    internal sealed class MobileAudioPump
    {
        /// <summary>20 ms blocks the native queue tries to hold — five of them, 100 ms.</summary>
        private const int TargetQueuedBlocks = 5;

        private readonly IMobileVoiceBackend _backend;
        private readonly Action<float[], int, int> _mix;
        private readonly int _sampleRate;
        private readonly float[] _mixBlock;
        private readonly short[] _pcmBlock;

        internal MobileAudioPump(IMobileVoiceBackend backend, int sampleRate, Action<float[], int, int> mix)
        {
            _backend = backend;
            _sampleRate = sampleRate;
            _mix = mix;
            _mixBlock = new float[Math.Max(1, sampleRate / 50)];
            _pcmBlock = new short[_mixBlock.Length];
        }

        internal void Playback()
        {
            // Keep ~100 ms queued, and at most that per Update. A single frame
            // hitch longer than the queue is what turns playback into stutter on
            // a phone: the native worker fills the gap with 2 ms of silence each
            // time it wakes to nothing, so the queue must outlast the game's own
            // spikes, not just the network's.
            int missing = Math.Max(0, _mixBlock.Length * TargetQueuedBlocks - _backend.PlaybackQueuedSamples);
            missing = Math.Min(missing, Math.Max(0, _backend.PlaybackHeadroomSamples));
            int blocks = Math.Min(TargetQueuedBlocks, (missing + _mixBlock.Length - 1) / _mixBlock.Length);
            for (int block = 0; block < blocks; ++block)
            {
                Array.Clear(_mixBlock, 0, _mixBlock.Length);
                _mix(_mixBlock, 1, _sampleRate);
                for (int i = 0; i < _pcmBlock.Length; ++i)
                {
                    float sample = _mixBlock[i];
                    if (float.IsNaN(sample)) sample = 0;
                    sample = Math.Max(-1f, Math.Min(1f, sample));
                    _pcmBlock[i] = (short)(sample < 0 ? sample * 32768f : sample * 32767f);
                }
                _backend.WritePlayback(_pcmBlock);
            }
        }
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    internal sealed class AndroidVoiceBackend : IMobileVoiceBackend
    {
        private readonly AndroidJavaObject _native;

        internal AndroidVoiceBackend(int sampleRate)
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                _native = new AndroidJavaObject("ir.cloudfort.callum.unity.MobileVoiceAudio", activity, sampleRate);
        }

        public void StartPlayback() => _native.Call("startPlayback");
        public void StopPlayback() => _native.Call("stopPlayback");
        public void StartCapture() => _native.Call("startCapture");
        public void StopCapture() => _native.Call("stopCapture");
        public int PlaybackQueuedSamples => _native.Call<int>("getPlaybackQueuedSamples");
        public int PlaybackHeadroomSamples => _native.Call<int>("getPlaybackHeadroomSamples");
        public void WritePlayback(short[] samples) => _native.Call("writePlayback", (object)samples);
        public short[] ReadCapture(int maxSamples) => _native.Call<short[]>("readCapture", Math.Max(0, maxSamples));
        public void SetSpeakerphoneOn(bool on) => _native.Call("setSpeakerphoneOn", on);
        public string GetError() => _native.Call<string>("getError");
        public void Dispose()
        {
            try { _native.Call("dispose"); }
            finally { _native.Dispose(); }
        }
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    internal sealed class IosVoiceBackend : IMobileVoiceBackend
    {
        // The native iOS voice AudioUnit owns the process-wide communication session.
        private static bool _owned;
        private readonly int _sampleRate;
        private readonly short[] _capture;
        private bool _disposed;

        internal IosVoiceBackend(int sampleRate)
        {
            if (_owned) throw new InvalidOperationException("Only one mobile voice audio engine may be active on iOS.");
            _sampleRate = sampleRate;
            // Sized for the same drain ceiling the engine asks for; the native call is
            // clamped to this array, so a larger request cannot overflow it.
            _capture = new short[sampleRate / 10];
            _owned = true;
        }

        [DllImport("__Internal")] private static extern int CallumVoice_StartPlayback(int sampleRate);
        [DllImport("__Internal")] private static extern int CallumVoice_StartCapture();
        [DllImport("__Internal")] private static extern void CallumVoice_StopCapture();
        [DllImport("__Internal")] private static extern void CallumVoice_StopPlayback();
        [DllImport("__Internal")] private static extern void CallumVoice_WritePlayback([In] short[] samples, int count);
        [DllImport("__Internal")] private static extern int CallumVoice_ReadCapture([Out] short[] samples, int maxSamples);
        [DllImport("__Internal")] private static extern int CallumVoice_GetPlaybackBufferedSamples();
        [DllImport("__Internal")] private static extern int CallumVoice_SetSpeakerphone(int on);
        [DllImport("__Internal")] private static extern IntPtr CallumVoice_GetError();
        [DllImport("__Internal")] private static extern void CallumVoice_Dispose();

        private void Require(int result)
        {
            if (result == 0) throw new InvalidOperationException(GetError() ?? "Native voice processing failed; microphone capture is disabled.");
        }

        public void StartPlayback() => Require(CallumVoice_StartPlayback(_sampleRate));
        public void StopPlayback() => CallumVoice_StopPlayback();
        public void StartCapture() => Require(CallumVoice_StartCapture());
        public void StopCapture() => CallumVoice_StopCapture();
        public int PlaybackQueuedSamples => CallumVoice_GetPlaybackBufferedSamples();
        // The iOS native queue holds the same 200 ms PCM budget as the Android one;
        // the managed watermark approximates its remaining space.
        public int PlaybackHeadroomSamples { get { return Math.Max(0, _sampleRate / 5 - PlaybackQueuedSamples); } }
        public void WritePlayback(short[] samples) => CallumVoice_WritePlayback(samples, samples.Length);
        public short[] ReadCapture(int maxSamples)
        {
            int count = CallumVoice_ReadCapture(_capture, Math.Min(Math.Max(0, maxSamples), _capture.Length));
            if (count <= 0) return Array.Empty<short>();
            var result = new short[count];
            Array.Copy(_capture, result, count);
            return result;
        }
        public void SetSpeakerphoneOn(bool on) => Require(CallumVoice_SetSpeakerphone(on ? 1 : 0));
        public string GetError() => Marshal.PtrToStringAnsi(CallumVoice_GetError());
        public void Dispose()
        {
            if (_disposed) return;
            try { CallumVoice_Dispose(); }
            finally { _disposed = true; _owned = false; }
        }
    }
#endif
}
