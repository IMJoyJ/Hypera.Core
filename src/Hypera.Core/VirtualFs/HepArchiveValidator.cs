using System.Security.Cryptography;
using Hypera.Bytecode;
using Hypera.Persistence;

namespace Hypera.VirtualFs;

/// <summary>
/// Structured outcome produced by <see cref="HepArchiveValidator"/> after inspecting a <c>.hep</c> v1/v2 package.
/// </summary>
public sealed record HepArchiveValidationResult(
    bool IsValid,
    ushort FormatVersion,
    uint EntryCount,
    bool IntegrityDigestVerified,
    bool HasSignature,
    bool? SignatureVerified,
    bool EmbeddedBytecodeVerified,
    HepPackageManifest? Manifest,
    string? ErrorMessage = null);

/// <summary>
/// Full-archive verifier for untrusted <c>.hep</c> v1/v2 packages: validates header/section/payload bounds,
/// non-overlapping regions, strict paths, streaming CNSA 2.0 SHA-512/SHA-384 digest, optional FIPS 204
/// ML-DSA-87 signature, and optional embedded <c>.heb</c> bytecode verification via <see cref="BytecodeVerifier"/>.
/// </summary>
public static class HepArchiveValidator
{
    public static HepArchiveValidationResult ValidateFile(
        string archivePath,
        HepReadOptions? options = null,
        BytecodeReadOptions? bytecodeOptions = null,
        bool verifyEmbeddedBytecode = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        using var fs = new FileStream(Path.GetFullPath(archivePath), FileMode.Open, FileAccess.Read, FileShare.Read);
        return ValidateStream(fs, options, bytecodeOptions, verifyEmbeddedBytecode);
    }

    public static HepArchiveValidationResult ValidateStream(
        Stream stream,
        HepReadOptions? options = null,
        BytecodeReadOptions? bytecodeOptions = null,
        bool verifyEmbeddedBytecode = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        HepReadOptions opts = options ?? HepReadOptions.Default;

        try
        {
            // Open structurally without forcing double-hash; perform explicit integrity & signature checks below.
            HepReadOptions openOpts = opts with
            {
                VerifyIntegrityOnOpen = false,
                RequireSignature = false,
            };

            using var vfs = new HepArchiveVfs(stream, "validate.hep", leaveOpen: true, options: openOpts);
            ushort version = vfs.FormatVersion;
            uint entryCount = vfs.Header.EntryCount;
            bool hasSignature = vfs.HasSignature;
            bool digestOk = false;
            bool? sigOk = null;

            if (version == HepHeaderV2.CurrentVersion)
            {
                digestOk = vfs.VerifyIntegrityDigest();
                if (!digestOk)
                {
                    return new HepArchiveValidationResult(
                        IsValid: false,
                        FormatVersion: version,
                        EntryCount: entryCount,
                        IntegrityDigestVerified: false,
                        HasSignature: hasSignature,
                        SignatureVerified: null,
                        EmbeddedBytecodeVerified: false,
                        Manifest: vfs.Manifest,
                        ErrorMessage: "CNSA 2.0 integrity digest mismatch (archive was corrupted or tampered).");
                }

                if (opts.RequireSignature && !hasSignature)
                {
                    return new HepArchiveValidationResult(
                        IsValid: false,
                        FormatVersion: version,
                        EntryCount: entryCount,
                        IntegrityDigestVerified: true,
                        HasSignature: false,
                        SignatureVerified: false,
                        EmbeddedBytecodeVerified: false,
                        Manifest: vfs.Manifest,
                        ErrorMessage: "Archive is unsigned, but RequireSignature is enabled.");
                }

                if (hasSignature && opts.TrustedPublicKey.HasValue)
                {
                    sigOk = vfs.VerifySignature(opts.TrustedPublicKey.Value.Span, opts.PqcBackend);
                    if (sigOk != true)
                    {
                        return new HepArchiveValidationResult(
                            IsValid: false,
                            FormatVersion: version,
                            EntryCount: entryCount,
                            IntegrityDigestVerified: true,
                            HasSignature: true,
                            SignatureVerified: false,
                            EmbeddedBytecodeVerified: false,
                            Manifest: vfs.Manifest,
                            ErrorMessage: "FIPS 204 ML-DSA-87 signature verification failed.");
                    }
                }
                else if (opts.RequireSignature)
                {
                    return new HepArchiveValidationResult(
                        IsValid: false,
                        FormatVersion: version,
                        EntryCount: entryCount,
                        IntegrityDigestVerified: true,
                        HasSignature: hasSignature,
                        SignatureVerified: false,
                        EmbeddedBytecodeVerified: false,
                        Manifest: vfs.Manifest,
                        ErrorMessage: "TrustedPublicKey is required when RequireSignature is enabled.");
                }
            }
            else if (opts.RequireSignature)
            {
                return new HepArchiveValidationResult(
                    IsValid: false,
                    FormatVersion: version,
                    EntryCount: entryCount,
                    IntegrityDigestVerified: false,
                    HasSignature: false,
                    SignatureVerified: false,
                    EmbeddedBytecodeVerified: false,
                    Manifest: null,
                    ErrorMessage: ".hep v1 archives do not support CNSA 2.0 signatures.");
            }

            bool bytecodeVerified = false;
            if (verifyEmbeddedBytecode && vfs.HasPrebuiltBytecode)
            {
                string? hebPath = vfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath)
                    ? HepPackageWriter.DefaultPrebuiltBytecodePath
                    : vfs.FileExists("__hypera/module.heb")
                        ? "__hypera/module.heb"
                        : null;

                if (hebPath is not null)
                {
                    byte[] hebBytes = vfs.ReadAllBytes(hebPath);
                    BytecodeReadOptions bcOpts = bytecodeOptions ?? BytecodeReadOptions.Default;
                    _ = BytecodeSerializer.Deserialize(hebBytes, bcOpts, verify: true);
                    bytecodeVerified = true;
                }
            }

            return new HepArchiveValidationResult(
                IsValid: true,
                FormatVersion: version,
                EntryCount: entryCount,
                IntegrityDigestVerified: digestOk,
                HasSignature: hasSignature,
                SignatureVerified: sigOk,
                EmbeddedBytecodeVerified: bytecodeVerified,
                Manifest: vfs.Manifest);
        }
        catch (Exception ex) when (ex is InvalidDataException or ResourceLimitExceededException or EndOfStreamException or ArgumentException or CryptographicException)
        {
            return new HepArchiveValidationResult(
                IsValid: false,
                FormatVersion: 0,
                EntryCount: 0,
                IntegrityDigestVerified: false,
                HasSignature: false,
                SignatureVerified: null,
                EmbeddedBytecodeVerified: false,
                Manifest: null,
                ErrorMessage: ex.Message);
        }
    }
}
