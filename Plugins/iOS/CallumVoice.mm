#include <TargetConditionals.h>

#if TARGET_OS_IOS

#import <AVFoundation/AVFoundation.h>
#import <AudioToolbox/AudioToolbox.h>
#import <Foundation/Foundation.h>
#import <dispatch/dispatch.h>
#include <pthread.h>
#include <sched.h>
#include <cstdarg>
#include <cstdio>
#include <cmath>
#include "CallumVoiceRing.h"

#if !__has_feature(objc_arc)
#error CallumVoice.mm requires -fobjc-arc (configured in its Unity plugin importer).
#endif

@interface CallumVoiceSessionObserver : NSObject {
    uint32_t _epoch;
}
- (instancetype)initWithEpoch:(uint32_t)epoch;
- (void)audioSessionChanged:(NSNotification*)notification;
@end

namespace callum_voice {

constexpr UInt32 MaxCallbackFrames = 65536;
constexpr UInt32 RequestedMaxFrames = 8192;
constexpr NSTimeInterval PreferredBufferDuration = 0.01;

// Control state belongs exclusively to the OS main thread. Only explicitly atomic
// fields, the SPSC rings and callback scratch storage are accessed by audio threads.
struct Engine {
    AudioUnit unit = nullptr;
    bool initialized = false;
    bool playbackWanted = false;
    bool captureWanted = false;
    bool speakerphone = true;
    bool interrupted = false;
    bool mediaLost = false;
    bool resumeBlocked = false;
    int sampleRate = 0;
    PcmRing playback;
    PcmRing capture;
    alignas(64) int16_t captureScratch[MaxCallbackFrames] = {};
    alignas(64) int16_t outputScratch[MaxCallbackFrames] = {};
    std::atomic<uint32_t> callbacksEnabled{0};
    std::atomic<uint32_t> callbacksInFlight{0};
    std::atomic<uint32_t> captureEnabled{0};
    std::atomic<uint32_t> playbackEnabled{0};
    std::atomic<int32_t> realtimeFailure{0};
    std::atomic<uint32_t> captureOverflow{0};
    std::atomic<uint32_t> wrongThread{0};
    std::atomic<uint32_t> notificationEpoch{0};
    __strong CallumVoiceSessionObserver* observer = nil;
    __strong NSString* routeSignature = nil;
    bool sessionSaved = false;
    __strong NSString* previousCategory = nil;
    __strong NSString* previousMode = nil;
    AVAudioSessionCategoryOptions previousOptions = 0;
    NSTimeInterval previousDuration = 0;
    __strong NSString* appliedCategory = nil;
    __strong NSString* appliedMode = nil;
    AVAudioSessionCategoryOptions appliedOptions = 0;
    NSTimeInterval appliedDuration = 0;
    bool durationChanged = false;
    char pendingError[1024] = {};
    char returnedError[1024] = {};
};

static Engine g;

static void Error(const char* format, ...) {
    size_t offset = std::strlen(g.pendingError);
    if (offset >= sizeof(g.pendingError) - 4) return;
    if (offset != 0) {
        g.pendingError[offset++] = ';';
        g.pendingError[offset++] = ' ';
    }
    va_list args;
    va_start(args, format);
    std::vsnprintf(g.pendingError + offset, sizeof(g.pendingError) - offset, format, args);
    va_end(args);
}

static bool Check(OSStatus status, const char* operation) {
    if (status == noErr) return true;
    Error("%s failed (OSStatus %d)", operation, static_cast<int>(status));
    return false;
}

static bool CheckSession(BOOL success, NSError* error, const char* operation) {
    if (success) return true;
    Error("%s failed: %s", operation, error ? error.localizedDescription.UTF8String : "unknown session error");
    return false;
}

// No formatting, ObjC messaging, dispatch, locks or allocation in audio callbacks.
static void RealtimeFailure(OSStatus status) noexcept {
    g.callbacksEnabled.store(0);
    int32_t expected = 0;
    g.realtimeFailure.compare_exchange_strong(expected, static_cast<int32_t>(status));
}

struct CallbackGuard {
    bool enabled;
    CallbackGuard() noexcept {
        g.callbacksInFlight.fetch_add(1);
        enabled = g.callbacksEnabled.load() != 0;
    }
    ~CallbackGuard() { g.callbacksInFlight.fetch_sub(1); }
};

static void Silence(AudioBufferList* buffers) noexcept {
    if (!buffers) return;
    for (UInt32 i = 0; i < buffers->mNumberBuffers; ++i) {
        AudioBuffer& buffer = buffers->mBuffers[i];
        if (buffer.mData) std::memset(buffer.mData, 0, buffer.mDataByteSize);
    }
}

static OSStatus Output(void*, AudioUnitRenderActionFlags* flags, const AudioTimeStamp*,
                       UInt32, UInt32 frames, AudioBufferList* buffers) noexcept {
    CallbackGuard guard;
    if (!guard.enabled) {
        Silence(buffers);
        if (flags) *flags |= kAudioUnitRenderAction_OutputIsSilence;
        return noErr;
    }
    if (!buffers || buffers->mNumberBuffers != 1 || frames > MaxCallbackFrames ||
        buffers->mBuffers[0].mNumberChannels != 1) {
        Silence(buffers);
        RealtimeFailure(kAudio_ParamError);
        return kAudio_ParamError;
    }
    AudioBuffer& buffer = buffers->mBuffers[0];
    const UInt32 bytes = frames * sizeof(int16_t);
    if (!buffer.mData) {
        buffer.mData = g.outputScratch;
        buffer.mDataByteSize = bytes;
    } else if (buffer.mDataByteSize < bytes) {
        Silence(buffers);
        RealtimeFailure(kAudio_ParamError);
        return kAudio_ParamError;
    }
    buffer.mDataByteSize = bytes;
    auto* destination = static_cast<int16_t*>(buffer.mData);
    const UInt32 used = g.playbackEnabled.load(std::memory_order_relaxed)
        ? g.playback.Pop(destination, frames) : 0;
    std::memset(destination + used, 0, (frames - used) * sizeof(int16_t));
    if (flags) {
        if (used == 0) *flags |= kAudioUnitRenderAction_OutputIsSilence;
        else *flags &= ~kAudioUnitRenderAction_OutputIsSilence;
    }
    // This is the actual audible far-end signal, including underrun silence. In
    // duplex mode it goes through VPIO itself, not a parallel Unity AudioSource.
    return noErr;
}

static OSStatus Input(void*, AudioUnitRenderActionFlags* flags, const AudioTimeStamp* time,
                      UInt32, UInt32 frames, AudioBufferList*) noexcept {
    CallbackGuard guard;
    if (!guard.enabled || !g.captureEnabled.load(std::memory_order_acquire) || frames == 0)
        return noErr;
    if (frames > MaxCallbackFrames) {
        RealtimeFailure(kAudioUnitErr_TooManyFramesToProcess);
        return kAudioUnitErr_TooManyFramesToProcess;
    }
    AudioBufferList buffers = {};
    buffers.mNumberBuffers = 1;
    buffers.mBuffers[0].mNumberChannels = 1;
    buffers.mBuffers[0].mDataByteSize = frames * sizeof(int16_t);
    buffers.mBuffers[0].mData = g.captureScratch;
    const OSStatus status = AudioUnitRender(g.unit, flags, time, 1, frames, &buffers);
    if (status != noErr) {
        RealtimeFailure(status);
        return status;
    }
    if (buffers.mNumberBuffers != 1 || buffers.mBuffers[0].mData != g.captureScratch ||
        buffers.mBuffers[0].mDataByteSize != frames * sizeof(int16_t)) {
        RealtimeFailure(kAudio_ParamError);
        return kAudio_ParamError;
    }
    if (flags && (*flags & kAudioUnitRenderAction_OutputIsSilence))
        std::memset(g.captureScratch, 0, frames * sizeof(int16_t));
    if (g.capture.Push(g.captureScratch, frames) != frames)
        g.captureOverflow.store(1, std::memory_order_relaxed);
    return noErr;
}

static bool Suspended() {
    return g.interrupted || g.mediaLost || g.resumeBlocked;
}

static bool CloseUnit(bool keepPlayback) {
    g.callbacksEnabled.store(0);
    g.captureEnabled.store(0);
    g.playbackEnabled.store(0);
    if (g.unit) {
        // Closing the gate precedes stopping; callbacks already inside the gate
        // retire before uninitialization, disposal, or ring reconfiguration.
        if (g.initialized) Check(AudioOutputUnitStop(g.unit), "AudioOutputUnitStop");
        while (g.callbacksInFlight.load() != 0) sched_yield();
        if (g.initialized && Check(AudioUnitUninitialize(g.unit), "AudioUnitUninitialize"))
            g.initialized = false;
        // Retain a failed-to-dispose handle for a subsequent cleanup attempt.
        // Never reopen over it: callbacks from the old unit must not see a new
        // unit or reset rings after the callback gate is reopened.
        if (!Check(AudioComponentInstanceDispose(g.unit), "AudioComponentInstanceDispose")) return false;
        g.unit = nullptr;
        g.initialized = false;
        while (g.callbacksInFlight.load() != 0) sched_yield();
    }
    g.capture.Reset();
    g.captureOverflow.store(0);
    if (!keepPlayback) g.playback.Reset();
    g.routeSignature = nil;
    return true;
}

static NSString* CurrentRouteSignature() {
    AVAudioSession* session = AVAudioSession.sharedInstance;
    NSMutableString* result = [NSMutableString stringWithFormat:@"%.3f/%.6f", session.sampleRate, session.IOBufferDuration];
    for (AVAudioSessionPortDescription* port in session.currentRoute.inputs)
        [result appendFormat:@"/i:%@:%@", port.portType, port.UID];
    for (AVAudioSessionPortDescription* port in session.currentRoute.outputs)
        [result appendFormat:@"/o:%@:%@", port.portType, port.UID];
    for (AVAudioSessionPortDescription* port in session.availableInputs)
        [result appendFormat:@"/a:%@:%@", port.portType, port.UID];
    return result;
}

static bool HasExternalRoute(AVAudioSession* session) {
    for (AVAudioSessionPortDescription* port in session.currentRoute.outputs) {
        if (![port.portType isEqualToString:AVAudioSessionPortBuiltInSpeaker] &&
            ![port.portType isEqualToString:AVAudioSessionPortBuiltInReceiver]) return true;
    }
    for (AVAudioSessionPortDescription* port in session.currentRoute.inputs)
        if (![port.portType isEqualToString:AVAudioSessionPortBuiltInMic]) return true;
    // Also defer to a newly available wired/USB/HFP input before route selection
    // settles. A speaker preference must not displace an external accessory.
    for (AVAudioSessionPortDescription* port in session.availableInputs)
        if (![port.portType isEqualToString:AVAudioSessionPortBuiltInMic]) return true;
    return false;
}

static bool SessionMatchesApplied() {
    AVAudioSession* session = AVAudioSession.sharedInstance;
    return g.appliedCategory && [session.category isEqualToString:g.appliedCategory] &&
        [session.mode isEqualToString:g.appliedMode] && session.categoryOptions == g.appliedOptions;
}

static void RemoveObservers() {
    g.notificationEpoch.fetch_add(1);
    if (g.observer) [NSNotificationCenter.defaultCenter removeObserver:g.observer];
    g.observer = nil;
}

static void InstallObservers() {
    if (g.observer) return;
    const uint32_t epoch = g.notificationEpoch.fetch_add(1) + 1;
    g.observer = [[CallumVoiceSessionObserver alloc] initWithEpoch:epoch];
    NSNotificationCenter* center = NSNotificationCenter.defaultCenter;
    for (NSString* name in @[AVAudioSessionRouteChangeNotification,
                            AVAudioSessionInterruptionNotification,
                            AVAudioSessionMediaServicesWereLostNotification,
                            AVAudioSessionMediaServicesWereResetNotification]) {
        [center addObserver:g.observer selector:@selector(audioSessionChanged:) name:name object:nil];
    }
}

static void RestoreSession() {
    RemoveObservers();
    if (g.sessionSaved) {
        AVAudioSession* session = AVAudioSession.sharedInstance;
        NSError* error = nil;
        // Avoid undoing a newer category/mode decision made by Unity or another
        // native plugin. No preferred input or sample-rate preference is changed.
        if (SessionMatchesApplied()) {
            const BOOL ok = [session setCategory:g.previousCategory mode:g.previousMode
                                       options:g.previousOptions error:&error];
            CheckSession(ok, error, "Restoring previous audio-session category/mode");
        }
        if (g.durationChanged && std::fabs(session.preferredIOBufferDuration - g.appliedDuration) < 0.000001) {
            error = nil;
            const BOOL ok = [session setPreferredIOBufferDuration:g.previousDuration error:&error];
            CheckSession(ok, error, "Restoring previous audio-session buffer preference");
        }
        // iOS exposes no public 'isActive' getter. Do not setActive:NO: doing so
        // would stop Unity's game audio. The shared session remains active.
    }
    g.sessionSaved = false;
    g.previousCategory = nil;
    g.previousMode = nil;
    g.appliedCategory = nil;
    g.appliedMode = nil;
    g.durationChanged = false;
    g.interrupted = false;
    g.mediaLost = false;
    g.resumeBlocked = false;
}

static bool ConfigureSession(bool duplex, bool preferExternalRoute) {
    AVAudioSession* session = AVAudioSession.sharedInstance;
    if (!g.sessionSaved) {
        g.previousCategory = session.category;
        g.previousMode = session.mode;
        g.previousOptions = session.categoryOptions;
        g.previousDuration = session.preferredIOBufferDuration;
        g.sessionSaved = true;
    }
    InstallObservers();
    // Category controls routing, not whether the mic is opened. Keep the call
    // category even while muted so receiver audio never jumps to the loudspeaker.
    // Playback-only RemoteIO has input explicitly disabled; no VPIO is created
    // and no microphone is opened until permission and StartCapture.
    NSString* category = AVAudioSessionCategoryPlayAndRecord;
    NSString* mode = duplex ? AVAudioSessionModeVoiceChat : AVAudioSessionModeDefault;
    AVAudioSessionCategoryOptions options = AVAudioSessionCategoryOptionMixWithOthers |
        AVAudioSessionCategoryOptionAllowBluetooth | AVAudioSessionCategoryOptionAllowBluetoothA2DP;
    if (g.speakerphone && !preferExternalRoute && !HasExternalRoute(session))
        options |= AVAudioSessionCategoryOptionDefaultToSpeaker;
    // Apply a speaker default only with built-in routes. On accessory arrival,
    // remove it even if route selection is still pending. Never force the speaker
    // with overrideOutputAudioPort or force an input: both can steal headsets.
    NSError* error = nil;
    BOOL ok = [session setCategory:category mode:mode options:options error:&error];
    if (!CheckSession(ok, error, "Configuring audio-session category/mode")) return false;
    g.appliedCategory = session.category;
    g.appliedMode = session.mode;
    g.appliedOptions = session.categoryOptions;
    error = nil;
    ok = [session setPreferredIOBufferDuration:PreferredBufferDuration error:&error];
    if (!CheckSession(ok, error, "Setting audio-session buffer preference")) return false;
    g.appliedDuration = session.preferredIOBufferDuration;
    g.durationChanged = true;
    error = nil;
    ok = [session setActive:YES error:&error];
    if (!CheckSession(ok, error, "Activating audio session")) return false;
    if (duplex && !session.inputAvailable) {
        Error("Voice-processing capture requires an available microphone route");
        return false;
    }
    return true;
}

static bool SetProperty(AudioUnitPropertyID property, AudioUnitScope scope, AudioUnitElement element,
                        const void* data, UInt32 size, const char* operation) {
    return Check(AudioUnitSetProperty(g.unit, property, scope, element, data, size), operation);
}

static bool VerifyVoiceProcessing() {
    UInt32 bypass = 1;
    UInt32 size = sizeof(bypass);
    if (!Check(AudioUnitGetProperty(g.unit, kAUVoiceIOProperty_BypassVoiceProcessing,
                                   kAudioUnitScope_Global, 0, &bypass, &size), "Reading VPIO bypass state"))
        return false;
    if (size != sizeof(bypass) || bypass != 0) {
        Error("Voice processing is bypassed; refusing unprocessed microphone capture");
        return false;
    }
    return true;
}

static bool VerifyClientFormat(AudioUnitScope scope, AudioUnitElement element) {
    AudioStreamBasicDescription format = {};
    UInt32 size = sizeof(format);
    if (!Check(AudioUnitGetProperty(g.unit, kAudioUnitProperty_StreamFormat, scope, element,
                                   &format, &size), "Reading PCM client stream format")) return false;
    const AudioFormatFlags flags = kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked;
    if (size != sizeof(format) || format.mFormatID != kAudioFormatLinearPCM ||
        format.mFormatFlags != flags || format.mSampleRate != g.sampleRate ||
        format.mChannelsPerFrame != 1 || format.mBitsPerChannel != 16 ||
        format.mBytesPerFrame != 2 || format.mBytesPerPacket != 2 || format.mFramesPerPacket != 1) {
        Error("AudioUnit did not retain the requested PCM16 mono client sample rate/format");
        return false;
    }
    return true;
}

static bool VerifyMaximumFrames() {
    UInt32 maximum = 0;
    UInt32 size = sizeof(maximum);
    if (!Check(AudioUnitGetProperty(g.unit, kAudioUnitProperty_MaximumFramesPerSlice,
                                   kAudioUnitScope_Global, 0, &maximum, &size), "Reading maximum AudioUnit frame count"))
        return false;
    if (size != sizeof(maximum) || maximum == 0 || maximum > MaxCallbackFrames) {
        Error("AudioUnit maximum slice exceeds preallocated callback storage (%u)", static_cast<unsigned>(maximum));
        return false;
    }
    return true;
}

static bool CreateUnit(bool duplex) {
    AudioComponentDescription description = {};
    description.componentType = kAudioUnitType_Output;
    description.componentSubType = duplex ? kAudioUnitSubType_VoiceProcessingIO : kAudioUnitSubType_RemoteIO;
    description.componentManufacturer = kAudioUnitManufacturer_Apple;
    AudioComponent component = AudioComponentFindNext(nullptr, &description);
    if (!component) {
        Error(duplex ? "VoiceProcessingIO is unavailable; raw microphone fallback is prohibited"
                     : "Playback-only RemoteIO is unavailable");
        return false;
    }
    if (!Check(AudioComponentInstanceNew(component, &g.unit), "Creating audio unit")) return false;
    const UInt32 enabled = 1;
    const UInt32 inputEnabled = duplex ? 1 : 0;
    const UInt32 disabled = 0;
    if (!SetProperty(kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Input, 1, &inputEnabled,
                     sizeof(inputEnabled), "Configuring microphone I/O") ||
        !SetProperty(kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Output, 0, &enabled,
                     sizeof(enabled), "Enabling output I/O")) return false;

    AudioStreamBasicDescription format = {};
    format.mSampleRate = g.sampleRate;
    format.mFormatID = kAudioFormatLinearPCM;
    format.mFormatFlags = kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked;
    format.mBytesPerPacket = sizeof(int16_t);
    format.mFramesPerPacket = 1;
    format.mBytesPerFrame = sizeof(int16_t);
    format.mChannelsPerFrame = 1;
    format.mBitsPerChannel = 16;
    // These are CLIENT formats: input of output bus 0, output of input bus 1.
    // RemoteIO/VPIO performs device/client rate conversion. Do not assume the
    // requested preferred hardware rate was honored, or relabel device-rate PCM.
    if (!SetProperty(kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &format,
                     sizeof(format), "Setting playback PCM client format")) return false;
    if (duplex) {
        if (!SetProperty(kAudioUnitProperty_StreamFormat, kAudioUnitScope_Output, 1, &format,
                         sizeof(format), "Setting capture PCM client format") ||
            !SetProperty(kAudioUnitProperty_ShouldAllocateBuffer, kAudioUnitScope_Output, 1, &disabled,
                         sizeof(disabled), "Disabling capture buffer allocation") ||
            !SetProperty(kAUVoiceIOProperty_BypassVoiceProcessing, kAudioUnitScope_Global, 0, &disabled,
                         sizeof(disabled), "Enabling VPIO voice processing") ||
            !VerifyVoiceProcessing()) return false;
    }
    const UInt32 maximum = RequestedMaxFrames;
    if (!SetProperty(kAudioUnitProperty_MaximumFramesPerSlice, kAudioUnitScope_Global, 0, &maximum,
                     sizeof(maximum), "Setting maximum AudioUnit slice")) return false;
    AURenderCallbackStruct output = {Output, nullptr};
    if (!SetProperty(kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &output,
                     sizeof(output), "Installing playback callback")) return false;
    if (duplex) {
        AURenderCallbackStruct input = {Input, nullptr};
        if (!SetProperty(kAudioOutputUnitProperty_SetInputCallback, kAudioUnitScope_Global, 1, &input,
                         sizeof(input), "Installing capture callback")) return false;
    }
    if (!Check(AudioUnitInitialize(g.unit), "Initializing audio unit")) return false;
    g.initialized = true;
    if (!VerifyClientFormat(kAudioUnitScope_Input, 0) || !VerifyMaximumFrames() ||
        (duplex && (!VerifyClientFormat(kAudioUnitScope_Output, 1) || !VerifyVoiceProcessing()))) return false;
    g.playbackEnabled.store(g.playbackWanted ? 1 : 0);
    g.callbacksEnabled.store(1);
    if (!Check(AudioOutputUnitStart(g.unit), "Starting audio unit")) return false;
    // Do not publish any capture, even during startup, before post-start checks.
    if (!VerifyMaximumFrames() || (duplex && !VerifyVoiceProcessing())) return false;
    if (g.realtimeFailure.load() != 0) {
        Error("AudioUnit failed in a realtime callback during startup");
        return false;
    }
    g.captureEnabled.store(duplex ? 1 : 0, std::memory_order_release);
    g.routeSignature = CurrentRouteSignature();
    return true;
}

static bool HasMicrophonePermission() {
    // Unity owns permission prompting and NSMicrophoneUsageDescription. Never
    // call requestRecordPermission (or instantiate VPIO) before permission exists.
    if (AVAudioSession.sharedInstance.recordPermission == AVAudioSessionRecordPermissionGranted) return true;
    Error("Microphone permission must be granted by Unity before StartCapture");
    return false;
}

static bool OpenRequestedUnit(bool preferExternalRoute) {
    if (g.captureWanted && !HasMicrophonePermission()) return false;
    return ConfigureSession(g.captureWanted, preferExternalRoute) && CreateUnit(g.captureWanted);
}

static bool Rebuild(bool keepPlayback, bool preferExternalRoute = false) {
    if (!CloseUnit(keepPlayback)) return false;
    if (!g.playbackWanted && !g.captureWanted) {
        RestoreSession();
        return true;
    }
    if (Suspended()) return false;
    if (OpenRequestedUnit(preferExternalRoute)) return true;
    // A failed VPIO may fall back to OUTPUT ONLY, never to raw capture. Preserve
    // its error and return failure even when existing playback can be recovered.
    const bool recoverPlayback = g.captureWanted && g.playbackWanted;
    g.captureWanted = false;
    if (!CloseUnit(keepPlayback)) return false;
    g.realtimeFailure.store(0);
    if (recoverPlayback && OpenRequestedUnit(preferExternalRoute)) return false;
    g.playbackWanted = false;
    if (CloseUnit(false)) RestoreSession();
    return false;
}

static void ServiceRealtimeErrors() {
    if (g.wrongThread.exchange(0)) Error("CallumVoice API must be called on the OS main thread");
    const int32_t status = g.realtimeFailure.exchange(0);
    if (status != 0) {
        Error("AudioUnit realtime callback failed (OSStatus %d); explicitly restart audio", static_cast<int>(status));
        g.captureWanted = false;
        g.playbackWanted = false;
        if (CloseUnit(false)) RestoreSession();
    }
    // A stalled Unity frame can overrun this bounded queue. Dropping samples is
    // backpressure, not loss of voice processing; do not terminate a healthy call.
    g.captureOverflow.exchange(0);
}

static bool BeginAPI(bool serviceErrors = true) {
    if (!pthread_main_np()) {
        g.wrongThread.store(1);
        return false;
    }
    // Queue APIs stay nonblocking, including on a callback fault. GetError or a
    // lifecycle call handles deferred teardown; callbacks already silence/fail closed.
    if (serviceErrors) ServiceRealtimeErrors();
    return true;
}

static void OnNotification(NSNotification* notification) {
    // Always called on main via an epoch-guarded block. Notifications generated
    // by our own category/route setup compare equal and do not cause restart loops.
    if ([notification.name isEqualToString:AVAudioSessionInterruptionNotification]) {
        const NSUInteger type = [notification.userInfo[AVAudioSessionInterruptionTypeKey] unsignedIntegerValue];
        if (type == AVAudioSessionInterruptionTypeBegan) {
            g.interrupted = true;
            CloseUnit(false);
        } else {
            g.interrupted = false;
            const NSUInteger options = [notification.userInfo[AVAudioSessionInterruptionOptionKey] unsignedIntegerValue];
            g.resumeBlocked = (options & AVAudioSessionInterruptionOptionShouldResume) == 0;
            if (g.resumeBlocked) Error("Audio interruption ended without automatic-resume permission; explicitly restart audio");
            else if (!g.mediaLost) Rebuild(false);
        }
    } else if ([notification.name isEqualToString:AVAudioSessionMediaServicesWereLostNotification]) {
        g.mediaLost = true;
        CloseUnit(false);
    } else if ([notification.name isEqualToString:AVAudioSessionMediaServicesWereResetNotification]) {
        g.mediaLost = false;
        if (!Suspended()) Rebuild(false);
    } else if (!Suspended() && (g.playbackWanted || g.captureWanted)) {
        NSString* signature = CurrentRouteSignature();
        const NSUInteger reason = [notification.userInfo[AVAudioSessionRouteChangeReasonKey] unsignedIntegerValue];
        const bool releaseSpeakerDefault = reason == AVAudioSessionRouteChangeReasonNewDeviceAvailable &&
            (g.appliedOptions & AVAudioSessionCategoryOptionDefaultToSpeaker) != 0;
        if (!g.unit || ![signature isEqualToString:g.routeSignature] || !SessionMatchesApplied() || releaseSpeakerDefault)
            Rebuild(false, releaseSpeakerDefault);
    }
}

static void QueueNotification(NSNotification* notification, uint32_t epoch) {
    // Epoch belongs to the observer registration, not the delivery time. Even an
    // old observer callback racing Dispose/restart cannot target the new session.
    dispatch_async(dispatch_get_main_queue(), ^{
        if (g.observer && epoch == g.notificationEpoch.load()) OnNotification(notification);
    });
}

} // namespace callum_voice

@implementation CallumVoiceSessionObserver
- (instancetype)initWithEpoch:(uint32_t)epoch {
    self = [super init];
    if (self) _epoch = epoch;
    return self;
}
- (void)audioSessionChanged:(NSNotification*)notification {
    callum_voice::QueueNotification(notification, _epoch);
}
@end

// C linkage and explicit visibility are required for Unity IL2CPP __Internal imports.
#define CALLUM_EXPORT extern "C" __attribute__((visibility("default"), used))

CALLUM_EXPORT int CallumVoice_StartPlayback(int sampleRate) {
    using namespace callum_voice;
    if (!BeginAPI()) return 0;
    if (sampleRate < 8000 || sampleRate > 96000) {
        Error("PCM sample rate must be between 8000 and 96000 Hz");
        return 0;
    }
    if (g.interrupted || g.mediaLost) {
        Error("Cannot start playback while the audio session is interrupted or unavailable");
        return 0;
    }
    g.resumeBlocked = false;
    if (g.playbackWanted && g.unit && g.callbacksEnabled.load() && g.sampleRate == sampleRate) return 1;
    if (g.sampleRate != sampleRate) {
        if (!CloseUnit(false)) return 0;
        g.sampleRate = sampleRate;
        // Hard latency bounds, not a target. Managed Update should feed 20-ms
        // chunks to maintain 40-60 ms; overflow drops newest data, never grows.
        g.playback.Configure(static_cast<uint32_t>(sampleRate * 120 / 1000));
        g.capture.Configure(static_cast<uint32_t>(sampleRate * 200 / 1000));
    }
    g.playbackWanted = true;
    return Rebuild(true) ? 1 : 0;
}

CALLUM_EXPORT int CallumVoice_StartCapture() {
    using namespace callum_voice;
    if (!BeginAPI()) return 0;
    if (g.sampleRate == 0) {
        Error("StartPlayback(sampleRate) must configure the PCM rate before StartCapture");
        return 0;
    }
    if (!HasMicrophonePermission()) return 0;
    if (g.interrupted || g.mediaLost) {
        Error("Cannot start capture while the audio session is interrupted or unavailable");
        return 0;
    }
    g.resumeBlocked = false;
    if (g.captureWanted && g.unit && g.captureEnabled.load()) return 1;
    g.captureWanted = true;
    return Rebuild(true) ? 1 : 0;
}

CALLUM_EXPORT void CallumVoice_StopCapture() {
    using namespace callum_voice;
    if (!BeginAPI()) return;
    if (!g.captureWanted) return;
    g.captureWanted = false;
    // Dispose VPIO completely, clearing capture after callbacks retire. If
    // playback is wanted it resumes in microphone-disabled RemoteIO.
    Rebuild(true);
}

CALLUM_EXPORT void CallumVoice_StopPlayback() {
    using namespace callum_voice;
    if (!BeginAPI()) return;
    if (!g.playbackWanted) return;
    g.playbackWanted = false;
    // Capture may continue in VPIO with silence as its far-end reference.
    Rebuild(false);
}

CALLUM_EXPORT void CallumVoice_WritePlayback(const int16_t* samples, int count) {
    using namespace callum_voice;
    if (!BeginAPI(false)) return;
    if (count < 0 || (count > 0 && !samples)) {
        Error("Invalid playback PCM buffer/count");
        return;
    }
    if (count == 0 || !g.unit || !g.playbackWanted || Suspended() || !g.callbacksEnabled.load()) return;
    const uint32_t written = g.playback.Push(samples, static_cast<uint32_t>(count));
    if (written != static_cast<uint32_t>(count))
        Error("Playback queue overflow: newest samples were dropped (120-ms hard limit)");
}

CALLUM_EXPORT int CallumVoice_ReadCapture(int16_t* samples, int maxSamples) {
    using namespace callum_voice;
    if (!BeginAPI(false)) return 0;
    if (maxSamples < 0 || (maxSamples > 0 && !samples)) {
        Error("Invalid capture PCM buffer/count");
        return 0;
    }
    if (!g.captureWanted || !g.unit || Suspended() || !g.callbacksEnabled.load()) return 0;
    return static_cast<int>(g.capture.Pop(samples, static_cast<uint32_t>(maxSamples)));
}

CALLUM_EXPORT int CallumVoice_GetPlaybackBufferedSamples() {
    using namespace callum_voice;
    if (!BeginAPI(false)) return 0;
    return static_cast<int>(g.playback.BufferedOnProducer());
}

CALLUM_EXPORT int CallumVoice_SetSpeakerphone(int on) {
    using namespace callum_voice;
    if (!BeginAPI()) return 0;
    const bool wanted = on != 0;
    if (g.speakerphone == wanted) return 1;
    g.speakerphone = wanted;
    // Apply routing during playback-only calls too, without enabling microphone I/O.
    if ((!g.captureWanted && !g.playbackWanted) || Suspended()) return 1;
    return Rebuild(true) ? 1 : 0;
}

CALLUM_EXPORT const char* CallumVoice_GetError() {
    using namespace callum_voice;
    if (!BeginAPI()) return "CallumVoice API must be called on the OS main thread";
    if (g.pendingError[0] == '\0') {
        g.returnedError[0] = '\0';
        return nullptr;
    }
    std::memcpy(g.returnedError, g.pendingError, sizeof(g.returnedError));
    g.pendingError[0] = '\0';
    // Other API calls and Dispose never mutate returnedError. The pointer/content
    // remain valid until the NEXT GetError, which drains a new message or null.
    return g.returnedError;
}

CALLUM_EXPORT void CallumVoice_Dispose() {
    using namespace callum_voice;
    if (!BeginAPI()) return;
    g.captureWanted = false;
    g.playbackWanted = false;
    if (!CloseUnit(false)) return;
    RestoreSession();
    g.realtimeFailure.store(0);
    g.captureOverflow.store(0);
    g.sampleRate = 0;
    g.speakerphone = true;
}

#endif // TARGET_OS_IOS
