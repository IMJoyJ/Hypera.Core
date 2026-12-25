using Hypera.Bytecode;
using Hypera.Configuration;

namespace Hypera.VirtualFs;

/// <summary>
/// Options controlling <c>.hep</c> archive writing: format version (v2 default, v1 legacy compat),
/// Zstd compression &amp; auto-trained game dictionary, manifest metadata, and CNSA 2.0 SHA-512 + ML-DSA-87 signing.
/// </summary>
public sealed record HepWriteOptions
{
    public static HepWriteOptions Default { get; } = new();

    /// <summary>
    /// Target <c>.hep</c> binary format version. Defaults to <see cref="HepHeaderV2.CurrentVersion"/> (2).
    /// Set to <see cref="ArchivePackageHeader.CurrentVersion"/> (1) only for legacy v1 compatibility tests.
    /// </summary>
    public ushort FormatVersion { get; init; } = HepHeaderV2.CurrentVersion;

    /// <summary>
    /// Enables entry compression (Zstd in v2; Deflate in legacy v1). Default: <see langword="true"/>.
    /// </summary>
    public bool Compress { get; init; } = true;

    /// <summary>
    /// Zstd compression level for v2 archives (default: 3).
    /// </summary>
    public int ZstdCompressionLevel { get; init; } = 3;

    /// <summary>
    /// Enables automatic Zstd dictionary training over small text/structured entries when net byte savings are achieved.
    /// Default: <see langword="true"/>.
    /// </summary>
    public bool UseAutoDictionary { get; init; } = true;

    /// <summary>
    /// Maximum entry byte length eligible for Zstd dictionary training and <see cref="HepCompressionMethod.ZstdWithDict"/>
    /// compression (default: 64 KiB). Entries larger than this use plain <see cref="HepCompressionMethod.Zstd"/>.
    /// </summary>
    public int SmallEntryThresholdBytes { get; init; } = 64 * 1024;

    /// <summary>
    /// Minimum number of eligible small text/structured entries required before attempting dictionary training (default: 16).
    /// </summary>
    public int MinDictionarySampleCount { get; init; } = 16;

    /// <summary>
    /// Minimum combined byte size of eligible small entries required before attempting dictionary training (default: 32 KiB).
    /// </summary>
    public int MinDictionarySampleTotalBytes { get; init; } = 32 * 1024;

    /// <summary>
    /// Target Zstd dictionary capacity in bytes (default: 64 KiB; clamped to 32–64 KiB during training).
    /// </summary>
    public int TargetDictionaryBytes { get; init; } = 64 * 1024;

    /// <summary>
    /// Marks the package as compiled-only (raw ERB/ERH script sources stripped).
    /// </summary>
    public bool CompiledOnly { get; init; } = false;

    /// <summary>
    /// Optional compiled <see cref="BytecodeModule"/> whose symbol names and string constants supplement
    /// Zstd dictionary training and whose <see cref="BytecodeModule.CompilerOptions"/> populates the manifest.
    /// </summary>
    public BytecodeModule? CompiledBytecodeModule { get; init; }

    /// <summary>
    /// Optional explicit <see cref="CompilerOptions"/> recorded in <see cref="HepPackageManifest.CompilerOptionsSummary"/>.
    /// </summary>
    public CompilerOptions? CompilerOptions { get; init; }

    /// <summary>
    /// Optional explicit manifest title override (auto-extracted from <c>csv/GameBase.csv</c> when null).
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Optional explicit manifest author override (auto-extracted from <c>csv/GameBase.csv</c> when null).
    /// </summary>
    public string? Author { get; init; }

    /// <summary>
    /// Optional explicit manifest game version override (auto-extracted from <c>csv/GameBase.csv</c> when null).
    /// </summary>
    public string? GameVersion { get; init; }

    /// <summary>
    /// Optional explicit manifest game code override (auto-extracted from <c>csv/GameBase.csv</c> when null).
    /// </summary>
    public long? GameCode { get; init; }

    /// <summary>
    /// UTC build time to record. Without one the package records none.
    /// </summary>
    public DateTimeOffset? BuiltAtUtc { get; init; }

    /// <summary>
    /// CNSA 2.0 trailer integrity hash algorithm (default: <see cref="HepHashAlgorithm.Sha512"/>).
    /// </summary>
    public HepHashAlgorithm HashAlgorithm { get; init; } = HepHashAlgorithm.Sha512;

    /// <summary>
    /// Optional ML-DSA-87 signing private key: raw FIPS 204 private key (4,896 bytes),
    /// raw 32-byte seed, or PKCS#8 DER private key. When provided, signs the v2 trailer using ML-DSA-87.
    /// </summary>
    public ReadOnlyMemory<byte>? SigningPrivateKey { get; init; }

    /// <summary>
    /// Optional raw ML-DSA-87 public key (2,592 bytes) used to derive the default <see cref="SigningKeyId"/>
    /// fingerprint when <see cref="SigningKeyId"/> is null and only an expanded private key was supplied.
    /// </summary>
    public ReadOnlyMemory<byte>? SigningPublicKey { get; init; }

    /// <summary>
    /// Optional explicit UTF-8 key identifier stored in the signed v2 trailer.
    /// Defaults to the lowercase hex SHA-512 fingerprint of the raw public key when omitted.
    /// </summary>
    public string? SigningKeyId { get; init; }

    /// <summary>
    /// ML-DSA-87 signing backend selection (default: <see cref="HepPqcBackend.Auto"/>).
    /// </summary>
    public HepPqcBackend PqcBackend { get; init; } = HepPqcBackend.Auto;

    internal Func<byte[], byte[]>? SignTranscript { get; init; }
}
