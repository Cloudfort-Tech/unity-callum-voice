# Concentus (pure managed Opus)

`Concentus.dll` is the netstandard2.0 build of Concentus 2.2.3, taken from the
NuGet package cache (`concentus/2.2.3/lib/netstandard2.0/`). Unity has no NuGet
resolver, so the codec that `Callum.Voice/Codec/OpusAudioCodec.cs` drives is
shipped as a plugin assembly.

- Keep **API Compatibility Level = .NET Standard 2.1** (Project Settings →
  Player). The v2 layer uses `Span<T>` / `BinaryPrimitives`, which need it.
- The DLL is auto-referenced by `Assembly-CSharp`; if the Callum sources ever move
  into an `.asmdef`, enable Auto Reference or add the plugin explicitly.
- If the console reports that `System.Memory` cannot be resolved, copy
  `System.Memory.dll`, `System.Buffers.dll` and
  `System.Runtime.CompilerServices.Unsafe.dll` from the matching NuGet packages
  into this folder. Under .NET Standard 2.1 this is normally unnecessary.

Nothing else is needed for protocol v2: the Opus encoder, the UDP data channel and
the spatial field are managed sources inside `Assets/Callum/Callum.Voice`.
