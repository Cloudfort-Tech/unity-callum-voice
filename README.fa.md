# Callum — SDK چت صوتی برای Unity (راهنمای فارسی)

Callum کتابخانه صوتی CloudFort است که در این پروژه vendored شده. بازی کافی است
یک `CallemBehaviour` در scene بگذارد (یا مستقیم `VoiceClient` را هدایت کند)،
وارد یک اتاق نام‌دار روی سرور صوتی Callum (`callem.cloudfort.ir`) شود، و
بازیکنان همان اتاق صدای هم را با echo cancellation می‌شنوند — روی Editor،
Android و iOS.

صدا روی **پروتکل v2** حرکت می‌کند: فریم‌های Opus (Concentus)، یک data plane
احراز‌شده روی UDP وقتی شبکه اجازه دهد، جای‌دهی مکانی (spatial) peerهای راه‌دور،
noise gate قبل از انکودر، و RTT اندازه‌گیری‌شده. سروری که قدیمی‌تر از v2 باشد
هم کار می‌کند: کلاینت روی همان WebSocket به framing PCM قدیمی برمی‌گردد و اتاق
از کار نمی‌افتد.

اینکه صدا روی کدام سوکت برود یک سوئیچ است، نه حدس: `TransportMode` بین UDP و
WebSocket/TCP انتخاب می‌کند — با یک مقدار در config، با سازنده `CallumClient`، یا با
dropdown در Inspector یونیتی؛ بخش [انتخاب UDP یا WebSocket](#انتخاب-udp-یا-websocket).

نسخه انگلیسی: `README.md` همین پوشه.

## فهرست

- [ساختار](#ساختار)
- [شروع سریع](#شروع-سریع)
- [پیکربندی](#پیکربندی)
- [انتخاب UDP یا WebSocket](#انتخاب-udp-یا-websocket)
- [سطح پروتکل v2](#سطح-پروتکل-v2)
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
│   ├── VoiceChannelV2.cs         # data plane نسخه 2: gate → Opus → UDP/WebSocket، spatial، RTT
│   ├── VoiceConfig.cs            # سرور، کلید، sample rate، AEC/NS/AGC + کلید v2
│   ├── TransportMode.cs          # سوئیچ حمل‌ونقل UDP ⇄ WebSocket/TCP (Auto / WebSocket / Udp)
│   ├── VoiceClientState.cs       # enum وضعیت: Disconnected → … → InRoom
│   ├── IAudioEngine.cs           # قرارداد engine که کلاینت با آن حرف می‌زند (+ IPeerSpatialAudio)
│   ├── UnityAudioEngine.cs       # engine پیش‌فرض: ring buffer هر peer، میکس، resample
│   ├── MobileVoiceBackend.cs     # پل audio native موبایل + MobileAudioPump
│   ├── Wire/CallumPacket.cs      # framing 0CF مشترک با relay گو و بقیه SDKها
│   ├── Wire/JsonFlat.cs          # خواننده/نویسنده JSON کم‌هزینه (بدون System.Text.Json، Unity-safe)
│   ├── Codec/OpusAudioCodec.cs   # خط لوله انکود/دیکد Concentus + FEC درون‌باند
│   ├── Audio/NoiseGate.cs        # gate تطبیقی + میدان spatial (falloff، pan برابر-توان)
│   └── Transport/UdpDataChannel.cs # plane داده UDP با توکن، keepalive و RTT
├── CallemBehaviour.cs            # پاکت MonoBehaviour با UnityEvents (راه آسان)
├── CallemAudioHelper.cs          # توابع کمکی PCM
├── Plugins/
│   ├── Concentus/Concentus.dll   # Opus کاملاً managed (نسخه/منبع در README خودش)
│   ├── Android/CallumVoice.androidlib/   # MobileVoiceAudio.java (با Gradle یونیتی کامپایل می‌شود)
│   └── iOS/CallumVoice.mm, CallumVoiceRing.h   # بک‌اند VoiceProcessingIO
├── Editor/CallumVoiceIosBuild.cs # post-process: درج مجوز میکروفون در Info.plist
├── Cloudfort/CallumClient.cs     # نمای `using Cloudfort.Callum;` که در مستندات آمده
├── package.json                  # مانیفست UPM (نام `ir.cloudfort.callum-voice`)
├── Examples/CallemExample.cs     # demo‌ای که scene نمونه واقعاً استفاده می‌کند
├── Examples~/GameController.cs, VoiceChatUI.cs
│                                 # دمو‌های TextMeshPro؛ `~` آن‌ها را از
│                                 # اسمبلی کامپایل‌شده بیرون می‌گیرد تا TMP
│                                 # اختیاری بماند
└── Tests~/                       # تست‌های اتصال: `dotnet test Tests~/Callum.Voice.Tests`
```

`Callum.Voice.asmdef` خودکار ارجاع می‌شود، پس کد بازی در `Assembly-CSharp` بدون تنظیم به
کلاس‌ها دسترسی دارد. Unity اسکریپت‌های پکیج UPM بدون asmdef را نادیده می‌گیرد. اگر کد خودتان
asmdef دارد، `Callum.Voice` را به ارجاع‌های آن اضافه کنید.

## نصب

دو مسیر منتشرشده، هر دو از همین پوشه:

- **`.unitypackage`** — وارد کردن به `Assets/`. محتوای پکیج همین پوشه است، پس
  خروجی گرفتن از آن کل کار است.
- **UPM، «Add package from git URL»** — یونیتی ریپوی git را با
  `package.json` در **ریشهٔ ریپو** تشخیص می‌دهد، پس ریپوی منتشرشده
  (`Cloudfort-Tech/unity-callum-voice`) باید *همین پوشه را به‌عنوان ریشهٔ خود*
  داشته باشد: `package.json`، `Callum.Voice/`، `Cloudfort/`، `Plugins/`،
  `Editor/` در سطح بالا. `package.json` دقیقاً برای همین اینجا commit شده و
  داخل `Assets/` بی‌اثر است.

`package.json` مقدار `"unity": "2021.3"` را اعلام می‌کند. این کفِ نسخه از خواندن
static کد به‌دست آمده، نه از نصب تست‌شده («تخمین»): کدک سیم از `Span<T>` و
`System.Buffers.Binary.BinaryPrimitives` استفاده می‌کند، پس **API Compatibility
Level پروژه باید .NET Standard 2.1** باشد (پیش‌فرض یونیتی ۲۰۲۱.۲ به بعد) و روی
پروفایل قدیمی .NET Standard 2.0 resolve نمی‌شود. آنچه اینجا است، عملاً با
یونیتی **6000.5.8f1** (نسخهٔ ادیتور KasoSher) ساخته و اجرا شده؛ مسیر
Android/iOS به build واقعی روی دستگاه نیاز دارد.

**هیچ چیزی در پکیج به بازی وابسته نیست.** قبلاً وابسته بود:
`CallemBehaviour` مستقیم `Cloudfort.Platform.SecureStore` را می‌خواند — نوعی که
در `Assets/Top` خود بازی است — و دو اسکریپت demo هم TMP import می‌کردند. حالا
هیچ‌کدام نیست: `CallemBehaviour.CredentialSource` یک هوک است که خود پروژه آن را
ست می‌کند (در KasoSher از `Assets/Scripts/PlatformCredentials.cs`، قبل از بارگذاری
صحنه) و UI دموی TMP به `Examples~/` رفته. پکیج را در هر پروژه‌ای نصب کنید،
تنها کامپایل می‌شود؛ نام‌های کلیدهایی که دنبالشان می‌گردد `callum.host` و
`callum.api_key` است.

### پلتفرم‌های پشتیبانی‌شده

استندالون (ویندوز/macOS/لینوکس)، اندروید و iOS — هر با Mono و هر با IL2CPP:
`UnityAudioEngine` با `Microphone.Start` ضبط می‌کند و در `OnAudioFilterRead` میکس
می‌کند، و planes UDP پروتکل v2 هم روی این پلتفرم‌ها کار می‌کند.

**WebGL پشتیبانی نمی‌شود.** در پلیر مرورگر هیچ `System.Net` socket ای نیست (پس
`ClientWebSocket` استثنا می‌دهد)، thread برای capture وجود ندارد، و
`Microphone` عملاً بی‌عمل است؛ صدا در WebGL به یک پل jslib روی WebAudio/WebSocket
نیاز دارد که این پکیج آن را ندارد. `CallumClient.IsSupportedPlatform` قبل از
تلاش informing می‌کند، سازنده با همان دلیل `PlatformNotSupportedException`
می‌دهد، و `CallemBehaviour.Connect()` به‌جای شکست مبهم وسط سشن، یک خطای صریح
لاگ می‌کند.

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
| `UseTls` | `null` | null یعنی WSS، مگر برای `localhost`، `*.local` و IP خالی؛ برای relay بدون TLS پشت دامنه `false` بگذارید |
| `SampleRate` | 48000 | نرخ capture، wire و playback |
| `AutoReconnect` / `MaxReconnectAttempts` / `ReconnectDelay` | true / 5 / 2s | |
| `EchoCancellation`, `NoiseSuppression`, `AutoGainControl` | true | روی موبایل AEC اجباری است؛ AGC native غیرفعال است |
| `UseProtocolV2` | true | false = فقط framing PCM/WebSocket قدیمی |
| `UseOpus` | true | فشرده‌سازی خاموش ⇒ PCM Int16 داخل همان framing v2 |
| `OpusFrameMilliseconds` | 20 | 2.5/5/10/20/40/60؛ به relay هم اعلام می‌شود تا اتاق pin کند |
| `OpusBitrate` / `OpusComplexity` | 24000 / 10 | اندازه‌گیری‌شده ≈28kbps روی سیم در برابر 768kbps برای PCM |
| `EnableOpusFec` / `ExpectedPacketLossPercent` | true / 15 | افزونگی درون‌باند تا یک datagram گم‌شده قابل بازیابی باشد |
| `EnableOpusDtx` | true | سکوت به تقریب صفر فشرده می‌شود (gate قبل از آن اجرا می‌شود) |
| `EnableNoiseGate` / `NoiseGateThreshold` / `NoiseGateHangover` | true / 0.012 / 220ms | threshold صفر = کف نویز تطبیقی |
| `EnableSpatialAudio` / `SpatialMinDistance` / `SpatialMaxDistance` | true / 1m / 60m | gain هر peer از موقعیت‌ها، نه 3D sound یونیتی |
| `UdpHandshakeTimeoutSeconds` | 5 | بعد از آن کلاینت بدون خطا روی WebSocket می‌ماند |
| `TransportMode` | `Auto` | سوئیچ UDP/TCP: `Auto` / `WebSocket` / `Udp` — بخش [انتخاب UDP یا WebSocket](#انتخاب-udp-یا-websocket) |
| `UdpHostOverride` | `""` | میزبان UDP را به‌جای مقدار اعلامی relay پین می‌کند (مثلاً `194.62.43.188`)؛ خالی = مقدار relay |
| `UdpPortOverride` | 0 | پورت UDP را پین می‌کند؛ 0 = پورت اعلامی relay |

## انتخاب UDP یا WebSocket

`TransportMode` (فایل `Callum.Voice/TransportMode.cs`) تنها کلیدی است که تعیین می‌کند
صدا روی کدام سوکت برود. عوض‌کردنش چیزی را روی سیم تغییر نمی‌دهد: framing نسخه 2 با
پیشوند `0CF` روی هر دو حامل بایت‌به‌بایت یکسان است، و همین اجازه می‌دهد یک peer روی
UDP و یک peer روی WebSocket در همان اتاق با هم حرف بزنند.

| حالت | رفتار | کِی استفاده کنیم |
| --- | --- | --- |
| `Auto` | رفتار امروز. به‌محض اینکه relay یک `udp_token` بدهد سوکت UDP bound می‌شود؛ اگر توکن نرسد یا دست‌دهی کامل نشود، صدا **بی‌صدا** روی همان WebSocket می‌ماند. | پیش‌فرض. وقتی می‌خواهید صدا روی هر شبکه‌ای کار کند و `Transport` بگوید کدام plane برنده شده است. |
| `WebSocket` | هرگز سوکت UDP باز نمی‌کند، حتی وقتی توکن صادر می‌شود: توکن نگه داشته می‌شود (تازه‌سازی‌ها برای relay ارزان می‌ماند) و نادیده گرفته می‌شود. صدا، موقعیت‌ها و RTT با ping/pong همه روی connection کنترل، با همان framing نسخه 2 می‌روند. | شبکه‌هایی که UDP را می‌بندند یا محدود می‌کنند، عبور از proxy، یا یک پورت برای همه‌چیز. هزینه‌اش head-of-line blocking در TCP است. |
| `Udp` | data plane روی UDP **الزامی** است. فریم صوتی روی connection کنترل حمل نمی‌شود: تا وقتی UDP بالا نیاید هیچ ارسالی نیست، `FramesRefused` فریم‌های نگه‌داشته را می‌شمارد، و رویداد degrade یک‌بار با دلیلی که نام حالت را می‌گوید fire می‌شود. | وقتی بازگشت بی‌صدای TCP بدتر از یک شکست آشکار است — تماسی که نباید degrade شود، یا راستی‌آزمایی اینکه UDP واقعاً کار می‌کند. |

سه در، یک معنا:

```csharp
// (a) یک انتساب در config
var config = new VoiceConfig { Server = "callem.cloudfort.ir", ApiKey = key, PeerId = peer,
                               TransportMode = TransportMode.Udp };

// (b) همان نمای مستندات: پارامتر سازنده، یا عوض‌کردن در زمان اجرا
var client = new CallumClient("vc_live_…", transportMode: TransportMode.WebSocket);
client.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);   // join بعدی، بدون قطع تماس
```

```csharp
// (c) Inspector یونیتی → Callem Client → گروه "Protocol v2" → dropdown **Transport Mode**،
//     با Udp Host Override و Udp Port Override کنارش؛ یا از کد بازی:
callemBehaviour.SetTransportMode(TransportMode.Udp, "194.62.43.188", 1111);
```

`SetTransportMode` فقط config را می‌نویسد، پس تغییر از **join بعدی** (و از تازه‌سازی
بعدی توکن توسط relay) اعمال می‌شود و به‌خودی‌خود یک session زنده را نمی‌شکند: همان
plane که اکنون صدا را می‌برد تا بازسازی channel به کارش ادامه می‌دهد. اگر در سازنده
`transportMode` صریح داده شود، بر انتخابِ `config` اولویت دارد؛ `Auto` یعنی «همانکه
config گفته بود».

**چرا override وجود دارد:** در deployment اندازه‌گیری‌شده، control plane پشت یک دامنه و
reverse proxy سرو می‌شود، در حالی که UDP فقط روی IP خام پاسخ می‌دهد
(`194.62.43.188:1111`). `UdpHostOverride` و `UdpPortOverride` همان endpoint را پین
می‌کنند، صرف‌نظر از آنچه relay اعلام می‌کند — خالی/0 یعنی «مقدار اعلامی را معتبر بدان».
پین وقتی اعمال می‌شود که bind مجاز باشد (`Auto` و `Udp`)؛ در حالت `WebSocket` اصلاً
سوکتی باز نمی‌شود.

**خواندن یک session با UDP اجباری:** تا وقتی plane بالا نیاید `Transport` همان
`"websocket"` را می‌گوید، چون تنها سوکت موجود همان است؛ پس `Transport` به‌تنهایی ثابت
نمی‌کند صدا در حال رفتن است. `FramesRefused` را ببینید (غیرصفر یعنی مشکل از transport
است، نه از میکروفون) و دلیلِ `TransportDegraded` را، که حالت و endpoint را نام می‌برد.

## سطح پروتکل v2

`VoiceClient` همان چیزی را که مذاکره واقعاً تعیین کرده بیرون می‌دهد، پس UI و
تلمتری هیچ‌وقت حدس نمی‌زنند:

| عضو | معنا |
| --- | --- |
| `Transport` | وقتی data plane احراز‌شده bound شود `"udp"`، وگرنه `"websocket"` |
| `AudioCodec` | `"opus"` یا `"pcm16"` — همان codec که اتاق pin کرده |
| `Latency` | RTT اندازه‌گیری‌شده روی هر plane که صدا را حمل می‌کند |
| `IsUsingUdp` | همان `Transport == "udp"` |
| `MicrophoneLevel` | آخرین RMS ضبط‌شده (۰–۱) آن‌طور که noise gate دیده |
| `SetLocalPositionAsync(x, y, z, gain)` | موقعیت شنونده را منتشر می‌کند؛ peerهای راه‌دور مقابل آن میکس می‌شوند |
| `MeasureLatencyAsync()` | `Latency` را تازه می‌کند (keepalive UDP هم آن را تغذیه می‌کند) |
| `SetNoiseGateEnabled(bool)` | معادل mute برای انکودر، بدون دست‌زدن به دستگاه |
| `TransportDegraded` | relay نسخه 2 را رد کرده یا UDP bound نشده — صدا روی WebSocket ادامه می‌یابد، مگر حالت `TransportMode.Udp` که هیچ چیزی نمی‌فرستد |
| `FramesRefused` | فریم‌های صوتی که روی connection کنترل گذاشته نشدند، چون حالت `TransportMode.Udp` سوکت UDP آماده‌ای نداشت |
| `SetTransportMode(mode, host, port)` (روی `CallumClient`) | عوض‌کردن UDP ⇄ WebSocket برای join بعدی؛ بدون شکستن session زنده |
| `PeerMoved` | یک peer راه‌دور موقعیت جدید گزارش کرده |

`UnityAudioEngine` اینترنس `IPeerSpatialAudio` را پیاده می‌کند: استریم mono هر
peer را با gainهایی که میدان spatial حساب کرده در تصویر stereo جای می‌دهد. در
session صوتی native موبایل engine جواب `false` می‌دهد و کلاینت همان gainها را
نرم‌افزاری اعمال می‌کند، چون خروجی را پلتفرم میکس می‌کند.

`CallemBehaviour` همین گزینه‌ها را در Inspector دارد (پروتکل v2، dropdown
**Transport Mode** با مقدارهای `Auto` / `WebSocket` / `Udp` و کنارش **Udp Host
Override** و **Udp Port Override** — همه در گروه «Protocol v2»، درست بعد از
`useProtocolV2`؛ اندازه/بیت‌ریت/پیچیدگی فریم Opus، FEC با packet loss مورد انتظار،
DTX، noise gate، میدان
spatial و فاصله‌هایش، timeout دست‌دهی UDP و `receiveBufferMilliseconds`) بعلاوه
`peerTimeoutSeconds` (پیش‌فرض ۵ — peerهای بی‌اثر حذف می‌شوند)، بازیابی
credential از طریق هوکِ استاتیک `CallemBehaviour.CredentialSource` تا کلید dev
hard-code نشود، و
**Room Id** که موقع connect و بعد از reconnect واقعاً join می‌شود.
readoutهای همان جدول بالا (`Transport`, `AudioCodec`, `LatencyMilliseconds`,
`MicrophoneLevel`, `IsUsingUdp`, `FramesRefused`, `ActiveTransportMode`) و eventها
(`OnTransportDegraded`, `OnPeerMoved`) هم اینجا هستند، بعلاوه `SetLocalPosition`,
`MeasureLatency`, `SetNoiseGateEnabled`, `SetTransportMode` که در کد بازی async
نمی‌خواهند.

## مسیر جریان صدا

```
capture ──► noise gate ──► Opus 20ms ──► UDP datagram ──► fan-out سرور در اتاق
                                        │ (با توکن احراز می‌شود)
                                        └► WebSocket binary frame، همان framing
                                            0CF، وقتی UDP در دسترس نیست
                                                        │
peer ring buffer (jitter) ◄── decode ◄──────────────────┘
        │
   gain spatial + میکس + resample ──► دستگاه پخش
```

- **فرمت سیم:** `[0xCF][ver 2][type][roomLen][room][peerLen][peer][payload]`،
  payload صدا `[4B seq][opus|pcm]` — `Wire/CallumPacket.cs`. همین framing روی
  هر دو حامل است که peer UDP و peer WebSocket می‌توانند با هم حرف بزنند.
- **اندازهٔ قاب:** هدر حداکثر ۵۱۵ بایت و payload حداکثر `CallumProtocol.MaxPayloadBytes`
  (۸۱۹۲ بایت)، پس یک قاب تا ۸۷۰۷ بایت. این سقف بر اساس کدک **fallback** انتخاب شده نه
  کدک ترجیحی: بستهٔ Opus از ۱۲۷۵ بایت بیشتر نمی‌شود، ولی قاب ۶۰ms PCM در همان framing
  یعنی ۵۷۶۴ بایت. payload بیش‌ازحد رد می‌شود و هرگز بریده نمی‌شود — نیم‌قاب PCM نویز است.
- **مذاکره:** URL دست‌دهی و `hello` اعلام می‌کنند
  `proto=2&codec=&frame_ms=&spatial=`؛ relay codec اتاق را pin می‌کند (اولین
  ورودی تصمیم می‌گیرد) و با `hello_ack` بعلاوه `udp_token` جواب می‌دهد. در صورت
  ردشدن، `TransportDegraded` بالا می‌آید و کلاینت v1 صحبت می‌کند.
- **تمدید token سمت سرور است:** token یک ساعت عمر دارد و relay در نیمهٔ عمر یک
  `udp_token` تازه push می‌کند، پس تماس طولانی نمی‌میرد و کلاینت لازم نیست
  `udp_token_refresh` بفرستد. `VoiceChannelV2` فقط وقتی UDP را bind می‌کند که سوکت باز
  نباشد، بنابراین پیام تمدید صدای زنده را قطع نمی‌کند؛ endpoint هم تنها در صورتی عوض
  می‌شود که relay هاست تازه‌ای advertise کند — یا `UdpHostOverride` و `UdpPortOverride`
  آن را پین کرده باشند (بخش [انتخاب UDP یا WebSocket](#انتخاب-udp-یا-websocket)).
- **انتخاب حامل:** `TransportMode` تعیین می‌کند اصلاً شاخهٔ WebSocket این نمودار وجود
  داشته باشد یا نه. در `WebSocket` هرگز سوکتی bound نمی‌شود؛ در `Udp` هیچ فریم صوتی روی
  connection کنترل نمی‌رود (همان فریم‌ها در `FramesRefused` شمرده می‌شوند و یک رویداد
  degrade نام حالت را می‌گوید)؛ و `Auto` — پیش‌فرض — مثل همیشه از هر دو مسیر استفاده
  می‌کند.
- **تغییر اتاق:** `JoinRoom` پیام `{"type":"join","room":…,"codec":…}` را می‌فرستد و
  relay با `join_ack` جواب می‌دهد — همان فیلدهای `hello_ack` (`proto`، `room`، codec
  **pin‌شدهٔ** اتاق، `spatial`، `peers`، `server_ts_ns` و `client_ts_ns` اکو‌شده) — و بعد
  session UDP را روی اتاق تازه pin می‌کند و با یک `ack` روی UDP تأییدش می‌کند. pinِ خودِ
  اتاق بر درخواست تازه‌وارد می‌چربد، پس codec را از ack بخوانید نه از چیزی که خواسته‌اید.
  بدون این جواب، تعویض اتاق بی‌صداست: انتظارِ pin شدن codec تمامِ timeout را می‌سوزاند و
  هر فریم UDP تا ۳۰ ثانیه دور ریخته می‌شود، تا وقتی janitor session کهنه را ببندد.
- **Capture:** روی دسکتاپ هر tick 20ms PCM؛ روی موبایل صف capture native یک‌بار
  در هر فریم رندر تخلیه می‌شود (سقف drain 100ms).
- **مسیر ارسال:** فریم‌های gate‌شده و انکودشده وارد یک صف FIFO کران‌دار
  (`PendingAudio`، ۴ فریم ≈ 80ms) می‌شوند که یک حلقه فرستنده برای هر session
  تخلیه‌شان می‌کند. socket گیرکرده صدا را **تأخیر** می‌دهد نه **حذف**؛ بعد از
  سقف صف، *قدیمی‌ترین* فریم حذف می‌شود تا صحبت زنده پیوسته بماند. `StopMic` و
  بستن session صف را خالی می‌کنند تا صدای بعد از mute هرگز دیررس نرسد. صدای
  مقصد UDP این صف را رد می‌کند — datagramها ذاتاً بی‌ترتیب‌اند.
- **مسیر دریافت:** هر peer انکودر و ring buffer خودش را دارد
  (`UnityAudioEngine`)؛ شماره ترتیب packetها را مرتب و گم‌شدن را می‌شمارد تا
  PLC/FEC یک شک واقعی برای کار داشتن باشند. پخش بعد از prebuffer لرزش
  (~`receiveBufferMilliseconds`، پیش‌فرض 80ms) شروع می‌شود و یک قطعی کوتاه با
  آستانه‌ی نصف همان prebuffer از سرگرفته می‌شود، نه از صفر.
- **Spatial:** peerها فریم موقعیت `0x03` می‌فرستند؛ میدان محلی فاصله را به
  افت‌صدا و azimuth را به pan stereo برابر-توان تبدیل می‌کند.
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
- Opus با فریم 20ms به‌همراه FEC درون‌باند، پس یک datagram گم‌شده از فریم بعدی
  بازیابی می‌شود و به سوراخ صوتی تبدیل نمی‌شود؛ DTX سکوت را از سیم بیرون
  نگه می‌دارد.
- `Latency` یک round-trip اندازه‌گیری‌شده است، نه تخمین: RTT keepalive روی
  plane داده UDP، و RTT `ping`/`pong` روی connection کنترل. قبل از نمایش عدد به
  بازیکن با `MeasureLatencyAsync()` تازه‌اش کنید.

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
| صدای راه‌دور تکه‌تکه/پرپر | تیک **Log Audio Diagnostics** را روی `CallemBehaviour` روشن کنید (یا `SetDiagnosticsEnabled(true)` روی `UnityAudioEngine`)؛ شمارنده‌ها را ببینید — حذف در فرستنده (سرریز `PendingAudio`)، underrun گیرنده، عمق صف |
| خطای "Must be in a room" بلافاصله بعد از join | `JoinRoom` async است؛ قبل از تنظیم mic/speaker صبر `IsInRoom`/`RoomJoined` (ویس‌چت‌منیجر تا ۵s poll می‌کند) |
| بعد از بک‌گراند شدن، میکروفون کار نمی‌کند | لاگ watchdog گیرکردن جاوا (`AudioTrack stalled…`) را چک و reconnect کنید |
| اکو روی بلندگو | AEC فقط روی `VOICE_COMMUNICATION`/`USAGE_VOICE_COMMUNICATION` کار می‌کند؛ از صحت `SetSpeakerphoneOn(true)` مطمئن شوید |
| بی‌صدایی کامل / بدون peer | کلید API باید به همان بازی/اتاق قید باشد؛ مسیر دست‌دهی lobby: `/ws?room=__lobby__…` |
| میکروفون سالم است ولی کسی شما را نمی‌شنود | اگر `FramesRefused` زیاد می‌شود و `Transport` روی `"websocket"` مانده، یعنی **Transport Mode = Udp** بوده و plane صوتی بالا نیامده؛ دلیلش را `OnTransportDegraded` با نام endpoint می‌گوید. `Udp Host Override`/`Udp Port Override` را روی آدرس خام UDP پین کنید یا حالت را به `Auto` برگردانید — بخش [انتخاب UDP یا WebSocket](#انتخاب-udp-یا-websocket) |

تگ لاگ: `[VoiceChat]` (لایه بازی) و `Debug` یونیتی از engine.

## تغییرات اخیر

- **۲۰۲۶-۱۲-۰۴ — سوئیچ UDP/TCP.** فایل `Callum.Voice/TransportMode.cs` یک enum اضافه
  می‌کند (`Auto` / `WebSocket` / `Udp`) که تنها کلید تعیین‌کننده سوکت صداست، با سه در
  برای setting آن: `VoiceConfig.TransportMode` (به‌همراه `UdpHostOverride` و
  `UdpPortOverride` برای deployment‌ای که control plane آن proxy است و UDP فقط روی IP
  خام جواب می‌دهد)، پارامتر سازنده `new CallumClient(…, transportMode: …)` و
  `client.SetTransportMode(mode, host, port)` که از join بعدی اعمال می‌شود و تماس زنده
  را نمی‌شکند، و dropdown **Transport Mode** در Inspector `CallemBehaviour` به‌همراه
  `SetTransportMode` از کد بازی. در حالت `WebSocket` توکن نگه داشته می‌شود و هیچ سوکتی
  باز نمی‌شود؛ در حالت `Udp` صدا روی connection کنترل حمل نمی‌شود، پس `FramesRefused`
  فریم‌های نگه‌داشته را می‌شمارد و `TransportDegraded` با نام حالت و endpoint بالا
  می‌آید — یک transport اجباری که بالا نیامده، بی‌صدا نیست. framing نسخه 2 در هر سه
  حالت بایت‌به‌بایت یکسان مانده، و harness یونیتی هم سوئیچ و هم همان framing را pin
  می‌کند (۵۴ case اجرا‌شده).
- **۲۰۲۶-۱۲-۰۴ — پکیج حالا مستقل نصب می‌شود.** دو وابستگی پنهان به همین بازی
  حذف شد: `CallemBehaviour` مستقیم `Cloudfort.Platform.SecureStore` (نوعی در
  `Assets/Top`، نه داخل پکیج) را برای credential صدا می‌زد — که به هوک
  `CallemBehaviour.CredentialSource` تبدیل شد و سمت بازی در
  `Assets/Scripts/PlatformCredentials.cs` وصل می‌شود — و اسکریپت‌های demo با
  TextMeshPro به `Examples~/` منتقل شدند تا پروژه‌ای که TMP ندارد هم بدون خطا
  کامپایل شود. بعلاوه `Cloudfort/CallumClient.cs` (همان اسنیپت
  `using Cloudfort.Callum;` سایت)، `package.json` برای نصب با git URL، و
  هم‌سازی `callem/Assets/Callum` که چند ماه عقب بود — از جمله
  `MobileVoiceAudio.java` که نسخهٔ synced شدهٔ C# متد
  `getPlaybackHeadroomSamples` آن را صدا می‌زند.
- **۲۰۲۶-۱۲-۰۴ — پروتکل v2** (زیرساخت همان وعده‌های Opus/UDP/spatial)، port
  شده از SDK مرجع و merge شده روی اصلاحات موبایل:
  - `Wire/CallumPacket.cs` (framing مشترک 0CF با relay گو و بقیه SDKها)،
    `Codec/OpusAudioCodec.cs` (Concentus با FEC و DTX درون‌باند)،
    `Audio/NoiseGate.cs` (gate + میدان spatial)،
    `Transport/UdpDataChannel.cs` (UDP با توکن احراز و RTT keepalive) و
    `VoiceChannelV2.cs` که همه را به هم وصل می‌کند.
  - `VoiceConfig` کلیدهای v2 را گرفت (پیش‌فرض روی مسیر v2)؛ `UnityAudioEngine`
    اینترنس `IPeerSpatialAudio` را پیاده می‌کند؛ `VoiceClient` عضوهای
    `Transport` / `AudioCodec` / `Latency` / `MicrophoneLevel` را بیرون می‌دهد و
    به‌جای قطع تماس، `TransportDegraded` را بالا می‌برد.
  - relay قدیمی‌تر از v2، یا شبکه‌ای که UDP در آن bound نمی‌شود، از کار نمی‌افتد:
    کلاینت framing PCM قدیمی را نگه می‌دارد و همان صف ارسال کران‌دار کار می‌کند.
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
