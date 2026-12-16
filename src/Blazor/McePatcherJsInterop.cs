using System.Security.Cryptography;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Serilog.Events;

namespace MCEPatcher.Blazor;

public sealed class McePatcherJsInterop : IAsyncDisposable
{
    private const int ChunkSize = 2 * 1024 * 1024; // 2 MB chunks for safe Blazor JS interop

    private readonly IJSRuntime _jsRuntime;
    private readonly string _moduleVersion;
    private IJSObjectReference? _module;
    private DotNetObjectReference<McePatcherJsInterop>? _selfRef;

    public event Action<string, LogEventLevel>? WorkerLogReceived;
    public event Action<double>? WorkerProgressReceived;

    public McePatcherJsInterop(IJSRuntime jsRuntime)
    {
        _jsRuntime = jsRuntime;
        _moduleVersion = typeof(McePatcherJsInterop).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    }

    private async Task<IJSObjectReference> GetModuleAsync()
    {
        if (_module is null)
        {
            try
            {
                _module = await _jsRuntime.InvokeAsync<IJSObjectReference>(
                    "import", $"./_content/MCEPatcher.Blazor/mcepatcher.js?v={_moduleVersion}");
            }
            catch (JSException ex)
            {
                throw new InvalidOperationException($"Failed to load MCEPatcher JS module: {ex.Message}", ex);
            }
        }

        if (_selfRef is null)
        {
            _selfRef = DotNetObjectReference.Create(this);
            await InvokeVoidAsync(_module, "setLogCallback", CancellationToken.None, _selfRef);
        }

        return _module;
    }

    private static async ValueTask<T> InvokeAsync<T>(IJSObjectReference module, string identifier, CancellationToken ct, params object?[] args)
    {
        try
        {
            return await module.InvokeAsync<T>(identifier, ct, args);
        }
        catch (JSException ex)
        {
            throw new InvalidOperationException($"JS interop '{identifier}' failed: {ex.Message}", ex);
        }
    }

    private static async ValueTask InvokeVoidAsync(IJSObjectReference module, string identifier, CancellationToken ct, params object?[] args)
    {
        try
        {
            await module.InvokeVoidAsync(identifier, ct, args);
        }
        catch (JSException ex)
        {
            throw new InvalidOperationException($"JS interop '{identifier}' failed: {ex.Message}", ex);
        }
    }

    [JSInvokable]
    public void OnWorkerLog(string message, string level)
    {
        var parsed = Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var lvl)
            ? lvl
            : LogEventLevel.Information;
        WorkerLogReceived?.Invoke(message, parsed);
    }

    [JSInvokable]
    public void OnWorkerProgress(double fraction)
    {
        WorkerProgressReceived?.Invoke(double.Clamp(fraction, 0d, 1d));
    }

    public async Task<SelectedBrowserFile?> CaptureInputFileAsync(ElementReference inputElement)
    {
        var module = await GetModuleAsync();
        return await InvokeAsync<SelectedBrowserFile?>(module, "captureInputFile", CancellationToken.None, inputElement);
    }

    public async Task ReleaseFileHandleAsync(string handleId)
    {
        var module = await GetModuleAsync();
        await InvokeVoidAsync(module, "releaseFileHandle", CancellationToken.None, handleId);
    }

    public async Task<string> ComputeFileSha256HexAsync(SelectedBrowserFile file, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        long offset = 0;
        while (offset < file.Size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int len = (int)Math.Min(ChunkSize, file.Size - offset);
            byte[] chunk = await InvokeAsync<byte[]>(module, "readFileChunk", cancellationToken, file.HandleId, offset, len);
            sha.AppendData(chunk);
            offset += chunk.Length;
            onProgress?.Invoke(file.Size > 0 ? (double)offset / file.Size : 1.0);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public async Task CopyBrowserFileToLocalPathAsync(SelectedBrowserFile file, string destinationPath, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        long offset = 0;
        while (offset < file.Size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int len = (int)Math.Min(ChunkSize, file.Size - offset);
            byte[] chunk = await InvokeAsync<byte[]>(module, "readFileChunk", cancellationToken, file.HandleId, offset, len);
            await fs.WriteAsync(chunk, cancellationToken);
            offset += chunk.Length;
            onProgress?.Invoke(file.Size > 0 ? (double)offset / file.Size : 1.0);
        }
    }

    public async Task InitWorkerAsync(WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var workerUrl = $"{config.WorkerUrl}?v={_moduleVersion}";
        await InvokeVoidAsync(module, "initWorker", cancellationToken, config.CheerpJLoaderUrl, config.BridgeJarUrl, workerUrl);
    }

    public async Task<Dictionary<string, long>> DecodeCompiledInWorkerAsync(byte[] miniApkBytes, string targetFilesSpec, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var workerUrl = $"{config.WorkerUrl}?v={_moduleVersion}";
        return await InvokeAsync<Dictionary<string, long>>(
            module,
            "decodeCompiledInWorker",
            cancellationToken,
            miniApkBytes,
            targetFilesSpec,
            config.CheerpJLoaderUrl,
            config.BridgeJarUrl,
            workerUrl);
    }

    public async Task PullWorkerFilesToDirectoryAsync(Dictionary<string, long> manifest, string targetDir, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        foreach (var (relPath, totalLength) in manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(targetDir, relPath);
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            long offset = 0;
            while (offset < totalLength)
            {
                int len = (int)Math.Min(ChunkSize, totalLength - offset);
                byte[] chunk = await InvokeAsync<byte[]>(module, "readWorkerFileChunk", cancellationToken, relPath, offset, len);
                await fs.WriteAsync(chunk, cancellationToken);
                offset += chunk.Length;
            }
        }
    }

    public async Task<Dictionary<string, byte[]>> PullWorkerFilesToMemoryAsync(Dictionary<string, long> manifest, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (relPath, totalLength) in manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] buffer = new byte[totalLength];
            long offset = 0;
            while (offset < totalLength)
            {
                int len = (int)Math.Min(ChunkSize, totalLength - offset);
                byte[] chunk = await InvokeAsync<byte[]>(module, "readWorkerFileChunk", cancellationToken, relPath, offset, len);
                Buffer.BlockCopy(chunk, 0, buffer, (int)offset, chunk.Length);
                offset += chunk.Length;
            }
            result[relPath] = buffer;
        }
        await InvokeVoidAsync(module, "clearWorkerFileCache", cancellationToken);
        return result;
    }

    public async Task<Dictionary<string, byte[]>> EncodeCompiledInWorkerAsync(
        IReadOnlyDictionary<string, byte[]> modifiedTextFiles,
        string[] expectedOutputs,
        WasmServerConfig config,
        CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        await InvokeVoidAsync(module, "beginStageTextFiles", cancellationToken);
        foreach (var (relPath, bytes) in modifiedTextFiles)
        {
            await InvokeVoidAsync(module, "stageTextFile", cancellationToken, relPath, bytes);
        }

        var workerUrl = $"{config.WorkerUrl}?v={_moduleVersion}";
        var manifest = await InvokeAsync<Dictionary<string, long>>(
            module,
            "encodeCompiledInWorker",
            cancellationToken,
            expectedOutputs,
            workerUrl);

        return await PullWorkerFilesToMemoryAsync(manifest, cancellationToken);
    }

    public async Task<long> PrepareLocalFileForDownloadAsync(string localPath, string mimeType = "application/octet-stream", Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        await InvokeVoidAsync(module, "beginOutputBlob", cancellationToken);

        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long total = fs.Length;
        long sent = 0;
        byte[] buffer = new byte[ChunkSize];
        int read;
        while ((read = await fs.ReadAsync(buffer, cancellationToken)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = read == buffer.Length ? buffer : buffer[..read];
            await InvokeVoidAsync(module, "appendOutputChunk", cancellationToken, slice);
            sent += read;
            onProgress?.Invoke(total > 0 ? (double)sent / total : 1.0);
        }

        return await InvokeAsync<long>(module, "finalizeOutputBlob", cancellationToken, mimeType);
    }

    public async Task TriggerPendingDownloadAsync(string fileName)
    {
        var module = await GetModuleAsync();
        await InvokeVoidAsync(module, "triggerPendingDownload", CancellationToken.None, fileName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try
            {
                await _module.DisposeAsync();
            }
            catch
            {
            }
            _module = null;
        }
        _selfRef?.Dispose();
    }
}
