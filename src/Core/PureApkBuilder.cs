using System.IO.Compression;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# raw-copy APK rebuilder + APK Signature Scheme v2 signer.
/// Copies untouched ZIP entries verbatim (zero inflate/deflate), compresses only modified/new entries
/// with periodic async yielding on browser WASM, 4-byte-aligns all STORED entries (including resources.arsc),
/// and inserts the APK Signature Scheme v2 Signing Block in-place.
/// </summary>
public static class PureApkBuilder
{
    public static async Task BuildAndSignAsync(
        string origApkPath,
        string outApkPath,
        IReadOnlyDictionary<string, byte[]> memoryOverrides,
        IReadOnlyDictionary<string, string> fileOverrides,
        PureApkSigner.SigningMaterial? signingMaterial = null,
        Action<double>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        signingMaterial ??= PureApkSigner.LoadEmbeddedSigningMaterial();

        var outDir = Path.GetDirectoryName(outApkPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var compressLevel = OperatingSystem.IsBrowser() ? CompressionLevel.Fastest : CompressionLevel.Optimal;
        var written = new HashSet<string>(StringComparer.Ordinal);

        await using var inStream = new FileStream(origApkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var outStream = new FileStream(outApkPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var entries = RawZipRebuilder.ReadCentralDirectory(inStream);
        var writer = new RawZipRebuilder.Writer(outStream);

        int totalWork = entries.Count + memoryOverrides.Count + fileOverrides.Count;
        int done = 0;

        // 1. Write resources.arsc FIRST as STORED (4-byte aligned for Android 11+)
        if (memoryOverrides.TryGetValue("resources.arsc", out var arscBytes))
        {
            await writer.WriteBytesEntryAsync("resources.arsc", arscBytes, store: true, compressLevel, alignStored: 4, cancellationToken);
            written.Add("resources.arsc");
        }
        else if (entries.FirstOrDefault(e => e.Name == "resources.arsc") is { } origArsc)
        {
            await writer.CopyRawEntryAsync(inStream, origArsc, alignStored: 4, cancellationToken);
            written.Add("resources.arsc");
        }

        // 2. Raw-copy all untouched entries verbatim; compress only modified entries
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = entry.Name;

            if (name.EndsWith('/') || IsSignatureEntry(name) || written.Contains(name))
            {
                done++;
                continue;
            }

            if (memoryOverrides.TryGetValue(name, out var memBytes))
            {
                await writer.WriteBytesEntryAsync(name, memBytes, store: entry.Method == 0, compressLevel, alignStored: 4, cancellationToken);
            }
            else if (fileOverrides.TryGetValue(name, out var filePath))
            {
                await writer.WriteFileEntryAsync(name, filePath, store: entry.Method == 0, compressLevel, alignStored: 4, cancellationToken);
            }
            else
            {
                await writer.CopyRawEntryAsync(inStream, entry, alignStored: 4, cancellationToken);
            }

            written.Add(name);
            done++;
            if (done % 100 == 0 || done == totalWork)
            {
                onProgress?.Invoke(Math.Min(0.80, (double)done / Math.Max(1, totalWork) * 0.80));
                if (OperatingSystem.IsBrowser())
                    await Task.Delay(1, cancellationToken);
            }
        }

        // 3. Write any brand-new entries (e.g., added by resource pack)
        int newWritten = 0;
        foreach (var (name, memBytes) in memoryOverrides)
        {
            if (written.Contains(name)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteBytesEntryAsync(name, memBytes, store: false, compressLevel, alignStored: 4, cancellationToken);
            written.Add(name);
        }

        foreach (var (name, filePath) in fileOverrides)
        {
            if (written.Contains(name)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteFileEntryAsync(name, filePath, store: false, compressLevel, alignStored: 4, cancellationToken);
            written.Add(name);
            newWritten++;
            if (OperatingSystem.IsBrowser() && newWritten % 50 == 0)
            {
                onProgress?.Invoke(Math.Min(0.85, 0.80 + (double)newWritten / Math.Max(1, fileOverrides.Count) * 0.05));
                await Task.Delay(1, cancellationToken);
            }
        }

        writer.Finish();

        onProgress?.Invoke(0.86);
        if (OperatingSystem.IsBrowser())
            await Task.Delay(1, cancellationToken);

        // 4. Insert APK Signature Scheme v2 Signing Block in-place (streams in 1 MiB chunks with periodic yielding)
        await PureApkSigner.SignV2InPlaceAsync(
            outStream,
            signingMaterial,
            p => onProgress?.Invoke(0.86 + p * 0.14),
            cancellationToken);

        onProgress?.Invoke(1.0);
    }

    private static bool IsSignatureEntry(string name)
    {
        return name.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)
                && (name.EndsWith(".SF", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".EC", StringComparison.OrdinalIgnoreCase)));
    }
}
