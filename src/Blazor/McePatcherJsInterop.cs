using System.Security.Cryptography;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Serilog.Events;

namespace MCEPatcher.Blazor;

public sealed class McePatcherJsInterop : IAsyncDisposable
{
    private const int ChunkSize = 2 * 1024 * 1024;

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
                _module = await _jsRuntime.InvokeAsync<IJSObjectReference>("import", $"./_content/MCEPatcher.Blazor/mcepatcher.js?v={_moduleVersion}");
            }
            catch (JSException exception)
            {
                throw new InvalidOperationException($"Failed to load MCEPatcher JS module: {exception.Message}", exception);
            }
        }

        if (_selfRef is null)
        {
            _selfRef = DotNetObjectReference.Create(this);
            await InvokeVoidAsync(_module, "setLogCallback", CancellationToken.None, _selfRef);
        }

        return _module;
    }

    private static async ValueTask<T> InvokeAsync<T>(IJSObjectReference module, string identifier, CancellationToken cancellationToken, params object?[] args)
    {
        try
        {
            return await module.InvokeAsync<T>(identifier, cancellationToken, args);
        }
        catch (JSException exception)
        {
            throw new InvalidOperationException($"JS interop '{identifier}' failed: {exception.Message}", exception);
        }
    }

    private static async ValueTask InvokeVoidAsync(IJSObjectReference module, string identifier, CancellationToken cancellationToken, params object?[] args)
    {
        try
        {
            await module.InvokeVoidAsync(identifier, cancellationToken, args);
        }
        catch (JSException exception)
        {
            throw new InvalidOperationException($"JS interop '{identifier}' failed: {exception.Message}", exception);
        }
    }

    [JSInvokable]
    public void OnWorkerLog(string message, string level)
    {
        var parsed = Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var levelEnum)
            ? levelEnum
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

        var nativeHex = await InvokeAsync<string?>(module, "computeFileSha256Hex", cancellationToken, file.HandleId);
        if (!string.IsNullOrEmpty(nativeHex))
        {
            onProgress?.Invoke(1.0);
            return nativeHex;
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var offset = 0L;
        while (offset < file.Size)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var length = (int)long.Min(ChunkSize, file.Size - offset);
            var chunk = await InvokeAsync<byte[]>(module, "readFileChunk", cancellationToken, file.HandleId, offset, length);
            sha.AppendData(chunk);
            offset += chunk.Length;
            onProgress?.Invoke(file.Size > 0 ? (double)offset / file.Size : 1.0);
            await Task.Delay(1, cancellationToken);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public async Task CopyBrowserFileToLocalPathAsync(SelectedBrowserFile file, string destinationPath, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var destinationDirectory = Path.GetDirectoryName(destinationPath);

        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        await using var destinationStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var offset = 0L;
        while (offset < file.Size)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var length = (int)long.Min(ChunkSize, file.Size - offset);
            var chunk = await InvokeAsync<byte[]>(module, "readFileChunk", cancellationToken, file.HandleId, offset, length);
            await destinationStream.WriteAsync(chunk, cancellationToken);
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

    public async Task<Dictionary<string, long>> DecodeCompiledInWorkerAsync(byte[] apkBytes, string targetFilesSpec, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var workerUrl = $"{config.WorkerUrl}?v={_moduleVersion}";
        return await InvokeAsync<Dictionary<string, long>>(
            module,
            "decodeCompiledInWorker",
            cancellationToken,
            apkBytes,
            targetFilesSpec,
            config.CheerpJLoaderUrl,
            config.BridgeJarUrl,
            workerUrl);
    }

    public async Task PullWorkerFilesToDirectoryAsync(Dictionary<string, long> manifest, string targetDirectory, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();

        foreach (var (relativePath, totalLength) in manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(targetDirectory, relativePath);
            var parentDirectory = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(parentDirectory))
            {
                Directory.CreateDirectory(parentDirectory);
            }

            await using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var offset = 0L;
            while (offset < totalLength)
            {
                var length = (int)long.Min(ChunkSize, totalLength - offset);
                byte[] chunk = await InvokeAsync<byte[]>(module, "readWorkerFileChunk", cancellationToken, relativePath, offset, length);
                await stream.WriteAsync(chunk, cancellationToken);
                offset += chunk.Length;
            }
        }
    }

    public async Task<Dictionary<string, byte[]>> PullWorkerFilesToMemoryAsync(Dictionary<string, long> manifest, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var (relativePath, totalLength) in manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();

            byte[] buffer = new byte[totalLength];
            var offset = 0L;
            while (offset < totalLength)
            {
                var length = (int)long.Min(ChunkSize, totalLength - offset);
                byte[] chunk = await InvokeAsync<byte[]>(module, "readWorkerFileChunk", cancellationToken, relativePath, offset, length);
                Buffer.BlockCopy(chunk, 0, buffer, (int)offset, chunk.Length);
                offset += chunk.Length;
            }

            result[relativePath] = buffer;
        }

        await InvokeVoidAsync(module, "clearWorkerFileCache", cancellationToken);
        return result;
    }

    public async Task<Dictionary<string, byte[]>> EncodeCompiledInWorkerAsync(IReadOnlyDictionary<string, byte[]> modifiedTextFiles, string[] expectedOutputs, WasmServerConfig config, CancellationToken cancellationToken = default)
    {
        var module = await GetModuleAsync();
        await InvokeVoidAsync(module, "beginStageTextFiles", cancellationToken);

        foreach (var (relativePath, bytes) in modifiedTextFiles)
        {
            await InvokeVoidAsync(module, "stageTextFile", cancellationToken, relativePath, bytes);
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

        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var total = stream.Length;
        var sent = 0L;
        var buffer = new byte[ChunkSize];
        int read;

        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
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
