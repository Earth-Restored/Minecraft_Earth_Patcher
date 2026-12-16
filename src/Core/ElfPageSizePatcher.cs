using System.Buffers.Binary;
using Serilog;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# ELF64 16 KB page-size verifier and p_align patcher for Android 15+ (arm64-v8a).
/// Works identically on Desktop, Android, and Blazor WebAssembly without external patchelf binaries.
/// </summary>
public static class ElfPageSizePatcher
{
    public const ulong TargetPageSize = 16384; // 0x4000
    private const uint PtLoad = 1;

    public static readonly string[] TargetLibraries =
    [
        "libazurespatialanchorsndk.so",
        "libc++_shared.so",
        "libfmod.so",
        "libfmodstudio.so",
        "libgenoa.so"
    ];

    public static async Task<bool> PatchDirectoryAsync(DirectoryInfo decodedDir, CancellationToken cancellationToken = default)
    {
        var libsDir = Path.Combine(decodedDir.FullName, "lib", "arm64-v8a");
        if (!Directory.Exists(libsDir))
            return true;

        foreach (var fileName in TargetLibraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(libsDir, fileName);
            if (!File.Exists(path))
                continue;

            await PatchFileAsync(path, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// Sequentially inspects an ELF64-LE stream (works on non-seekable ZIP streams) to check
    /// whether any PT_LOAD segment has p_align &lt; 16 KB and needs patching.
    /// </summary>
    public static async Task<bool> NeedsPatchingAsync(Stream elfStream, CancellationToken cancellationToken = default)
    {
        byte[] ehdr = new byte[64];
        if (!await ReadExactOrEofAsync(elfStream, ehdr, cancellationToken))
            return false;

        if (ehdr[0] != 0x7F || ehdr[1] != (byte)'E' || ehdr[2] != (byte)'L' || ehdr[3] != (byte)'F'
            || ehdr[4] != 2 || ehdr[5] != 1)
            return false;

        ulong phoff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(32, 8));
        ushort phentsize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(54, 2));
        ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(56, 2));

        if (phentsize < 56 || phnum == 0 || phoff < 64)
            return false;

        long toSkip = (long)phoff - 64;
        if (toSkip > 0)
        {
            byte[] skipBuf = new byte[(int)Math.Min(toSkip, 4096)];
            while (toSkip > 0)
            {
                int read = await elfStream.ReadAsync(skipBuf.AsMemory(0, (int)Math.Min(toSkip, skipBuf.Length)), cancellationToken);
                if (read == 0) return false;
                toSkip -= read;
            }
        }

        byte[] phdr = new byte[phentsize];
        for (int i = 0; i < phnum; i++)
        {
            if (!await ReadExactOrEofAsync(elfStream, phdr, cancellationToken))
                return false;

            uint pType = BinaryPrimitives.ReadUInt32LittleEndian(phdr.AsSpan(0, 4));
            if (pType != PtLoad)
                continue;

            ulong pOffset = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(8, 8));
            ulong pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(16, 8));
            ulong pAlign = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(48, 8));

            if ((pOffset % TargetPageSize) == (pVaddr % TargetPageSize) && pAlign < TargetPageSize)
                return true;
        }

        return false;
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    public static async Task<bool> PatchFileAsync(string elfPath, CancellationToken cancellationToken = default)
    {
        await using var fs = new FileStream(elfPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (fs.Length < 64)
            return false;

        byte[] ehdr = new byte[64];
        await fs.ReadExactlyAsync(ehdr, cancellationToken);

        // Verify ELF64 little-endian magic (\x7fELF, class=2 (64-bit), data=1 (LE))
        if (ehdr[0] != 0x7F || ehdr[1] != (byte)'E' || ehdr[2] != (byte)'L' || ehdr[3] != (byte)'F'
            || ehdr[4] != 2 || ehdr[5] != 1)
        {
            Log.Warning("Skipping non-ELF64-LE file: {File}", Path.GetFileName(elfPath));
            return false;
        }

        ulong phoff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(32, 8));
        ushort phentsize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(54, 2));
        ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(56, 2));

        if (phentsize < 56 || phnum == 0)
            return false;

        byte[] phdr = new byte[phentsize];
        int patchedSegments = 0;

        for (int i = 0; i < phnum; i++)
        {
            long pos = (long)phoff + (long)i * phentsize;
            fs.Seek(pos, SeekOrigin.Begin);
            await fs.ReadExactlyAsync(phdr, cancellationToken);

            uint pType = BinaryPrimitives.ReadUInt32LittleEndian(phdr.AsSpan(0, 4));
            if (pType != PtLoad)
                continue;

            ulong pOffset = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(8, 8));
            ulong pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(16, 8));
            ulong pAlign = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(48, 8));

            if ((pOffset % TargetPageSize) != (pVaddr % TargetPageSize))
            {
                Log.Warning("{File}: PT_LOAD[{Index}] offset (0x{Offset:X}) and vaddr (0x{Vaddr:X}) are not congruent mod 16 KB.",
                    Path.GetFileName(elfPath), i, pOffset, pVaddr);
                continue;
            }

            if (pAlign < TargetPageSize)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(phdr.AsSpan(48, 8), TargetPageSize);
                fs.Seek(pos + 48, SeekOrigin.Begin);
                await fs.WriteAsync(phdr.AsMemory(48, 8), cancellationToken);
                patchedSegments++;
            }
        }

        if (patchedSegments > 0)
        {
            await fs.FlushAsync(cancellationToken);
            Log.Information("Updated {Count} PT_LOAD segment(s) in {File} to 16 KB alignment.", patchedSegments, Path.GetFileName(elfPath));
        }
        else
        {
            Log.Debug("{File} is already 16 KB page-size compatible.", Path.GetFileName(elfPath));
        }

        return true;
    }
}
