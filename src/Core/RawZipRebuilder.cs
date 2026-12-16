using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MCEPatcher.Core;

/// <summary>
/// High-performance ZIP rebuilder that raw-copies already-compressed bytes for untouched entries
/// (zero inflate/deflate) while compressing only modified/new entries, and 4-byte-aligns all STORED entries.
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
        uint LocalHeaderOffset);

    public static List<CentralEntry> ReadCentralDirectory(Stream zipStream)
    {
        long fileLength = zipStream.Length;
        long eocdOffset = FindEocdOffset(zipStream, fileLength);

        byte[] eocd = new byte[22];
        zipStream.Seek(eocdOffset, SeekOrigin.Begin);
        ReadExactly(zipStream, eocd);

        ushort totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(10, 2));
        uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(12, 4));
        uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(16, 4));

        byte[] cd = new byte[cdSize];
        zipStream.Seek(cdOffset, SeekOrigin.Begin);
        ReadExactly(zipStream, cd);

        var entries = new List<CentralEntry>(totalEntries);
        int pos = 0;
        for (int i = 0; i < totalEntries; i++)
        {
            uint sig = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos, 4));
            if (sig != CentralDirHeaderSig)
                throw new InvalidDataException($"Invalid ZIP central directory signature at offset {pos}.");

            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 10, 2));
            ushort modTime = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 12, 2));
            ushort modDate = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 14, 2));
            uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 16, 4));
            uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 20, 4));
            uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 24, 4));
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28, 2));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30, 2));
            ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32, 2));
            uint extAttr = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 38, 4));
            uint localOff = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 42, 4));

            byte[] nameBytes = cd.AsSpan(pos + 46, nameLen).ToArray();
            string name = Encoding.UTF8.GetString(nameBytes);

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

        public async Task CopyRawEntryAsync(Stream sourceZip, CentralEntry entry, int alignStored = 4, Action<long>? onBytesProcessed = null, CancellationToken ct = default)
        {
            // Read source local file header to locate the exact compressed data start
            byte[] localHdr = new byte[30];
            sourceZip.Seek(entry.LocalHeaderOffset, SeekOrigin.Begin);
            ReadExactly(sourceZip, localHdr);

            if (BinaryPrimitives.ReadUInt32LittleEndian(localHdr.AsSpan(0, 4)) != LocalFileHeaderSig)
                throw new InvalidDataException($"Invalid local file header for '{entry.Name}'.");

            ushort srcNameLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(26, 2));
            ushort srcExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(28, 2));
            long dataStart = entry.LocalHeaderOffset + 30L + srcNameLen + srcExtraLen;

            int extraPad = 0;
            if (entry.Method == 0 && alignStored > 1)
            {
                long dataOffset = _out.Position + 30 + entry.NameBytes.Length;
                int rem = (int)(dataOffset % alignStored);
                if (rem != 0) extraPad = alignStored - rem;
            }

            uint newLocalOffset = checked((uint)_out.Position);
            WriteLocalHeader(entry.NameBytes, entry.Method, entry.ModTime, entry.ModDate, entry.Crc32, entry.CompressedSize, entry.UncompressedSize, extraPad);

            sourceZip.Seek(dataStart, SeekOrigin.Begin);
            long remaining = entry.CompressedSize;
            long bytesSinceYield = 0;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(_copyBuf.Length, remaining);
                int read = await sourceZip.ReadAsync(_copyBuf.AsMemory(0, toRead), ct);
                if (read == 0) throw new EndOfStreamException($"Unexpected EOF copying '{entry.Name}'.");
                await _out.WriteAsync(_copyBuf.AsMemory(0, read), ct);
                remaining -= read;
                bytesSinceYield += read;
                onBytesProcessed?.Invoke(read);
                if (OperatingSystem.IsBrowser() && bytesSinceYield >= 4 * 1024 * 1024)
                {
                    bytesSinceYield = 0;
                    await Task.Delay(1, ct);
                }
            }

            _writtenEntries.Add(entry with { LocalHeaderOffset = newLocalOffset });
        }

        public async Task WriteBytesEntryAsync(string name, byte[] data, bool store, CompressionLevel level, int alignStored = 4, uint externalAttributes = 0, Action<long>? onBytesProcessed = null, CancellationToken ct = default)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            uint crc = ComputeCrc32(data);
            ushort method;
            byte[] payload;

            if (store)
            {
                method = 0;
                payload = data;
                onBytesProcessed?.Invoke(data.Length);
            }
            else
            {
                method = 8;
                using var ms = new MemoryStream(data.Length / 2 + 64);
                using (var ds = new DeflateStream(ms, level, leaveOpen: true))
                {
                    int offset = 0;
                    const int chunk = 256 * 1024;
                    int sinceYield = 0;
                    while (offset < data.Length)
                    {
                        int len = Math.Min(chunk, data.Length - offset);
                        await ds.WriteAsync(data.AsMemory(offset, len), ct);
                        offset += len;
                        sinceYield += len;
                        onBytesProcessed?.Invoke(len);
                        if (OperatingSystem.IsBrowser() && sinceYield >= 1 * 1024 * 1024)
                        {
                            sinceYield = 0;
                            await Task.Delay(1, ct);
                        }
                    }
                }
                payload = ms.ToArray();
            }

            int extraPad = 0;
            if (method == 0 && alignStored > 1)
            {
                long dataOffset = _out.Position + 30 + nameBytes.Length;
                int rem = (int)(dataOffset % alignStored);
                if (rem != 0) extraPad = alignStored - rem;
            }

            uint localOffset = checked((uint)_out.Position);
            WriteLocalHeader(nameBytes, method, 0, 0x5421, crc, (uint)payload.Length, (uint)data.Length, extraPad);
            await _out.WriteAsync(payload, ct);

            _writtenEntries.Add(new CentralEntry(name, nameBytes, method, 0, 0x5421, crc, (uint)payload.Length, (uint)data.Length, externalAttributes, localOffset));
        }

        public async Task WriteFileEntryAsync(string name, string filePath, bool store, CompressionLevel level, int alignStored = 4, Action<long>? onBytesProcessed = null, CancellationToken ct = default)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            uint localOffset = checked((uint)_out.Position);

            int extraPad = 0;
            if (store && alignStored > 1)
            {
                long dataOffset = _out.Position + 30 + nameBytes.Length;
                int rem = (int)(dataOffset % alignStored);
                if (rem != 0) extraPad = alignStored - rem;
            }

            ushort method = store ? (ushort)0 : (ushort)8;
            // Write placeholder local header; we'll patch crc32 + sizes right after streaming!
            WriteLocalHeader(nameBytes, method, 0, 0x5421, 0, 0, 0, extraPad);
            long dataStart = _out.Position;

            uint crc = 0xFFFFFFFFu;
            long uncompSize = 0;
            long bytesSinceYield = 0;

            await using var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (store)
            {
                int read;
                while ((read = await src.ReadAsync(_copyBuf, ct)) > 0)
                {
                    crc = UpdateCrc32(crc, _copyBuf.AsSpan(0, read));
                    await _out.WriteAsync(_copyBuf.AsMemory(0, read), ct);
                    uncompSize += read;
                    bytesSinceYield += read;
                    onBytesProcessed?.Invoke(read);
                    if (OperatingSystem.IsBrowser() && bytesSinceYield >= 2 * 1024 * 1024)
                    {
                        bytesSinceYield = 0;
                        await Task.Delay(1, ct);
                    }
                }
            }
            else
            {
                await using var ds = new DeflateStream(_out, level, leaveOpen: true);
                int read;
                while ((read = await src.ReadAsync(_copyBuf, ct)) > 0)
                {
                    crc = UpdateCrc32(crc, _copyBuf.AsSpan(0, read));
                    await ds.WriteAsync(_copyBuf.AsMemory(0, read), ct);
                    uncompSize += read;
                    bytesSinceYield += read;
                    onBytesProcessed?.Invoke(read);
                    if (OperatingSystem.IsBrowser() && bytesSinceYield >= 1 * 1024 * 1024)
                    {
                        bytesSinceYield = 0;
                        await Task.Delay(1, ct);
                    }
                }
                await ds.FlushAsync(ct);
            }

            crc ^= 0xFFFFFFFFu;
            long dataEnd = _out.Position;
            uint compSize = checked((uint)(dataEnd - dataStart));
            uint uncompSizeU32 = checked((uint)uncompSize);

            // Patch crc32, compressedSize, uncompressedSize in the local header
            byte[] patch = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(0, 4), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(4, 4), compSize);
            BinaryPrimitives.WriteUInt32LittleEndian(patch.AsSpan(8, 4), uncompSizeU32);
            _out.Seek(localOffset + 14, SeekOrigin.Begin);
            _out.Write(patch);
            _out.Seek(dataEnd, SeekOrigin.Begin);

            _writtenEntries.Add(new CentralEntry(name, nameBytes, method, 0, 0x5421, crc, compSize, uncompSizeU32, 0, localOffset));
        }

        public void Finish()
        {
            uint cdOffset = checked((uint)_out.Position);
            byte[] cdHdr = new byte[46];

            foreach (var e in _writtenEntries)
            {
                Array.Clear(cdHdr);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(0, 4), CentralDirHeaderSig);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(4, 2), 20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(6, 2), 20);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(8, 2), 0);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(10, 2), e.Method);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(12, 2), e.ModTime);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(14, 2), e.ModDate);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(16, 4), e.Crc32);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(20, 4), e.CompressedSize);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(24, 4), e.UncompressedSize);
                BinaryPrimitives.WriteUInt16LittleEndian(cdHdr.AsSpan(28, 2), (ushort)e.NameBytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(38, 4), e.ExternalAttributes);
                BinaryPrimitives.WriteUInt32LittleEndian(cdHdr.AsSpan(42, 4), e.LocalHeaderOffset);

                _out.Write(cdHdr);
                _out.Write(e.NameBytes);
            }

            uint cdSize = checked((uint)(_out.Position - cdOffset));
            byte[] eocd = new byte[22];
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
            byte[] hdr = new byte[30];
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
                Span<byte> zeros = stackalloc byte[extraPad];
                zeros.Clear();
                _out.Write(zeros);
            }
        }
    }

    private static long FindEocdOffset(Stream stream, long fileLength)
    {
        int maxSearch = (int)Math.Min(fileLength, 22 + 65535);
        byte[] tail = new byte[maxSearch];
        stream.Seek(fileLength - maxSearch, SeekOrigin.Begin);
        ReadExactly(stream, tail);

        for (int i = maxSearch - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                if (i + 22 + commentLen == maxSearch)
                    return fileLength - maxSearch + i;
            }
        }

        throw new InvalidDataException("ZIP End of Central Directory (EOCD) record not found.");
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read == 0) throw new EndOfStreamException("Unexpected end of ZIP stream.");
            total += read;
        }
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data) => UpdateCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
