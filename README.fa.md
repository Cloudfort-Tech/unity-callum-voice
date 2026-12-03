# Callum — SDK چت صوتی برای Unity (راهنمای فارسی)

Callum کتابخانه صوتی CloudFort است که در این پروژه vendored شده. بازی کافی است
یک `CallemBehaviour` در scene بگذارد (یا مستقیم `VoiceClient` را هدایت کند)،
وارد یک اتاق نام‌دار روی سرور صوتی Callum (`callem.cloudfort.ir`) شود، و
بازیکنان همان اتاق صدای هم را با echo cancellation می‌شنوند — روی Editor،
Android و iOS.

نسخه انگلیسی: `README.md` همین پوشه.

## فهرست

- [ساختار](#ساختار)
- [شروع سریع](#شروع-سریع)
- [پیکربندی](#پیکربندی)
- [مسیر جریان صدا](#مسیر-جریان-صدا)
- [معماری صوت موبایل](#معماری-صوت-موبایل)
- [سیاست تأخیر و jitter](#سیاست-تأخیر-و-jitter)
- [دسترسی‌ها و تنظیم build](#دسترسیها-و-تنظیم-build)
- [استفاده از کد بازی (نمونه KasoSher)](#استفاده-از-کد-بازی)
- [عیب‌یابی](#عیبیابی)
- [تغییرات اخیر](#تغییرات-اخیر)

## ساختار

```
Assets/Callum/
├── Callum.Voice/                 # SDK فعلی صوت (namespace Callum.Voice)
│   ├── VoiceClient.cs            # کلاینت WebSocket: اتاق، peerها، صف ارسال
│   ├── VoiceConfig.cs            # سرور، کلید، sample rate، فلگ‌های AEC/NS/AGC
│   ├── VoiceClientState.cs       # enum وضعیت: Disconnected → … → InRoom
│   ├── IAudioEngine.cs           # قرارداد engine که کلاینت با آن حرف می‌زند
│   ├── UnityAudioEngine.cs       # engine پیش‌فرض: ring buffer هر peer، میکس، resample
│   └── MobileVoiceBackend.cs     # پل audio native موبایل + MobileAudioPump
├── CallemBehaviour.cs            # پاکت MonoBehaviour با UnityEvents (راه آسان)
├── Callem*.cs, WsTransport.cs, UdpTransport.cs, CallemAudioHelper.cs
│                                 # لایه realtime قدیمی Callem (نت‌کد قبلی؛ فقط برای
│                                 # مرجع مانده — کار جدید از Callum.Voice است)
├── Plugins/
│   ├── Android/CallumVoice.androidlib/   # MobileVoiceAudio.java (با Gradle یونیتی کامپایل می‌شود)
│   └── iOS/CallumVoice.mm, CallumVoiceRing.h   # بک‌اند VoiceProcessingIO
├── Editor/CallumVoiceIosBuild.cs # post-process: درج مجوز میکروفون در Info.plist
├── Examples/                     # CallemExample، GameController، VoiceChatUI
└── TestMinimal*.cs، TestRef.cs   # فایل‌های دست‌یک توسعه (در مسیر gameplay نیستند)
```

asmdef ندارد؛ همه‌چیز در `Assembly-CSharp` کامپایل می‌شود.

## شروع سریع

مسیر Inspector (همان کاری که بازی می‌کند):

1. یک GameObject خالی → **Add Component → Callem Client** (`CallemBehaviour`).
2. **Server** را روی `callem.cloudfort.ir`، **Api Key** را روی کلید اکانت
   Callum (پیشوند `vc_live_` — به یک بازی قید شده) و **Room Id** بگذارید؛ اگر
   می‌خواهید خودکار وصل شود **Connect On Start** را تیک بزنید.
3. UnityEventها (`OnConnected`, `PeerJoined`, `PeerSpeaking`, …) را در Inspector
   وصل کنید یا در کد به eventهای `VoiceClient` subscribe کنید.
4. کنترل mute یک‌به‌یک است: `StartMicrophone()/StopMicrophone()` و
   `EnableSpeaker()/DisableSpeaker()`.

مسیر کد: `new VoiceClient(new VoiceConfig{ … })` بسازید، eventها را بگیرید،
`await ConnectAsync()`، `JoinRoomAsync(room)`، `EnableMicAsync()`. همه فراخوانی
چرخه عمر باید روی main thread یونیتی اجرا شوند (کلاینت خودش assert می‌کند).

## پیکربندی

فیلدهای `VoiceConfig` و پیش‌فرض‌ها:

| فیلد | پیش‌فرض | توضیح |
| --- | --- | --- |
| `Server` | — | فقط host؛ طرح‌وار با `UseTls` تعیین می‌شود |
| `ApiKey` | — | کلید اکانت Callum؛ در URL دست‌دهی lobby هم فرستاده می‌شود |
| `PeerId` | — | هویتی که به اتاق نشان داده می‌شود |
| `UseTls` | `null` | null = خودکار (`ws` مگر secure درخواست شود) |
| `SampleRate` | 48000 | نرخ capture، wire و playback |
| `AutoReconnect` / `MaxReconnectAttempts` / `ReconnectDelay` | true / 5 / 2s | |
| `EchoCancellation`, `NoiseSuppression`, `AutoGainControl` | true | روی موبایل AEC اجباری است؛ AGC native غیرفعال است |

`CallemBehaviour` همین گزینه‌ها را در Inspector دارد بعلاوه
`peerTimeoutSeconds` (پیش‌فرض ۵ — peerهای بی‌اثر حذف می‌شوند) و بازیابی
credential از `Cloudfort.Platform.SecureStore` تا کلید dev hard-code نشود.

## مسیر جریان صدا

```
capture ──► فریم PCM16 ──► WebSocket binary ──► fan-out سرور در اتاق
                                                        │
peer ring buffer (jitter) ◄── receive ◄─────────────────┘
        │
   mix + resample ──► دستگاه پخش
```

- **Capture:** روی دسکتاپ هر tick 20ms PCM؛ روی موبایل صف capture native یک‌بار
  در هر فریم رندر تخلیه می‌شود (سقف drain 100ms).
- **مسیر ارسال:** فریم‌های ضبط‌شده وارد یک صف FIFO کران‌دار
  (`PendingAudio`، ۴ فریم ≈ 80ms) می‌شوند که یک حلقه فرستنده برای هر session
  تخلیه‌شان می‌کند. socket گیرکرده صدا را **تأخیر** می‌دهد نه **حذف**؛ بعد از
  سقف صف، *قدیمی‌ترین* فریم حذف می‌شود تا صحبت زنده پیوسته بماند. `StopMic` و
  بستن session صف را خالی می‌کنند تا صدای بعد از mute هرگز دیررس نرسد.
- **مسیر دریافت:** هر peer ring buffer خودش را دارد (`UnityAudioEngine`)؛
  پخش بعد از prebuffer لرزش (~`receiveBufferMilliseconds`، پیش‌فرض 80ms)
  شروع می‌شود و یک قطعی کوتاه با آستانه‌ی نصف همان prebuffer از سرگرفته
  می‌شود، نه از صفر.
- **تشخیص صحبت:** بررسی RMS برای هر peer رویداد `PeerSpeaking`/`PeerStopped`
  می‌زند — برای نشانگر آواتار.

## معماری صوت موبایل

روی Android/iOS engine، callback صوت یونیتی را کنار می‌گذارد و مستقیم با
stack ارتباطی پلتفرم حرف می‌زند تا AEC سخت‌افزاری سیگنال واقعی far-end را ببیند:

- **اندروید** — `MobileVoiceAudio.java` در androidlib:
  `AudioRecord` (منبع `VOICE_COMMUNICATION`، AEC اجباری) و `AudioTrack`
  (`USAGE_VOICE_COMMUNICATION`)، هر دو با thread جاوای اختصاصی و صف نمونه
  non-blocking کران‌دار. `MobileAudioPump` (main thread، یک‌بار در هر `Update`)
  حدود 100ms در صف نگه می‌دارد و با `getPlaybackHeadroomSamples()` محدود
  می‌شود تا burst جبران‌بعد از- hitch هرگز صف را سرریز نکند.
- **iOS** — `CallumVoice.mm`: AudioUnit از نوع VoiceProcessingIO با حلقه
  lock-free SPSC (`CallumVoiceRing.h`، ظرفیت 65536). ورودی/خروجی خام میکروفون
  عمداً مجاز نیست؛ AEC از خود پلتفرم می‌آید.
- **Editor/دسکتاپ** — `OnAudioFilterRead` ساده، بدون کد native.

شکاف معماری `IMobileVoiceBackend` است؛ `SetSpeakerphoneOn` بین گوشی و
بلندگو مسیردهی می‌کند.

## سیاست تأخیر و jitter

انتخاب‌های آگاهانه بافر، به ترتیب تازگی:

- بافر درایور AudioTrack ≈ مجموع 120ms / burst 40ms (اندروید). hitch فریم
  گوشی به‌راحتی از 20ms بیشتر است؛ درایور باید از آن بلندتر دوام بیاورند وگرنه
  هر hitch به‌صورت وقفه صدا پخش می‌شود.
- صف ارسال حداکثر ۴ فریم؛ حذف به ترتیب قدیمی‌ترین.
- prebuffer پخش 80ms با resume در آستانه نصف (`_primed`)، سقف trim حلقه هر
  peer 300ms.
- drain capture native حداکثر 100ms در هر `Update` (تا stall بلند، مسیر
  انکودر را سیل نکند).

## دسترسی‌ها و تنظیم build

- **اندروید**: `AndroidManifest.xml` موجود در androidlib دسترسی‌های
  `RECORD_AUDIO` و `MODIFY_AUDIO_SETTINGS` را اعلام می‌کند (minSdk 23،
  compileSdk 33). مجوز runtime با
  `IAudioEngine.RequestMicrophonePermission()` گرفته می‌شود.
- **iOS**: `Editor/CallumVoiceIosBuild.cs` بعد از build پروژه Xcode، توضیح
  استفاده از میکروفون را به Info.plist تزریق می‌کند.
- خروجی‌های `build/` و `Verification~/` داخل androidlib کش Gradle هستند؛
  یونیتی دوباره تولیدشان می‌کند — دستی ویرایششان نکنید.

## استفاده از کد بازی

`Assets/Scripts/Networking/VoiceChatManager.cs` نمونه درون‌پروژه‌ای است:

- نام اتاق = `"match-" + matchCode` که `matchCode` از matchmaking سرویس **Top**
  می‌آید، پس فقط دو بازیکن جفت‌شده اتاق مشترک دارند.
- سیاست: اسپیکر روشن / میکروفون mute در شروع؛ میکروفون فقط وقتی اسپیکر فعال
  است می‌تواند زنده باشد (خاموش‌کردن اسپیکر، میکروفون را هم force-mute می‌کند).
- Ducking: وقتی میکروفون و اسپیکر هر دو فعال‌اند، صدای موزیک به ۵٪ افت می‌کند.

## عیب‌یابی

| علامت | کجا را ببینید |
| --- | --- |
| صدای راه‌دور تکه‌تکه/پرپر | تیک `logDiagnostics` را روی `UnityAudioEngine` روشن کنید؛ شمارنده‌ها را ببینید — حذف در فرستنده (سرریز `PendingAudio`)، underrun گیرنده، عمق صف |
| خطای "Must be in a room" بلافاصله بعد از join | `JoinRoom` async است؛ قبل از تنظیم mic/speaker صبر `IsInRoom`/`RoomJoined` (ویس‌چت‌منیجر تا ۵s poll می‌کند) |
| بعد از بک‌گراند شدن، میکروفون کار نمی‌کند | لاگ watchdog گیرکردن جاوا (`AudioTrack stalled…`) را چک و reconnect کنید |
| اکو روی بلندگو | AEC فقط روی `VOICE_COMMUNICATION`/`USAGE_VOICE_COMMUNICATION` کار می‌کند؛ از صحت `SetSpeakerphoneOn(true)` مطمئن شوید |
| بی‌صدایی کامل / بدون peer | کلید API باید به همان بازی/اتاق قید باشد؛ مسیر دست‌دهی lobby: `/ws?room=__lobby__…` |

تگ لاگ: `[VoiceChat]` (لایه بازی) و `Debug` یونیتی از engine.

## تغییرات اخیر

- **۲۰۲۶-۱۲-۰۳ — فیکس پرپر صدا روی موبایل، بخش دوم** (ریشه‌ها با مقایسه با
  engine مرجع MAUI پیدا شد):
  - فرستنده: سیاست «اگر ارسالی در جریان است فریم را دور بریز» با صف FIFO
    کران‌دار (توضیح بالا) جایگزین شد؛ فریم‌های قدیمی حذف می‌شوند و صحبت زنده
    از stall شبکه سالم رد می‌شود.
  - اندروید: بافر درایور AudioTrack از یک burst 20ms به حدود 120ms (burst
    40ms) رسید و `nativePlaybackCapacity` حالا مجموع بافر درایور است تا
    headroom دقیقاً همان چیزی باشد که `WRITE_NON_BLOCKING` قبول می‌کند.
- **آبان/آذر ۱۴۰۵ (زودتر همین فصل)** — پامپ پخش ~100ms در صف نگه می‌دارد با
  clamp headroom (`getPlaybackHeadroomSamples`)، و حلقه peer بعد از گرسنگی
  کوتاه با آستانه نصف prebuffer ازسرگیری می‌کند نه pause تا full refill.
- **بک‌اند iOS + تزریق مجوز** (شهریور ۱۴۰۵)؛ **بک‌اند native اندروید** با AEC
  اجباری؛ اتصال `CallemBehaviour` به credential store (آذر ۱۴۰۵).
