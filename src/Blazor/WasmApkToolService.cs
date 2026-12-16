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
            var relative = raw.Replace('\\', '/');
            if (relative is "AndroidManifest.xml" || relative is "res/values/strings.xml" || relative.StartsWith("smali/", StringComparison.Ordinal))
            {
                _compiledTargets.Add(relative);
            }
            else if (relative.StartsWith("res/xml/", StringComparison.Ordinal) && relative.EndsWith(".xml", StringComparison.Ordinal))
            {
                _compiledTargets.Add(relative);
                resXmlTargets.Add(relative);
            }
            else
            {
                rawBinaryTargets.Add(relative);
            }
        }

        // build a mini-APK containing only AndroidManifest.xml, res/xml/*.xml, resources.arsc, classes.dex, and extract raw binary targets directly in C#
        byte[] miniApkBytes;
        using (var inZip = ZipFile.OpenRead(_localInputApkPath))
        {
            foreach (var rawRel in rawBinaryTargets)
            {
                var entry = inZip.GetEntry(rawRel);
                if (entry is null)
                {
                    continue;
                }

                var outPath = Path.Combine(decodedDir.FullName, rawRel);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                entry.ExtractToFile(outPath, overwrite: true);
            }

            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                IEnumerable<string> compiledEntries = ["AndroidManifest.xml", "resources.arsc", "classes.dex", .. resXmlTargets];

                foreach (var entryName in compiledEntries.Distinct(StringComparer.Ordinal))
                {
                    var sourceEntry = inZip.GetEntry(entryName);
                    if (sourceEntry is null)
                    {
                        continue;
                    }

                    var destinationEntry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                    await using var source = sourceEntry.Open();
                    await using var destination = destinationEntry.Open();
                    await source.CopyToAsync(destination, cancellationToken);
                }
            }
            miniApkBytes = stream.ToArray();
        }

        // send only the mini-APK to CheerpJ to decode XML/ARSC + smali classes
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
        // send only the modified text/smali files back to CheerpJ
        var textOverrides = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var expectedOutputs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relative in _compiledTargets)
        {
            var fullPath = Path.Combine(decodedDir.FullName, relative);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            textOverrides[relative] = await File.ReadAllBytesAsync(fullPath, cancellationToken);

            if (relative == "AndroidManifest.xml")
            {
                expectedOutputs.Add("AndroidManifest.xml");
            }
            else if (relative == "res/values/strings.xml")
            {
                expectedOutputs.Add("resources.arsc");
            }
            else if (relative.StartsWith("res/xml/", StringComparison.Ordinal))
            {
                expectedOutputs.Add(relative);
            }
            else if (relative.StartsWith("smali/", StringComparison.Ordinal))
            {
                expectedOutputs.Add("classes.dex");
            }
        }

        var compiledOutputs = await _js.EncodeCompiledInWorkerAsync(textOverrides, [.. expectedOutputs], _config, cancellationToken);

        // collect modified lib/** and assets/** files directly from decodedDir
        var fileOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var subName in (IEnumerable<string>)["lib", "assets",])
        {
            var subDirectory = Path.Combine(decodedDir.FullName, subName);
            if (!Directory.Exists(subDirectory))
            {
                continue;
            }

            foreach (var fullPath in Directory.EnumerateFiles(subDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(decodedDir.FullName, fullPath).Replace('\\', '/');
                fileOverrides[relative] = fullPath;
            }
        }

        // stream-rebuild & v1+v2 sign the final APK
        Log.Information("Rebuilding & signing APK ({CompiledCount} compiled + {FileCount} binary/asset overrides)...", compiledOutputs.Count, fileOverrides.Count);

        await PureApkBuilder.BuildAndSignAsync(
            _localInputApkPath,
            outputApk.FullName,
            compiledOutputs,
            fileOverrides,
            onProgress: progress => PatchProgress.ReportProgress(progress),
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

        // inspect target native libraries straight from the input APK stream and only extract/patch a library if a PT_LOAD segment actually has p_align < 16 KB.
        using (var inputZip = ZipFile.OpenRead(_localInputApkPath))
        {
            foreach (var fileName in ElfPageSizePatcher.TargetLibraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(libsDir, fileName);
                if (File.Exists(destination))
                {
                    await ElfPageSizePatcher.PatchFileAsync(destination, cancellationToken);
                    continue;
                }

                var entry = inputZip.GetEntry($"lib/arm64-v8a/{fileName}");
                if (entry is null) {continue;
                }

                bool needsPatch;
                await using (var entryStream = entry.Open())
                {
                    needsPatch = await ElfPageSizePatcher.NeedsPatchingAsync(entryStream, cancellationToken);
                }

                if (needsPatch)
                {
                    Directory.CreateDirectory(libsDir);
                    entry.ExtractToFile(destination, overwrite: true);
                    await ElfPageSizePatcher.PatchFileAsync(destination, cancellationToken);
                }
            }
        }

        return true;
    }
}
