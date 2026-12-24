using System.Buffers.Binary;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class Phase0SerializerAndOptionsTests
{
    private const int EmptyExtensionAreaBytes = sizeof(uint);

    [Fact]
    public void CompilerOptions_OptimizationProfiles_DefaultsAndEffectiveCompactInstructions()
    {
        CompilerOptions def = CompilerOptions.Default;
        Assert.Equal(BytecodeOptimizationProfile.DebugOptimized, def.OptimizationProfile);
        Assert.False(def.StripDebugStatements);
        Assert.False(def.AdceElideBoundsChecks);
        Assert.False(def.ForceDiscardDeadArgParams);
        Assert.Null(def.CompactInstructions);
        Assert.True(def.EffectiveCompactInstructions);

        var unopt = def with { OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized };
        Assert.False(unopt.EffectiveCompactInstructions);
        Assert.True((unopt with { CompactInstructions = true }).EffectiveCompactInstructions);

        var rel = def with { OptimizationProfile = BytecodeOptimizationProfile.Release };
        Assert.True(rel.EffectiveCompactInstructions);
        Assert.False((rel with { CompactInstructions = false }).EffectiveCompactInstructions);
    }

    [Fact]
    public void CompilerOptionsOverride_OptimizationProfileFields_ApplyMergeDescribeAndJsonRoundTrip()
    {
        var baseOverride = new CompilerOptionsOverride
        {
            OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized,
            StripDebugStatements = false,
            CompactInstructions = false,
        };
        var overlay = new CompilerOptionsOverride
        {
            OptimizationProfile = BytecodeOptimizationProfile.Release,
            AdceElideBoundsChecks = true,
            ForceDiscardDeadArgParams = true,
        };

        CompilerOptionsOverride merged = baseOverride.MergeWith(overlay);
        Assert.Equal(BytecodeOptimizationProfile.Release, merged.OptimizationProfile);
        Assert.False(merged.StripDebugStatements);
        Assert.True(merged.AdceElideBoundsChecks);
        Assert.True(merged.ForceDiscardDeadArgParams);
        Assert.False(merged.CompactInstructions);
        Assert.Equal(5, merged.OverrideCount);

        CompilerOptions applied = merged.ApplyTo(CompilerOptions.Default);
        Assert.Equal(BytecodeOptimizationProfile.Release, applied.OptimizationProfile);
        Assert.False(applied.StripDebugStatements);
        Assert.True(applied.AdceElideBoundsChecks);
        Assert.True(applied.ForceDiscardDeadArgParams);
        Assert.False(applied.CompactInstructions);
        Assert.False(applied.EffectiveCompactInstructions);

        string? json = merged.ToJson();
        Assert.NotNull(json);
        Assert.Contains("Release", json, StringComparison.Ordinal);
        CompilerOptionsOverride? parsed = CompilerOptionsOverride.FromJson(json);
        Assert.Equal(merged, parsed);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized, false, false, false, null)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized, false, false, false, null)]
    [InlineData(BytecodeOptimizationProfile.Release, false, false, false, null)]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized, true, false, false, true)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized, false, true, false, false)]
    [InlineData(BytecodeOptimizationProfile.Release, true, true, true, true)]
    [InlineData(BytecodeOptimizationProfile.Release, false, false, true, false)]
    public void BytecodeSerializer_CompilerOptions_RoundTripsAllProfilesAndPreservesV3WireCompatibility(
        BytecodeOptimizationProfile profile,
        bool stripDebug,
        bool adceElideBounds,
        bool forceDiscardArgs,
        bool? compactInstructions)
    {
        var opts = new CompilerOptions
        {
            IgnoreCase = false,
            SkiaRealNumericProfile = true,
            ReplaceContinuationBR = "<br/>",
            OptimizationProfile = profile,
            StripDebugStatements = stripDebug,
            AdceElideBoundsChecks = adceElideBounds,
            ForceDiscardDeadArgParams = forceDiscardArgs,
            CompactInstructions = compactInstructions,
        };

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            CompilerOptions = opts,
        };

        byte[] raw = BytecodeSerializer.Serialize(module);
        // Prefix: 28B header + 4B empty extension area + DefaultFunctionStaticSizes.Default (1000,100,1000,100,1000,1000 = 10B ULEB128)
        const int DefaultSizesWireBytes = 10;
        int compilerOptsOffset = BytecodeModuleHeader.SizeInBytes + EmptyExtensionAreaBytes + DefaultSizesWireBytes;
        byte modeByte = raw[compilerOptsOffset + 4];
        bool expectExtByte = stripDebug || adceElideBounds || forceDiscardArgs || compactInstructions.HasValue;
        Assert.Equal(expectExtByte, (modeByte & 0x80) != 0);

        if (profile == BytecodeOptimizationProfile.DebugOptimized && !expectExtByte)
        {
            // Compact default wire encoding: bits 5..7 are zero when default profile & default opt-in flags are used.
            Assert.Equal(0, modeByte & 0xE0);
        }

        // Round-trip via zero-copy ReadOnlySpan<byte>
        BytecodeModule fromSpan = BytecodeSerializer.Deserialize(raw.AsSpan());
        Assert.Equal(opts, fromSpan.CompilerOptions);

        // Round-trip via Stream
        using var ms = new MemoryStream(raw, writable: false);
        BytecodeModule fromStream = BytecodeSerializer.Deserialize(ms);
        Assert.Equal(opts, fromStream.CompilerOptions);

        // Zero-copy TryReadCompilerOptions on full buffer AND minimal prefix slice (ULEB128 strLen = 1B for "<br/>")
        Assert.True(BytecodeSerializer.TryReadCompilerOptions(raw, out CompilerOptions? peekFull));
        Assert.Equal(opts, peekFull);

        int prefixLen = compilerOptsOffset + 4 + 1 + (expectExtByte ? 1 : 0) + 1 + Encoding.UTF8.GetByteCount(opts.ReplaceContinuationBR);
        Assert.True(BytecodeSerializer.TryReadCompilerOptions(raw.AsSpan(0, prefixLen), out CompilerOptions? peekPrefix));
        Assert.Equal(opts, peekPrefix);
    }

    [Fact]
    public void TryReadCompilerOptions_RejectsTruncatedInvalidAndOverflowLengthsWithoutThrowing()
    {
        Assert.False(BytecodeSerializer.TryReadCompilerOptions([], out _));
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(new byte[20], out _));

        // 28B header + 4B empty extension area + 6x1B zero DefaultFunctionStaticSizes = offset 38
        const int OptsOffset = BytecodeModuleHeader.SizeInBytes + EmptyExtensionAreaBytes + 6;

        // Valid v4 header, but extended mode byte bit 7 set without extOptByte + strLen room
        byte[] truncExt = new byte[OptsOffset + 4 + 1 + 1];
        BytecodeModuleHeader.Create(0, 0, 0, 0, 0).WriteTo(truncExt);
        truncExt[OptsOffset + 4] = 0x80;
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(truncExt, out _));

        // Valid v4 header, forged uint.MaxValue ULEB128 ReplaceContinuationBR length
        byte[] hugeStr = new byte[OptsOffset + 16];
        BytecodeModuleHeader.Create(0, 0, 0, 0, 0).WriteTo(hugeStr);
        hugeStr[OptsOffset + 5] = 0xFF;
        hugeStr[OptsOffset + 6] = 0xFF;
        hugeStr[OptsOffset + 7] = 0xFF;
        hugeStr[OptsOffset + 8] = 0xFF;
        hugeStr[OptsOffset + 9] = 0x0F;
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(hugeStr, out _));

        // Valid v4 header, malformed 5-byte ULEB128 overflow
        hugeStr[OptsOffset + 9] = 0x10;
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(hugeStr, out _));

        // Legacy v4 version header rejected
        byte[] v4Header = new byte[OptsOffset + 4 + 1 + 1];
        BytecodeModuleHeader.Create(0, 0, 0, 0, 0).WriteTo(v4Header);
        BinaryPrimitives.WriteUInt16LittleEndian(v4Header.AsSpan(4, 2), 4);
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(v4Header, out _));

        // Default zero modeByte bits 5..7 decode as DebugOptimized + false/null opt-in flags
        byte[] minimal = new byte[OptsOffset + 4 + 1 + 1];
        BytecodeModuleHeader.Create(0, 0, 0, 0, 0).WriteTo(minimal);
        Assert.True(BytecodeSerializer.TryReadCompilerOptions(minimal, out CompilerOptions? minimalOpts));
        Assert.NotNull(minimalOpts);
        Assert.Equal(BytecodeOptimizationProfile.DebugOptimized, minimalOpts!.OptimizationProfile);
        Assert.False(minimalOpts.StripDebugStatements);
        Assert.False(minimalOpts.AdceElideBoundsChecks);
        Assert.False(minimalOpts.ForceDiscardDeadArgParams);
        Assert.Null(minimalOpts.CompactInstructions);
    }

    [Fact]
    public void BytecodeSerializer_Utf8StringsAndMultiChunkInstructions_RoundTripSeekableAndNonSeekable()
    {
        // Straddle the 512-byte stackalloc threshold with ASCII, CJK, and surrogate-pair emoji, plus ArrayPool sizes.
        string[] strings =
        [
            string.Empty,
            "short",
            new string('a', 170),
            new string('b', 171),
            new string('c', 511),
            new string('d', 512),
            new string('e', 513),
            new string('あ', 170),       // 510 UTF-8 bytes
            new string('あ', 170) + "xy", // 512 UTF-8 bytes
            new string('あ', 171),       // 513 UTF-8 bytes
            string.Concat(Enumerable.Repeat("😀", 128)), // 512 UTF-8 bytes (256 UTF-16 chars)
            string.Concat(Enumerable.Repeat("😀", 129)), // 516 UTF-8 bytes
            new string('K', 4096),
            new string('漢', 30_000),    // 90,000 UTF-8 bytes (> 64 KiB chunk)
        ];

        // Exceed single 131,072-instruction chunk boundary to exercise multi-chunk direct MemoryMarshal reads.
        const int InsnCount = 140_000;
        var insns = new Instruction[InsnCount];
        for (int i = 0; i < InsnCount; i++)
        {
            insns[i] = new Instruction(OpCode.LoadIntImm, (ushort)(i & 0xFFFF), 1, 2, 3, 4, i);
        }

        long[] intConsts = [0L, 1L, -1L, long.MinValue, long.MaxValue, 0x0123_4567_89AB_CDEF];

        var original = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 0, (uint)intConsts.Length, (uint)strings.Length, 0),
            Instructions = [.. insns],
            IntConstants = [.. intConsts],
            StringConstants = [.. strings],
        };

        byte[] raw = BytecodeSerializer.Serialize(original);

        // Zero-copy span path
        BytecodeModule fromSpan = BytecodeSerializer.Deserialize(raw.AsSpan());
        Assert.Equal(InsnCount, fromSpan.Instructions.Length);
        Assert.Equal(insns[0], fromSpan.Instructions[0]);
        Assert.Equal(insns[131_071], fromSpan.Instructions[131_071]);
        Assert.Equal(insns[131_072], fromSpan.Instructions[131_072]);
        Assert.Equal(insns[^1], fromSpan.Instructions[^1]);
        Assert.Equal<long>(intConsts, fromSpan.IntConstants);
        Assert.Equal<string>(strings, fromSpan.StringConstants);

        // Unknown-length non-seekable path
        using var ns = new ChunkedNonSeekableStream(raw, maxChunk: 4093);
        BytecodeModule fromNonSeekable = BytecodeSerializer.Deserialize(ns);
        Assert.Equal(InsnCount, fromNonSeekable.Instructions.Length);
        Assert.Equal(insns[^1], fromNonSeekable.Instructions[^1]);
        Assert.Equal<long>(intConsts, fromNonSeekable.IntConstants);
        Assert.Equal<string>(strings, fromNonSeekable.StringConstants);
    }

    [Fact]
    public void BytecodeSerializer_SoftLimits_DenyByDefaultApproveOnceWithVerify_AndNeverBypassHardCaps()
    {
        var fn = new FunctionDescriptor(
            FunctionId: 0,
            Name: "MAIN",
            EntryPc: 0,
            InstructionCount: 4,
            IntRegisterCount: 2,
            StrRegisterCount: 1,
            IsMethodFunction: false,
            MethodReturnKind: null,
            EventFlags: EventDirectiveFlags.None,
            Parameters: [],
            LocalVariables: []);

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(4, 1, 2, 2, 2),
            Instructions =
            [
                Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 10),
                Instruction.FromWideImmediate(OpCode.LoadIntImm, 1, 20),
                Instruction.Reg2(OpCode.AddInt, 0, 1),
                Instruction.Simple(OpCode.ReturnVoid),
            ],
            IntConstants = [1L, 2L],
            StringConstants = ["alpha", new string('x', 128)],
            Functions = [fn],
            StaticVariables =
            [
                new VariableSlotDescriptor(0, "V0", VariableValueKind.Int, VariableScopeKind.GlobalDim, [4]),
                new VariableSlotDescriptor(1, "V1", VariableValueKind.Int, VariableScopeKind.GlobalDim, [4]),
            ],
        };

        byte[] raw = BytecodeSerializer.Serialize(module);

        // Tight soft caps, null callback -> fails with ResourceLimitExceededException (subclass of IOException).
        var tightOpts = new BytecodeReadOptions
        {
            MaxInstructionCount = 2,
            MaxStaticVariableCount = 1,
            MaxConstantCount = 1,
            MaxStringByteLength = 32,
        };

        var denied = Assert.Throws<ResourceLimitExceededException>(() => BytecodeSerializer.Deserialize(raw, tightOpts));
        Assert.IsAssignableFrom<IOException>(denied);
        Assert.Equal(ResourceLimitKind.BytecodeInstructionCount, denied.Context.Kind);
        Assert.Equal(2, denied.Context.LimitBytesOrCount);
        Assert.Equal(4, denied.Context.ActualBytesOrCount);
        Assert.Equal("instructions", denied.Context.UnitLabel);

        // Approving callback -> prompted ONCE per exceeded kind, and verify: true succeeds!
        var seenKinds = new List<ResourceLimitKind>();
        var allowOpts = tightOpts with
        {
            VerifyBytecode = true,
            SoftLimitApprovalCallback = ctx =>
            {
                seenKinds.Add(ctx.Kind);
                return true;
            },
        };

        BytecodeModule loaded = BytecodeSerializer.Deserialize(raw, allowOpts, verify: true);
        Assert.Equal(4, loaded.Instructions.Length);
        Assert.Equal(2, loaded.StaticVariables.Length);
        Assert.Equal(seenKinds.Distinct().Count(), seenKinds.Count);
        Assert.Contains(ResourceLimitKind.BytecodeInstructionCount, seenKinds);
        Assert.Contains(ResourceLimitKind.BytecodeIntConstantCount, seenKinds);
        Assert.Contains(ResourceLimitKind.BytecodeStringConstantCount, seenKinds);
        Assert.Contains(ResourceLimitKind.BytecodeStaticVariableCount, seenKinds);
        Assert.Contains(ResourceLimitKind.BytecodeStringByteLength, seenKinds);

        // Hard cap (> HardMaxInstructionCount) and hard truncation ALWAYS throw plain InvalidDataException without invoking callback.
        int hardCalls = 0;
        var hardCheckOpts = new BytecodeReadOptions
        {
            SoftLimitApprovalCallback = _ => { hardCalls++; return true; },
        };

        byte[] hardOver = new byte[100];
        BytecodeModuleHeader.Create(uint.MaxValue, 0, 0, 0, 0).WriteTo(hardOver);
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(hardOver, hardCheckOpts));

        byte[] truncatedBomb = new byte[100];
        BytecodeModuleHeader.Create(25_000_000u, 0, 0, 0, 0).WriteTo(truncatedBomb);
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(truncatedBomb, hardCheckOpts));
        Assert.Equal(0, hardCalls);
    }

    [Fact]
    public void BytecodeReadOptions_MaxDecodeParallelism_DefaultsAndClampsNegativeToOne()
    {
        Assert.Equal(0, BytecodeReadOptions.Default.MaxDecodeParallelism);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), BytecodeReadOptions.Default.ResolveDecodeParallelism());
        Assert.Equal(1, (new BytecodeReadOptions { MaxDecodeParallelism = 1 }).ResolveDecodeParallelism());
        Assert.Equal(1, (new BytecodeReadOptions { MaxDecodeParallelism = -5 }).ResolveDecodeParallelism());
        Assert.Equal(1, (new BytecodeReadOptions { MaxDecodeParallelism = int.MinValue }).ResolveDecodeParallelism());

        // Negative MaxDecodeParallelism is clamped rather than throwing ArgumentOutOfRangeException during Deserialize.
        byte[] emptyRaw = BytecodeSerializer.Serialize(BytecodeModule.Empty);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(emptyRaw, new BytecodeReadOptions { MaxDecodeParallelism = -1 });
        Assert.Empty(loaded.Instructions);
    }

    [Fact]
    public void SourceMap_FastCtor_HandlesSortedUnsortedStableDuplicatesAndDefensiveCopy()
    {
        SourceFileEntry[] sortedFiles =
        [
            new SourceFileEntry(0, "erb/a.erb", "a.erb"),
            new SourceFileEntry(1, "erb/b.erb", "b.erb"),
        ];
        SourceMapRun[] sortedRuns =
        [
            new SourceMapRun(0, 0, 10),
            new SourceMapRun(5, 0, 12),
            new SourceMapRun(10, 1, 30),
        ];

        var sortedMap = new SourceMap(sortedFiles, sortedRuns);
        // Mutating caller arrays must not mutate SourceMap.
        sortedRuns[0] = new SourceMapRun(999, 1, 999);
        sortedFiles[0] = new SourceFileEntry(99, "mutated", "mutated");

        Assert.True(sortedMap.TryLookup(0, out SourceLocation loc0));
        Assert.Equal("erb/a.erb", loc0.VirtualPath);
        Assert.Equal(10, loc0.LineNo);
        Assert.True(sortedMap.TryLookup(12, out SourceLocation loc12));
        Assert.Equal("erb/b.erb", loc12.VirtualPath);
        Assert.Equal(30, loc12.LineNo);

        // Unsorted files and runs with duplicate StartPc preserve relative order (stable sort).
        var unsortedMap = new SourceMap(
            [
                new SourceFileEntry(2, "erb/c.erb", "c.erb"),
                new SourceFileEntry(0, "erb/a.erb", "a.erb"),
            ],
            [
                new SourceMapRun(20, 2, 100),
                new SourceMapRun(10, 0, 1),
                new SourceMapRun(10, 0, 2),
                new SourceMapRun(0, 0, 5),
            ]);

        Assert.Equal<int>([0, 2], unsortedMap.Files.Select(static f => f.FileId));
        Assert.Equal<int>([0, 10, 10, 20], unsortedMap.Runs.Select(static r => r.StartPc));
        Assert.Equal<int>([5, 1, 2, 100], unsortedMap.Runs.Select(static r => r.LineNo));

        // Internal owned-array factory keeps sorted arrays directly and sorts unsorted arrays.
        SourceMap ownedSorted = SourceMap.CreateFromOwnedArrays(
            [new SourceFileEntry(0, "erb/x.erb", "x.erb")],
            [new SourceMapRun(0, 0, 1), new SourceMapRun(4, 0, 2)]);
        Assert.True(ownedSorted.TryLookup(4, out SourceLocation ownedLoc));
        Assert.Equal(2, ownedLoc.LineNo);

        SourceMap ownedUnsorted = SourceMap.CreateFromOwnedArrays(
            [new SourceFileEntry(1, "erb/y.erb", "y.erb"), new SourceFileEntry(0, "erb/x.erb", "x.erb")],
            [new SourceMapRun(8, 1, 9), new SourceMapRun(0, 0, 1)]);
        Assert.Equal<int>([0, 1], ownedUnsorted.Files.Select(static f => f.FileId));
        Assert.Equal<int>([0, 8], ownedUnsorted.Runs.Select(static r => r.StartPc));
    }

    private sealed class ChunkedNonSeekableStream(byte[] data, int maxChunk) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = data.Length - _pos;
            if (available <= 0)
            {
                return 0;
            }

            int take = Math.Min(Math.Min(count, available), maxChunk);
            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
    }
}
