using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace Hypera.VirtualFs;

/// <summary>
/// Selects the ML-DSA-87 cryptographic implementation backend.
/// </summary>
public enum HepPqcBackend
{
    /// <summary>
    /// Automatically uses native .NET <see cref="MLDsa"/> (Windows 11 CNG / OpenSSL 3.5+) when
    /// <see cref="MLDsa.IsSupported"/> is <see langword="true"/>, and transparently falls back to
    /// pure managed <c>BouncyCastle.Cryptography</c> FIPS 204 otherwise.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Forces native .NET <see cref="MLDsa"/> (<see cref="MLDsaAlgorithm.MLDsa87"/>).
    /// Throws <see cref="PlatformNotSupportedException"/> if <see cref="MLDsa.IsSupported"/> is <see langword="false"/>.
    /// </summary>
    NativeDotNet = 1,

    /// <summary>
    /// Forces pure managed <c>BouncyCastle.Cryptography</c> FIPS 204 ML-DSA-87.
    /// </summary>
    BouncyCastle = 2,
}

/// <summary>
/// FIPS 204 ML-DSA-87 key pair in standardized raw byte representations with derived SHA-512 fingerprint KeyId.
/// </summary>
public sealed record HepPqcKeyPair(
    byte[] PublicKey,
    byte[] PrivateKey,
    byte[]? PrivateSeed,
    string KeyId)
{
    /// <summary>
    /// Exports the public key in X.509 SubjectPublicKeyInfo (DER) format.
    /// </summary>
    public byte[] ExportSubjectPublicKeyInfo() => HepPqcSigner.ExportSubjectPublicKeyInfo(PublicKey);

    /// <summary>
    /// Exports the private key in PKCS#8 PrivateKeyInfo (DER) format.
    /// </summary>
    public byte[] ExportPkcs8PrivateKey() => HepPqcSigner.ExportPkcs8PrivateKey(PrivateSeed ?? PrivateKey);
}

/// <summary>
/// Dual-engine FIPS 204 / CNSA 2.0 pure ML-DSA-87 signer and verifier for <c>.hep</c> v2 archives.
/// Uses native .NET <see cref="MLDsa"/> when supported by the OS and seamlessly falls back to pure managed
/// <c>BouncyCastle.Cryptography</c> with identical FIPS 204 transcript and context string (<c>"hypera-hep-v2"</c>).
/// </summary>
public static class HepPqcSigner
{
    public const int MlDsa87PublicKeyBytes = 2592;
    public const int MlDsa87PrivateKeyBytes = 4896;
    public const int MlDsa87PrivateSeedBytes = 32;
    public const int MlDsa87SignatureBytes = 4627;

    /// <summary>
    /// Domain-separation prefix prepended to the v2 signing transcript.
    /// </summary>
    public static ReadOnlySpan<byte> TranscriptDomainPrefix => "hypera-hep-v2-sig"u8;

    /// <summary>
    /// FIPS 204 pure ML-DSA-87 context string used by both native CNG/OpenSSL and BouncyCastle providers.
    /// </summary>
    public static ReadOnlySpan<byte> DefaultSignatureContext => "hypera-hep-v2"u8;

    /// <summary>
    /// Returns <see langword="true"/> when native .NET <see cref="MLDsa"/> is available on the current platform.
    /// </summary>
    public static bool IsNativeSupported => MLDsa.IsSupported;

    /// <summary>
    /// Builds the domain-separated, O(1)-memory signing transcript:
    /// <c>"hypera-hep-v2-sig" || Header(80B) || HashAlgorithm(1B) || DigestBytes</c>.
    /// </summary>
    public static byte[] BuildSigningTranscript(
        HepHeaderV2 header,
        HepHashAlgorithm hashAlgorithm,
        ReadOnlySpan<byte> digest)
    {
        Span<byte> headerBytes = stackalloc byte[HepHeaderV2.SizeInBytes];
        header.WriteTo(headerBytes);
        return BuildSigningTranscript(headerBytes, hashAlgorithm, digest);
    }

    /// <summary>
    /// Builds the domain-separated signing transcript from raw 80-byte header bytes, hash algorithm ID, and digest bytes.
    /// </summary>
    public static byte[] BuildSigningTranscript(
        ReadOnlySpan<byte> rawHeader80,
        HepHashAlgorithm hashAlgorithm,
        ReadOnlySpan<byte> digest)
    {
        if (rawHeader80.Length != HepHeaderV2.SizeInBytes)
        {
            throw new ArgumentException($"Header must be exactly {HepHeaderV2.SizeInBytes} bytes.", nameof(rawHeader80));
        }

        int expectedDigestLen = HepTrailerV2.GetExpectedDigestLength(hashAlgorithm);
        if (digest.Length != expectedDigestLen)
        {
            throw new ArgumentException(
                $"Digest length {digest.Length} does not match expected {expectedDigestLen} bytes for {hashAlgorithm}.",
                nameof(digest));
        }

        ReadOnlySpan<byte> prefix = TranscriptDomainPrefix;
        byte[] transcript = new byte[prefix.Length + HepHeaderV2.SizeInBytes + 1 + digest.Length];
        int pos = 0;
        prefix.CopyTo(transcript.AsSpan(pos, prefix.Length));
        pos += prefix.Length;
        rawHeader80.CopyTo(transcript.AsSpan(pos, HepHeaderV2.SizeInBytes));
        pos += HepHeaderV2.SizeInBytes;
        transcript[pos++] = (byte)hashAlgorithm;
        digest.CopyTo(transcript.AsSpan(pos, digest.Length));
        return transcript;
    }

    /// <summary>
    /// Computes the canonical lowercase hex SHA-512 fingerprint of a raw (or SPKI-encoded) ML-DSA-87 public key.
    /// </summary>
    public static string ComputeKeyId(ReadOnlySpan<byte> publicKeyOrSpki)
    {
        byte[] rawPublicKey = NormalizePublicKeyToRaw(publicKeyOrSpki);
        byte[] hash = SHA512.HashData(rawPublicKey);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Generates a fresh FIPS 204 ML-DSA-87 key pair using the requested backend.
    /// </summary>
    public static HepPqcKeyPair GenerateKeyPair(HepPqcBackend backend = HepPqcBackend.Auto)
    {
        HepPqcBackend effective = ResolveBackend(backend);
        if (effective == HepPqcBackend.NativeDotNet)
        {
            using MLDsa mldsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
            byte[] pub = mldsa.ExportMLDsaPublicKey();
            byte[] priv = mldsa.ExportMLDsaPrivateKey();
            byte[]? seed = TryExportNativeSeed(mldsa);
            string keyId = Convert.ToHexStringLower(SHA512.HashData(pub));
            return new HepPqcKeyPair(pub, priv, seed, keyId);
        }

        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_87));
        AsymmetricCipherKeyPair kp = generator.GenerateKeyPair();
        var bcPub = (MLDsaPublicKeyParameters)kp.Public;
        var bcPriv = (MLDsaPrivateKeyParameters)kp.Private;

        byte[] bcPubBytes = bcPub.GetEncoded();
        byte[] bcPrivBytes = bcPriv.GetEncoded();
        byte[]? bcSeedBytes = bcPriv.GetSeed();
        string bcKeyId = Convert.ToHexStringLower(SHA512.HashData(bcPubBytes));
        return new HepPqcKeyPair(bcPubBytes, bcPrivBytes, bcSeedBytes, bcKeyId);
    }

    /// <summary>
    /// Derives the raw 2,592-byte ML-DSA-87 public key from a raw private key (4,896 bytes), raw 32-byte seed,
    /// or PKCS#8 DER private key.
    /// </summary>
    public static byte[] DerivePublicKey(ReadOnlySpan<byte> privateKeyOrSeedOrPkcs8, HepPqcBackend backend = HepPqcBackend.Auto)
    {
        HepPqcBackend effective = ResolveBackend(backend);
        if (effective == HepPqcBackend.NativeDotNet)
        {
            using MLDsa mldsa = ImportNativePrivateKey(privateKeyOrSeedOrPkcs8);
            return mldsa.ExportMLDsaPublicKey();
        }

        MLDsaPrivateKeyParameters bcPriv = ImportBouncyCastlePrivateKey(privateKeyOrSeedOrPkcs8);
        return bcPriv.GetPublicKeyEncoded();
    }

    /// <summary>
    /// Exports a raw 2,592-byte ML-DSA-87 public key as X.509 SubjectPublicKeyInfo (DER).
    /// </summary>
    public static byte[] ExportSubjectPublicKeyInfo(ReadOnlySpan<byte> rawPublicKey)
    {
        byte[] raw = NormalizePublicKeyToRaw(rawPublicKey);
        if (MLDsa.IsSupported)
        {
            using MLDsa mldsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa87, raw);
#pragma warning disable SYSLIB5006
            return mldsa.ExportSubjectPublicKeyInfo();
#pragma warning restore SYSLIB5006
        }

        var bcPub = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_87, raw);
        return SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(bcPub).GetEncoded();
    }

    /// <summary>
    /// Exports a raw ML-DSA-87 private key (4,896 bytes) or seed (32 bytes) as PKCS#8 PrivateKeyInfo (DER).
    /// </summary>
    public static byte[] ExportPkcs8PrivateKey(ReadOnlySpan<byte> privateKeyOrSeed)
    {
        if (MLDsa.IsSupported)
        {
            using MLDsa mldsa = ImportNativePrivateKey(privateKeyOrSeed);
#pragma warning disable SYSLIB5006
            return mldsa.ExportPkcs8PrivateKey();
#pragma warning restore SYSLIB5006
        }

        MLDsaPrivateKeyParameters bcPriv = ImportBouncyCastlePrivateKey(privateKeyOrSeed);
        return PrivateKeyInfoFactory.CreatePrivateKeyInfo(bcPriv).GetEncoded();
    }

    /// <summary>
    /// Signs <paramref name="message"/> using FIPS 204 pure ML-DSA-87 with the default <c>"hypera-hep-v2"</c> context string.
    /// </summary>
    public static byte[] Sign(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> privateKeyOrSeedOrPkcs8,
        HepPqcBackend backend = HepPqcBackend.Auto) =>
        Sign(message, privateKeyOrSeedOrPkcs8, DefaultSignatureContext, backend);

    /// <summary>
    /// Signs <paramref name="message"/> using FIPS 204 pure ML-DSA-87 with an explicit context string (0..255 bytes).
    /// </summary>
    public static byte[] Sign(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> privateKeyOrSeedOrPkcs8,
        ReadOnlySpan<byte> context,
        HepPqcBackend backend = HepPqcBackend.Auto)
    {
        if (context.Length > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(context), "FIPS 204 ML-DSA context length must not exceed 255 bytes.");
        }

        HepPqcBackend effective = ResolveBackend(backend);
        if (effective == HepPqcBackend.NativeDotNet)
        {
            using MLDsa mldsa = ImportNativePrivateKey(privateKeyOrSeedOrPkcs8);
            byte[] signature = new byte[MLDsaAlgorithm.MLDsa87.SignatureSizeInBytes];
            mldsa.SignData(message, signature, context);
            return signature;
        }

        MLDsaPrivateKeyParameters bcPriv = ImportBouncyCastlePrivateKey(privateKeyOrSeedOrPkcs8);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
        ICipherParameters cipherParams = context.IsEmpty
            ? bcPriv
            : new ParametersWithContext(bcPriv, context);
        signer.Init(forSigning: true, cipherParams);
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }

    /// <summary>
    /// Verifies a FIPS 204 pure ML-DSA-87 signature with the default <c>"hypera-hep-v2"</c> context string.
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKeyOrSpki,
        HepPqcBackend backend = HepPqcBackend.Auto) =>
        Verify(message, signature, publicKeyOrSpki, DefaultSignatureContext, backend);

    /// <summary>
    /// Verifies a FIPS 204 pure ML-DSA-87 signature with an explicit context string (0..255 bytes).
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKeyOrSpki,
        ReadOnlySpan<byte> context,
        HepPqcBackend backend = HepPqcBackend.Auto)
    {
        if (context.Length > 255)
        {
            return false;
        }

        if (signature.Length != MlDsa87SignatureBytes || publicKeyOrSpki.IsEmpty)
        {
            return false;
        }

        HepPqcBackend effective = ResolveBackend(backend);
        if (effective == HepPqcBackend.NativeDotNet)
        {
            try
            {
                using MLDsa mldsa = ImportNativePublicKey(publicKeyOrSpki);
                return mldsa.VerifyData(message, signature, context);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        try
        {
            MLDsaPublicKeyParameters bcPub = ImportBouncyCastlePublicKey(publicKeyOrSpki);
            var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
            ICipherParameters cipherParams = context.IsEmpty
                ? bcPub
                : new ParametersWithContext(bcPub, context);
            verifier.Init(forSigning: false, cipherParams);
            verifier.BlockUpdate(message);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or CryptoException)
        {
            return false;
        }
    }

    /// <summary>
    /// Normalizes a raw 2,592-byte ML-DSA-87 public key or X.509 SubjectPublicKeyInfo DER blob to raw 2,592 bytes.
    /// </summary>
    public static byte[] NormalizePublicKeyToRaw(ReadOnlySpan<byte> publicKeyOrSpki)
    {
        if (publicKeyOrSpki.Length == MlDsa87PublicKeyBytes)
        {
            return publicKeyOrSpki.ToArray();
        }

        if (MLDsa.IsSupported)
        {
#pragma warning disable SYSLIB5006
            using MLDsa mldsa = MLDsa.ImportSubjectPublicKeyInfo(publicKeyOrSpki);
#pragma warning restore SYSLIB5006
            if (mldsa.Algorithm != MLDsaAlgorithm.MLDsa87)
            {
                throw new InvalidDataException($"Expected ML-DSA-87 public key, got '{mldsa.Algorithm.Name}'.");
            }

            return mldsa.ExportMLDsaPublicKey();
        }

        AsymmetricKeyParameter key = PublicKeyFactory.CreateKey(publicKeyOrSpki.ToArray());
        if (key is not MLDsaPublicKeyParameters bcPub || !Equals(bcPub.Parameters, MLDsaParameters.ml_dsa_87))
        {
            throw new InvalidDataException("SubjectPublicKeyInfo does not contain an ML-DSA-87 public key.");
        }

        return bcPub.GetEncoded();
    }

    internal static HepPqcBackend ResolveBackend(HepPqcBackend requested) => requested switch
    {
        HepPqcBackend.Auto => MLDsa.IsSupported ? HepPqcBackend.NativeDotNet : HepPqcBackend.BouncyCastle,
        HepPqcBackend.NativeDotNet => MLDsa.IsSupported
            ? HepPqcBackend.NativeDotNet
            : throw new PlatformNotSupportedException("Native System.Security.Cryptography.MLDsa is not supported on this OS."),
        HepPqcBackend.BouncyCastle => HepPqcBackend.BouncyCastle,
        _ => throw new ArgumentOutOfRangeException(nameof(requested), requested, "Unknown PQC backend."),
    };

    private static MLDsa ImportNativePrivateKey(ReadOnlySpan<byte> keyBytes)
    {
        if (keyBytes.Length == MlDsa87PrivateSeedBytes)
        {
            return MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa87, keyBytes);
        }

        if (keyBytes.Length == MlDsa87PrivateKeyBytes)
        {
            return MLDsa.ImportMLDsaPrivateKey(MLDsaAlgorithm.MLDsa87, keyBytes);
        }

#pragma warning disable SYSLIB5006
        MLDsa imported = MLDsa.ImportPkcs8PrivateKey(keyBytes);
#pragma warning restore SYSLIB5006
        if (imported.Algorithm != MLDsaAlgorithm.MLDsa87)
        {
            imported.Dispose();
            throw new InvalidDataException($"Expected ML-DSA-87 private key, got '{imported.Algorithm.Name}'.");
        }

        return imported;
    }

    private static MLDsa ImportNativePublicKey(ReadOnlySpan<byte> keyBytes)
    {
        if (keyBytes.Length == MlDsa87PublicKeyBytes)
        {
            return MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa87, keyBytes);
        }

#pragma warning disable SYSLIB5006
        MLDsa imported = MLDsa.ImportSubjectPublicKeyInfo(keyBytes);
#pragma warning restore SYSLIB5006
        if (imported.Algorithm != MLDsaAlgorithm.MLDsa87)
        {
            imported.Dispose();
            throw new InvalidDataException($"Expected ML-DSA-87 public key, got '{imported.Algorithm.Name}'.");
        }

        return imported;
    }

    private static MLDsaPrivateKeyParameters ImportBouncyCastlePrivateKey(ReadOnlySpan<byte> keyBytes)
    {
        if (keyBytes.Length == MlDsa87PrivateSeedBytes)
        {
            return MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_87, keyBytes.ToArray());
        }

        if (keyBytes.Length == MlDsa87PrivateKeyBytes)
        {
            return MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_87, keyBytes.ToArray());
        }

        AsymmetricKeyParameter key = PrivateKeyFactory.CreateKey(keyBytes.ToArray());
        if (key is not MLDsaPrivateKeyParameters bcPriv || !Equals(bcPriv.Parameters, MLDsaParameters.ml_dsa_87))
        {
            throw new InvalidDataException("PKCS#8 private key does not contain an ML-DSA-87 key.");
        }

        return bcPriv;
    }

    private static MLDsaPublicKeyParameters ImportBouncyCastlePublicKey(ReadOnlySpan<byte> keyBytes)
    {
        if (keyBytes.Length == MlDsa87PublicKeyBytes)
        {
            return MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_87, keyBytes.ToArray());
        }

        AsymmetricKeyParameter key = PublicKeyFactory.CreateKey(keyBytes.ToArray());
        if (key is not MLDsaPublicKeyParameters bcPub || !Equals(bcPub.Parameters, MLDsaParameters.ml_dsa_87))
        {
            throw new InvalidDataException("SubjectPublicKeyInfo does not contain an ML-DSA-87 public key.");
        }

        return bcPub;
    }

    private static byte[]? TryExportNativeSeed(MLDsa mldsa)
    {
        try
        {
            return mldsa.ExportMLDsaPrivateSeed();
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
