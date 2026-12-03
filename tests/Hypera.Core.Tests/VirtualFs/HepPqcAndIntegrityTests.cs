using System.Text;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.VirtualFs;

public sealed class HepPqcAndIntegrityTests
{
    [Fact]
    public void HepV2_Sha512TamperDetection_CatchesSingleBitFlipInEverySection()
    {
        // Build a v2 archive containing Header + Payloads + Dictionary + Manifest + Compressed Index + Trailer.
        var entries = new List<(string Path, byte[] Data)>();
        for (int i = 0; i < 80; i++)
        {
            string body = string.Concat(Enumerable.Repeat($"基礎,体力,{1000 + i}\n素質,好奇心,1\nCSTR,説明,テスト用データ_{i:D3}\n", 20));
            entries.Add(($"csv/Chara{i:D3}.csv", Encoding.UTF8.GetBytes(body)));
        }

        using var ms = new MemoryStream();
        HepHeaderV2 header = HepPackageWriter.PackEntriesV2(entries, ms, HepWriteOptions.Default);
        Assert.True(header.Flags.HasFlag(HepV2Flags.HasZstdDictionary));
        Assert.True(header.Flags.HasFlag(HepV2Flags.HasManifest));
        byte[] validBytes = ms.ToArray();

        // Baseline valid
        using (var baseline = new MemoryStream(validBytes, writable: false))
        {
            HepArchiveValidationResult ok = HepArchiveValidator.ValidateStream(baseline);
            Assert.True(ok.IsValid, ok.ErrorMessage);
            Assert.True(ok.IntegrityDigestVerified);
        }

        // Locate offsets for each distinct region
        int headerFlipPos = 64; // Inside TotalUncompressedBytes or Reserved/Header region -> let's flip Flag bit 31 (unused bit) so structural parse succeeds and SHA-512 catches it!
        headerFlipPos = 11; // MSB of Flags uint32
        int payloadFlipPos = HepHeaderV2.SizeInBytes + 5;
        int dictFlipPos = checked((int)header.DictOffset) + 10;
        int manifestFlipPos = checked((int)header.ManifestOffset) + 10;
        int indexFlipPos = checked((int)header.IndexOffset) + 5;
        int trailerDigestFlipPos = checked((int)header.TrailerOffset) + HepTrailerV2.FixedPrefixBytes + 10;

        int[] flipPositions = [headerFlipPos, payloadFlipPos, dictFlipPos, manifestFlipPos, indexFlipPos, trailerDigestFlipPos];
        foreach (int pos in flipPositions)
        {
            byte[] tampered = (byte[])validBytes.Clone();
            tampered[pos] ^= 0x01;

            using var tamperedStream = new MemoryStream(tampered, writable: false);
            HepArchiveValidationResult res = HepArchiveValidator.ValidateStream(tamperedStream);
            Assert.False(res.IsValid, $"Expected tamper detection at byte offset {pos}.");

            tamperedStream.Position = 0;
            Assert.Throws<InvalidDataException>(() =>
                new HepArchiveVfs(tamperedStream, "tampered.hep", leaveOpen: true, options: new HepReadOptions { VerifyIntegrityOnOpen = true }));
        }

        // Trailing garbage byte appended past trailer EOF must be rejected
        byte[] withTrailing = [.. validBytes, 0x00];
        using (var trailingStream = new MemoryStream(withTrailing, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(trailingStream, "trailing.hep"));
        }
    }

    [Fact]
    public void HepV2_Sha384HashAlgorithm_RoundTripsAndDetectsTampering()
    {
        using var ms = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [("erb/main.erb", Encoding.UTF8.GetBytes("PRINTL SHA384\n"))],
            ms,
            new HepWriteOptions { HashAlgorithm = HepHashAlgorithm.Sha384 });

        ms.Position = 0;
        using (var vfs = new HepArchiveVfs(ms, "sha384.hep", leaveOpen: true, options: new HepReadOptions { VerifyIntegrityOnOpen = true }))
        {
            Assert.Equal(HepHashAlgorithm.Sha384, vfs.Trailer!.HashAlgorithm);
            Assert.Equal(48, vfs.Trailer.Digest.Length);
            Assert.True(vfs.VerifyIntegrityDigest());
        }

        byte[] tampered = ms.ToArray();
        tampered[HepHeaderV2.SizeInBytes] ^= 0x80;
        using var tamperedMs = new MemoryStream(tampered, writable: false);
        Assert.False(HepArchiveValidator.ValidateStream(tamperedMs).IsValid);
    }

    [Fact]
    public void MlDsa87_BouncyCastleBackend_KeyGenSignVerifyAndFormatRoundTrip()
    {
        HepPqcKeyPair kp = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
        Assert.Equal(HepPqcSigner.MlDsa87PublicKeyBytes, kp.PublicKey.Length);
        Assert.Equal(HepPqcSigner.MlDsa87PrivateKeyBytes, kp.PrivateKey.Length);
        Assert.NotNull(kp.PrivateSeed);
        Assert.Equal(HepPqcSigner.MlDsa87PrivateSeedBytes, kp.PrivateSeed.Length);
        Assert.Equal(128, kp.KeyId.Length); // 64-byte SHA-512 lowercase hex
        Assert.Equal(kp.KeyId, HepPqcSigner.ComputeKeyId(kp.PublicKey));

        byte[] message = Encoding.UTF8.GetBytes("hypera-hep-v2-sig:unit-test-transcript");
        byte[] sigFromPriv = HepPqcSigner.Sign(message, kp.PrivateKey, HepPqcBackend.BouncyCastle);
        byte[] sigFromSeed = HepPqcSigner.Sign(message, kp.PrivateSeed, HepPqcBackend.BouncyCastle);
        Assert.Equal(HepPqcSigner.MlDsa87SignatureBytes, sigFromPriv.Length);
        Assert.Equal(HepPqcSigner.MlDsa87SignatureBytes, sigFromSeed.Length);

        Assert.True(HepPqcSigner.Verify(message, sigFromPriv, kp.PublicKey, HepPqcBackend.BouncyCastle));
        Assert.True(HepPqcSigner.Verify(message, sigFromSeed, kp.PublicKey, HepPqcBackend.BouncyCastle));

        // Wrong context string must fail FIPS 204 verification
        Assert.False(HepPqcSigner.Verify(message, sigFromPriv, kp.PublicKey, "wrong-context"u8, HepPqcBackend.BouncyCastle));

        // Tampered message or wrong key must fail
        byte[] alteredMsg = (byte[])message.Clone();
        alteredMsg[0] ^= 0xFF;
        Assert.False(HepPqcSigner.Verify(alteredMsg, sigFromPriv, kp.PublicKey, HepPqcBackend.BouncyCastle));

        HepPqcKeyPair otherKp = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
        Assert.False(HepPqcSigner.Verify(message, sigFromPriv, otherKp.PublicKey, HepPqcBackend.BouncyCastle));

        // SPKI / PKCS#8 DER roundtrip
        byte[] spki = kp.ExportSubjectPublicKeyInfo();
        byte[] pkcs8 = kp.ExportPkcs8PrivateKey();
        Assert.Equal(kp.PublicKey, HepPqcSigner.NormalizePublicKeyToRaw(spki));
        byte[] sigFromPkcs8 = HepPqcSigner.Sign(message, pkcs8, HepPqcBackend.BouncyCastle);
        Assert.True(HepPqcSigner.Verify(message, sigFromPkcs8, spki, HepPqcBackend.BouncyCastle));
    }

    [Fact]
    public void MlDsa87_BidirectionalInterop_NativeDotNetAndBouncyCastle_DirectAndArchiveLevel()
    {
        if (!HepPqcSigner.IsNativeSupported)
        {
            // Non-Windows / older OpenSSL CI runners without native CNG/OpenSSL 3.5+ gracefully exercise BouncyCastle fallback.
            Assert.Equal(HepPqcBackend.BouncyCastle, HepPqcSigner.ResolveBackend(HepPqcBackend.Auto));
            return;
        }

        byte[] transcript = Encoding.UTF8.GetBytes("hypera-hep-v2-sig:cross-engine-fips204-interop-payload");

        // 1. Key generated by Native .NET CNG -> Sign with Native, Verify with BouncyCastle AND vice versa!
        HepPqcKeyPair cngKey = HepPqcSigner.GenerateKeyPair(HepPqcBackend.NativeDotNet);
        byte[] cngSig = HepPqcSigner.Sign(transcript, cngKey.PrivateKey, HepPqcBackend.NativeDotNet);
        Assert.True(
            HepPqcSigner.Verify(transcript, cngSig, cngKey.PublicKey, HepPqcBackend.BouncyCastle),
            "CNG-signed ML-DSA-87 signature MUST verify under BouncyCastle with 'hypera-hep-v2' context.");

        byte[] bcSigFromCngKey = HepPqcSigner.Sign(transcript, cngKey.PrivateKey, HepPqcBackend.BouncyCastle);
        Assert.True(
            HepPqcSigner.Verify(transcript, bcSigFromCngKey, cngKey.PublicKey, HepPqcBackend.NativeDotNet),
            "BouncyCastle-signed ML-DSA-87 signature (using CNG key) MUST verify under Native .NET CNG.");

        // 2. Key generated by BouncyCastle -> Sign with BouncyCastle, Verify with Native CNG AND vice versa!
        HepPqcKeyPair bcKey = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
        byte[] bcSig = HepPqcSigner.Sign(transcript, bcKey.PrivateKey, HepPqcBackend.BouncyCastle);
        Assert.True(
            HepPqcSigner.Verify(transcript, bcSig, bcKey.PublicKey, HepPqcBackend.NativeDotNet),
            "BouncyCastle-signed ML-DSA-87 signature MUST verify under Native .NET CNG with 'hypera-hep-v2' context.");

        byte[] cngSigFromBcKey = HepPqcSigner.Sign(transcript, bcKey.PrivateKey, HepPqcBackend.NativeDotNet);
        Assert.True(
            HepPqcSigner.Verify(transcript, cngSigFromBcKey, bcKey.PublicKey, HepPqcBackend.BouncyCastle),
            "CNG-signed ML-DSA-87 signature (using BC key) MUST verify under BouncyCastle.");

        // 3. Full .hep v2 archive bidirectional interop:
        //    (a) Pack & sign archive with Native CNG -> Validate with BouncyCastle!
        using var cngArchiveStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("タイトル,CNG Signed\nコード,101\n")),
                ("ERB/Main.erb", Encoding.UTF8.GetBytes("@SYSTEM_TITLE\nPRINTL PQC\nQUIT\n")),
            ],
            cngArchiveStream,
            new HepWriteOptions
            {
                SigningPrivateKey = cngKey.PrivateKey,
                PqcBackend = HepPqcBackend.NativeDotNet,
            });

        cngArchiveStream.Position = 0;
        HepArchiveValidationResult bcVerifiedCngArchive = HepArchiveValidator.ValidateStream(
            cngArchiveStream,
            new HepReadOptions
            {
                RequireSignature = true,
                TrustedPublicKey = cngKey.PublicKey,
                PqcBackend = HepPqcBackend.BouncyCastle,
            });
        Assert.True(bcVerifiedCngArchive.IsValid, bcVerifiedCngArchive.ErrorMessage);
        Assert.True(bcVerifiedCngArchive.IntegrityDigestVerified);
        Assert.True(bcVerifiedCngArchive.SignatureVerified);

        //    (b) Pack & sign archive with BouncyCastle -> Validate with Native CNG!
        using var bcArchiveStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("タイトル,BC Signed\nコード,202\n")),
                ("ERB/Main.erb", Encoding.UTF8.GetBytes("@SYSTEM_TITLE\nPRINTL PQC2\nQUIT\n")),
            ],
            bcArchiveStream,
            new HepWriteOptions
            {
                SigningPrivateKey = bcKey.PrivateSeed!,
                PqcBackend = HepPqcBackend.BouncyCastle,
            });

        bcArchiveStream.Position = 0;
        HepArchiveValidationResult cngVerifiedBcArchive = HepArchiveValidator.ValidateStream(
            bcArchiveStream,
            new HepReadOptions
            {
                RequireSignature = true,
                TrustedPublicKey = bcKey.PublicKey,
                PqcBackend = HepPqcBackend.NativeDotNet,
            });
        Assert.True(cngVerifiedBcArchive.IsValid, cngVerifiedBcArchive.ErrorMessage);
        Assert.True(cngVerifiedBcArchive.IntegrityDigestVerified);
        Assert.True(cngVerifiedBcArchive.SignatureVerified);

        // 4. SPKI / PKCS#8 cross-engine key interop
        byte[] cngSpki = cngKey.ExportSubjectPublicKeyInfo();
        byte[] cngPkcs8 = cngKey.ExportPkcs8PrivateKey();
        byte[] bcSigViaCngPkcs8 = HepPqcSigner.Sign(transcript, cngPkcs8, HepPqcBackend.BouncyCastle);
        Assert.True(HepPqcSigner.Verify(transcript, bcSigViaCngPkcs8, cngSpki, HepPqcBackend.NativeDotNet));
    }

    [Fact]
    public void HepV2_SignedArchive_RejectsTamperedPayloadWrongKeyAndUnsignedWhenRequired()
    {
        HepPqcKeyPair keyA = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
        HepPqcKeyPair keyB = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);

        using var signedStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [("ERB/Main.erb", Encoding.UTF8.GetBytes("PRINTL Signed\n"))],
            signedStream,
            new HepWriteOptions
            {
                SigningPrivateKey = keyA.PrivateKey,
                SigningPublicKey = keyA.PublicKey,
                PqcBackend = HepPqcBackend.BouncyCastle,
            });

        byte[] signedBytes = signedStream.ToArray();

        // Valid open with RequireSignature + TrustedPublicKey
        using (var ms = new MemoryStream(signedBytes, writable: false))
        using (var vfs = new HepArchiveVfs(
            ms,
            "signed.hep",
            options: new HepReadOptions
            {
                VerifyIntegrityOnOpen = true,
                RequireSignature = true,
                TrustedPublicKey = keyA.PublicKey,
                PqcBackend = HepPqcBackend.BouncyCastle,
            }))
        {
            Assert.True(vfs.HasSignature);
            Assert.Equal(keyA.KeyId, vfs.Trailer!.KeyId);
            Assert.True(vfs.VerifySignature(keyA.PublicKey, HepPqcBackend.BouncyCastle));
            Assert.False(vfs.VerifySignature(keyB.PublicKey, HepPqcBackend.BouncyCastle));
        }

        // Wrong trusted public key must fail on open and validator
        using (var ms = new MemoryStream(signedBytes, writable: false))
        {
            Assert.Throws<InvalidDataException>(() =>
                new HepArchiveVfs(
                    ms,
                    "wrongkey.hep",
                    options: new HepReadOptions
                    {
                        RequireSignature = true,
                        TrustedPublicKey = keyB.PublicKey,
                        PqcBackend = HepPqcBackend.BouncyCastle,
                    }));
        }

        // Flip 1 byte in payload -> VerifySignature MUST return false because digest changed!
        byte[] tamperedPayload = (byte[])signedBytes.Clone();
        tamperedPayload[HepHeaderV2.SizeInBytes + 1] ^= 0x01;
        using (var ms = new MemoryStream(tamperedPayload, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "tampered.hep"))
        {
            Assert.False(vfs.VerifySignature(keyA.PublicKey, HepPqcBackend.BouncyCastle));
        }

        // Unsigned archive rejected when RequireSignature = true
        using var unsignedStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2([("a.txt", Encoding.UTF8.GetBytes("hello"))], unsignedStream);
        unsignedStream.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            new HepArchiveVfs(
                unsignedStream,
                "unsigned.hep",
                leaveOpen: true,
                options: new HepReadOptions
                {
                    RequireSignature = true,
                    TrustedPublicKey = keyA.PublicKey,
                }));
    }
}
