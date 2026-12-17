using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MCEPatcher.Core;

/// <summary>
/// ZIP rebuilder that raw-copies already-compressed bytes for untouched entries while compressing only modified/new entries, and 4-byte-aligns all stored entries.
/// </summary>
public static class RawZipRebuilder
{
    private const uint LocalFileHeaderSig = 0x04034b50u;
    private const uint CentralDirHeaderSig = 0x02014b50u;
    private const uint EndOfCentralDirSig = 0x06054b50u;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    public sealed record CentralEntry(
        string Name,
        byte[] NameBytes,
        ushort Method,
        ushort ModTime,
        ushort ModDate,
        uint Crc32,
        uint CompressedSize,
        uint UncompressedSize,
        uint ExternalAttributes,
        uint LocalHeaderOffset
    );

    public static List<CentralEntry> ReadCentralDirectory(Stream zipStream)
    {
        var fileLength = zipStream.Length;
        var eocdOffset = FindEocdOffset(zipStream, fileLength);

        var eocd = new byte[22];
        zipStream.Seek(eocdOffset, SeekOrigin.Begin);
        zipStream.ReadExactly(eocd);

        var totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(10, 2));
        var cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(12, 4));
        var cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(16, 4));

        var cd = new byte[cdSize];
        zipStream.Seek(cdOffset, SeekOrigin.Begin);
        zipStream.ReadExactly(cd);

        var entries = new List<CentralEntry>(totalEntries);
        var pos = 0;
        for (var i = 0; i < totalEntries; i++)
        {
            var sig = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos, 4));
            if (sig != CentralDirHeaderSig)
            {
                throw new InvalidDataException($"Invalid ZIP central directory signature at offset {pos}.");
            }

            var method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 10, 2));
            var modTime = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 12, 2));
            var modDate = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 14, 2));
            var crc32 = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 16, 4));
            var compSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 20, 4));
            var uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 24, 4));
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30, 2));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32, 2));
            var extAttr = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 38, 4));
            var localOff = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 42, 4));

            var nameBytes = cd.AsSpan(pos + 46, nameLen).ToArray();
            var name = Encoding.UTF8.GetString(nameBytes);

            entries.Add(new CentralEntry(name, nameBytes, method, modTime, modDate, crc32, compSize, uncompSize, extAttr, localOff));
            pos += 46 + nameLen + extraLen + commentLen;
        }

        return entries;
    }

    public sealed class Writer
    {
        private readonly Stream _out;
        private readonly List<CentralEntry> _writtenEntries = [];
        private readonly byte[] _copyBuf = new byte[256 * 1024];

        public Writer(Stream output)
        {
            _out = output;
        }

        public async Task CopyRawEntryAsync(Stream sourceZip, CentralEntry entry, int alignStored = 4, Action<long>? onBytesProcessed = null, CancellationToken cancellationToken = default)
        {
            // Read source local file header to locate the exact compressed data start
            var localHdr = new byte[30];
            sourceZip.Seek(entry.LocalHeaderOffset, SeekOrigin.Begin);
            sourceZip.ReadExactly(localHdr);

            if (BinaryPrimitives.ReadUInt32LittleEndian(localHdr.AsSpan(0, 4)) != LocalFileHeaderSig)
            {
                throw new InvalidDataException($"Invalid local file header for '{entry.Name}'.");
            }

            var srcNameLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(26, 2));
            var srcExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(28, 2));
            var dataStart = entry.LocalHeaderOffset + 30L + srcNameLen + srcExtraLen;

        var extraPad = entry.Method is 0 ? ComputeAlignmentPad(_out.Position + 30 + entry.NameBytes.Length, alignStored) : 0;

            var newLocalOffset = checked((uint)_out.Position);
            WriteLocalHeader(entry.NameBytes, entry.Method, entry.ModTime, entry.ModDate, entry.Crc32, entry.CompressedSize, entry.UncompressedSize, extraPad);

            sourceZip.Seek(dataStart, SeekOrigin.Begin);
            var remaining = (long)entry.CompressedSize;
            var bytesSinceYield = 0L;

            while (remaining > 0)
            {
                var toRead = (int)long.Min(_copyBuf.Length, remaining);
                var read = await sourceZip.ReadAsync(_copyBuf.AsMemory(0, toRead), cancellationToken);
                if (read is 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF copying '{entry.Name}'.");
                }

                await _out.WriteAsync(_copyBuf.AsMemory(0, read), cancellationToken);
                remaining -= read;
                bytesSinceYield += read;
                onBytesProcessed?.Invoke(read);
                if (OperatingSystem.IsBrowser() && bytesSinceYield >= 4 * 1024 * 1024)
                {
                    bytesSinceYield = 0;
                    await Task.Delay(1, cancellationToken);
                }
            }

            _writtenEntries.Add(entry with { LocalHeaderOffset = newLocalOffset, });
        }

        public async Task WriteBytesEntryAsync(string name, byte[] data, bool store, CompressionLevel level, int alignStored = 4, uint externalAttributes = 0, Action<long>? onBytesProcessed = null, CancellationToken cancellationToken = default)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var crc = 0xFFFFFFFFu;
            ushort method;
            byte[] payload;

            if (store)
            {
                method = 0;
                crc = ComputeCrc32(data);
                payload = data;
                onBytesProcessed?.Invoke(data.Length);
            }
            else
            {
                method = 8;
                using var stream = new MemoryStream(data.Length / 2 + 64);
                using (var deflateStream = new DeflateStream(stream, level, leaveOpen: true))
                {
                    var offset = 0;
                    const int chunk = 256 * 1024;
                    var sinceYield = 0;
                    while (offset < data.Length)
                    {
                        var length = int.Min(chunk, data.Length - offset);
                        crc = UpdateCrc32(crc, data.AsSpan(offset, length));
                        await deflateStream.WriteAsync(data.AsMemory(offset, length), cancellationToken);
                        offset += length;
                        sinceYield += length;
                        onBytesProcessed?.Invoke(length);
                        if (OperatingSystem.IsBrowser() && sinceYield >= 1 * 1024 * 1024)
                        {
                            sinceYield = 0;
                            await Task.Delay(1, cancellationToken);
                        }
                    }
                }

                crc ^= 0xFFFFFFFFu;
                payload = stream.ToArray();
            }

            var extraPad = method is 0 ? ComputeAlignmentPad(_out.Position + 30 + nameBytes.Length, alignStored) : 0;

            var localOffset = checked((uint)_out.Position);
            WriteLocalHeader(nameBytes, method, 0, 0x5421, crc, (uint)payload.Length, (uint)data.Length, extraPad);
            await _out.WriteAsync(payload, cancellationToken);

            _writtenEntries.Add(new CentralEntry(name, nameBytes, method, 0, 0x5421, crc, (uint)payload.Length, (uint)data.Length, externalAttributes, localOffset));
        }

        public async Task WriteFileEntryAsync(string name, string filePath, bool store, CompressionLevel level, int alignStored = 4, Action<long>? onBytesProcessed = null, CancellationToken cancellationToken = default)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            uint localOffset = checked((uint)_out.Position);

            var extraPad = store ? ComputeAlignmentPad(_out.Position + 30 + nameBytes.Length, alignStored) : 0;

            var method = store ? (ushort)0 : (ushort)8;
            // write placeholder local header; we'll patch crc32 + sizes after streaming
            WriteLocalHeader(nameBytes, method, 0, 0x5421, 0, 0, 0, extraPad);
            var dataStart = _out.Position;

            var crc = 0xFFFFFFFFu;
            var uncompSize = 0L;
            var bytesSinceYield = 0L;

            await using var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (store)
            {
                int read;
                while ((read = await src.ReadAsync(_copyBuf, cancellationToken)) > 0)
                {
                    crc = UpdateCrc32(crc, _copyBuf.AsSpan(0, read));
                    await _out.WriteAsync(_copyBuf.AsMemory(0, read), cancellationToken);
                    uncompSize += read;
                    bytesSinceYield += read;
                    onBytesProcessed?.Invoke(read);
                    if (OperatingSystem.IsBrowser() && bytesSinceYield >= 2 * 1024 * 1024)
                    {
                        bytesSinceYield = 0;
                        await Task.Delay(1, cancellationToken);
                    }
                }
            }
            else
            {
                await using var deflateStream = new DeflateStream(_out, level, leaveOpen: true);
                int read;
                while ((read = await src.ReadAsync(_copyBuf, cancellationToken)) > 0)
                {
                    crc = UpdateCrc32(crc, _copyBuf.AsSpan(0, read));
                    await deflateStream.WriteAsync(_copyBuf.AsMemory(0, read), cancellationToken);
                    uncompSize += read;
                    bytesSinceYield += read;
                    onBytesProcessed?.Invoke(read);
                    if (OperatingSystem.IsBrowser() && bytesSinceYield >= 1 * 1024 * 1024)
                    {
                        bytesSinceYield = 0;
                        await Task.Delay(1, cancellationToken);
                    }
                }

                await deflateStream.FlushAsync(cancellationToken);
            }

            crc ^= 0xFFFFFFFFu;
            var dataEnd = _out.Position;
            var compSize = checked((uint)(dataEnd - dataStart));
            var uncompSizeU32 = checked((uint)uncompSize);

            // patch crc32, compressedSize, uncompressedSize in the local header
            Span<byte> patch = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(0, 4), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(4, 4), compSize);
            BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(8, 4), uncompSizeU32);
            _out.Seek(localOffset + 14, SeekOrigin.Begin);
            _out.Write(patch);
            _out.Seek(dataEnd, SeekOrigin.Begin);

            _writtenEntries.Add(new CentralEntry(name, nameBytes, method, 0, 0x5421, crc, compSize, uncompSizeU32, 0, localOffset));
        }

        public void Finish()
        {
            uint cdOffset = checked((uint)_out.Position);
            var cdHdr = new byte[46];

            foreach (var entry in _writtenEntries)
            {
                Array.Clear(cdHdr);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(0, 4), CentralDirHeaderSig);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(4, 2), 20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(6, 2), 20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(8, 2), 0);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(10, 2), entry.Method);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(12, 2), entry.ModTime);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(14, 2), entry.ModDate);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(16, 4), entry.Crc32);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(20, 4), entry.CompressedSize);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(24, 4), entry.UncompressedSize);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(28, 2), (ushort)entry.NameBytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(38, 4), entry.ExternalAttributes);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(42, 4), entry.LocalHeaderOffset);

                _out.Write(cdHdr);
                _out.Write(entry.NameBytes);
            }

            var cdSize = checked((uint)(_out.Position - cdOffset));
            var eocd = new byte[22];
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(0, 4), EndOfCentralDirSig);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8, 2), checked((ushort)_writtenEntries.Count));
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10, 2), checked((ushort)_writtenEntries.Count));
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12, 4), cdSize);
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16, 4), cdOffset);
            _out.Write(eocd);
            _out.Flush();
        }

        private void WriteLocalHeader(byte[] nameBytes, ushort method, ushort modTime, ushort modDate, uint crc32, uint compSize, uint uncompSize, int extraPad)
        {
            var hdr = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), LocalFileHeaderSig);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(4, 2), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(8, 2), method);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(10, 2), modTime);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(12, 2), modDate);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(14, 4), crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(18, 4), compSize);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(22, 4), uncompSize);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(26, 2), (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(28, 2), (ushort)extraPad);
            _out.Write(hdr);
            _out.Write(nameBytes);
            if (extraPad > 0)
            {
                Span<byte> zeros = stackalloc byte[256];
                zeros.Clear();
                var remaining = extraPad;
                while (remaining > 0)
                {
                    var chunk = int.Min(zeros.Length, remaining);
                    _out.Write(zeros[..chunk]);
                    remaining -= chunk;
                }
            }
        }

        private static int ComputeAlignmentPad(long dataOffset, int alignStored)
        {
            if (alignStored <= 1)
            {
                return 0;
            }

            var rem = (int)(dataOffset % alignStored);
            return rem is 0 ? 0 : alignStored - rem;
        }
    }

    internal static long FindEocdOffset(Stream stream, long fileLength)
    {
        var maxSearch = (int)long.Min(fileLength, 22 + 65535);
        var tail = new byte[maxSearch];
        stream.Seek(fileLength - maxSearch, SeekOrigin.Begin);
        stream.ReadExactly(tail);

        for (var i = maxSearch - 22; i >= 0; i--)
        {
            if (tail[i] is 0x50 && tail[i + 1] is 0x4B && tail[i + 2] is 0x05 && tail[i + 3] is 0x06)
            {
                var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                if (i + 22 + commentLen == maxSearch)
                {
                    return fileLength - maxSearch + i;
                }
            }
        }

        throw new InvalidDataException("ZIP End of Central Directory (EOCD) record not found.");
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
        => UpdateCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte @byte in data)
        {
            crc = Crc32Table[(crc ^ @byte) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }
}
