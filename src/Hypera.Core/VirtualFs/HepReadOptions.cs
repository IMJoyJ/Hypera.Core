namespace Hypera.VirtualFs;

/// <summary>
/// Defense-in-depth resource caps, path validation, and CNSA 2.0 integrity / PQC verification policy
/// for opening and validating <c>.hep</c> v1 and v2 archives.
/// </summary>
public sealed record HepReadOptions
{
    public static HepReadOptions Default { get; } = new();

    /// <summary>
    /// Maximum allowed number of entries in the archive index table (default: 50,000).
    /// </summary>
    public int MaxEntryCount { get; init; } = 50_000;

    /// <summary>
    /// Maximum allowed uncompressed (and stored) byte size of the archive index table (default: 32 MiB).
    /// </summary>
    public long MaxIndexBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>
    /// Maximum allowed byte size of the embedded UTF-8 Manifest JSON (default: 2 MiB).
    /// </summary>
    public long MaxManifestBytes { get; init; } = 2L * 1024 * 1024;

    /// <summary>
    /// Maximum allowed byte size of the embedded Zstd dictionary (default: 1 MiB).
    /// </summary>
    public long MaxDictionaryBytes { get; init; } = 1L * 1024 * 1024;

    /// <summary>
    /// Maximum allowed uncompressed byte size of any single archive entry (default: 256 MiB).
    /// </summary>
    public long MaxSingleEntryUncompressedBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// Maximum allowed sum of uncompressed byte sizes across all archive entries (default: 4 GiB).
    /// </summary>
    public long MaxTotalUncompressedBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed character length of a virtual entry path (default: 1,024).
    /// </summary>
    public int MaxPathLength { get; init; } = VfsPathNormalizer.DefaultMaxArchivePathLength;

    /// <summary>
    /// When <see langword="true"/> (default), every archive path is validated with
    /// <see cref="VfsPathNormalizer.ValidateStrictArchivePath"/>.
    /// </summary>
    public bool StrictPathValidation { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/>, opening a <c>.hep</c> v2 archive streams the entire payload region
    /// to verify the CNSA 2.0 trailer digest (and signature when <see cref="TrustedPublicKey"/> is set).
    /// Defaults to <see langword="false"/> so random-access open stays instant; use
    /// <see cref="HepArchiveValidator"/> or <see cref="HepArchiveVfs.VerifyIntegrityDigest"/> for full verification.
    /// </summary>
    public bool VerifyIntegrityOnOpen { get; init; } = false;

    /// <summary>
    /// Optional trusted raw ML-DSA-87 public key (2,592 bytes) or SubjectPublicKeyInfo DER bytes
    /// used to verify signed <c>.hep</c> v2 archives.
    /// </summary>
    public ReadOnlyMemory<byte>? TrustedPublicKey { get; init; }

    /// <summary>
    /// When <see langword="true"/>, rejects unsigned archives and requires a valid ML-DSA-87 signature
    /// verified against <see cref="TrustedPublicKey"/>.
    /// </summary>
    public bool RequireSignature { get; init; } = false;

    /// <summary>
    /// Preferred ML-DSA-87 implementation backend (default: <see cref="HepPqcBackend.Auto"/>).
    /// </summary>
    public HepPqcBackend PqcBackend { get; init; } = HepPqcBackend.Auto;

    /// <summary>
    /// Optional headless callback invoked when a configurable soft resource cap (such as
    /// <see cref="MaxSingleEntryUncompressedBytes"/>, <see cref="MaxTotalUncompressedBytes"/>, or
    /// <see cref="MaxEntryCount"/>) is exceeded. Return <see langword="true"/> to allow the operation
    /// or <see langword="false"/> to reject with <see cref="ResourceLimitExceededException"/>.
    /// Defaults to <see langword="null"/> (fail-safe deny). Hard structural/CLR caps never invoke this callback.
    /// </summary>
    public Func<ResourceLimitPromptContext, bool>? SoftLimitApprovalCallback { get; init; }
}
