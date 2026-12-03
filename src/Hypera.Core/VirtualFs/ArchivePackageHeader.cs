using System.Buffers.Binary;
using System.Text;

namespace Hypera.VirtualFs;

[Flags]
public enum ArchivePackageFlags : ushort
{
    None = 0,
    DeflateCompressed = 1 << 0,
    IncludesPrebuiltBytecode = 1 << 1,
}

/// <summary>
/// Per-entry compression codec identifier stored in <c>.hep</c> v2 index descriptors.
/// v2 writers never emit <see cref="Deflate"/> (reserved for v1 read-only backward compatibility).
/// </summary>
public enum HepCompressionMethod : byte
{
    Stored = 0,
    Deflate = 1,
    Zstd = 2,
    ZstdWithDict = 3,
}

/// <summary>
/// Per-entry metadata flags stored in <c>.hep</c> v2 index descriptors.
/// </summary>
[Flags]
public enum HepEntryFlags : byte
{
    None = 0,
    DirectoryMarker = 1 << 0,
    PrebuiltBytecode = 1 << 1,
    PluginBinary = 1 << 2,
}

/// <summary>
/// Archive-level flags stored in the 80-byte <see cref="HepHeaderV2"/> header.
/// </summary>
[Flags]
public enum HepV2Flags : uint
{
    None = 0,
    IncludesPrebuiltBytecode = 1u << 0,
    CompiledOnly = 1u << 1,
    HasZstdDictionary = 1u << 2,
    HasManifest = 1u << 3,
    IndexCompressed = 1u << 4,
    HasPlugins = 1u << 5,
    HasSignature = 1u << 6,
}

/// <summary>
/// CNSA 2.0 integrity digest algorithm identifier in <see cref="HepTrailerV2"/>.
/// </summary>
public enum HepHashAlgorithm : byte
{
    Sha512 = 1,
    Sha384 = 2,
}

/// <summary>
/// Post-quantum digital signature algorithm identifier in <see cref="HepTrailerV2"/>.
/// </summary>
public enum HepSignatureAlgorithm : byte
{
    None = 0,
    MlDsa87 = 1,
    MlDsa65 = 2,
    SlhDsaSha2_256s = 3,
}

/// <summary>
/// Fixed 32-byte v1 header for single-file Hypera Engine Packages (.hep).
/// Magic bytes: "HEPK" (0x4B504548 in little-endian).
/// Also used as a summary descriptor returned by legacy <see cref="HepPackageWriter"/> overloads.
/// </summary>
public readonly record struct ArchivePackageHeader(
    uint Magic,
    ushort Version,
    ArchivePackageFlags Flags,
    uint EntryCount,
    uint Reserved,
    ulong IndexOffset,
    ulong IndexByteLength)
{
    public const uint ExpectedMagic = 0x4B504548u; // "HEPK" in little-endian ASCII
    public const ushort CurrentVersion = 1;
    public const int SizeInBytes = 32;

    public bool IsValid => Magic == ExpectedMagic && (Version == CurrentVersion || Version == HepHeaderV2.CurrentVersion);

    public static ArchivePackageHeader Create(
        uint entryCount,
        ulong indexOffset,
        ulong indexByteLength,
        ArchivePackageFlags flags = ArchivePackageFlags.None) =>
        new(ExpectedMagic, CurrentVersion, flags, entryCount, 0u, indexOffset, indexByteLength);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination span must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], (ushort)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], EntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], Reserved);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], IndexOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], IndexByteLength);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out ArchivePackageHeader header)
    {
        if (source.Length < SizeInBytes)
        {
            header = default;
            return false;
        }

        header = new ArchivePackageHeader(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            Version: BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            Flags: (ArchivePackageFlags)BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            EntryCount: BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            Reserved: BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            IndexOffset: BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            IndexByteLength: BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]));

        return header.Magic == ExpectedMagic && header.Version == CurrentVersion;
    }
}

/// <summary>
/// Fixed 80-byte little-endian, 8-byte-aligned header for <c>.hep</c> v2 archives.
/// Magic bytes: "HEPK" (0x4B504548), Version = 2, HeaderSize = 80.
/// </summary>
public readonly record struct HepHeaderV2(
    uint Magic,
    ushort Version,
    ushort HeaderSize,
    HepV2Flags Flags,
    uint EntryCount,
    ulong DictOffset,
    ulong DictByteLength,
    ulong ManifestOffset,
    ulong ManifestByteLength,
    ulong IndexOffset,
    ulong IndexByteLength,
    ulong TotalUncompressedBytes,
    ulong TrailerOffset)
{
    public const uint ExpectedMagic = ArchivePackageHeader.ExpectedMagic; // "HEPK"
    public const ushort CurrentVersion = 2;
    public const ushort SizeInBytes = 80;

    public bool IsValid =>
        Magic == ExpectedMagic
        && Version == CurrentVersion
        && HeaderSize == SizeInBytes;

    public static HepHeaderV2 Create(
        HepV2Flags flags,
        uint entryCount,
        ulong dictOffset,
        ulong dictByteLength,
        ulong manifestOffset,
        ulong manifestByteLength,
        ulong indexOffset,
        ulong indexByteLength,
        ulong totalUncompressedBytes,
        ulong trailerOffset) =>
        new(
            ExpectedMagic,
            CurrentVersion,
            SizeInBytes,
            flags,
            entryCount,
            dictOffset,
            dictByteLength,
            manifestOffset,
            manifestByteLength,
            indexOffset,
            indexByteLength,
            totalUncompressedBytes,
            trailerOffset);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination span must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], (uint)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], EntryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], DictOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], DictByteLength);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[32..40], ManifestOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[40..48], ManifestByteLength);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[48..56], IndexOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[56..64], IndexByteLength);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[64..72], TotalUncompressedBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[72..80], TrailerOffset);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out HepHeaderV2 header)
    {
        if (source.Length < SizeInBytes)
        {
            header = default;
            return false;
        }

        header = new HepHeaderV2(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            Version: BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            HeaderSize: BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            Flags: (HepV2Flags)BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            EntryCount: BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            DictOffset: BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            DictByteLength: BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]),
            ManifestOffset: BinaryPrimitives.ReadUInt64LittleEndian(source[32..40]),
            ManifestByteLength: BinaryPrimitives.ReadUInt64LittleEndian(source[40..48]),
            IndexOffset: BinaryPrimitives.ReadUInt64LittleEndian(source[48..56]),
            IndexByteLength: BinaryPrimitives.ReadUInt64LittleEndian(source[56..64]),
            TotalUncompressedBytes: BinaryPrimitives.ReadUInt64LittleEndian(source[64..72]),
            TrailerOffset: BinaryPrimitives.ReadUInt64LittleEndian(source[72..80]));

        return header.IsValid;
    }

    /// <summary>
    /// Projects v2 metadata onto the legacy <see cref="ArchivePackageHeader"/> summary record
    /// so existing callers inspecting <see cref="ArchivePackageHeader.EntryCount"/> or
    /// <see cref="ArchivePackageFlags.IncludesPrebuiltBytecode"/> remain source-compatible.
    /// </summary>
    public ArchivePackageHeader ToSummaryHeader()
    {
        ArchivePackageFlags legacyFlags = ArchivePackageFlags.None;
        if (Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode))
        {
            legacyFlags |= ArchivePackageFlags.IncludesPrebuiltBytecode;
        }

        return new ArchivePackageHeader(
            Magic: Magic,
            Version: Version,
            Flags: legacyFlags,
            EntryCount: EntryCount,
            Reserved: (uint)Flags,
            IndexOffset: IndexOffset,
            IndexByteLength: IndexByteLength);
    }
}

/// <summary>
/// CNSA 2.0 integrity digest and optional FIPS 204 ML-DSA-87 signature trailer at the end of a <c>.hep</c> v2 archive.
/// Magic bytes: "HEPT" (0x54504548 in little-endian).
/// </summary>
public sealed record HepTrailerV2(
    HepHashAlgorithm HashAlgorithm,
    HepSignatureAlgorithm SignatureAlgorithm,
    ushort Reserved,
    byte[] Digest,
    string? KeyId = null,
    byte[]? Signature = null)
{
    public const uint ExpectedMagic = 0x54504548u; // "HEPT" in little-endian ASCII
    public const int FixedPrefixBytes = 10;        // Magic(4) + HashAlg(1) + SigAlg(1) + Reserved(2) + DigestLen(2)
    public const int MaxKeyIdBytes = 1024;
    public const int MaxSignatureBytes = 64 * 1024;

    public static int GetExpectedDigestLength(HepHashAlgorithm algorithm) => algorithm switch
    {
        HepHashAlgorithm.Sha512 => 64,
        HepHashAlgorithm.Sha384 => 48,
        _ => throw new InvalidDataException($"Unsupported .hep v2 hash algorithm: {(byte)algorithm}."),
    };

    public void WriteTo(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        int expectedDigestLen = GetExpectedDigestLength(HashAlgorithm);
        if (Digest is null || Digest.Length != expectedDigestLen)
        {
            throw new ArgumentException($"Digest length must be {expectedDigestLen} bytes for {HashAlgorithm}.");
        }

        Span<byte> prefix = stackalloc byte[FixedPrefixBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[0..4], ExpectedMagic);
        prefix[4] = (byte)HashAlgorithm;
        prefix[5] = (byte)SignatureAlgorithm;
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[6..8], Reserved);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[8..10], checked((ushort)Digest.Length));
        output.Write(prefix);
        output.Write(Digest, 0, Digest.Length);

        if (SignatureAlgorithm != HepSignatureAlgorithm.None)
        {
            byte[] keyIdBytes = Encoding.UTF8.GetBytes(KeyId ?? string.Empty);
            if (keyIdBytes.Length > MaxKeyIdBytes)
            {
                throw new ArgumentException($"KeyId UTF-8 length {keyIdBytes.Length} exceeds limit {MaxKeyIdBytes}.");
            }

            if (Signature is null || Signature.Length == 0 || Signature.Length > MaxSignatureBytes)
            {
                throw new ArgumentException("Signature payload is missing or exceeds maximum allowed size.");
            }

            Span<byte> keyIdLenBuf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(keyIdLenBuf, (ushort)keyIdBytes.Length);
            output.Write(keyIdLenBuf);
            if (keyIdBytes.Length > 0)
            {
                output.Write(keyIdBytes, 0, keyIdBytes.Length);
            }

            Span<byte> sigLenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(sigLenBuf, (uint)Signature.Length);
            output.Write(sigLenBuf);
            output.Write(Signature, 0, Signature.Length);
        }
    }

    public static HepTrailerV2 ReadFrom(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < FixedPrefixBytes)
        {
            throw new InvalidDataException("Truncated .hep v2 trailer.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..4]);
        if (magic != ExpectedMagic)
        {
            throw new InvalidDataException($"Invalid .hep v2 trailer magic: 0x{magic:X8}.");
        }

        var hashAlg = (HepHashAlgorithm)buffer[4];
        int expectedDigestLen = GetExpectedDigestLength(hashAlg);
        var sigAlg = (HepSignatureAlgorithm)buffer[5];
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(buffer[6..8]);
        ushort digestLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer[8..10]);
        if (digestLen != expectedDigestLen)
        {
            throw new InvalidDataException(
                $"Invalid .hep v2 trailer digest length {digestLen} for {hashAlg} (expected {expectedDigestLen}).");
        }

        int pos = FixedPrefixBytes;
        if (buffer.Length - pos < digestLen)
        {
            throw new InvalidDataException("Truncated .hep v2 trailer digest.");
        }

        byte[] digest = buffer.Slice(pos, digestLen).ToArray();
        pos += digestLen;

        string? keyId = null;
        byte[]? signature = null;

        if (sigAlg != HepSignatureAlgorithm.None)
        {
            if (sigAlg is not (HepSignatureAlgorithm.MlDsa87 or HepSignatureAlgorithm.MlDsa65 or HepSignatureAlgorithm.SlhDsaSha2_256s))
            {
                throw new InvalidDataException($"Unsupported .hep v2 signature algorithm: {(byte)sigAlg}.");
            }

            if (buffer.Length - pos < 2)
            {
                throw new InvalidDataException("Truncated .hep v2 trailer KeyId length.");
            }

            ushort keyIdLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(pos, 2));
            pos += 2;
            if (keyIdLen > MaxKeyIdBytes || buffer.Length - pos < keyIdLen)
            {
                throw new InvalidDataException("Invalid or truncated .hep v2 trailer KeyId.");
            }

            keyId = keyIdLen == 0 ? string.Empty : Encoding.UTF8.GetString(buffer.Slice(pos, keyIdLen));
            pos += keyIdLen;

            if (buffer.Length - pos < 4)
            {
                throw new InvalidDataException("Truncated .hep v2 trailer signature length.");
            }

            uint sigLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(pos, 4));
            pos += 4;
            if (sigLen == 0 || sigLen > MaxSignatureBytes || (uint)(buffer.Length - pos) < sigLen)
            {
                throw new InvalidDataException("Invalid or truncated .hep v2 trailer signature bytes.");
            }

            signature = buffer.Slice(pos, (int)sigLen).ToArray();
            pos += (int)sigLen;
        }

        if (pos != buffer.Length)
        {
            throw new InvalidDataException($"Unexpected trailing bytes ({buffer.Length - pos}) after .hep v2 trailer.");
        }

        return new HepTrailerV2(hashAlg, sigAlg, reserved, digest, keyId, signature);
    }
}

public readonly record struct ArchiveEntryDescriptor(
    string NormalizedPath,
    ulong PayloadOffset,
    ulong StoredByteLength,
    ulong UncompressedByteLength,
    uint Crc32,
    bool IsCompressed,
    HepCompressionMethod CompressionMethod = HepCompressionMethod.Stored,
    HepEntryFlags EntryFlags = HepEntryFlags.None);
