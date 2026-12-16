using System.IO.Compression;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# raw-copy APK rebuilder + APK Signature Scheme v2 signer.
/// Copies untouched ZIP entries verbatim (zero inflate/deflate), compresses only modified/new entries
/// with byte-weighted progress and periodic async yielding on browser WASM, 4-byte-aligns all STORED entries,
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

        // Compute total byte weight for smooth progress (compressed entries are weighted 4x vs raw-copied bytes)
        long totalWeight = 0;
        var seenForWeight = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Name.EndsWith('/') || IsSignatureEntry(e.Name)) continue;
            seenForWeight.Add(e.Name);
            if (memoryOverrides.TryGetValue(e.Name, out var mb))
                totalWeight += mb.Length * 4L;
            else if (fileOverrides.TryGetValue(e.Name, out var fp))
                totalWeight += new FileInfo(fp).Length * 4L;
            else
                totalWeight += e.CompressedSize;
        }
        foreach (var (name, mb) in memoryOverrides)
            if (seenForWeight.Add(name)) totalWeight += mb.Length * 4L;
        foreach (var (name, fp) in fileOverrides)
            if (seenForWeight.Add(name)) totalWeight += new FileInfo(fp).Length * 4L;

        if (totalWeight <= 0) totalWeight = 1;
        long doneWeight = 0;
        double lastReported = -1;

        void ReportBytes(long bytes, int multiplier)
        {
            doneWeight += bytes * multiplier;
            double frac = Math.Min(0.85, (double)doneWeight / totalWeight * 0.85);
            if (frac - lastReported >= 0.005)
            {
                lastReported = frac;
                onProgress?.Invoke(frac);
            }
        }

        // 1. Write resources.arsc FIRST as STORED (4-byte aligned for Android 11+)
        if (memoryOverrides.TryGetValue("resources.arsc", out var arscBytes))
        {
            await writer.WriteBytesEntryAsync("resources.arsc", arscBytes, store: true, compressLevel, alignStored: 4, onBytesProcessed: b => ReportBytes(b, 4), ct: cancellationToken);
            written.Add("resources.arsc");
        }
        else if (entries.FirstOrDefault(e => e.Name == "resources.arsc") is { } origArsc)
        {
            await writer.CopyRawEntryAsync(inStream, origArsc, alignStored: 4, onBytesProcessed: b => ReportBytes(b, 1), ct: cancellationToken);
            written.Add("resources.arsc");
        }

        // 2. Raw-copy all untouched entries verbatim; compress only modified entries
        int entryCount = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = entry.Name;

            if (name.EndsWith('/') || IsSignatureEntry(name) || written.Contains(name))
                continue;

            int align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;

            if (memoryOverrides.TryGetValue(name, out var memBytes))
            {
                await writer.WriteBytesEntryAsync(name, memBytes, store: entry.Method == 0, compressLevel, alignStored: align, onBytesProcessed: b => ReportBytes(b, 4), ct: cancellationToken);
            }
            else if (fileOverrides.TryGetValue(name, out var filePath))
            {
                await writer.WriteFileEntryAsync(name, filePath, store: entry.Method == 0, compressLevel, alignStored: align, onBytesProcessed: b => ReportBytes(b, 4), ct: cancellationToken);
            }
            else
            {
                await writer.CopyRawEntryAsync(inStream, entry, alignStored: align, onBytesProcessed: b => ReportBytes(b, 1), ct: cancellationToken);
            }

            written.Add(name);
            entryCount++;
            if (OperatingSystem.IsBrowser() && entryCount % 200 == 0)
                await Task.Delay(1, cancellationToken);
        }

        // 3. Write any brand-new entries (e.g., added by resource pack)
        int newWritten = 0;
        foreach (var (name, memBytes) in memoryOverrides)
        {
            if (written.Contains(name)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            int align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;
            await writer.WriteBytesEntryAsync(name, memBytes, store: false, compressLevel, alignStored: align, onBytesProcessed: b => ReportBytes(b, 4), ct: cancellationToken);
            written.Add(name);
        }

        foreach (var (name, filePath) in fileOverrides)
        {
            if (written.Contains(name)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            int align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;
            await writer.WriteFileEntryAsync(name, filePath, store: false, compressLevel, alignStored: align, onBytesProcessed: b => ReportBytes(b, 4), ct: cancellationToken);
            written.Add(name);
            newWritten++;
            if (OperatingSystem.IsBrowser() && newWritten % 100 == 0)
                await Task.Delay(1, cancellationToken);
        }

        writer.Finish();

        onProgress?.Invoke(0.86);
        if (OperatingSystem.IsBrowser())
            await Task.Delay(1, cancellationToken);

        // 4. Insert APK Signature Scheme v2 Signing Block in-place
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
