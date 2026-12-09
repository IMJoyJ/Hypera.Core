using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Hypera.VirtualFs;
using Xunit;
using ZstdSharp;

namespace Hypera.Tests.VirtualFs;

public sealed class HepSecurityAdversarialTests
{
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../b.txt")]
    [InlineData("a/b/..")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/./b.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("\\windows\\win.ini")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("C:evil.txt")]
    [InlineData("file.txt:hidden_ads")]
    [InlineData("foo\0bar.txt")]
    [InlineData("foo\nbar.txt")]
    [InlineData("foo\rbar.txt")]
    [InlineData("foo\tbar.txt")]
    [InlineData("dir./file.txt")]
    [InlineData("dir /file.txt")]
    [InlineData("file.txt.")]
    [InlineData("file.txt ")]
    [InlineData(" leading.txt")]
    [InlineData("a//b.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("")]
    public void StrictArchivePathValidation_RejectsAllAdversarialPaths(string badPath)
    {
        Assert.Throws<InvalidDataException>(() => VfsPathNormalizer.ValidateStrictArchivePath(badPath, out _));

        // Also reject when embedded directly inside a crafted v1 AND v2 archive index table!
        if (badPath.Length > 0)
        {
            byte[] v1Raw = BuildRawV1Archive([(badPath, 32UL, 0UL, 0UL, 0u, (byte)0)], []);
            using var v1Ms = new MemoryStream(v1Raw, writable: false);
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(v1Ms, "bad_v1.hep"));

            byte[] v2Raw = BuildRawV2Archive([(badPath, 80UL, 0UL, 0UL, 0u, HepCompressionMethod.Stored, HepEntryFlags.None)], []);
            using var v2Ms = new MemoryStream(v2Raw, writable: false);
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(v2Ms, "bad_v2.hep"));
        }
    }

    [Fact]
    public void StrictArchivePathValidation_RejectsPathsOver1024Characters()
    {
        string tooLong = new string('a', 1025);
        Assert.Throws<InvalidDataException>(() => VfsPathNormalizer.ValidateStrictArchivePath(tooLong, out _));

        string maxOk = new string('a', 1024);
        Assert.Equal(maxOk, VfsPathNormalizer.ValidateStrictArchivePath(maxOk, out bool isDir));
        Assert.False(isDir);
    }

    [Theory]
    [InlineData("ReadMe/ReadMe@eraSQN\u0083p\u0083b\u0083`.txt", "ReadMe/ReadMe@eraSQN\\u0083p\\u0083b\\u0083`.txt", "U+0083", 20)]
    [InlineData("foo\0bar.txt", "foo\\u0000bar.txt", "U+0000", 3)]
    [InlineData("dir/line\nbreak.txt", "dir/line\\u000Abreak.txt", "U+000A", 8)]
    [InlineData("dir/esc\u001B[31m.txt", "dir/esc\\u001B[31m.txt", "U+001B", 7)]
    public void StrictArchivePathValidation_ControlCharacterError_IncludesEscapedPathAndIndex(
        string badPath,
        string expectedEscapedPath,
        string expectedCodePoint,
        int expectedIndex)
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(
            () => VfsPathNormalizer.ValidateStrictArchivePath(badPath, out _));

        Assert.Contains($"'{expectedEscapedPath}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expectedCodePoint, ex.Message, StringComparison.Ordinal);
        Assert.Contains($"at index {expectedIndex}", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ex.Message, static ch => ch == '\0' || char.IsControl(ch));

        using var outMs = new MemoryStream();
        InvalidDataException packEx = Assert.Throws<InvalidDataException>(
            () => HepPackageWriter.PackEntriesV2([(badPath, [1, 2, 3])], outMs));
        Assert.Contains($"'{expectedEscapedPath}'", packEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HepV1AndV2_Uint64OverflowWraparoundAndSignFlip_AreRejected()
    {
        // 1. v1 IndexOffset + IndexByteLength uint64 wraparound (0xFFFF_FFFF_FFFF_FFF0 + 0x20 == 0x10!)
        byte[] v1Wrap = new byte[64];
        ArchivePackageHeader.Create(entryCount: 1, indexOffset: ulong.MaxValue - 15UL, indexByteLength: 32UL).WriteTo(v1Wrap);
        using (var ms = new MemoryStream(v1Wrap, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "v1_wrap.hep"));
        }

        // 2. v1 IndexOffset high bit set (cast to long would be negative < stream.Length!)
        byte[] v1SignFlip = new byte[64];
        ArchivePackageHeader.Create(entryCount: 1, indexOffset: 0x8000_0000_0000_0000UL, indexByteLength: 16UL).WriteTo(v1SignFlip);
        using (var ms = new MemoryStream(v1SignFlip, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "v1_signflip.hep"));
        }

        // 3. v2 IndexOffset uint64 wraparound
        byte[] v2Wrap = new byte[HepHeaderV2.SizeInBytes + HepTrailerV2.FixedPrefixBytes + 64];
        HepHeaderV2.Create(
            flags: HepV2Flags.None,
            entryCount: 1,
            dictOffset: 0,
            dictByteLength: 0,
            manifestOffset: 0,
            manifestByteLength: 0,
            indexOffset: ulong.MaxValue - 15UL,
            indexByteLength: 32UL,
            totalUncompressedBytes: 0,
            trailerOffset: HepHeaderV2.SizeInBytes).WriteTo(v2Wrap);
        WriteSha512TrailerInPlace(v2Wrap, HepHeaderV2.SizeInBytes);
        using (var ms = new MemoryStream(v2Wrap, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "v2_wrap.hep"));
        }

        // 4. Entry PayloadOffset + StoredByteLength uint64 wraparound
        byte[] entryWrapV2 = BuildRawV2Archive(
            [("a.txt", ulong.MaxValue - 10UL, 20UL, 20UL, 0u, HepCompressionMethod.Stored, HepEntryFlags.None)],
            []);
        using (var ms = new MemoryStream(entryWrapV2, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "entry_wrap.hep"));
        }
    }

    [Fact]
    public void HepV1AndV2_IndexOomAndCompressedIndexBomb_AreRejectedWithoutOom()
    {
        // 1. EntryCount exceeding MaxEntryCount (default 50,000)
        byte[] tooManyV1 = new byte[64];
        ArchivePackageHeader.Create(entryCount: 100_000, indexOffset: 32, indexByteLength: 32).WriteTo(tooManyV1);
        using (var ms = new MemoryStream(tooManyV1, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "too_many.hep"));
        }

        // 2. Zstd-compressed v2 index bomb: compresses 2 MiB of zeros into ~150 bytes, opened with MaxIndexBytes = 64 KiB
        byte[] hugeZeros = new byte[2 * 1024 * 1024];
        byte[] zstdBombIndex;
        using (var comp = new Compressor(3))
        {
            zstdBombIndex = comp.Wrap(hugeZeros).ToArray();
        }

        Assert.True(zstdBombIndex.Length < 4096);

        using var bombMs = new MemoryStream();
        byte[] headerBuf = new byte[HepHeaderV2.SizeInBytes];
        ulong indexOffset = HepHeaderV2.SizeInBytes;
        ulong trailerOffset = indexOffset + (ulong)zstdBombIndex.Length;
        HepHeaderV2.Create(
            flags: HepV2Flags.IndexCompressed,
            entryCount: 1,
            dictOffset: 0,
            dictByteLength: 0,
            manifestOffset: 0,
            manifestByteLength: 0,
            indexOffset: indexOffset,
            indexByteLength: (ulong)zstdBombIndex.Length,
            totalUncompressedBytes: 0,
            trailerOffset: trailerOffset).WriteTo(headerBuf);
        bombMs.Write(headerBuf);
        bombMs.Write(zstdBombIndex);
        byte[] digest = SHA512.HashData(bombMs.ToArray());
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, digest).WriteTo(bombMs);

        bombMs.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            new HepArchiveVfs(bombMs, "index_bomb.hep", leaveOpen: true, options: new HepReadOptions { MaxIndexBytes = 64 * 1024 }));
    }

    [Fact]
    public void HepV1Deflate_AndHepV2Zstd_DecompressionBombs_UnderDeclaredAndOverDeclared_AreRejected()
    {
        // Actual decompressed payload is 1 MiB of zeros
        byte[] realZeros = new byte[1024 * 1024];
        byte[] deflateBomb = DeflateCompress(realZeros);
        byte[] zstdBomb;
        using (var comp = new Compressor(3))
        {
            zstdBomb = comp.Wrap(realZeros).ToArray();
        }

        // Compute CRC32 of only the first 1024 bytes so a naive reader that only reads declared length would pass CRC!
        uint crcFirst1024 = Crc32Helper.Compute(realZeros.AsSpan(0, 1024));

        // (A) v1 Deflate under-declared bomb (declares 1024B, stream expands to 1 MiB)
        byte[] v1UnderBomb = BuildRawV1Archive(
            [("bomb.txt", 32UL, (ulong)deflateBomb.Length, 1024UL, crcFirst1024, (byte)1)],
            deflateBomb);
        using (var ms = new MemoryStream(v1UnderBomb, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "v1_under_bomb.hep"))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("bomb.txt"));
        }

        // (B) v2 Zstd under-declared bomb (declares 1024B, stream expands to 1 MiB)
        byte[] v2UnderBomb = BuildRawV2Archive(
            [("bomb.txt", 80UL, (ulong)zstdBomb.Length, 1024UL, crcFirst1024, HepCompressionMethod.Zstd, HepEntryFlags.None)],
            zstdBomb);
        using (var ms = new MemoryStream(v2UnderBomb, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "v2_under_bomb.hep"))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("bomb.txt"));
        }

        // (C) Over-declared huge size (compressed payload is 16 bytes, declares 200 MiB under 256 MiB cap):
        //     Must NOT allocate 200 MiB and must throw InvalidDataException on premature EOF!
        byte[] tiny = Encoding.UTF8.GetBytes("sixteen_byte_str");
        byte[] tinyZstd;
        using (var comp = new Compressor(3))
        {
            tinyZstd = comp.Wrap(tiny).ToArray();
        }

        byte[] v2OverDeclared = BuildRawV2Archive(
            [("over.txt", 80UL, (ulong)tinyZstd.Length, 200UL * 1024 * 1024, 0u, HepCompressionMethod.Zstd, HepEntryFlags.None)],
            tinyZstd);
        using (var ms = new MemoryStream(v2OverDeclared, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "v2_over.hep"))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("over.txt"));
        }

        // (D) Exceeding MaxSingleEntryUncompressedBytes rejected immediately at open time
        byte[] v2ExceedsCap = BuildRawV2Archive(
            [("huge.bin", 80UL, (ulong)tinyZstd.Length, 512UL * 1024 * 1024, 0u, HepCompressionMethod.Zstd, HepEntryFlags.None)],
            tinyZstd);
        using (var ms = new MemoryStream(v2ExceedsCap, writable: false))
        {
            Assert.Throws<ResourceLimitExceededException>(() => new HepArchiveVfs(ms, "v2_exceeds_cap.hep"));
        }

        // (E) Exceeding MaxTotalUncompressedBytes across multiple entries rejected on open
        byte[] v2TotalExceeds = BuildRawV2Archive(
            [
                ("p1.bin", 80UL, (ulong)tinyZstd.Length, 100_000UL, 0u, HepCompressionMethod.Zstd, HepEntryFlags.None),
                ("p2.bin", 80UL + (ulong)tinyZstd.Length, (ulong)tinyZstd.Length, 100_000UL, 0u, HepCompressionMethod.Zstd, HepEntryFlags.None),
            ],
            [.. tinyZstd, .. tinyZstd]);
        using (var ms = new MemoryStream(v2TotalExceeds, writable: false))
        {
            Assert.Throws<ResourceLimitExceededException>(() =>
                new HepArchiveVfs(ms, "v2_total_cap.hep", options: new HepReadOptions { MaxTotalUncompressedBytes = 150_000 }));
        }

        // (F) ZstdWithDict under-declared decompression bomb
        byte[] dummyDict = new byte[4096];
        for (int i = 0; i < dummyDict.Length; i++) dummyDict[i] = (byte)(i & 0xFF);
        byte[] dictBombPayload;
        using (var comp = new Compressor(3))
        {
            comp.LoadDictionary(dummyDict);
            dictBombPayload = comp.Wrap(realZeros).ToArray();
        }

        using var dictBombMs = new MemoryStream();
        dictBombMs.Write(new byte[HepHeaderV2.SizeInBytes]);
        ulong bombPayloadOff = HepHeaderV2.SizeInBytes;
        dictBombMs.Write(dictBombPayload);
        ulong dictOff = (ulong)dictBombMs.Position;
        dictBombMs.Write(dummyDict);
        ulong idxOff = (ulong)dictBombMs.Position;
        byte[] bombPathBytes = Encoding.UTF8.GetBytes("dictbomb.txt");
        Span<byte> lbuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lbuf, bombPathBytes.Length);
        dictBombMs.Write(lbuf);
        dictBombMs.Write(bombPathBytes);
        Span<byte> fbuf = stackalloc byte[30];
        BinaryPrimitives.WriteUInt64LittleEndian(fbuf[0..8], bombPayloadOff);
        BinaryPrimitives.WriteUInt64LittleEndian(fbuf[8..16], (ulong)dictBombPayload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(fbuf[16..24], 1024UL);
        BinaryPrimitives.WriteUInt32LittleEndian(fbuf[24..28], crcFirst1024);
        fbuf[28] = (byte)HepCompressionMethod.ZstdWithDict;
        fbuf[29] = 0;
        dictBombMs.Write(fbuf);
        ulong idxLen = (ulong)dictBombMs.Position - idxOff;
        ulong trlOff = (ulong)dictBombMs.Position;
        byte[] dictBombPrefix = dictBombMs.ToArray();
        HepHeaderV2.Create(
            HepV2Flags.HasZstdDictionary,
            1,
            dictOff,
            (ulong)dummyDict.Length,
            0,
            0,
            idxOff,
            idxLen,
            1024UL,
            trlOff).WriteTo(dictBombPrefix);
        using var dictBombFinal = new MemoryStream();
        dictBombFinal.Write(dictBombPrefix);
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, SHA512.HashData(dictBombPrefix)).WriteTo(dictBombFinal);
        dictBombFinal.Position = 0;
        using (var vfs = new HepArchiveVfs(dictBombFinal, "dict_bomb.hep", leaveOpen: true))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("dictbomb.txt"));
        }
    }

    [Fact]
    public void HepV1AndV2_OutOfBoundsPayload_AndOverlappingPayloadsOrSections_AreRejected()
    {
        byte[] payload = Encoding.UTF8.GetBytes("0123456789ABCDEF");
        uint crc = Crc32Helper.Compute(payload);

        // 1. Two entries with overlapping payloads (v2)
        byte[] overlapEntries = BuildRawV2Archive(
            [
                ("a.txt", 80UL, 10UL, 10UL, Crc32Helper.Compute(payload.AsSpan(0, 10)), HepCompressionMethod.Stored, HepEntryFlags.None),
                ("b.txt", 85UL, 10UL, 10UL, Crc32Helper.Compute(payload.AsSpan(5, 10)), HepCompressionMethod.Stored, HepEntryFlags.None),
            ],
            payload);
        using (var ms = new MemoryStream(overlapEntries, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "overlap_entries.hep"));
        }

        // 2. Payload extending past TrailerOffset (v2)
        byte[] pastTrailer = BuildRawV2Archive(
            [("oob.txt", 80UL, (ulong)payload.Length + 50UL, (ulong)payload.Length + 50UL, crc, HepCompressionMethod.Stored, HepEntryFlags.None)],
            payload);
        using (var ms = new MemoryStream(pastTrailer, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "past_trailer.hep"));
        }

        // 3. Payload starting inside Header (offset 16 < 80)
        byte[] insideHeader = BuildRawV2Archive(
            [("hdr.txt", 16UL, 8UL, 8UL, 0u, HepCompressionMethod.Stored, HepEntryFlags.None)],
            payload);
        using (var ms = new MemoryStream(insideHeader, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "inside_header.hep"));
        }

        // 4. v1 Payload overlapping Index table
        byte[] v1OverlapIndex = BuildRawV1Archive(
            [("a.txt", 32UL, (ulong)payload.Length + 4UL, (ulong)payload.Length + 4UL, crc, (byte)0)],
            payload);
        using (var ms = new MemoryStream(v1OverlapIndex, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "v1_overlap_index.hep"));
        }

        // 5. v2 Manifest overlapping Index section
        using var sectionOverlapMs = new MemoryStream();
        byte[] rawManifest = Encoding.UTF8.GetBytes("""{"schemaVersion":1,"plugins":[]}""");
        sectionOverlapMs.Write(new byte[HepHeaderV2.SizeInBytes]);
        ulong mOff = HepHeaderV2.SizeInBytes;
        sectionOverlapMs.Write(rawManifest);
        ulong trOff = (ulong)sectionOverlapMs.Position;
        byte[] secPrefix = sectionOverlapMs.ToArray();
        HepHeaderV2.Create(
            HepV2Flags.HasManifest,
            entryCount: 0,
            dictOffset: 0,
            dictByteLength: 0,
            manifestOffset: mOff,
            manifestByteLength: (ulong)rawManifest.Length,
            indexOffset: mOff + 4, // Overlaps Manifest!
            indexByteLength: 8,
            totalUncompressedBytes: 0,
            trailerOffset: trOff).WriteTo(secPrefix);
        using var secFinal = new MemoryStream();
        secFinal.Write(secPrefix);
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, SHA512.HashData(secPrefix)).WriteTo(secFinal);
        secFinal.Position = 0;
        Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(secFinal, "sec_overlap.hep", leaveOpen: true));
    }

    [Fact]
    public void HepV1AndV2_DuplicatePathsAndFileDirectoryCollisions_AreRejected()
    {
        byte[] data = Encoding.UTF8.GetBytes("hello");
        uint crc = Crc32Helper.Compute(data);

        // 1. Case-insensitive duplicate paths in v2
        byte[] dupV2 = BuildRawV2Archive(
            [
                ("CSV/Game.csv", 80UL, (ulong)data.Length, (ulong)data.Length, crc, HepCompressionMethod.Stored, HepEntryFlags.None),
                ("csv/game.csv", 80UL + (ulong)data.Length, (ulong)data.Length, (ulong)data.Length, crc, HepCompressionMethod.Stored, HepEntryFlags.None),
            ],
            [.. data, .. data]);
        using (var ms = new MemoryStream(dupV2, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "dup_v2.hep"));
        }

        // 2. Duplicate paths in v1
        byte[] dupV1 = BuildRawV1Archive(
            [
                ("CSV/Game.csv", 32UL, (ulong)data.Length, (ulong)data.Length, crc, (byte)0),
                ("csv/game.csv", 32UL + (ulong)data.Length, (ulong)data.Length, (ulong)data.Length, crc, (byte)0),
            ],
            [.. data, .. data]);
        using (var ms = new MemoryStream(dupV1, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "dup_v1.hep"));
        }

        // 3. File/directory collision: file "foo" AND file "foo/bar.txt"
        byte[] collisionV2 = BuildRawV2Archive(
            [
                ("foo", 80UL, (ulong)data.Length, (ulong)data.Length, crc, HepCompressionMethod.Stored, HepEntryFlags.None),
                ("foo/bar.txt", 80UL + (ulong)data.Length, (ulong)data.Length, (ulong)data.Length, crc, HepCompressionMethod.Stored, HepEntryFlags.None),
            ],
            [.. data, .. data]);
        using (var ms = new MemoryStream(collisionV2, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "collision_v2.hep"));
        }

        // 4. File/directory collision: file "foo" AND directory marker "foo/"
        byte[] dirCollisionV2 = BuildRawV2Archive(
            [
                ("foo", 80UL, (ulong)data.Length, (ulong)data.Length, crc, HepCompressionMethod.Stored, HepEntryFlags.None),
                ("foo/", 80UL + (ulong)data.Length, 0UL, 0UL, 0u, HepCompressionMethod.Stored, HepEntryFlags.DirectoryMarker),
            ],
            data);
        using (var ms = new MemoryStream(dirCollisionV2, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "dir_collision_v2.hep"));
        }
    }

    private static byte[] DeflateCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            d.Write(data, 0, data.Length);
        }

        return ms.ToArray();
    }

    private static byte[] BuildRawV1Archive(
        (string Path, ulong Offset, ulong StoredLen, ulong UncompressedLen, uint Crc32, byte CompByte)[] entries,
        byte[] payloadBlob)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[ArchivePackageHeader.SizeInBytes]);
        ms.Write(payloadBlob);

        ulong indexOffset = (ulong)ms.Position;
        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> fixedBuf = stackalloc byte[29];
        foreach (var e in entries)
        {
            byte[] pathUtf8 = Encoding.UTF8.GetBytes(e.Path);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathUtf8.Length);
            ms.Write(lenBuf);
            ms.Write(pathUtf8);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[0..8], e.Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[8..16], e.StoredLen);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[16..24], e.UncompressedLen);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedBuf[24..28], e.Crc32);
            fixedBuf[28] = e.CompByte;
            ms.Write(fixedBuf);
        }

        ulong indexLen = (ulong)ms.Position - indexOffset;
        byte[] result = ms.ToArray();
        ArchivePackageHeader.Create((uint)entries.Length, indexOffset, indexLen).WriteTo(result);
        return result;
    }

    private static byte[] BuildRawV2Archive(
        (string Path, ulong Offset, ulong StoredLen, ulong UncompressedLen, uint Crc32, HepCompressionMethod Method, HepEntryFlags Flags)[] entries,
        byte[] payloadBlob)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[HepHeaderV2.SizeInBytes]);
        ms.Write(payloadBlob);

        ulong indexOffset = (ulong)ms.Position;
        ulong totalUncompressed = 0;
        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> fixedBuf = stackalloc byte[30];
        foreach (var e in entries)
        {
            byte[] pathUtf8 = Encoding.UTF8.GetBytes(e.Path);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathUtf8.Length);
            ms.Write(lenBuf);
            ms.Write(pathUtf8);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[0..8], e.Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[8..16], e.StoredLen);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[16..24], e.UncompressedLen);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedBuf[24..28], e.Crc32);
            fixedBuf[28] = (byte)e.Method;
            fixedBuf[29] = (byte)e.Flags;
            ms.Write(fixedBuf);
            unchecked { totalUncompressed += e.UncompressedLen; }
        }

        ulong indexLen = (ulong)ms.Position - indexOffset;
        ulong trailerOffset = (ulong)ms.Position;

        byte[] prefix = ms.ToArray();
        HepHeaderV2.Create(
            flags: HepV2Flags.None,
            entryCount: (uint)entries.Length,
            dictOffset: 0,
            dictByteLength: 0,
            manifestOffset: 0,
            manifestByteLength: 0,
            indexOffset: indexOffset,
            indexByteLength: indexLen,
            totalUncompressedBytes: totalUncompressed,
            trailerOffset: trailerOffset).WriteTo(prefix);

        byte[] digest = SHA512.HashData(prefix);
        using var finalMs = new MemoryStream();
        finalMs.Write(prefix);
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, digest).WriteTo(finalMs);
        return finalMs.ToArray();
    }

    private static void WriteSha512TrailerInPlace(byte[] buffer, int trailerOffset)
    {
        byte[] digest = SHA512.HashData(buffer.AsSpan(0, trailerOffset));
        using var ms = new MemoryStream();
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, digest).WriteTo(ms);
        ms.ToArray().CopyTo(buffer.AsSpan(trailerOffset));
    }
}
