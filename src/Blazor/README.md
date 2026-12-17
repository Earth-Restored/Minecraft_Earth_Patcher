# EarthRestored.MCEPatcher.Blazor

Headless client-side Blazor WebAssembly library for patching Minecraft Earth `.apk` and `.ipa` files entirely in the user's browser

## Features

- Headless service
- In-browser APK patching
- In-browser IPA patching

## Setup

### 1. Register services in your Blazor WebAssembly client (`Program.cs`)

```csharp
using MCEPatcher.Blazor;

builder.Services.AddMcePatcher();
```

### 2. Configure your host server (ASP.NET Core)

Map the `.jar` MIME type so the bundled `mcepatcher-wasm-bridge.jar` static web asset can be fetched by the CheerpJ worker, and optionally expose a same-origin endpoint for ARCore (Google's Maven host does not send CORS headers):

```csharp
using MCEPatcher.Core;
using Microsoft.AspNetCore.StaticFiles;

var contentTypeProvider = new FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".jar"] = "application/java-archive";

app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = contentTypeProvider });

app.MapGet("/api/arcore.aar", async (IHttpClientFactory httpFactory, CancellationToken cancellationToken) =>
{
    using var http = httpFactory.CreateClient();
    var bytes = await http.GetByteArrayAsync(ArCoreUpdater.DownloadUrl, cancellationToken);
    return Results.File(bytes, "application/octet-stream", "core-arcore.aar");
});
```

### 3. Use `McePatcherWasmService` in a Razor page

```razor
@inject HttpClient Http
@inject McePatcherJsInterop JsInterop
@inject McePatcherWasmService PatcherService

@* Capture an <input type="file" @ref="_apkInput" /> via JsInterop.CaptureInputFileAsync(_apkInput),
   subscribe to PatcherService.StateChanged, render PatcherService.Steps,
   and trigger download manually with PatcherService.TriggerDownloadAsync("Solace.apk"). *@
```

## Attribution

APK patching in the browser uses the CheerpJ 5.0 runtime. When using the CheerpJ FOSS tier, include a visible **"Built with CheerpJ"** link (`https://cheerpj.com`) on your APK patcher page.

## License

MIT — see [LICENSE](https://github.com/Earth-Restored/Minecraft_Earth_Patcher/blob/main/LICENSE).
