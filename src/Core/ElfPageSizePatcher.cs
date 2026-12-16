using System.Buffers.Binary;
using Serilog;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# ELF64 16 KB page-size verifier and p_align patcher for Android 15+ (arm64-v8a).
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
        {
            return true;
        }

        foreach (var fileName in TargetLibraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(libsDir, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            await PatchFileAsync(path, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// Sequentially inspects an ELF64-LE stream to check whether any PT_LOAD segment has p_align &lt; 16 KB and needs patching.
    /// </summary>
    public static async Task<bool> NeedsPatchingAsync(Stream elfStream, CancellationToken cancellationToken = default)
    {
        var ehdr = new byte[64];
        if (await elfStream.ReadAtLeastAsync(ehdr, ehdr.Length, throwOnEndOfStream: false, cancellationToken) < ehdr.Length)
        {
            return false;
        }

        if (ehdr[0] is not 0x7F || ehdr[1] is not (byte)'E' || ehdr[2] is not (byte)'L' || ehdr[3] is not (byte)'F' || ehdr[4] is not 2 || ehdr[5] is not 1)
        {
            return false;
        }

        var phoff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(32, 8));
        var phentsize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(54, 2));
        var phnum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(56, 2));

        if (phentsize < 56 || phnum is 0 || phoff < 64)
        {
            return false;
        }

        var toSkip = (long)phoff - 64;
        if (toSkip > 0)
        {
            var skipBuf = new byte[(int)long.Min(toSkip, 4096)];
            while (toSkip > 0)
            {
                int read = await elfStream.ReadAsync(skipBuf.AsMemory(0, (int)long.Min(toSkip, skipBuf.Length)), cancellationToken);
                if (read is 0)
                {
                    return false;
                }

                toSkip -= read;
            }
        }

        var phdr = new byte[phentsize];
        for (var i = 0; i < phnum; i++)
        {
            if (await elfStream.ReadAtLeastAsync(phdr, phdr.Length, throwOnEndOfStream: false, cancellationToken) < phdr.Length)
            {
                return false;
            }

            var pType = BinaryPrimitives.ReadUInt32LittleEndian(phdr.AsSpan(0, 4));
            if (pType != PtLoad)
            {
                continue;
            }

            var pOffset = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(8, 8));
            var pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(16, 8));
            var pAlign = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(48, 8));

            if ((pOffset % TargetPageSize) == (pVaddr % TargetPageSize) && pAlign < TargetPageSize)
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<bool> PatchFileAsync(string elfPath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(elfPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length < 64)
        {
            return false;
        }

        var ehdr = new byte[64];
        await stream.ReadExactlyAsync(ehdr, cancellationToken);

        // verify ELF64 little-endian magic (\x7fELF, class=2 (64-bit), data=1 (LE))
        if (ehdr[0] is not 0x7F || ehdr[1] is not (byte)'E' || ehdr[2] is not (byte)'L' || ehdr[3] is not (byte)'F' || ehdr[4] is not 2 || ehdr[5] is not 1)
        {
            Log.Warning("Skipping non-ELF64-LE file: {File}", Path.GetFileName(elfPath));
            return false;
        }

        var phoff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(32, 8));
        var phentsize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(54, 2));
        var phnum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(56, 2));

        if (phentsize < 56 || phnum is 0)
        {
            return false;
        }

        var phdr = new byte[phentsize];
        var patchedSegments = 0;

        for (var i = 0; i < phnum; i++)
        {
            var pos = (long)phoff + (long)i * phentsize;
            stream.Seek(pos, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(phdr, cancellationToken);

            var pType = BinaryPrimitives.ReadUInt32LittleEndian(phdr.AsSpan(0, 4));
            if (pType != PtLoad)
            {
                continue;
            }

            var pOffset = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(8, 8));
            var pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(16, 8));
            var pAlign = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(48, 8));

            if ((pOffset % TargetPageSize) != (pVaddr % TargetPageSize))
            {
                Log.Warning("{File}: PT_LOAD[{Index}] offset (0x{Offset:X}) and vaddr (0x{Vaddr:X}) are not congruent mod 16 KB.", Path.GetFileName(elfPath), i, pOffset, pVaddr);
                continue;
            }

            if (pAlign < TargetPageSize)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(phdr.AsSpan(48, 8), TargetPageSize);
                stream.Seek(pos + 48, SeekOrigin.Begin);
                await stream.WriteAsync(phdr.AsMemory(48, 8), cancellationToken);
                patchedSegments++;
            }
        }

        if (patchedSegments > 0)
        {
            await stream.FlushAsync(cancellationToken);
            Log.Information("Updated {Count} PT_LOAD segment(s) in {File} to 16 KB alignment.", patchedSegments, Path.GetFileName(elfPath));
        }
        else
        {
            Log.Debug("{File} is already 16 KB page-size compatible.", Path.GetFileName(elfPath));
        }

        return true;
    }
}
