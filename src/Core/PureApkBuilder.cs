using System.IO.Compression;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# raw-copy APK rebuilder + APK Signature Scheme v2 signer.
/// </summary>
public static class PureApkBuilder
{
    public static async Task BuildAndSignAsync(string origApkPath, string outApkPath, IReadOnlyDictionary<string, byte[]> memoryOverrides, IReadOnlyDictionary<string, string> fileOverrides, PureApkSigner.SigningMaterial? signingMaterial = null, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        signingMaterial ??= PureApkSigner.LoadEmbeddedSigningMaterial();

        var outDir = Path.GetDirectoryName(outApkPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var compressLevel = OperatingSystem.IsBrowser() ? CompressionLevel.Fastest : CompressionLevel.Optimal;
        var written = new HashSet<string>(StringComparer.Ordinal);

        await using var inputStream = new FileStream(origApkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var outputStream = new FileStream(outApkPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var entries = RawZipRebuilder.ReadCentralDirectory(inputStream);
        var writer = new RawZipRebuilder.Writer(outputStream);

        // Compute total byte weight for smooth progress
        var totalWeight = 0L;
        var seenForWeight = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Name.EndsWith('/') || IsSignatureEntry(entry.Name))
            {
                continue;
            }

            seenForWeight.Add(entry.Name);
            if (memoryOverrides.TryGetValue(entry.Name, out var memoryOverride))
            {
                totalWeight += memoryOverride.Length * 4L;
            }
            else if (fileOverrides.TryGetValue(entry.Name, out var fileOverride))
            {
                totalWeight += new FileInfo(fileOverride).Length * 4L;
            }
            else
            {
                totalWeight += entry.CompressedSize;
            }
        }

        foreach (var (name, memoryOverride) in memoryOverrides)
        {
            if (seenForWeight.Add(name))
            {
                totalWeight += memoryOverride.Length * 4L;
            }
        }

        foreach (var (name, fileOverride) in fileOverrides)
        {
            if (seenForWeight.Add(name))
            {
                totalWeight += new FileInfo(fileOverride).Length * 4L;
            }
        }

        if (totalWeight <= 0)
        {
            totalWeight = 1;
        }

        var doneWeight = 0L;
        var lastReported = -1d;

        void ReportBytes(long bytes, int multiplier)
        {
            doneWeight += bytes * multiplier;
            var frac = double.Min(0.85, (double)doneWeight / totalWeight * 0.85);

            if (frac - lastReported >= 0.005)
            {
                lastReported = frac;
                onProgress?.Invoke(frac);
            }
        }

        // write resources.arsc first as stored
        if (memoryOverrides.TryGetValue("resources.arsc", out var arscBytes))
        {
            await writer.WriteBytesEntryAsync("resources.arsc", arscBytes, store: true, compressLevel, alignStored: 4, onBytesProcessed: bytes => ReportBytes(bytes, 4), cancellationToken: cancellationToken);
            written.Add("resources.arsc");
        }
        else if (entries.FirstOrDefault(entry => entry.Name is "resources.arsc") is { } origArsc)
        {
            await writer.CopyRawEntryAsync(inputStream, origArsc, alignStored: 4, onBytesProcessed: bytes => ReportBytes(bytes, 1), cancellationToken: cancellationToken);
            written.Add("resources.arsc");
        }

        // raw-copy all untouched entries, compress only modified entries
        var entryCount = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.Name;

            if (name.EndsWith('/') || IsSignatureEntry(name) || written.Contains(name))
            {
                continue;
            }

            var align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;

            if (memoryOverrides.TryGetValue(name, out var memBytes))
            {
                await writer.WriteBytesEntryAsync(name, memBytes, store: entry.Method is 0, compressLevel, alignStored: align, onBytesProcessed: bytes => ReportBytes(bytes, 4), cancellationToken: cancellationToken);
            }
            else if (fileOverrides.TryGetValue(name, out var filePath))
            {
                await writer.WriteFileEntryAsync(name, filePath, store: entry.Method is 0, compressLevel, alignStored: align, onBytesProcessed: bytes => ReportBytes(bytes, 4), cancellationToken: cancellationToken);
            }
            else
            {
                await writer.CopyRawEntryAsync(inputStream, entry, alignStored: align, onBytesProcessed: bytes => ReportBytes(bytes, 1), cancellationToken: cancellationToken);
            }

            written.Add(name);
            entryCount++;
            if (OperatingSystem.IsBrowser() && entryCount % 200 is 0)
            {
                await Task.Delay(1, cancellationToken);
            }
        }

        // write any brand-new entries
        int newWritten = 0;
        foreach (var (name, memoryBytes) in memoryOverrides)
        {
            if (written.Contains(name))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;
            await writer.WriteBytesEntryAsync(name, memoryBytes, store: false, compressLevel, alignStored: align, onBytesProcessed: bytes => ReportBytes(bytes, 4), cancellationToken: cancellationToken);
            written.Add(name);
        }

        foreach (var (name, filePath) in fileOverrides)
        {
            if (written.Contains(name))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var align = name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? 16384 : 4;
            await writer.WriteFileEntryAsync(name, filePath, store: false, compressLevel, alignStored: align, onBytesProcessed: b => ReportBytes(b, 4), cancellationToken: cancellationToken);
            written.Add(name);
            newWritten++;
            if (OperatingSystem.IsBrowser() && newWritten % 100 is 0)
            {
                await Task.Delay(1, cancellationToken);
            }
        }

        writer.Finish();

        onProgress?.Invoke(0.86);
        if (OperatingSystem.IsBrowser())
        {
            await Task.Delay(1, cancellationToken);
        }

        // insert APK Signature Scheme v2 Signing Block in-place
        await PureApkSigner.SignV2InPlaceAsync(outputStream, signingMaterial, progress => onProgress?.Invoke(0.86 + progress * 0.14), cancellationToken);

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
