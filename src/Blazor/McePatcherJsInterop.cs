using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace MCEPatcher.Blazor;

public sealed class McePatcherJsInterop : IAsyncDisposable
{
    private const int ChunkSize = 2 * 1024 * 1024; // 2 MB chunks for safe Blazor JS interop

    private readonly Lazy<Task<IJSObjectReference>> _moduleTask;
    private DotNetObjectReference<McePatcherJsInterop>? _selfRef;

    public event Action<string>? WorkerLogReceived;

    public McePatcherJsInterop(IJSRuntime jsRuntime)
    {
        var ver = typeof(McePatcherJsInterop).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        _moduleTask = new(() => jsRuntime.InvokeAsync<IJSObjectReference>(
            "import", $"./_content/MCEPatcher.Blazor/mcepatcher.js?v={ver}").AsTask());
    }

    private async Task<IJSObjectReference> GetModuleAsync()
    {
        var module = await _moduleTask.Value;
        if (_selfRef is null)
        {
            _selfRef = DotNetObjectReference.Create(this);
            await module.InvokeVoidAsync("setLogCallback", _selfRef);
        }
        return module;
    }

    [JSInvokable]
    public void OnWorkerLog(string message)
    {
        WorkerLogReceived?.Invoke(message);
    }

    public async Task<SelectedBrowserFile?> CaptureInputFileAsync(ElementReference inputElement)
    {
        var module = await GetModuleAsync();
        return await module.InvokeAsync<SelectedBrowserFile?>("captureInputFile", inputElement);
    }

    public async Task ReleaseFileHandleAsync(string handleId)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("releaseFileHandle", handleId);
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
            byte[] chunk = await module.InvokeAsync<byte[]>("readFileChunk", cancellationToken, file.HandleId, offset, len);
            await fs.WriteAsync(chunk, cancellationToken);
            offset += chunk.Length;
            onProgress?.Invoke(file.Size > 0 ? (double)offset / file.Size : 1.0);
        }
    }

    public async Task<Dictionary<string, long>> DecodeCompiledInWorkerAsync(byte[] miniApkBytes, string targetFilesSpec, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var ver = typeof(McePatcherJsInterop).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        var workerUrl = $"{config.WorkerUrl}?v={ver}";
        return await module.InvokeAsync<Dictionary<string, long>>(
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
                byte[] chunk = await module.InvokeAsync<byte[]>("readWorkerFileChunk", cancellationToken, relPath, offset, len);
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
                byte[] chunk = await module.InvokeAsync<byte[]>("readWorkerFileChunk", cancellationToken, relPath, offset, len);
                Buffer.BlockCopy(chunk, 0, buffer, (int)offset, chunk.Length);
                offset += chunk.Length;
            }
            result[relPath] = buffer;
        }
        await module.InvokeVoidAsync("clearWorkerFileCache", cancellationToken);
        return result;
    }

    public async Task<Dictionary<string, byte[]>> EncodeCompiledInWorkerAsync(
        IReadOnlyDictionary<string, byte[]> modifiedTextFiles,
        string[] expectedOutputs,
        WasmServerConfig config,
        CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("beginStageTextFiles", cancellationToken);
        foreach (var (relPath, bytes) in modifiedTextFiles)
        {
            await module.InvokeVoidAsync("stageTextFile", cancellationToken, relPath, bytes);
        }

        var manifest = await module.InvokeAsync<Dictionary<string, long>>(
            "encodeCompiledInWorker",
            cancellationToken,
            expectedOutputs,
            config.WorkerUrl);

        return await PullWorkerFilesToMemoryAsync(manifest, cancellationToken);
    }

    public async Task<long> PrepareLocalFileForDownloadAsync(string localPath, string mimeType = "application/octet-stream", Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("beginOutputBlob", cancellationToken);

        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long total = fs.Length;
        long sent = 0;
        byte[] buffer = new byte[ChunkSize];
        int read;
        while ((read = await fs.ReadAsync(buffer, cancellationToken)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = read == buffer.Length ? buffer : buffer[..read];
            await module.InvokeVoidAsync("appendOutputChunk", cancellationToken, slice);
            sent += read;
            onProgress?.Invoke(total > 0 ? (double)sent / total : 1.0);
        }

        return await module.InvokeAsync<long>("finalizeOutputBlob", cancellationToken, mimeType);
    }

    public async Task TriggerPendingDownloadAsync(string fileName)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("triggerPendingDownload", fileName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_moduleTask.IsValueCreated)
        {
            var module = await _moduleTask.Value;
            await module.DisposeAsync();
        }
        _selfRef?.Dispose();
    }
}
