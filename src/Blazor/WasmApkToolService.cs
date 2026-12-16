using System.IO.Compression;
using MCEPatcher.Core;
using MCEPatcher.Core.Services;
using Serilog;

namespace MCEPatcher.Blazor;

public sealed class WasmApkToolService : IApkToolService
{
    private readonly McePatcherJsInterop _js;
    private readonly WasmServerConfig _config;
    private readonly string _localInputApkPath;
    private readonly List<string> _compiledTargets = [];

    public WasmApkToolService(McePatcherJsInterop js, string localInputApkPath, WasmServerConfig config)
    {
        _js = js;
        _localInputApkPath = localInputApkPath;
        _config = config;
    }

    public async Task EnsurePrerequisitesAsync(ApkProcessor.Options options, CancellationToken cancellationToken = default)
    {
        PatchProgress.BeginStep("Initializing CheerpJ & WasmBridge");
        await _js.InitWorkerAsync(_config, cancellationToken);
    }

    public Task<bool> DecodeAsync(FileInfo inputApk, DirectoryInfo decodedDir, CancellationToken cancellationToken = default)
        => DecodeAsync(inputApk, decodedDir, Array.Empty<string>(), cancellationToken);

    public async Task<bool> DecodeAsync(FileInfo inputApk, DirectoryInfo decodedDir, IReadOnlyCollection<string> targetFiles, CancellationToken cancellationToken = default)
    {
        if (decodedDir.Exists)
        {
            decodedDir.Delete(true);
        }

        decodedDir.Create();

        _compiledTargets.Clear();
        var rawBinaryTargets = new List<string>();
        var resXmlTargets = new List<string>();

        foreach (var raw in targetFiles)
        {
            var rel = raw.Replace('\\', '/');
            if (rel == "AndroidManifest.xml" || rel == "res/values/strings.xml" || rel.StartsWith("smali/", StringComparison.Ordinal))
            {
                _compiledTargets.Add(rel);
            }
            else if (rel.StartsWith("res/xml/", StringComparison.Ordinal) && rel.EndsWith(".xml", StringComparison.Ordinal))
            {
                _compiledTargets.Add(rel);
                resXmlTargets.Add(rel);
            }
            else
            {
                rawBinaryTargets.Add(rel);
            }
        }

        // 1. Build a tiny ~4.5 MB mini-APK containing ONLY AndroidManifest.xml, res/xml/*.xml, resources.arsc, classes.dex,
        //    and extract raw binary targets (like libgenoa.so) directly in C# (never sent to CheerpJ!).
        byte[] miniApkBytes;
        using (var inZip = ZipFile.OpenRead(_localInputApkPath))
        {
            foreach (var rawRel in rawBinaryTargets)
            {
                var entry = inZip.GetEntry(rawRel);
                if (entry is null) continue;
                var outPath = Path.Combine(decodedDir.FullName, rawRel);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                entry.ExtractToFile(outPath, overwrite: true);
            }

            using var miniMs = new MemoryStream();
            using (var miniZip = new ZipArchive(miniMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var compiledEntries = new List<string> { "AndroidManifest.xml", "resources.arsc", "classes.dex" };
                compiledEntries.AddRange(resXmlTargets);

                foreach (var entryName in compiledEntries.Distinct(StringComparer.Ordinal))
                {
                    var srcEntry = inZip.GetEntry(entryName);
                    if (srcEntry is null) continue;
                    var dstEntry = miniZip.CreateEntry(entryName, CompressionLevel.Fastest);
                    await using var src = srcEntry.Open();
                    await using var dst = dstEntry.Open();
                    await src.CopyToAsync(dst, cancellationToken);
                }
            }
            miniApkBytes = miniMs.ToArray();
        }

        // 2. Send ONLY the tiny mini-APK (~4.5 MB) to CheerpJ to decode XML/ARSC + ~14 smali classes (~300 KB).
        var targetFilesSpec = string.Join('\n', _compiledTargets);
        Log.Information("Decoding compiled resources & smali in CheerpJ ({Size:N0} byte mini-APK)...", miniApkBytes.Length);
        var manifest = await _js.DecodeCompiledInWorkerAsync(miniApkBytes, targetFilesSpec, _config, cancellationToken);
        await _js.PullWorkerFilesToDirectoryAsync(manifest, decodedDir.FullName, cancellationToken);

        return true;
    }

    public Task<IEnumerable<string>?> GetExistingResourcePackFilesAsync(FileInfo inputApk, CancellationToken cancellationToken = default)
    {
        const string prefix = "assets/resource_packs/genoa_base/";
        var list = new List<string>();
        using var inZip = ZipFile.OpenRead(_localInputApkPath);
        foreach (var entry in inZip.Entries)
        {
            if (!entry.FullName.EndsWith('/') && entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
            {
                list.Add(entry.FullName[prefix.Length..]);
            }
        }
        return Task.FromResult<IEnumerable<string>?>(list);
    }

    public async Task<bool> EncodeAsync(DirectoryInfo decodedDir, FileInfo outputApk, CancellationToken cancellationToken = default)
    {
        // 1. Send ONLY the ~17 tiny modified text/smali files (~300 KB!) back to CheerpJ
        var textOverrides = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var expectedOutputs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rel in _compiledTargets)
        {
            var fullPath = Path.Combine(decodedDir.FullName, rel);
            if (!File.Exists(fullPath)) continue;
            textOverrides[rel] = await File.ReadAllBytesAsync(fullPath, cancellationToken);

            if (rel == "AndroidManifest.xml") expectedOutputs.Add("AndroidManifest.xml");
            else if (rel == "res/values/strings.xml") expectedOutputs.Add("resources.arsc");
            else if (rel.StartsWith("res/xml/", StringComparison.Ordinal)) expectedOutputs.Add(rel);
            else if (rel.StartsWith("smali/", StringComparison.Ordinal)) expectedOutputs.Add("classes.dex");
        }

        var compiledOutputs = await _js.EncodeCompiledInWorkerAsync(textOverrides, [.. expectedOutputs], _config, cancellationToken);

        // 2. Collect modified lib/** and assets/** files directly from decodedDir (never touched CheerpJ!)
        var fileOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var subName in new[] { "lib", "assets" })
        {
            var subDir = Path.Combine(decodedDir.FullName, subName);
            if (!Directory.Exists(subDir)) continue;
            foreach (var fullPath in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(decodedDir.FullName, fullPath).Replace('\\', '/');
                fileOverrides[rel] = fullPath;
            }
        }

        // 3. Stream-rebuild & v1+v2 sign the final APK in pure C# (BouncyCastle)
        Log.Information("Rebuilding & signing APK in pure C# ({CompiledCount} compiled + {FileCount} binary/asset overrides)...",
            compiledOutputs.Count, fileOverrides.Count);

        await PureApkBuilder.BuildAndSignAsync(
            _localInputApkPath,
            outputApk.FullName,
            compiledOutputs,
            fileOverrides,
            onProgress: p => PatchProgress.ReportProgress(p),
            cancellationToken: cancellationToken);

        return File.Exists(outputApk.FullName);
    }

    public Task<bool> AlignAsync(FileInfo apkFile, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public Task<bool> SignAsync(FileInfo apkFile, DirectoryInfo outputDir, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public async Task<bool> PatchPageSizeAsync(DirectoryInfo decodedDir, CancellationToken cancellationToken = default)
    {
        var libsDir = Path.Combine(decodedDir.FullName, "lib", "arm64-v8a");

        // Inspect target native libraries straight from the input APK stream (reads only the ELF header +
        // program headers, ~1 KB) and only extract/patch a library if a PT_LOAD segment actually has p_align < 16 KB.
        // This keeps untouched .so files (like 117 MB libgenoa.so) eligible for zero-recompression raw-copy.
        using (var inZip = ZipFile.OpenRead(_localInputApkPath))
        {
            foreach (var fileName in ElfPageSizePatcher.TargetLibraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dest = Path.Combine(libsDir, fileName);
                if (File.Exists(dest))
                {
                    await ElfPageSizePatcher.PatchFileAsync(dest, cancellationToken);
                    continue;
                }

                var entry = inZip.GetEntry($"lib/arm64-v8a/{fileName}");
                if (entry is null) continue;

                bool needsPatch;
                await using (var s = entry.Open())
                {
                    needsPatch = await ElfPageSizePatcher.NeedsPatchingAsync(s, cancellationToken);
                }

                if (needsPatch)
                {
                    Directory.CreateDirectory(libsDir);
                    entry.ExtractToFile(dest, overwrite: true);
                    await ElfPageSizePatcher.PatchFileAsync(dest, cancellationToken);
                }
            }
        }

        return true;
    }
}
