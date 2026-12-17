using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace MCEPatcher.Core;

/// <summary>
/// Pure-C# APK Signature Scheme v2 signer.
/// </summary>
public static class PureApkSigner
{
    private const string KeystoreResourceName = "MCEPatcher.Core.mcep_debug.p12";
    private const string DefaultAlias = "mcep";
    private const string DefaultPassword = "mcepcatcher";

    private const uint ApkSigSchemeV2BlockId = 0x7109871au;
    private const uint SigAlgRsaPkcs1V15WithSha256 = 0x0103u;
    private const int ChunkSize = 1024 * 1024; // 1 MiB
    private static readonly byte[] ApkSigBlockMagic = "APK Sig Block 42"u8.ToArray();

    public sealed record SigningMaterial(
        AsymmetricKeyParameter PrivateKey,
        X509Certificate Certificate,
        byte[] CertificateDer,
        byte[] PublicKeySpkiDer
    );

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
            alias = store.Aliases.FirstOrDefault(store.IsKeyEntry)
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
    /// Inserts an APK Signature Scheme v2 Signing Block into an existing APK ZIP file in-place.
    /// </summary>
    public static async Task SignV2InPlaceAsync(Stream apkStream, SigningMaterial material, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        if (!apkStream.CanRead || !apkStream.CanWrite || !apkStream.CanSeek)
        {
            throw new ArgumentException("APK stream must be readable, writable, and seekable.", nameof(apkStream));
        }

        var fileLength = apkStream.Length;
        var eocdOffset = RawZipRebuilder.FindEocdOffset(apkStream, fileLength);

        var eocd = new byte[fileLength - eocdOffset];
        apkStream.Seek(eocdOffset, SeekOrigin.Begin);
        apkStream.ReadExactly(eocd);

        var cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(12, 4));
        var cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(16, 4));

        if (cdOffset + cdSize != eocdOffset)
        {
            throw new InvalidDataException($"Unexpected ZIP layout: cdOffset ({cdOffset}) + cdSize ({cdSize}) != eocdOffset ({eocdOffset}).");
        }

        var topLevelDigest = await ComputeV2ContentDigestAsync(apkStream, cdOffset, eocdOffset, eocd, onProgress, cancellationToken);

        // Build v2 signed_data
        var digestsSeq = LengthPrefixed(LengthPrefixed(Concat(UInt32Le(SigAlgRsaPkcs1V15WithSha256), LengthPrefixed(topLevelDigest))));
        var certsSeq = LengthPrefixed(LengthPrefixed(material.CertificateDer));
        var additionalAttrs = LengthPrefixed(Array.Empty<byte>());
        var signedData = Concat(digestsSeq, certsSeq, additionalAttrs);

        // Sign signed_data with RSASSA-PKCS1-v1_5 + SHA-256
        var signature = SignRsaSha256(signedData, material.PrivateKey);

        var sigsSeq = LengthPrefixed(LengthPrefixed(Concat(UInt32Le(SigAlgRsaPkcs1V15WithSha256), LengthPrefixed(signature))));

        var signer = Concat(LengthPrefixed(signedData), sigsSeq, LengthPrefixed(material.PublicKeySpkiDer));

        var signersSeq = LengthPrefixed(LengthPrefixed(signer));

        var v2Pair = Concat(UInt64Le((ulong)(4 + signersSeq.Length)), UInt32Le(ApkSigSchemeV2BlockId), signersSeq);

        var sizeOfBlock = (ulong)(v2Pair.Length + 8 + ApkSigBlockMagic.Length);
        var signingBlock = Concat(UInt64Le(sizeOfBlock), v2Pair, UInt64Le(sizeOfBlock), ApkSigBlockMagic);

        var centralDir = new byte[cdSize];
        apkStream.Seek(cdOffset, SeekOrigin.Begin);
        apkStream.ReadExactly(centralDir);

        var newCdOffset = checked(cdOffset + (uint)signingBlock.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16, 4), newCdOffset);

        apkStream.Seek(cdOffset, SeekOrigin.Begin);
        await apkStream.WriteAsync(signingBlock, cancellationToken);
        await apkStream.WriteAsync(centralDir, cancellationToken);
        await apkStream.WriteAsync(eocd, cancellationToken);
        await apkStream.FlushAsync(cancellationToken);
    }

    private static async Task<byte[]> ComputeV2ContentDigestAsync(Stream stream, long cdOffset, long eocdOffset, byte[] eocd, Action<double>? onProgress, CancellationToken cancellationToken)
    {
        var sec1Chunks = CountChunks(cdOffset);
        var sec2Chunks = CountChunks(eocdOffset - cdOffset);
        var sec3Chunks = CountChunks(eocd.Length);
        var totalChunks = sec1Chunks + sec2Chunks + sec3Chunks;

        var concatDigests = new byte[1 + 4 + totalChunks * 32];
        concatDigests[0] = 0x5A;
        BinaryPrimitives.WriteUInt32LittleEndian(concatDigests.AsSpan(1, 4), (uint)totalChunks);

        var chunkIndex = 0;
        var chunkBuf = new byte[ChunkSize];
        var chunkPrefix = new byte[5];
        chunkPrefix[0] = 0xA5;

        async Task HashStreamRegionAsync(long start, long length)
        {
            stream.Seek(start, SeekOrigin.Begin);
            var remaining = length;

            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = (int)long.Min(ChunkSize, remaining);
                stream.ReadExactly(chunkBuf.AsSpan(0, toRead));
                BinaryPrimitives.WriteUInt32LittleEndian(chunkPrefix.AsSpan(1, 4), (uint)toRead);

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha.AppendData(chunkPrefix);
                sha.AppendData(chunkBuf, 0, toRead);
                sha.GetHashAndReset(concatDigests.AsSpan(5 + chunkIndex * 32, 32));

                chunkIndex++;
                remaining -= toRead;

                if (OperatingSystem.IsBrowser() && chunkIndex % 8 == 0)
                {
                    onProgress?.Invoke((double)chunkIndex / int.Max(1, totalChunks));
                    await Task.Delay(1, cancellationToken);
                }
            }
        }

        await HashStreamRegionAsync(0, cdOffset);
        await HashStreamRegionAsync(cdOffset, eocdOffset - cdOffset);

        var eocdPos = 0;
        while (eocdPos < eocd.Length)
        {
            var toRead = int.Min(ChunkSize, eocd.Length - eocdPos);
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

    private static int CountChunks(long length)
        => (int)((length + ChunkSize - 1) / ChunkSize);

    private static byte[] SignRsaSha256(byte[] data, AsymmetricKeyParameter privateKey)
    {
        var signer = SignerUtilities.GetSigner("SHA256withRSA");
        signer.Init(true, privateKey);
        signer.BlockUpdate(data, 0, data.Length);
        return signer.GenerateSignature();
    }

    private static byte[] UInt32Le(uint value)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        return buffer;
    }

    private static byte[] UInt64Le(ulong value)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        return buffer;
    }

    private static byte[] LengthPrefixed(byte[] payload)
        => Concat(UInt32Le((uint)payload.Length), payload);

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts)
        {
            total += part.Length;
        }

        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }
}
