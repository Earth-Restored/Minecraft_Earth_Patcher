using MCEPatcher.Core;

namespace MCEPatcher.Blazor;

public sealed record SelectedBrowserFile(string HandleId, string Name, long Size);

public enum PatchProtocol
{
    Http = 0,
    Https = 1
}

public sealed class WasmServerConfig
{
    public PatchProtocol LocatorProtocol { get; set; } = PatchProtocol.Https;
    public string LocatorHostname { get; set; } = string.Empty;

    public PatchProtocol LoginServerProtocol { get; set; } = PatchProtocol.Https;
    public string LoginServerHostname { get; set; } = string.Empty;

    public string AppName { get; set; } = "Solace";
    public string AppNameShort { get; set; } = "Solace";
    public string PackageName { get; set; } = "com.github.earth_restored.solace";
    public string SkinPackKey { get; set; } = Patcher.DefaultSkinPackKey;

    public int AndroidOSVersion { get; set; } = 15;
    public bool DisableSpeedLimit { get; set; } = true;

    /// <summary>
    /// Optional provider returning a readable stream of the ARCore .aar (ZIP) archive.
    /// Typically fetches from a same-origin endpoint on the portal server to avoid CORS on dl.google.com.
    /// </summary>
    public Func<CancellationToken, Task<Stream>>? ArCoreArchiveStreamProvider { get; set; }

    /// <summary>
    /// CheerpJ loader CDN URL (required for CheerpJ free FOSS tier).
    /// </summary>
    public string CheerpJLoaderUrl { get; set; } = "https://cjrtnc.leaningtech.com/5.0/loader.js";

    /// <summary>
    /// URL of the bundled WasmBridge JAR served as a static web asset.
    /// </summary>
    public string BridgeJarUrl { get; set; } = "/_content/MCEPatcher.Blazor/mcepatcher-wasm-bridge.jar";

    /// <summary>
    /// URL of the CheerpJ Web Worker script.
    /// </summary>
    public string WorkerUrl { get; set; } = "/_content/MCEPatcher.Blazor/mcepatcher-cheerpj-worker.js";
}
