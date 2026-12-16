using System.IO.Compression;
using Serilog;

namespace MCEPatcher.Core;

public static class ArCoreUpdater
{
    public static string FileName = $"arcore-{Version}.zip";

    public static string DownloadUrl = $"https://dl.google.com/android/maven2/com/google/ar/core/{Version}/core-{Version}.aar";

    private const string Version = "1.50.0";

    public static async Task UpdateArCoreLibs(DirectoryInfo decodedDir, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(FileName);
        await UpdateArCoreLibs(decodedDir, stream, cancellationToken);
    }

    public static async Task UpdateArCoreLibs(DirectoryInfo decodedDir, Stream arcoreArchiveStream, CancellationToken cancellationToken = default)
    {
        Log.Information($"Updating ARCore libs to {Version}");

        var libsDir = Path.Combine(decodedDir.FullName, "lib", "arm64-v8a");
        Directory.CreateDirectory(libsDir);

        var zipSource = arcoreArchiveStream;
        MemoryStream? bufferedStream = null;
        if (!arcoreArchiveStream.CanSeek)
        {
            bufferedStream = new MemoryStream();
            await arcoreArchiveStream.CopyToAsync(bufferedStream, cancellationToken);
            bufferedStream.Position = 0;
            zipSource = bufferedStream;
        }

        try
        {
            using var zip = new ZipArchive(zipSource, ZipArchiveMode.Read, leaveOpen: true);

            var sdkC = zip.GetEntry("jni/arm64-v8a/libarcore_sdk_c.so")
                ?? throw new InvalidDataException("ARCore archive is missing 'jni/arm64-v8a/libarcore_sdk_c.so'.");
            await ExtractEntryAsync(sdkC, Path.Combine(libsDir, "libarcore_sdk_c.so"), cancellationToken);

            var sdkJni = zip.GetEntry("jni/arm64-v8a/libarcore_sdk_jni.so")
                ?? throw new InvalidDataException("ARCore archive is missing 'jni/arm64-v8a/libarcore_sdk_jni.so'.");
            await ExtractEntryAsync(sdkJni, Path.Combine(libsDir, "libarcore_sdk_jni.so"), cancellationToken);
        }
        finally
        {
            if (bufferedStream is not null)
            {
                await bufferedStream.DisposeAsync();
            }
        }

        Log.Debug("Done");
    }

    private static async Task ExtractEntryAsync(ZipArchiveEntry entry, string destinationPath, CancellationToken cancellationToken)
    {
        await using var source = entry.Open();
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, cancellationToken);
    }
}
