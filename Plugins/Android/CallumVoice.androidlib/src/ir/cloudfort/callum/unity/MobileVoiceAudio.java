package ir.cloudfort.callum.unity;

import android.Manifest;
import android.content.Context;
import android.content.pm.PackageManager;
import android.media.AudioAttributes;
import android.media.AudioDeviceCallback;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.AudioTrack;
import android.media.MediaRecorder;
import android.media.audiofx.AcousticEchoCanceler;
import android.media.audiofx.AudioEffect;
import android.media.audiofx.AutomaticGainControl;
import android.media.audiofx.NoiseSuppressor;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.Process;

import java.util.ArrayDeque;
import java.util.Arrays;

public final class MobileVoiceAudio {
    private static final short[] EMPTY = new short[0];
    private static final long STALL_NANOS = 2_000_000_000L;
    private final Context context;
    private final AudioManager audioManager;
    private final int sampleRate;
    private final int blockSamples;
    private final int queueCapacity;
    private final SampleQueue playbackQueue;
    private final SampleQueue captureQueue;
    private final ArrayDeque<String> errors = new ArrayDeque<>();

    // Public methods serialize lifecycle on this. Workers NEVER acquire this monitor.
    // Queue monitors only protect short copies/counters, never I/O, sleep, or join.
    private AudioTrack player;
    private AudioRecord recorder;
    private AcousticEchoCanceler echoCanceler;
    private NoiseSuppressor noiseSuppressor;
    private AutomaticGainControl gainControl;
    private Thread playbackThread;
    private Thread captureThread;
    private volatile boolean playbackRunning;
    private volatile boolean captureRunning;
    private boolean disposed;
    private int nativePlaybackCapacity;
    // Protected by playbackQueue, including the unsigned playback-head wrap state.
    private int pendingPlaybackSamples;
    private long writtenPlaybackSamples;
    private long lastPlaybackHead;
    private long playbackHeadBase;

    private boolean communicationActive;
    private boolean routeChanged;
    private int previousMode;
    private boolean previousSpeakerphone;
    private AudioDeviceInfo previousCommunicationDevice;
    private Boolean speakerphoneRequested;
    private AudioDeviceCallback deviceCallback;

    public MobileVoiceAudio(Context context, int sampleRate) {
        if (context == null) throw new IllegalArgumentException("Context is required");
        if (Build.VERSION.SDK_INT < 23) throw new UnsupportedOperationException("Android API 23+ is required");
        if (sampleRate < 8000 || sampleRate > 192000) {
            throw new IllegalArgumentException("Sample rate must be between 8000 and 192000 Hz");
        }
        Context application = context.getApplicationContext();
        this.context = application != null ? application : context;
        audioManager = (AudioManager) this.context.getSystemService(Context.AUDIO_SERVICE);
        if (audioManager == null) throw new IllegalStateException("AudioManager is unavailable");
        this.sampleRate = sampleRate;
        blockSamples = (sampleRate + 49) / 50;
        queueCapacity = sampleRate / 5; // At most 200 ms; oldest audio is dropped on overflow.
        playbackQueue = new SampleQueue(queueCapacity);
        captureQueue = new SampleQueue(queueCapacity);
        // No microphone, permission request, mode change, or route change at construction.
    }

    public synchronized void startPlayback() {
        requireNotDisposed();
        if (playbackRunning) return;
        stopPlayback(); // Reap a worker that failed asynchronously before restarting.
        try {
            enterCommunication();
            int minimumBytes = AudioTrack.getMinBufferSize(sampleRate,
                    AudioFormat.CHANNEL_OUT_MONO, AudioFormat.ENCODING_PCM_16BIT);
            if (minimumBytes <= 0) throw new IllegalStateException("Unsupported playback sample rate: " + sampleRate);
            // The driver must hold ~120 ms, not one 20 ms block: a phone gaming frame
            // hitch (GC, load spike, 30 fps frame) easily exceeds 20 ms, and every
            // overrun of the burst threshold plays as an audible gap in remote voice.
            // The reference desktop/mobile engine keeps ~8 minimum buffers for the
            // same reason.
            int totalBufferFrames = Math.max(minimumBytes / 2, blockSamples * 6);
            player = new AudioTrack(new AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
                    .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build(),
                    new AudioFormat.Builder().setSampleRate(sampleRate)
                            .setChannelMask(AudioFormat.CHANNEL_OUT_MONO)
                            .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build(),
                    totalBufferFrames * 2, AudioTrack.MODE_STREAM,
                    AudioManager.AUDIO_SESSION_ID_GENERATE);
            if (player.getState() != AudioTrack.STATE_INITIALIZED || player.getSampleRate() != sampleRate) {
                throw new IllegalStateException("AudioTrack failed to initialize at the requested rate");
            }
            // Wake the worker every ~40 ms of consumption instead of after every block.
            player.setBufferSizeInFrames(Math.min(totalBufferFrames, blockSamples * 2));
            // WRITE_NON_BLOCKING accepts samples up to the total buffer, so capacity is
            // the total driver buffer, not the burst threshold.
            nativePlaybackCapacity = totalBufferFrames;
            int applicationCapacity = queueCapacity - nativePlaybackCapacity - blockSamples;
            if (nativePlaybackCapacity <= 0 || applicationCapacity < blockSamples) {
                throw new IllegalStateException("AudioTrack minimum buffer exceeds the 200 ms latency budget");
            }
            synchronized (playbackQueue) {
                playbackQueue.clear();
                playbackQueue.limit = applicationCapacity;
                pendingPlaybackSamples = 0;
                writtenPlaybackSamples = 0;
                lastPlaybackHead = 0;
                playbackHeadBase = 0;
            }
            player.play();
            if (player.getPlayState() != AudioTrack.PLAYSTATE_PLAYING) {
                throw new IllegalStateException("AudioTrack did not start");
            }
            final AudioTrack track = player;
            playbackRunning = true;
            playbackThread = new Thread(() -> playbackLoop(track), "Callum-Playback");
            playbackThread.start();
        } catch (RuntimeException failure) {
            stopPlayback();
            throw new IllegalStateException("Playback initialization failed: " + failure.getMessage(), failure);
        }
    }

    public synchronized void stopPlayback() {
        playbackRunning = false;
        synchronized (playbackQueue) {
            playbackQueue.clear();
        }
        // Nonblocking AudioTrack writes + interruptible polling: no driver write is
        // deliberately left blocking during join. The worker pauses/flushes on exit.
        interruptAndJoin(playbackThread);
        playbackThread = null;
        if (player != null) {
            pauseAndFlush(player); // Also covers initialization failures with no worker.
            try { player.release(); } catch (RuntimeException e) { report("Release playback", e); }
            player = null;
        }
        synchronized (playbackQueue) {
            playbackQueue.clear();
            pendingPlaybackSamples = 0;
            writtenPlaybackSamples = 0;
            nativePlaybackCapacity = 0;
        }
        leaveCommunicationIfIdle();
    }

    public synchronized void startCapture() {
        requireNotDisposed();
        if (captureRunning) return;
        stopCapture();
        try {
            if (context.checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                throw new SecurityException("Microphone permission must be granted by managed code before startCapture");
            }
            if (!AcousticEchoCanceler.isAvailable()) {
                throw new IllegalStateException("Required acoustic echo cancellation is unavailable; raw capture is disabled");
            }
            enterCommunication();
            int minimumBytes = AudioRecord.getMinBufferSize(sampleRate,
                    AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
            if (minimumBytes <= 0) throw new IllegalStateException("Unsupported capture sample rate: " + sampleRate);
            if (minimumBytes > queueCapacity * 2) {
                throw new IllegalStateException("AudioRecord minimum buffer exceeds 200 ms");
            }
            recorder = new AudioRecord(MediaRecorder.AudioSource.VOICE_COMMUNICATION, sampleRate,
                    AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT,
                    Math.max(minimumBytes, blockSamples * 4));
            if (recorder.getState() != AudioRecord.STATE_INITIALIZED || recorder.getSampleRate() != sampleRate) {
                throw new IllegalStateException("AudioRecord failed to initialize at the requested rate");
            }
            int session = recorder.getAudioSessionId();
            echoCanceler = AcousticEchoCanceler.create(session);
            if (echoCanceler == null || !echoCanceler.hasControl()
                    || echoCanceler.setEnabled(true) != AudioEffect.SUCCESS) {
                throw new IllegalStateException("Required AEC could not be created, controlled, or enabled");
            }
            requireEchoCancellation(echoCanceler);
            // VOICE_COMMUNICATION can insert AGC by default. Disable it best-effort;
            // availability/control is optional, unlike AEC. Never add gain or boost PCM.
            try {
                if (AutomaticGainControl.isAvailable()) {
                    gainControl = AutomaticGainControl.create(session);
                    if (gainControl != null && gainControl.hasControl()) {
                        gainControl.setEnabled(false);
                    }
                }
            } catch (RuntimeException optionalEffectFailure) {
                // Platform AGC failures must not prevent recording. Keep any created
                // handle until stopCapture, even if the device rejects disabling it.
            }
            try {
                if (NoiseSuppressor.isAvailable()) {
                    noiseSuppressor = NoiseSuppressor.create(session);
                    if (noiseSuppressor != null && noiseSuppressor.setEnabled(true) != AudioEffect.SUCCESS) {
                        releaseEffect(noiseSuppressor);
                        noiseSuppressor = null;
                    }
                }
            } catch (RuntimeException optionalEffectFailure) {
                releaseEffect(noiseSuppressor);
                noiseSuppressor = null; // Noise suppression is optional; AEC is not.
            }
            recorder.startRecording();
            if (recorder.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING) {
                throw new IllegalStateException("AudioRecord did not start recording");
            }
            requireEchoCancellation(echoCanceler);
            synchronized (captureQueue) {
                captureQueue.clear();
                captureRunning = true;
            }
            final AudioRecord record = recorder;
            final AcousticEchoCanceler aec = echoCanceler;
            captureThread = new Thread(() -> captureLoop(record, aec), "Callum-Capture");
            captureThread.start();
        } catch (RuntimeException failure) {
            stopCapture(); // Leaves an independently running playback stream untouched.
            throw new IllegalStateException("Capture initialization failed: " + failure.getMessage(), failure);
        }
    }

    public synchronized void stopCapture() {
        synchronized (captureQueue) {
            captureRunning = false;
            captureQueue.clear(); // Mute never leaves previously captured microphone PCM.
        }
        // READ_NON_BLOCKING and interruptible polling eliminate the blocking-read/join
        // deadlock. The worker stops the mic before returning; release follows its join.
        interruptAndJoin(captureThread);
        captureThread = null;
        if (recorder != null) stopRecord(recorder);
        releaseEffect(noiseSuppressor);
        releaseEffect(gainControl);
        releaseEffect(echoCanceler);
        noiseSuppressor = null;
        gainControl = null;
        echoCanceler = null;
        if (recorder != null) {
            try { recorder.release(); } catch (RuntimeException e) { report("Release capture", e); }
            recorder = null;
        }
        synchronized (captureQueue) { captureQueue.clear(); }
        leaveCommunicationIfIdle();
    }

    public synchronized void writePlayback(short[] samples) {
        if (samples == null) throw new IllegalArgumentException("Playback samples must not be null");
        synchronized (playbackQueue) {
            if (playbackRunning) playbackQueue.write(samples, samples.length);
        }
    }

    public synchronized short[] readCapture(int maxSamples) {
        if (maxSamples < 0) throw new IllegalArgumentException("maxSamples must not be negative");
        synchronized (captureQueue) {
            int count = captureRunning ? Math.min(maxSamples, captureQueue.size) : 0;
            if (count == 0) return EMPTY;
            short[] result = new short[count];
            captureQueue.read(result, count);
            return result;
        }
    }

    // Scheduling watermark excludes AudioTrack's constantly replenished underrun
    // silence. Including it can starve real audio on devices with a large minimum buffer.
    public synchronized int getPlaybackQueuedSamples() {
        synchronized (playbackQueue) {
            return playbackRunning ? playbackQueue.size + pendingPlaybackSamples : 0;
        }
    }

    // Samples the application may still enqueue before the queue limit would drop
    // the oldest PCM. The Unity pump stays inside this so a catch-up burst after
    // a frame hitch never eats the audio that is still waiting to play.
    public synchronized int getPlaybackHeadroomSamples() {
        synchronized (playbackQueue) {
            if (!playbackRunning) return 0;
            return Math.max(0, playbackQueue.limit - playbackQueue.size - pendingPlaybackSamples);
        }
    }

    public synchronized int getPlaybackBufferedSamples() {
        if (!playbackRunning || player == null) return 0;
        synchronized (playbackQueue) {
            int nativeQueued;
            try {
                nativeQueued = nativeBufferedSamples(player);
            } catch (RuntimeException e) {
                report("Read playback latency", e);
                nativeQueued = nativePlaybackCapacity;
            }
            // Includes app PCM, an in-flight worker block, and frames submitted but not
            // consumed by AudioTrack (including silence). Public APIs do not expose
            // downstream DSP/DAC/Bluetooth latency; this is not an acoustic timestamp.
            return playbackQueue.size + pendingPlaybackSamples + nativeQueued;
        }
    }

    public synchronized void setSpeakerphoneOn(boolean on) {
        requireNotDisposed();
        speakerphoneRequested = on;
        if (communicationActive) applyRequestedRoute();
    }

    public String getError() {
        synchronized (errors) {
            if (errors.isEmpty()) return null;
            StringBuilder result = new StringBuilder();
            while (!errors.isEmpty()) {
                if (result.length() != 0) result.append('\n');
                result.append(errors.removeFirst());
            }
            return result.toString();
        }
    }

    public synchronized void dispose() {
        if (disposed) return;
        disposed = true;
        stopCapture();
        stopPlayback();
    }

    private void playbackLoop(AudioTrack track) {
        short[] block = new short[blockSamples];
        int silenceSamples = Math.max(1, sampleRate / 500); // Only 2 ms of speculative silence.
        try {
            setAudioPriority();
            while (playbackRunning) {
                int count;
                synchronized (playbackQueue) {
                    if (!playbackRunning) break;
                    count = playbackQueue.read(block, block.length);
                    if (count == 0) {
                        count = silenceSamples;
                        Arrays.fill(block, 0, count, (short) 0);
                    }
                    pendingPlaybackSamples = count;
                }
                int offset = 0;
                long lastProgress = System.nanoTime();
                while (playbackRunning && offset < count) {
                    int written = track.write(block, offset, count - offset, AudioTrack.WRITE_NON_BLOCKING);
                    if (written < 0) throw new IllegalStateException("AudioTrack.write returned " + written);
                    if (written == 0) {
                        if (System.nanoTime() - lastProgress > STALL_NANOS) {
                            throw new IllegalStateException("AudioTrack stalled for two seconds");
                        }
                        Thread.sleep(2);
                        continue;
                    }
                    offset += written;
                    lastProgress = System.nanoTime();
                    synchronized (playbackQueue) {
                        writtenPlaybackSamples += written;
                        pendingPlaybackSamples -= written;
                        nativeBufferedSamples(track); // Track 32-bit head wrap even without managed polling.
                    }
                }
            }
        } catch (Exception e) {
            if (playbackRunning) report("Playback worker failed", e);
        } finally {
            playbackRunning = false;
            synchronized (playbackQueue) {
                playbackQueue.clear();
                pendingPlaybackSamples = 0;
            }
            pauseAndFlush(track);
        }
    }

    private void captureLoop(AudioRecord record, AcousticEchoCanceler aec) {
        short[] block = new short[blockSamples];
        long lastProgress = System.nanoTime();
        try {
            setAudioPriority();
            while (captureRunning) {
                requireEchoCancellation(aec);
                // OEM AGC may remain enabled or be re-enabled; it is not a capture gate.
                int read = record.read(block, 0, block.length, AudioRecord.READ_NON_BLOCKING);
                if (read < 0) throw new IllegalStateException("AudioRecord.read returned " + read);
                if (read == 0) {
                    if (System.nanoTime() - lastProgress > STALL_NANOS) {
                        throw new IllegalStateException("AudioRecord stalled for two seconds");
                    }
                    Thread.sleep(2);
                    continue;
                }
                requireEchoCancellation(aec); // Do not publish a frame after AEC was disabled/revoked.
                lastProgress = System.nanoTime();
                synchronized (captureQueue) {
                    if (captureRunning) captureQueue.write(block, read);
                }
            }
        } catch (Exception e) {
            if (captureRunning) report("Capture worker failed", e);
        } finally {
            synchronized (captureQueue) {
                captureRunning = false;
                captureQueue.clear();
            }
            stopRecord(record); // Also closes the active microphone on asynchronous failure.
        }
    }

    private static void requireEchoCancellation(AcousticEchoCanceler aec) {
        if (aec == null || !aec.hasControl() || !aec.getEnabled()) {
            throw new IllegalStateException("Required AEC is not enabled or control was lost; raw capture is disabled");
        }
    }

    private int nativeBufferedSamples(AudioTrack track) {
        long head = track.getPlaybackHeadPosition() & 0xffffffffL;
        if (head < lastPlaybackHead) playbackHeadBase += 0x100000000L;
        lastPlaybackHead = head;
        long buffered = writtenPlaybackSamples - (playbackHeadBase + head);
        return (int) Math.max(0L, Math.min(nativePlaybackCapacity, buffered));
    }

    private void enterCommunication() {
        if (communicationActive) return;
        previousMode = audioManager.getMode();
        previousSpeakerphone = audioManager.isSpeakerphoneOn();
        previousCommunicationDevice = Build.VERSION.SDK_INT >= 31 ? audioManager.getCommunicationDevice() : null;
        communicationActive = true; // Allows rollback if any subsequent initialization fails.
        routeChanged = false;
        audioManager.setMode(AudioManager.MODE_IN_COMMUNICATION);
        if (audioManager.getMode() != AudioManager.MODE_IN_COMMUNICATION) {
            throw new IllegalStateException("Could not enter communication audio mode");
        }
        applyRequestedRoute();
        deviceCallback = new AudioDeviceCallback() {
            @Override public void onAudioDevicesAdded(AudioDeviceInfo[] devices) { updateRoute(); }
            @Override public void onAudioDevicesRemoved(AudioDeviceInfo[] devices) { updateRoute(); }
            private void updateRoute() {
                synchronized (MobileVoiceAudio.this) {
                    if (!communicationActive || disposed) return;
                    try { applyRequestedRoute(); } catch (RuntimeException e) { report("Communication route changed", e); }
                }
            }
        };
        audioManager.registerAudioDeviceCallback(deviceCallback, new Handler(Looper.getMainLooper()));
    }

    private void applyRequestedRoute() {
        if (speakerphoneRequested == null) return; // Preserve the existing/automatic route by default.
        boolean speaker = speakerphoneRequested && !hasExternalOutput();
        if (Build.VERSION.SDK_INT >= 31) {
            if (speaker) {
                AudioDeviceInfo target = null;
                for (AudioDeviceInfo device : audioManager.getAvailableCommunicationDevices()) {
                    if (device.getType() == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER) {
                        target = device;
                        break;
                    }
                }
                if (target == null) throw new IllegalStateException("Communication loudspeaker is unavailable");
                AudioDeviceInfo current = audioManager.getCommunicationDevice();
                if (current == null || current.getId() != target.getId()) {
                    routeChanged = true;
                    if (!audioManager.setCommunicationDevice(target)) {
                        throw new IllegalStateException("Android rejected the communication loudspeaker route");
                    }
                }
            } else if (isBuiltInSpeaker(audioManager.getCommunicationDevice())) {
                routeChanged = true;
                // Never pin the earpiece or initiate Bluetooth SCO: clearing our speaker
                // preference lets Android retain/select wired, USB, hearing-aid, or BT audio.
                audioManager.clearCommunicationDevice();
            }
        } else if (audioManager.isSpeakerphoneOn() != speaker) {
            routeChanged = true;
            audioManager.setSpeakerphoneOn(speaker);
        }
    }

    private boolean hasExternalOutput() {
        // AudioManager enumeration does not need BLUETOOTH_CONNECT or location access.
        for (AudioDeviceInfo device : audioManager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)) {
            switch (device.getType()) {
                case AudioDeviceInfo.TYPE_WIRED_HEADSET:
                case AudioDeviceInfo.TYPE_WIRED_HEADPHONES:
                case AudioDeviceInfo.TYPE_USB_DEVICE:
                case AudioDeviceInfo.TYPE_USB_ACCESSORY:
                case AudioDeviceInfo.TYPE_USB_HEADSET:
                case AudioDeviceInfo.TYPE_BLUETOOTH_SCO:
                case AudioDeviceInfo.TYPE_BLUETOOTH_A2DP:
                case AudioDeviceInfo.TYPE_HEARING_AID:
                case AudioDeviceInfo.TYPE_BLE_HEADSET:
                case AudioDeviceInfo.TYPE_BLE_SPEAKER:
                    return true;
                default:
                    break;
            }
        }
        return false;
    }

    private static boolean isBuiltInSpeaker(AudioDeviceInfo device) {
        return device != null && device.getType() == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER;
    }

    private void leaveCommunicationIfIdle() {
        // Muting capture must not tear down the still-live playback route (or vice versa).
        if (!communicationActive || player != null || recorder != null) return;
        if (deviceCallback != null) {
            try { audioManager.unregisterAudioDeviceCallback(deviceCallback); }
            catch (RuntimeException e) { report("Unregister audio routing callback", e); }
            deviceCallback = null;
        }
        try {
            if (routeChanged) {
                if (Build.VERSION.SDK_INT >= 31) {
                    audioManager.clearCommunicationDevice();
                    // Public Android APIs expose the observed device, not whether a prior
                    // owner selected it explicitly. Restore that observed route if present.
                    if (previousCommunicationDevice != null) {
                        for (AudioDeviceInfo device : audioManager.getAvailableCommunicationDevices()) {
                            if (device.getId() == previousCommunicationDevice.getId()) {
                                if (!audioManager.setCommunicationDevice(device)) {
                                    throw new IllegalStateException("Android rejected the previous communication route");
                                }
                                break;
                            }
                        }
                    }
                } else {
                    audioManager.setSpeakerphoneOn(previousSpeakerphone);
                }
            }
        } catch (RuntimeException e) {
            report("Restore audio route", e);
        } finally {
            try {
                // Do not overwrite another owner's mode change (for example a phone call).
                if (audioManager.getMode() == AudioManager.MODE_IN_COMMUNICATION) audioManager.setMode(previousMode);
            } catch (RuntimeException e) { report("Restore audio mode", e); }
            communicationActive = false;
            routeChanged = false;
            previousCommunicationDevice = null;
        }
    }

    private void requireNotDisposed() {
        if (disposed) throw new IllegalStateException("MobileVoiceAudio has been disposed");
    }

    private static void setAudioPriority() {
        try { Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO); }
        catch (RuntimeException ignored) { /* Scheduling priority is optional, unlike AEC. */ }
    }

    private static void interruptAndJoin(Thread thread) {
        if (thread == null) return;
        thread.interrupt();
        boolean interrupted = false;
        for (;;) {
            try {
                thread.join();
                break;
            } catch (InterruptedException e) {
                interrupted = true; // Never release a resource still in use by its worker.
            }
        }
        if (interrupted) Thread.currentThread().interrupt();
    }

    private void pauseAndFlush(AudioTrack track) {
        try {
            if (track.getState() == AudioTrack.STATE_INITIALIZED) {
                track.pause();
                track.flush();
            }
        } catch (RuntimeException e) { report("Stop playback", e); }
    }

    private void stopRecord(AudioRecord record) {
        try {
            if (record.getRecordingState() == AudioRecord.RECORDSTATE_RECORDING) record.stop();
        } catch (RuntimeException e) { report("Stop capture", e); }
    }

    private void releaseEffect(AudioEffect effect) {
        if (effect == null) return;
        try { effect.release(); } catch (RuntimeException e) { report("Release audio effect", e); }
    }

    private void report(String operation, Throwable error) {
        String message = operation + ": " + error.getClass().getSimpleName() + ": " + error.getMessage();
        if (message.length() > 512) message = message.substring(0, 512);
        synchronized (errors) {
            if (errors.size() == 8) errors.removeFirst();
            errors.addLast(message);
        }
    }

    private static final class SampleQueue {
        private final short[] data;
        private int head;
        private int size;
        private int limit;

        SampleQueue(int capacity) {
            data = new short[capacity];
            limit = capacity;
        }

        void clear() {
            head = 0;
            size = 0;
            Arrays.fill(data, (short) 0);
        }

        void write(short[] source, int count) {
            int kept = Math.min(count, limit);
            int dropped = Math.max(0, size + kept - limit);
            head = (head + dropped) % data.length;
            size -= dropped;
            int tail = (head + size) % data.length;
            int first = Math.min(kept, data.length - tail);
            System.arraycopy(source, count - kept, data, tail, first);
            System.arraycopy(source, count - kept + first, data, 0, kept - first);
            size += kept;
        }

        int read(short[] destination, int maximum) {
            int count = Math.min(size, maximum);
            int first = Math.min(count, data.length - head);
            System.arraycopy(data, head, destination, 0, first);
            System.arraycopy(data, 0, destination, first, count - first);
            head = (head + count) % data.length;
            size -= count;
            return count;
        }
    }
}
