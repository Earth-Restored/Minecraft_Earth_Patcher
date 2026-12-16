using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities.Collections;
using Org.BouncyCastle.X509;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# (BouncyCastle) APK v1 (JAR) and APK Signature Scheme v2 signer.
/// Works identically on Desktop, Android, and Blazor WebAssembly with minimal memory overhead.
/// </summary>
public static class PureApkSigner
{
    private const string KeystoreResourceName = "MCEPatcher.Core.mcep_debug.p12";
    private const string DefaultAlias = "mcep";
    private const string DefaultPassword = "mcepcatcher";

    private const uint ApkSigSchemeV2BlockId = 0x7109871au;
    private const uint SigAlgRsaPkcs1V15WithSha256 = 0x0103u;
    private const int ChunkSize = 1024 * 1024; // 1 MiB
    private static readonly byte[] ApkSigBlockMagic = Encoding.ASCII.GetBytes("APK Sig Block 42");

    public sealed record SigningMaterial(
        AsymmetricKeyParameter PrivateKey,
        X509Certificate Certificate,
        byte[] CertificateDer,
        byte[] PublicKeySpkiDer);

    public static SigningMaterial LoadEmbeddedSigningMaterial()
    {
        using var stream = typeof(PureApkSigner).Assembly.GetManifestResourceStream(KeystoreResourceName)
            ?? throw new FileNotFoundException($"Embedded signing keystore '{KeystoreResourceName}' not found.");
        return LoadSigningMaterial(stream, DefaultPassword, DefaultAlias);
    }

    public static SigningMaterial LoadSigningMaterial(Stream pkcs12Stream, string password, string alias)
    {
        var store = new Pkcs12StoreBuilder().Build();
        store.Load(pkcs12Stream, password.ToCharArray());

        if (!store.IsKeyEntry(alias))
        {
            alias = store.Aliases.FirstOrDefault(a => store.IsKeyEntry(a))
                ?? throw new InvalidDataException($"Keystore does not contain a private key entry for alias '{alias}'.");
        }

        var keyEntry = store.GetKey(alias);
        var certEntry = store.GetCertificate(alias)
            ?? throw new InvalidDataException($"Keystore does not contain a certificate for alias '{alias}'.");

        var cert = certEntry.Certificate;
        var certDer = cert.GetEncoded();
        var spkiDer = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(cert.GetPublicKey()).GetDerEncoded();

        return new SigningMaterial(keyEntry.Key, cert, certDer, spkiDer);
    }

    /// <summary>
    /// Generates JAR v1 signature files (META-INF/MANIFEST.MF, META-INF/CERT.SF, META-INF/CERT.RSA)
    /// from the SHA-256 digests of all APK entries.
    /// </summary>
    public static (byte[] ManifestMf, byte[] CertSf, byte[] CertRsa) CreateV1SignatureFiles(
        IReadOnlyList<(string EntryName, byte[] Sha256Digest)> entryDigests,
        SigningMaterial material)
    {
        var mfBuilder = new StringBuilder();
        AppendHeader(mfBuilder, "Manifest-Version", "1.0");
        AppendHeader(mfBuilder, "Created-By", "MCEPatcher");
        mfBuilder.Append("\r\n");

        var sfSections = new List<string>(entryDigests.Count);

        foreach (var (name, digest) in entryDigests)
        {
            var section = new StringBuilder();
            AppendHeader(section, "Name", name);
            AppendHeader(section, "SHA-256-Digest", Convert.ToBase64String(digest));
            section.Append("\r\n");

            var sectionText = section.ToString();
            mfBuilder.Append(sectionText);

            var sectionHash = SHA256.HashData(Encoding.UTF8.GetBytes(sectionText));
            var sfSection = new StringBuilder();
            AppendHeader(sfSection, "Name", name);
            AppendHeader(sfSection, "SHA-256-Digest", Convert.ToBase64String(sectionHash));
            sfSection.Append("\r\n");
            sfSections.Add(sfSection.ToString());
        }

        byte[] manifestBytes = Encoding.UTF8.GetBytes(mfBuilder.ToString());
        byte[] manifestHash = SHA256.HashData(manifestBytes);

        var sfBuilder = new StringBuilder();
        AppendHeader(sfBuilder, "Signature-Version", "1.0");
        AppendHeader(sfBuilder, "Created-By", "MCEPatcher");
        AppendHeader(sfBuilder, "SHA-256-Digest-Manifest", Convert.ToBase64String(manifestHash));
        AppendHeader(sfBuilder, "X-Android-APK-Signed", "2");
        sfBuilder.Append("\r\n");
        foreach (var sec in sfSections)
        {
            sfBuilder.Append(sec);
        }

        byte[] sfBytes = Encoding.UTF8.GetBytes(sfBuilder.ToString());
        byte[] certRsaBytes = SignPkcs7Detached(sfBytes, material);

        return (manifestBytes, sfBytes, certRsaBytes);
    }

    /// <summary>
    /// Inserts an APK Signature Scheme v2 Signing Block into an existing APK ZIP file in-place.
    /// Streams in 1 MiB chunks and yields periodically on browser WASM so the UI stays responsive.
    /// </summary>
    public static Task SignV2InPlaceAsync(Stream apkStream, SigningMaterial material, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
        => SignV2InPlaceCoreAsync(apkStream, material, onProgress, cancellationToken);

    public static void SignV2InPlace(Stream apkStream, SigningMaterial material)
        => SignV2InPlaceCoreAsync(apkStream, material, null, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task SignV2InPlaceCoreAsync(Stream apkStream, SigningMaterial material, Action<double>? onProgress, CancellationToken cancellationToken)
    {
        if (!apkStream.CanRead || !apkStream.CanWrite || !apkStream.CanSeek)
            throw new ArgumentException("APK stream must be readable, writable, and seekable.", nameof(apkStream));

        long fileLength = apkStream.Length;
        long eocdOffset = FindEocdOffset(apkStream, fileLength);

        byte[] eocd = new byte[fileLength - eocdOffset];
        apkStream.Seek(eocdOffset, SeekOrigin.Begin);
        ReadExactly(apkStream, eocd);

        uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(12, 4));
        uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(16, 4));

        if (cdOffset + cdSize != eocdOffset)
            throw new InvalidDataException($"Unexpected ZIP layout: cdOffset ({cdOffset}) + cdSize ({cdSize}) != eocdOffset ({eocdOffset}).");

        byte[] topLevelDigest = await ComputeV2ContentDigestAsync(apkStream, cdOffset, eocdOffset, eocd, onProgress, cancellationToken);

        // Build v2 signed_data
        byte[] digestsSeq = LengthPrefixed(LengthPrefixed(Concat(
            UInt32Le(SigAlgRsaPkcs1V15WithSha256),
            LengthPrefixed(topLevelDigest))));
        byte[] certsSeq = LengthPrefixed(LengthPrefixed(material.CertificateDer));
        byte[] additionalAttrs = LengthPrefixed(Array.Empty<byte>());
        byte[] signedData = Concat(digestsSeq, certsSeq, additionalAttrs);

        // Sign signed_data with RSASSA-PKCS1-v1_5 + SHA-256
        byte[] signature = SignRsaSha256(signedData, material.PrivateKey);

        byte[] sigsSeq = LengthPrefixed(LengthPrefixed(Concat(
            UInt32Le(SigAlgRsaPkcs1V15WithSha256),
            LengthPrefixed(signature))));

        byte[] signer = Concat(
            LengthPrefixed(signedData),
            sigsSeq,
            LengthPrefixed(material.PublicKeySpkiDer));

        byte[] signersSeq = LengthPrefixed(LengthPrefixed(signer));

        byte[] v2Pair = Concat(
            UInt64Le((ulong)(4 + signersSeq.Length)),
            UInt32Le(ApkSigSchemeV2BlockId),
            signersSeq);

        ulong sizeOfBlock = (ulong)(v2Pair.Length + 8 + ApkSigBlockMagic.Length);
        byte[] signingBlock = Concat(
            UInt64Le(sizeOfBlock),
            v2Pair,
            UInt64Le(sizeOfBlock),
            ApkSigBlockMagic);

        byte[] centralDir = new byte[cdSize];
        apkStream.Seek(cdOffset, SeekOrigin.Begin);
        ReadExactly(apkStream, centralDir);

        uint newCdOffset = checked(cdOffset + (uint)signingBlock.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16, 4), newCdOffset);

        apkStream.Seek(cdOffset, SeekOrigin.Begin);
        await apkStream.WriteAsync(signingBlock, cancellationToken);
        await apkStream.WriteAsync(centralDir, cancellationToken);
        await apkStream.WriteAsync(eocd, cancellationToken);
        await apkStream.FlushAsync(cancellationToken);
    }

    private static async Task<byte[]> ComputeV2ContentDigestAsync(Stream stream, long cdOffset, long eocdOffset, byte[] eocd, Action<double>? onProgress, CancellationToken cancellationToken)
    {
        int sec1Chunks = CountChunks(cdOffset);
        int sec2Chunks = CountChunks(eocdOffset - cdOffset);
        int sec3Chunks = CountChunks(eocd.Length);
        int totalChunks = sec1Chunks + sec2Chunks + sec3Chunks;

        byte[] concatDigests = new byte[1 + 4 + totalChunks * 32];
        concatDigests[0] = 0x5A;
        BinaryPrimitives.WriteUInt32LittleEndian(concatDigests.AsSpan(1, 4), (uint)totalChunks);

        int chunkIndex = 0;
        byte[] chunkBuf = new byte[ChunkSize];
        byte[] chunkPrefix = new byte[5];
        chunkPrefix[0] = 0xA5;

        async Task HashStreamRegionAsync(long start, long length)
        {
            stream.Seek(start, SeekOrigin.Begin);
            long remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, remaining);
                ReadExactly(stream, chunkBuf.AsSpan(0, toRead));
                BinaryPrimitives.WriteUInt32LittleEndian(chunkPrefix.AsSpan(1, 4), (uint)toRead);

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha.AppendData(chunkPrefix);
                sha.AppendData(chunkBuf, 0, toRead);
                sha.GetHashAndReset(concatDigests.AsSpan(5 + chunkIndex * 32, 32));

                chunkIndex++;
                remaining -= toRead;

                if (OperatingSystem.IsBrowser() && chunkIndex % 8 == 0)
                {
                    onProgress?.Invoke((double)chunkIndex / Math.Max(1, totalChunks));
                    await Task.Delay(1, cancellationToken);
                }
            }
        }

        await HashStreamRegionAsync(0, cdOffset);
        await HashStreamRegionAsync(cdOffset, eocdOffset - cdOffset);

        int eocdPos = 0;
        while (eocdPos < eocd.Length)
        {
            int toRead = Math.Min(ChunkSize, eocd.Length - eocdPos);
            BinaryPrimitives.WriteUInt32LittleEndian(chunkPrefix.AsSpan(1, 4), (uint)toRead);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha.AppendData(chunkPrefix);
            sha.AppendData(eocd, eocdPos, toRead);
            sha.GetHashAndReset(concatDigests.AsSpan(5 + chunkIndex * 32, 32));

            chunkIndex++;
            eocdPos += toRead;
        }

        return SHA256.HashData(concatDigests);
    }

    private static int CountChunks(long length) => (int)((length + ChunkSize - 1) / ChunkSize);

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
                {
                    return fileLength - maxSearch + i;
                }
            }
        }

        throw new InvalidDataException("ZIP End of Central Directory (EOCD) record not found.");
    }

    private static byte[] SignRsaSha256(byte[] data, AsymmetricKeyParameter privateKey)
    {
        var signer = SignerUtilities.GetSigner("SHA256withRSA");
        signer.Init(true, privateKey);
        signer.BlockUpdate(data, 0, data.Length);
        return signer.GenerateSignature();
    }

    private static byte[] SignPkcs7Detached(byte[] content, SigningMaterial material)
    {
        var gen = new CmsSignedDataGenerator();
        gen.AddSigner(material.PrivateKey, material.Certificate, CmsSignedGenerator.DigestSha256);
        gen.AddCertificates(CollectionUtilities.CreateStore(new[] { material.Certificate }));

        var cms = gen.Generate(new CmsProcessableByteArray(content), encapsulate: false);
        return cms.GetEncoded();
    }

    private static void AppendHeader(StringBuilder sb, string key, string value)
    {
        string line = $"{key}: {value}";
        byte[] utf8 = Encoding.UTF8.GetBytes(line);
        if (utf8.Length <= 70)
        {
            sb.Append(line).Append("\r\n");
            return;
        }

        // JAR manifest 72-byte line wrapping
        int charPos = 0;
        bool first = true;
        while (charPos < line.Length)
        {
            int maxBytes = first ? 70 : 69;
            int byteCount = 0;
            int start = charPos;
            while (charPos < line.Length)
            {
                int nextBytes = Encoding.UTF8.GetByteCount(line.AsSpan(charPos, 1));
                if (byteCount + nextBytes > maxBytes)
                    break;
                byteCount += nextBytes;
                charPos++;
            }
            if (!first) sb.Append(' ');
            sb.Append(line.AsSpan(start, charPos - start)).Append("\r\n");
            first = false;
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read == 0)
                throw new EndOfStreamException("Unexpected end of stream while reading APK.");
            total += read;
        }
    }

    private static byte[] UInt32Le(uint value)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }

    private static byte[] UInt64Le(ulong value)
    {
        byte[] b = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, value);
        return b;
    }

    private static byte[] LengthPrefixed(byte[] payload)
        => Concat(UInt32Le((uint)payload.Length), payload);

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (var p in parts) total += p.Length;
        byte[] res = new byte[total];
        int offset = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, res, offset, p.Length);
            offset += p.Length;
        }
        return res;
    }
}
