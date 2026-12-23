using Serilog;

namespace MCEPatcher.Core;

public static class ExtendLibgenoa
{
    public const string Name = "extend-libgenoa";

    public const int ExtendedPadding = 10965232;
    public const long ExtendedHeaderOffset = 0x60;
    public const long ExtendedBaseAddress = 0x07000000;

    public static readonly byte[] HeaderPatch = [
        0x00, 0x20, 0x00, 0x07, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x20, 0x00, 0x07, 0x00, 0x00, 0x00, 0x00
    ];

    public static void Extent(DirectoryInfo decodedFiles)
    {
        string path = Path.Combine(decodedFiles.FullName, "lib", "arm64-v8a", "libgenoa.so");

        if (!File.Exists(path))
        {
            return;
        }

        using var fs = OpenReadWriteWithRetry(path);

        if (IsExtended(fs))
        {
            return;
        }

        Log.Information($"Extending '{path}'");

        Extend(fs);

        Log.Debug("Done");
    }

    public static bool IsExtended(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return IsExtended(fs);
    }

    public static bool IsExtended(FileStream fs)
    {
        if (fs.Length < ExtendedBaseAddress || fs.Length < ExtendedHeaderOffset + HeaderPatch.Length)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[HeaderPatch.Length];
        fs.Seek(ExtendedHeaderOffset, SeekOrigin.Begin);
        int read = fs.Read(header);

        return read == HeaderPatch.Length && header.SequenceEqual(HeaderPatch);
    }

    public static void Extend(FileStream fs)
    {
        long oldLength = fs.Length;
        long newLength = oldLength + ExtendedPadding;

        fs.SetLength(newLength);

        // Zero-fill between oldLength and ExtendedBaseAddress (if needed)
        if (oldLength < ExtendedBaseAddress)
        {
            fs.Seek(oldLength, SeekOrigin.Begin);
            var zeroesNeeded = ExtendedBaseAddress - oldLength;
            byte[] zeroChunk = new byte[long.Min(64 * 1024, zeroesNeeded)];
            while (zeroesNeeded > 0)
            {
                int toWrite = (int)long.Min(zeroChunk.Length, zeroesNeeded);
                fs.Write(zeroChunk, 0, toWrite);
                zeroesNeeded -= toWrite;
            }
        }

        // Fill from ExtendedBaseAddress (0x07000000) to newLength with 0xFF
        if (newLength > ExtendedBaseAddress)
        {
            var ffStart = long.Max(oldLength, ExtendedBaseAddress);
            fs.Seek(ffStart, SeekOrigin.Begin);
            var ffNeeded = newLength - ffStart;
            var ffChunk = new byte[long.Min(64 * 1024, ffNeeded)];
            Array.Fill(ffChunk, (byte)0xFF);
            while (ffNeeded > 0)
            {
                int toWrite = (int)long.Min(ffChunk.Length, ffNeeded);
                fs.Write(ffChunk, 0, toWrite);
                ffNeeded -= toWrite;
            }
        }

        // Patch ELF header at 0x60
        fs.Seek(ExtendedHeaderOffset, SeekOrigin.Begin);
        fs.Write(HeaderPatch, 0, HeaderPatch.Length);
        fs.Flush();
    }

    internal static FileStream OpenReadWriteWithRetry(string path, int maxRetries = 10)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when (attempt < maxRetries && IsSharingViolation(exception))
            {
                var delayMs = 100 * (attempt + 1);
                Log.Debug($"File '{path}' is locked ({exception.Message}); retrying in {delayMs}ms ({attempt + 1}/{maxRetries})...");
                Thread.Sleep(delayMs);
            }
        }
    }

    private static bool IsSharingViolation(IOException exception)
    {
        // ERROR_SHARING_VIOLATION (0x20) or ERROR_LOCK_VIOLATION (0x21)
        const int ErrorSharingViolation = unchecked((int)0x80070020);
        const int ErrorLockViolation = unchecked((int)0x80070021);
        return exception.HResult is ErrorSharingViolation or ErrorLockViolation;
    }
}
