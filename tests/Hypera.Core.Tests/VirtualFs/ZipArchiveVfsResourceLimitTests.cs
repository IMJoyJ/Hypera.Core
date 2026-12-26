using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.VirtualFs;

public sealed class ZipArchiveVfsResourceLimitTests
{
    [Fact]
    public void ZipArchiveVfs_DefaultSingleEntryLimit_Rejects257MiBDeflatedEntry()
    {
        string tempZip = Path.Combine(Path.GetTempPath(), $"hypera_zip_bomb_{Guid.NewGuid():N}.zip");
        try
        {
            long cap = HepReadOptions.Default.MaxSingleEntryUncompressedBytes; // 256 MiB
            long oversizedBytes = cap + (1024L * 1024L);

            using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                ZipArchiveEntry entry = zip.CreateEntry("ERB/oversized.erb", CompressionLevel.SmallestSize);
                using Stream es = entry.Open();
                byte[] spaces = new byte[64 * 1024];
                Array.Fill(spaces, (byte)' ');
                long remaining = oversizedBytes;
                while (remaining > 0)
                {
                    int toWrite = (int)Math.Min(spaces.Length, remaining);
                    es.Write(spaces, 0, toWrite);
                    remaining -= toWrite;
                }
            }

            ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(() =>
            {
                using var vfs = new ZipArchiveVfs(tempZip);
                _ = vfs.ReadAllBytes("ERB/oversized.erb");
            });

            Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, ex.Context.Kind);
            Assert.Equal("ERB/oversized.erb", ex.Context.EntryPath);
            Assert.Equal(cap, ex.Context.LimitBytesOrCount);
            Assert.Equal(oversizedBytes, ex.Context.ActualBytesOrCount);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    [Fact]
    public void ZipArchiveVfs_SingleEntrySoftLimit_DeniesByDefaultAndApprovesOnce()
    {
        byte[] payload = Encoding.ASCII.GetBytes(new string('A', 64 * 1024));
        byte[] zipBytes = CreateZipBytes([("data/big.bin", payload)]);
        var tightOpts = new HepReadOptions { MaxSingleEntryUncompressedBytes = 8 * 1024 };

        // 1. Default null callback -> fail-safe ResourceLimitExceededException.
        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(
                () => new ZipArchiveVfs(ms, "soft_test.zip", leaveOpen: true, options: tightOpts));
            Assert.IsAssignableFrom<IOException>(ex);
            Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, ex.Context.Kind);
            Assert.Equal("soft_test.zip", ex.Context.PackagePath);
            Assert.Equal("data/big.bin", ex.Context.EntryPath);
            Assert.Equal(payload.Length, ex.Context.UncompressedBytes);
            Assert.InRange(ex.Context.CompressedBytes, 1L, payload.Length - 1L);
            Assert.Equal(8 * 1024L, ex.Context.LimitBytesOrCount);
            Assert.Equal(payload.Length, ex.Context.ActualBytesOrCount);
            Assert.Equal("bytes", ex.Context.UnitLabel);
        }

        // 2. Callback returning false -> denies.
        int denyCalls = 0;
        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            var denyOpts = tightOpts with
            {
                SoftLimitApprovalCallback = ctx =>
                {
                    denyCalls++;
                    Assert.Equal("data/big.bin", ctx.EntryPath);
                    return false;
                },
            };
            Assert.Throws<ResourceLimitExceededException>(
                () => new ZipArchiveVfs(ms, "soft_test.zip", leaveOpen: true, options: denyOpts));
            Assert.Equal(1, denyCalls);
        }

        // 3. Callback returning true -> approves once across open + OpenRead + ReadAllBytes.
        int approveCalls = 0;
        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            var allowOpts = tightOpts with
            {
                SoftLimitApprovalCallback = _ =>
                {
                    approveCalls++;
                    return true;
                },
            };
            using var vfs = new ZipArchiveVfs(ms, "soft_test.zip", leaveOpen: true, options: allowOpts);
            Assert.Equal(payload, vfs.ReadAllBytes("data/big.bin"));
            using Stream s = vfs.OpenRead("data/big.bin");
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            Assert.Equal(payload, copy.ToArray());
            Assert.Equal(1, approveCalls);
        }
    }

    [Fact]
    public void ZipArchiveVfs_TotalUncompressedSoftLimit_DeniesAndApprovesWithoutFalsePositivesOnRepeatedReads()
    {
        byte[] part = Encoding.ASCII.GetBytes(new string('Z', 16 * 1024));
        byte[] zipBytes = CreateZipBytes([("a.bin", part), ("b.bin", part), ("c.bin", part)]);
        var tightOpts = new HepReadOptions { MaxTotalUncompressedBytes = 20_000 };

        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(
                () => new ZipArchiveVfs(ms, "total.zip", leaveOpen: true, options: tightOpts));
            Assert.Equal(ResourceLimitKind.HepTotalUncompressedBytes, ex.Context.Kind);
            Assert.Null(ex.Context.EntryPath);
            Assert.Equal(20_000L, ex.Context.LimitBytesOrCount);
            Assert.Equal(48 * 1024L, ex.Context.ActualBytesOrCount);
            Assert.Equal(48 * 1024L, ex.Context.UncompressedBytes);
        }

        int calls = 0;
        ResourceLimitPromptContext? capturedContext = null;
        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            var allowOpts = tightOpts with
            {
                SoftLimitApprovalCallback = ctx =>
                {
                    calls++;
                    capturedContext = ctx;
                    return true;
                },
            };
            using var vfs = new ZipArchiveVfs(ms, "total.zip", leaveOpen: true, options: allowOpts);
            Assert.Equal(1, calls);
            Assert.NotNull(capturedContext);
            Assert.Equal(ResourceLimitKind.HepTotalUncompressedBytes, capturedContext.Kind);
            Assert.Null(capturedContext.EntryPath);
            Assert.Equal(48 * 1024L, capturedContext.ActualBytesOrCount);
            Assert.Equal(48 * 1024L, capturedContext.UncompressedBytes);
            Assert.Equal(part, vfs.ReadAllBytes("a.bin"));
            Assert.Equal(part, vfs.ReadAllBytes("b.bin"));
            Assert.Equal(part, vfs.ReadAllBytes("c.bin"));
            // Repeated reads of the same entries must not re-trigger the soft limit.
            Assert.Equal(part, vfs.ReadAllBytes("a.bin"));
            Assert.Equal(part, vfs.ReadAllBytes("b.bin"));
            Assert.Equal(1, calls);
        }

        // Reading a legitimate archive under MaxTotalUncompressedBytes many times must never trip total limit.
        using (var ms = new MemoryStream(CreateZipBytes([("single.bin", part)]), writable: false))
        {
            using var vfs = new ZipArchiveVfs(ms, "repeat.zip", leaveOpen: true, options: tightOpts);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(part, vfs.ReadAllBytes("single.bin"));
            }
        }
    }

    [Fact]
    public void ZipArchiveVfs_EntryCountLimit_DeniesAndApproves()
    {
        byte[] small = "ok"u8.ToArray();
        byte[] zipBytes = CreateZipBytes([("f1.txt", small), ("f2.txt", small), ("f3.txt", small)]);
        var tightOpts = new HepReadOptions { MaxEntryCount = 2 };

        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(
                () => new ZipArchiveVfs(ms, "count.zip", leaveOpen: true, options: tightOpts));
            Assert.Equal(ResourceLimitKind.HepEntryCount, ex.Context.Kind);
            Assert.Equal(2L, ex.Context.LimitBytesOrCount);
            Assert.Equal(3L, ex.Context.ActualBytesOrCount);
            Assert.Equal("entries", ex.Context.UnitLabel);
        }

        int calls = 0;
        using (var ms = new MemoryStream(zipBytes, writable: false))
        {
            var allowOpts = tightOpts with
            {
                SoftLimitApprovalCallback = _ =>
                {
                    calls++;
                    return true;
                },
            };
            using var vfs = new ZipArchiveVfs(ms, "count.zip", leaveOpen: true, options: allowOpts);
            Assert.Equal(1, calls);
            Assert.Equal(3, vfs.EntryCount);
        }
    }

    [Fact]
    public void ZipArchiveVfs_SpoofedSmallerHeaderLength_RejectedDuringDecompression()
    {
        // 1. Real ZIP with spoofed smaller declared uncompressed length in Local + Central headers:
        //    .NET's ZipArchive caps reads to the spoofed header length and ZipArchiveVfs rejects the
        //    resulting CRC-32 mismatch with InvalidDataException without expanding the payload.
        byte[] payload = Encoding.ASCII.GetBytes(new string('B', 128 * 1024));
        byte[] zipBytes = CreateZipBytes([("ERB/spoofed.erb", payload)]);
        PatchZipUncompressedLengths(zipBytes, expectedOldLength: (uint)payload.Length, spoofedLength: 16u);

        var tightSingleOpts = new HepReadOptions { MaxSingleEntryUncompressedBytes = 16 * 1024 };
        using (var ms = new MemoryStream(zipBytes, writable: false))
        using (var vfs = new ZipArchiveVfs(ms, "spoofed_single.zip", leaveOpen: true, options: tightSingleOpts))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("ERB/spoofed.erb"));
            Assert.Throws<InvalidDataException>(() => vfs.OpenRead("ERB/spoofed.erb"));
        }

        // 2. Direct streaming defense-in-depth: even if the underlying decompressor ignores a spoofed
        //    smaller header length (e.g. declaredLength == 16 or 0) and emits more bytes than allowed,
        //    ReadBoundedEntryStreamCore enforces both MaxSingleEntryUncompressedBytes and MaxTotalUncompressedBytes.
        byte[] emptyZip = CreateZipBytes([("ok.txt", "ok"u8.ToArray())]);
        uint payloadCrc = Crc32Helper.Finalize(Crc32Helper.Update(Crc32Helper.Initial, payload));

        using (var ms = new MemoryStream(emptyZip, writable: false))
        using (var vfs = new ZipArchiveVfs(ms, "spoofed_stream_single.zip", leaveOpen: true, options: tightSingleOpts))
        using (var rawStream = new MemoryStream(payload, writable: false))
        {
            ResourceLimitExceededException readEx = Assert.Throws<ResourceLimitExceededException>(
                () => vfs.ReadBoundedEntryStreamCore(rawStream, "ERB/spoofed.erb", declaredLength: 16L, compressedBytes: 145L, expectedCrc32: payloadCrc));
            Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, readEx.Context.Kind);
            Assert.Equal("ERB/spoofed.erb", readEx.Context.EntryPath);
            Assert.Equal(16 * 1024L, readEx.Context.LimitBytesOrCount);
            Assert.Equal(16 * 1024L + 1L, readEx.Context.ActualBytesOrCount);
        }

        // 3. Cumulative actual decompressed bytes across multiple spoofed-header entries trip MaxTotalUncompressedBytes.
        byte[] chunkPayload = Encoding.ASCII.GetBytes(new string('C', 32 * 1024));
        uint chunkCrc = Crc32Helper.Finalize(Crc32Helper.Update(Crc32Helper.Initial, chunkPayload));
        var tightTotalOpts = new HepReadOptions
        {
            MaxSingleEntryUncompressedBytes = 64 * 1024,
            MaxTotalUncompressedBytes = 48 * 1024,
        };

        using (var ms = new MemoryStream(emptyZip, writable: false))
        using (var vfs = new ZipArchiveVfs(ms, "spoofed_stream_total.zip", leaveOpen: true, options: tightTotalOpts))
        {
            using (var s1 = new MemoryStream(chunkPayload, writable: false))
            {
                Assert.Equal(
                    chunkPayload,
                    vfs.ReadBoundedEntryStreamCore(s1, "a.erb", declaredLength: 0L, compressedBytes: 64L, expectedCrc32: chunkCrc));
            }

            using (var s2 = new MemoryStream(chunkPayload, writable: false))
            {
                ResourceLimitExceededException totalEx = Assert.Throws<ResourceLimitExceededException>(
                    () => vfs.ReadBoundedEntryStreamCore(s2, "b.erb", declaredLength: 0L, compressedBytes: 64L, expectedCrc32: chunkCrc));
                Assert.Equal(ResourceLimitKind.HepTotalUncompressedBytes, totalEx.Context.Kind);
                Assert.Equal("b.erb", totalEx.Context.EntryPath);
                Assert.Equal(48 * 1024L, totalEx.Context.LimitBytesOrCount);
            }
        }
    }

    [Fact]
    public void ZipArchiveVfs_CrcMismatch_ThrowsInvalidDataException()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello hypera crc check payload");
        byte[] zipBytes = CreateZipBytes([("test.txt", payload)]);

        // Corrupt the CRC-32 field in the Central Directory header (offset +16 from 0x02014B50).
        int cdOffset = FindSignature(zipBytes, 0x02014B50u);
        Assert.True(cdOffset >= 0);
        uint origCrc = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(cdOffset + 16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(cdOffset + 16, 4), origCrc ^ 0xFFFFFFFFu);

        using var ms = new MemoryStream(zipBytes, writable: false);
        using var vfs = new ZipArchiveVfs(ms, "corrupt_crc.zip", leaveOpen: true);
        Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("test.txt"));
    }

    [Fact]
    public void HyperaGameHost_LoadFromZipArchive_ForwardsHepReadOptions()
    {
        string tempZip = Path.Combine(Path.GetTempPath(), $"hypera_host_zip_{Guid.NewGuid():N}.zip");
        try
        {
            byte[] big = Encoding.ASCII.GetBytes(new string('X', 32 * 1024));
            File.WriteAllBytes(tempZip, CreateZipBytes([("ERB/main.erb", big)]));

            var loadOptions = new HyperaGameLoadOptions
            {
                HepReadOptions = new HepReadOptions { MaxSingleEntryUncompressedBytes = 4 * 1024 },
            };

            ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(
                () => HyperaGameHost.LoadFromZipArchive(tempZip, loadOptions));
            Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, ex.Context.Kind);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    [Fact]
    public void ZipArchiveVfs_InvalidNegativeOptions_DisposesStreamCleanly()
    {
        byte[] zipBytes = CreateZipBytes([("test.txt", "hello"u8.ToArray())]);
        var invalidOpts = new HepReadOptions { MaxTotalUncompressedBytes = -1 };

        // 1. Stream constructor with leaveOpen: false disposes stream on invalid options.
        var ownedStream = new MemoryStream(zipBytes, writable: false);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ZipArchiveVfs(ownedStream, "invalid.zip", leaveOpen: false, options: invalidOpts));
        Assert.Throws<ObjectDisposedException>(() => _ = ownedStream.Length);

        // 2. Path constructor does not leak an open FileStream when options validation fails.
        string tempZip = Path.Combine(Path.GetTempPath(), $"hypera_invalid_opts_{Guid.NewGuid():N}.zip");
        try
        {
            File.WriteAllBytes(tempZip, zipBytes);
            Assert.Throws<ArgumentOutOfRangeException>(() => new ZipArchiveVfs(tempZip, options: invalidOpts));

            // Exclusive access verifies no lingering open file handle remains.
            using var exclusive = new FileStream(tempZip, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusive.Length > 0);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    private static byte[] CreateZipBytes(IEnumerable<(string Path, byte[] Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, byte[] content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(path, CompressionLevel.SmallestSize);
                using Stream es = entry.Open();
                es.Write(content, 0, content.Length);
            }
        }

        return ms.ToArray();
    }

    private static void PatchZipUncompressedLengths(byte[] zipBytes, uint expectedOldLength, uint spoofedLength)
    {
        int patched = 0;
        for (int i = 0; i <= zipBytes.Length - 30; i++)
        {
            uint sig = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i, 4));
            // Local file header: signature 0x04034B50, uncompressed size at offset +22.
            if (sig == 0x04034B50u && i + 26 <= zipBytes.Length)
            {
                uint current = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4));
                if (current == expectedOldLength)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4), spoofedLength);
                    patched++;
                }
            }
            // Central directory header: signature 0x02014B50, uncompressed size at offset +24.
            else if (sig == 0x02014B50u && i + 28 <= zipBytes.Length)
            {
                uint current = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4));
                if (current == expectedOldLength)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4), spoofedLength);
                    patched++;
                }
            }
        }

        Assert.True(patched >= 2, $"Expected to patch at least local + central headers, patched {patched}.");
    }

    private static int FindSignature(byte[] data, uint signature)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4)) == signature)
            {
                return i;
            }
        }

        return -1;
    }
}
