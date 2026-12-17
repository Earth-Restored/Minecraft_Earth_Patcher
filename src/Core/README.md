# EarthRestored.MCEPatcher.Core

Core Android (`.apk`) and iOS (`.ipa`) patching library for Minecraft Earth.

## Features

- **APK patching** (`ApkProcessor`, `Patcher`, `ResourcePackPatcher`, `ArCoreUpdater`, `ElfPageSizePatcher`)
  - Applies Smali, XML, and resource-pack patches via an injectable `IApkToolService`
  - Updates ARCore native libraries
  - Pure-C# ELF64 16 KB page-size verification & patching
  - Pure-C# streaming raw-copy APK rebuilder and APK Signature Scheme v2 signer
- **IPA patching** (`IpaProcessor`)
  - Patches `Info.plist`, `minecraftearthtf`, and `Xal` in-memory and rebuilds the `.ipa` with zero-recompression raw entry copying

## Quick Start

```csharp
using MCEPatcher.Core;

// Verify input hashes
bool validApk = ApkProcessor.VerifyApkHash(apkStream);
bool validIpa = IpaProcessor.VerifyIpaHash(ipaStream);

// Patch an IPA directly with streams
bool ok = await IpaProcessor.RunAsync(inputIpaStream, outputIpaStream, new IpaProcessor.Options
{
    Autonomous = true,
    Protocol = 1, // https
    Hostname = "auth.example.com",
    LocatorProtocol = 1,
    LocatorHostname = "locator.example.com",
    AppName = "Solace"
});
```

For client-side Blazor WebAssembly patching in the browser, see **`EarthRestored.MCEPatcher.Blazor`**.

## License

MIT — see [LICENSE](https://github.com/Earth-Restored/Minecraft_Earth_Patcher/blob/main/LICENSE).
