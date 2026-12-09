using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class Phase3JumpTableWireTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_DenseSparseAndStringJumpTables_PreservesBoundariesAndAutoSetsFlag(bool compact)
    {
        // Function body of 10 instructions (indices 0..9) allowing negative & positive relative PCs.
        Instruction[] insns =
        [
            Instruction.Simple(OpCode.Nop),                              // 0 (backward target)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 0), // 1: Dense[0] (-5..-3)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 1, aux: 0), // 2: Dense[1] (long.MinValue, Count=2)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 2, aux: 0), // 3: Dense[2] (long.MaxValue, Count=1)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 1), // 4: Sparse[0] (long.MinValue -> long.MaxValue!)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 1, aux: 1), // 5: Sparse[1] (multi-key spanning 64-bit)
            Instruction.Reg1(OpCode.JumpTable, 0, immediate: 2, aux: 1), // 6: Sparse[2] (empty Count=0)
            Instruction.Reg1(OpCode.JumpTableStr, 0, immediate: 0),      // 7: String[0] ("", ASCII, case, CJK, emoji)
            Instruction.Simple(OpCode.Nop),                              // 8
            Instruction.Simple(OpCode.ReturnVoid),                       // 9
        ];

        ImmutableArray<string> strConsts = [string.Empty, "abc", "ABC", "攻撃", "防御", "🔥"];

        var dense0 = new DenseIntJumpTable(-5L, defaultRelPc: 1, [-1, 7, 8]); // target PCs: 0, 8, 9; default=2
        var dense1 = new DenseIntJumpTable(long.MinValue, defaultRelPc: 7, [1, 6]); // targets: 3, 8; default=9
        var dense2 = new DenseIntJumpTable(long.MaxValue, defaultRelPc: 6, [1]); // target: 4; default=9

        // Full 64-bit unsigned delta = ulong.MaxValue (long.MaxValue - long.MinValue)!
        var sparse0 = new SparseIntJumpTable(defaultRelPc: 5, [long.MinValue, long.MaxValue], [-4, 1]);
        var sparse1 = new SparseIntJumpTable(
            defaultRelPc: 4,
            [long.MinValue, -1_000_000_000_000L, -1L, 0L, 1L, 44_949L, long.MaxValue],
            [-5, 1, 2, 3, 4, -5, 1]);
        var sparse2 = new SparseIntJumpTable(defaultRelPc: 1, [], []);

        var str0 = new StringJumpTable(
            defaultRelPc: 2, // -> PC 9
            [0, 1, 2, 3, 4, 5],
            [-7, 1, 2, -6, 1, 2]);

        // Deliberately omit HasJumpTablesSection from ModuleFlags to verify serializer auto-sets it!
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 1, 0, (uint)strConsts.Length, 0),
            ModuleFlags = compact ? BytecodeModuleFlags.CompactAosInstructions : BytecodeModuleFlags.None,
            CompilerOptions = CompilerOptions.Default with { CompactInstructions = compact },
            Instructions = [.. insns],
            DenseIntJumpTables = [dense0, dense1, dense2],
            SparseIntJumpTables = [sparse0, sparse1, sparse2],
            StringJumpTables = [str0],
            StringConstants = strConsts,
            Functions = [MakeFunc(0, "SWITCH_ALL", 0, insns.Length, intRegs: 1, strRegs: 1)],
        };

        byte[] raw = BytecodeSerializer.Serialize(module);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(raw, BytecodeReadOptions.Default, verify: true);

        Assert.True(loaded.ModuleFlags.HasFlag(BytecodeModuleFlags.HasJumpTablesSection));
        Assert.Equal<Instruction>(module.Instructions, loaded.Instructions);

        // Dense tables
        Assert.Equal(3, loaded.DenseIntJumpTables.Length);
        Assert.Equal(-5L, loaded.DenseIntJumpTables[0].MinKey);
        Assert.Equal(1, loaded.DenseIntJumpTables[0].DefaultRelPc);
        Assert.Equal<int>([-1, 7, 8], loaded.DenseIntJumpTables[0].RelTargets);
        Assert.Equal(long.MinValue, loaded.DenseIntJumpTables[1].MinKey);
        Assert.Equal(long.MaxValue, loaded.DenseIntJumpTables[2].MinKey);
        Assert.Equal(1, loaded.DenseIntJumpTables[2].Count);

        // Sparse tables (including full ulong.MaxValue jump from long.MinValue to long.MaxValue)
        Assert.Equal(3, loaded.SparseIntJumpTables.Length);
        Assert.Equal<long>([long.MinValue, long.MaxValue], loaded.SparseIntJumpTables[0].Keys);
        Assert.Equal<int>([-4, 1], loaded.SparseIntJumpTables[0].RelTargets);
        Assert.Equal<long>(sparse1.Keys, loaded.SparseIntJumpTables[1].Keys);
        Assert.Equal<int>(sparse1.RelTargets, loaded.SparseIntJumpTables[1].RelTargets);
        Assert.Equal(0, loaded.SparseIntJumpTables[2].Count);

        // String table + Ordinal LookupRelPc (including empty string "" & CJK & emoji & null coercion)
        StringJumpTable loadedStr = Assert.Single(loaded.StringJumpTables);
        Assert.Equal(2, loadedStr.DefaultRelPc);
        Assert.Equal<int>([0, 1, 2, 3, 4, 5], loadedStr.StringConstantIndices);
        Assert.Equal<int>([-7, 1, 2, -6, 1, 2], loadedStr.RelTargets);

        string fpBeforeLookup = SaveStateGameIdentity.ComputeModuleFingerprint(loaded);

        Assert.Equal(-7, loadedStr.LookupRelPc(string.Empty, loaded.StringConstants));
        Assert.Equal(-7, loadedStr.LookupRelPc(null!, loaded.StringConstants));
        Assert.Equal(1, loadedStr.LookupRelPc("abc", loaded.StringConstants));
        Assert.Equal(2, loadedStr.LookupRelPc("ABC", loaded.StringConstants)); // strict Ordinal
        Assert.Equal(2, loadedStr.LookupRelPc("Abc", loaded.StringConstants)); // miss -> DefaultRelPc
        Assert.Equal(-6, loadedStr.LookupRelPc("攻撃", loaded.StringConstants));
        Assert.Equal(1, loadedStr.LookupRelPc("防御", loaded.StringConstants));
        Assert.Equal(2, loadedStr.LookupRelPc("🔥", loaded.StringConstants));
        Assert.Equal(2, loadedStr.LookupRelPc("missing", loaded.StringConstants));

        // Lazy hash table is never serialized -> SHA-256 fingerprint stays identical after LookupRelPc!
        string fpAfterLookup = SaveStateGameIdentity.ComputeModuleFingerprint(loaded);
        Assert.Equal(fpBeforeLookup, fpAfterLookup);

        // Byte-identical re-serialization & non-seekable chunked stream round-trip
        byte[] reserialized = BytecodeSerializer.Serialize(loaded);
        Assert.Equal(raw, reserialized);

        using var ns = new ChunkedNonSeekableStream(raw, maxChunk: 17);
        BytecodeModule fromNonSeekable = BytecodeSerializer.Deserialize(ns, BytecodeReadOptions.Default, verify: true);
        Assert.Equal<long>([long.MinValue, long.MaxValue], fromNonSeekable.SparseIntJumpTables[0].Keys);
    }

    [Fact]
    public void StringJumpTable_ConcurrentLazyLookup_IsThreadSafeAcross8Threads()
    {
        const int KeyCount = 64;
        string[] pool = [string.Empty, .. Enumerable.Range(1, KeyCount - 1).Select(static i => $"KEY_{i}_項目")];
        int[] indices = [.. Enumerable.Range(0, KeyCount)];
        int[] relTargets = [.. Enumerable.Range(0, KeyCount).Select(static i => i * 3 + 1)];
        var strConsts = ImmutableArray.Create(pool);
        var table = new StringJumpTable(defaultRelPc: 999, [.. indices], [.. relTargets]);

        using var barrier = new Barrier(8);
        Exception? failure = null;
        var threads = new Thread[8];
        for (int t = 0; t < threads.Length; t++)
        {
            int seed = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait();
                    for (int round = 0; round < 50; round++)
                    {
                        for (int i = 0; i < KeyCount; i++)
                        {
                            int k = (i + seed) % KeyCount;
                            int actual = table.LookupRelPc(pool[k], strConsts);
                            if (actual != relTargets[k])
                            {
                                throw new InvalidOperationException($"Mismatch for key[{k}]: expected {relTargets[k]}, got {actual}.");
                            }
                        }

                        if (table.LookupRelPc("key_1_項目", strConsts) != 999)
                        {
                            throw new InvalidOperationException("Case mismatch did not return DefaultRelPc.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                }
            });
            threads[t].Start();
        }

        foreach (Thread th in threads)
        {
            th.Join();
        }

        Assert.Null(failure);
    }

    [Fact]
    public void LargeModule_Over65535TargetPc_AndParallelDecodeDeterminism_IdenticalSha256()
    {
        const int InsnCount = 70_000; // Exceeds both 65535 (old ushort B limit) and parallel decode threshold (65536)
        var insns = new Instruction[InsnCount];
        Array.Fill(insns, Instruction.Simple(OpCode.Nop));
        insns[0] = Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 0);
        insns[1] = Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 1);
        insns[2] = Instruction.Reg1(OpCode.JumpTableStr, 0, immediate: 0);
        insns[InsnCount - 1] = Instruction.Simple(OpCode.ReturnVoid);

        var dense = new DenseIntJumpTable(0L, defaultRelPc: InsnCount - 1, [1, 2, 66_000, InsnCount - 1]);
        var sparse = new SparseIntJumpTable(defaultRelPc: InsnCount - 2, [long.MinValue, 0L, long.MaxValue], [1, 66_500, InsnCount - 2]);
        var strTbl = new StringJumpTable(defaultRelPc: InsnCount - 3, [0, 1, 2], [1, 67_000, InsnCount - 3]);

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(InsnCount, 1, 0, 3, 0),
            ModuleFlags = BytecodeModuleFlags.CompactAosInstructions | BytecodeModuleFlags.HasJumpTablesSection | BytecodeModuleFlags.IsOptimized,
            Instructions = [.. insns],
            DenseIntJumpTables = [dense],
            SparseIntJumpTables = [sparse],
            StringJumpTables = [strTbl],
            StringConstants = [string.Empty, "alpha", "日本語"],
            Functions = [MakeFunc(0, "HUGE_SWITCH", 0, InsnCount, intRegs: 1, strRegs: 1)],
        };

        byte[] raw = BytecodeSerializer.Serialize(module);
        BytecodeModule seq = BytecodeSerializer.Deserialize(raw, new BytecodeReadOptions { MaxDecodeParallelism = 1 }, verify: true);
        BytecodeModule par = BytecodeSerializer.Deserialize(raw, new BytecodeReadOptions { MaxDecodeParallelism = 4 }, verify: true);

        Assert.Equal<int>(dense.RelTargets, par.DenseIntJumpTables[0].RelTargets);
        Assert.Equal<long>(sparse.Keys, par.SparseIntJumpTables[0].Keys);
        Assert.Equal<int>(sparse.RelTargets, par.SparseIntJumpTables[0].RelTargets);
        Assert.Equal<int>(strTbl.RelTargets, par.StringJumpTables[0].RelTargets);

        string fpOrig = SaveStateGameIdentity.ComputeModuleFingerprint(module);
        string fpSeq = SaveStateGameIdentity.ComputeModuleFingerprint(seq);
        string fpPar = SaveStateGameIdentity.ComputeModuleFingerprint(par);
        Assert.Equal(fpOrig, fpSeq);
        Assert.Equal(fpSeq, fpPar);
    }

    [Fact]
    public void WireFormat_RejectsMalformedJumpTables_Bombs_ZeroDelta_Overflow_TrailingGarbage_AndEnforcesSoftLimits()
    {
        int hardCallbackCalls = 0;
        var approvingOpts = new BytecodeReadOptions
        {
            SoftLimitApprovalCallback = _ => { hardCallbackCalls++; return true; },
        };

        // 1. Serialize guards for invalid tables
        var nonAscSparse = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            SparseIntJumpTables = [new SparseIntJumpTable(1, [10L, 10L], [1, 1])],
        };
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(nonAscSparse));

        var overflowDense = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            DenseIntJumpTables = [new DenseIntJumpTable(long.MaxValue, 1, [1, 1])],
        };
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(overflowDense));

        var mismatchStr = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 1, 0),
            StringConstants = ["a"],
            StringJumpTables = [new StringJumpTable(1, [0, 0], [1])],
        };
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(mismatchStr));

        // 2. Build a minimal flat (AoS16) 0-instruction module with a single SparseIntJumpTable([0, 1], [1, 1])
        //    so we know exact layout: [Header+Sizes+Opts+Replace] [jtLen] [dense=0, sparse=1, str=0, count=2, def=zz(1)=2, k0=zz(0)=0, diff=1, t0=2, t1=2]
        var baseMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            SparseIntJumpTables = [new SparseIntJumpTable(1, [0L, 1L], [1, 1])],
        };
        byte[] valid = BytecodeSerializer.Serialize(baseMod);
        ReadOnlySpan<byte> jtNeedle = [9, 0, 1, 0, 2, 2, 0, 1, 2, 2];
        int jtLenOffset = valid.AsSpan(BytecodeModuleHeader.SizeInBytes).IndexOf(jtNeedle);
        Assert.True(jtLenOffset >= 0, "Could not locate JumpTables section.");
        jtLenOffset += BytecodeModuleHeader.SizeInBytes;

        // 2a. Zero delta in SparseIntJumpTable (non-ascending key on wire) -> hard InvalidDataException
        {
            byte[] zeroDelta = [.. valid];
            zeroDelta[jtLenOffset + 7] = 0; // diff = 0
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(zeroDelta, approvingOpts));
        }

        // 2b. Trailing garbage byte inside JumpTables section -> hard InvalidDataException
        {
            byte[] trailing = new byte[valid.Length + 1];
            int secEnd = jtLenOffset + 1 + 9;
            Buffer.BlockCopy(valid, 0, trailing, 0, secEnd);
            trailing[jtLenOffset] = 10;
            trailing[secEnd] = 0x55;
            Buffer.BlockCopy(valid, secEnd, trailing, secEnd + 1, valid.Length - secEnd);
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(trailing, approvingOpts));
        }

        // 2c. Truncated JumpTables section (declared length 8 instead of 9) -> hard InvalidDataException
        {
            byte[] trunc = new byte[valid.Length - 1];
            Buffer.BlockCopy(valid, 0, trunc, 0, jtLenOffset + 9);
            trunc[jtLenOffset] = 8;
            Buffer.BlockCopy(valid, jtLenOffset + 10, trunc, jtLenOffset + 9, valid.Length - (jtLenOffset + 10));
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(trunc, approvingOpts));
        }

        // 2d. Bomb table count exceeding remaining section bytes -> hard InvalidDataException
        {
            byte[] bombCount = [.. valid];
            bombCount[jtLenOffset + 1] = 100; // denseCount = 100 in 9-byte section
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(bombCount, approvingOpts));
        }

        // 2e. SparseIntJumpTable key delta overflow past long.MaxValue (k0 = long.MaxValue, diff = 1)
        {
            byte[] maxKeyPayload = BuildSparsePayload(long.MaxValue, diff: 1UL);
            byte[] overflowWire = SpliceSection(valid, jtLenOffset, oldPayloadLen: 9, maxKeyPayload);
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(overflowWire, approvingOpts));
        }

        // 2f. DenseIntJumpTable wraparound on wire (minKey = long.MaxValue, count = 2)
        {
            byte[] denseWrapPayload = BuildDenseWrapPayload(long.MaxValue, count: 2);
            byte[] wrapWire = SpliceSection(valid, jtLenOffset, oldPayloadLen: 9, denseWrapPayload);
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(wrapWire, approvingOpts));
        }

        Assert.Equal(0, hardCallbackCalls);

        // 3. Soft limits (MaxJumpTableCount & MaxJumpTableEntryCount)
        var softMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions =
            [
                Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 0),
                Instruction.Simple(OpCode.ReturnVoid),
            ],
            DenseIntJumpTables =
            [
                new DenseIntJumpTable(0, 1, [1, 1, 1]),
                new DenseIntJumpTable(10, 1, [1, 1]),
            ],
            Functions = [MakeFunc(0, "SOFT", 0, 2, intRegs: 1, strRegs: 0)],
        };
        byte[] softBytes = BytecodeSerializer.Serialize(softMod);

        var tightOpts = new BytecodeReadOptions { MaxJumpTableCount = 1, MaxJumpTableEntryCount = 3 };
        var ex = Assert.Throws<ResourceLimitExceededException>(() => BytecodeSerializer.Deserialize(softBytes, tightOpts));
        Assert.Equal(ResourceLimitKind.BytecodeJumpTableCount, ex.Context.Kind);

        var seen = new List<ResourceLimitKind>();
        BytecodeModule approved = BytecodeSerializer.Deserialize(
            softBytes,
            tightOpts with
            {
                VerifyBytecode = true,
                SoftLimitApprovalCallback = ctx => { seen.Add(ctx.Kind); return true; },
            },
            verify: true);
        Assert.Equal(2, approved.DenseIntJumpTables.Length);
        Assert.Contains(ResourceLimitKind.BytecodeJumpTableCount, seen);
        Assert.Contains(ResourceLimitKind.BytecodeJumpTableEntryCount, seen);
    }

    [Fact]
    public void BytecodeVerifier_ValidatesJumpTables_RejectsMalformedAndRespectsIcfCache()
    {
        // Valid ICF shared body using Dense JumpTable + JumpTableStr
        Instruction[] sharedBody =
        [
            Instruction.Reg1(OpCode.JumpTable, a: 3, immediate: 0, aux: 0), // requires intRegs >= 4
            Instruction.Reg1(OpCode.JumpTableStr, a: 2, immediate: 0),      // requires strRegs >= 3
            Instruction.Simple(OpCode.ReturnVoid),
        ];
        var validDense = new DenseIntJumpTable(0, defaultRelPc: 1, [1, 2]);
        var validStr = new StringJumpTable(defaultRelPc: 1, [0, 1], [1, 1]);

        var icfValid = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(3, 2, 0, 2, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection | BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. sharedBody],
            DenseIntJumpTables = [validDense],
            StringJumpTables = [validStr],
            StringConstants = ["a", "b"],
            Functions =
            [
                MakeFunc(0, "C", 0, 3, intRegs: 4, strRegs: 3),
                MakeFunc(1, "A", 0, 3, intRegs: 4, strRegs: 3),
            ],
        };
        Assert.True(BytecodeVerifier.TryVerifyInternal(icfValid, BytecodeReadOptions.Default, out string? okErr, out int hits), okErr);
        Assert.Equal(1, hits);

        // Alias with insufficient StrRegisterCount for JumpTableStr MUST fail on cache hit!
        var icfBadStr = new BytecodeModule
        {
            Header = icfValid.Header,
            ModuleFlags = icfValid.ModuleFlags,
            Instructions = icfValid.Instructions,
            DenseIntJumpTables = icfValid.DenseIntJumpTables,
            StringJumpTables = icfValid.StringJumpTables,
            StringConstants = icfValid.StringConstants,
            Functions =
            [
                MakeFunc(0, "C", 0, 3, intRegs: 4, strRegs: 3),
                MakeFunc(1, "A_LOW_STR", 0, 3, intRegs: 4, strRegs: 2),
            ],
        };
        Assert.False(BytecodeVerifier.TryVerifyInternal(icfBadStr, BytecodeReadOptions.Default, out string? lowStrErr, out int lowHits));
        Assert.Equal(1, lowHits);
        Assert.Contains("StrRegisterCount", lowStrErr, StringComparison.Ordinal);

        // Reject structural / operand violations
        BytecodeModule[] invalidModules =
        [
            // Empty DenseIntJumpTable (count == 0)
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), dense: [new DenseIntJumpTable(0, 0, [])]),
            // DenseIntJumpTable Int64 wraparound (long.MaxValue - 1, count = 3)
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), dense: [new DenseIntJumpTable(long.MaxValue - 1, 0, [0, 0, 0])]),
            // SparseIntJumpTable non-ascending keys
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), sparse: [new SparseIntJumpTable(0, [5L, 5L], [0, 0])]),
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), sparse: [new SparseIntJumpTable(0, [10L, 5L], [0, 0])]),
            // SparseIntJumpTable mismatched lengths
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), sparse: [new SparseIntJumpTable(0, [1L, 2L], [0])]),
            // StringJumpTable duplicate Ordinal keys (distinct StringConstantIndices holding equal text "DUP"!)
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), strs: ["DUP", "DUP"], strTbls: [new StringJumpTable(0, [0, 1], [0, 0])]),
            // StringJumpTable OOB strIdx
            MakeSingleJumpMod(Instruction.Simple(OpCode.ReturnVoid), strs: ["only"], strTbls: [new StringJumpTable(0, [5], [0])]),
            // JumpTable Aux == 2
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 2), dense: [new DenseIntJumpTable(0, 0, [0])]),
            // JumpTable B != 0
            MakeSingleJumpMod(Instruction.Reg2(OpCode.JumpTable, 0, 1, immediate: 0, aux: 0), dense: [new DenseIntJumpTable(0, 0, [0])]),
            // JumpTable OOB dense table index
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTable, 0, immediate: 1, aux: 0), dense: [new DenseIntJumpTable(0, 0, [0])]),
            // JumpTable OOB sparse table index
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 1)),
            // JumpTable OOB target PC (rel = 1 on 1-insn func -> target 1 == fnEnd)
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 0), dense: [new DenseIntJumpTable(0, 0, [1])]),
            // JumpTable int.MaxValue rel overflow
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTable, 0, immediate: 0, aux: 0), dense: [new DenseIntJumpTable(0, int.MaxValue, [0])]),
            // JumpTableStr Aux != 0
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTableStr, 0, immediate: 0, aux: 1), strs: ["x"], strTbls: [new StringJumpTable(0, [0], [0])]),
            // JumpTableStr OOB DefaultRelPc (-1 -> target -1)
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTableStr, 0, immediate: 0), strs: ["x"], strTbls: [new StringJumpTable(-1, [0], [0])]),
            // JumpTableStr OOB table index
            MakeSingleJumpMod(Instruction.Reg1(OpCode.JumpTableStr, 0, immediate: 0)),
        ];

        for (int i = 0; i < invalidModules.Length; i++)
        {
            Assert.False(BytecodeVerifier.TryVerify(invalidModules[i], BytecodeReadOptions.Default, out _), $"Expected verifier rejection for invalidModules[{i}].");
        }
    }

    private static BytecodeModule MakeSingleJumpMod(
        Instruction insn,
        DenseIntJumpTable[]? dense = null,
        SparseIntJumpTable[]? sparse = null,
        StringJumpTable[]? strTbls = null,
        string[]? strs = null) =>
        new()
        {
            Header = BytecodeModuleHeader.Create(1, 1, 0, (uint)(strs?.Length ?? 0), 0),
            Instructions = [insn],
            DenseIntJumpTables = dense is null ? [] : [.. dense],
            SparseIntJumpTables = sparse is null ? [] : [.. sparse],
            StringJumpTables = strTbls is null ? [] : [.. strTbls],
            StringConstants = strs is null ? [] : [.. strs],
            Functions = [MakeFunc(0, "F", 0, 1, intRegs: 1, strRegs: 1)],
        };

    private static byte[] BuildSparsePayload(long key0, ulong diff)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0); // denseCount = 0
        ms.WriteByte(1); // sparseCount = 1
        ms.WriteByte(0); // strCount = 0
        ms.WriteByte(2); // count = 2
        ms.WriteByte(2); // defaultRelPc = zz(1)
        WriteVarUInt64(ms, unchecked((ulong)((key0 << 1) ^ (key0 >> 63))));
        WriteVarUInt64(ms, diff);
        ms.WriteByte(2); // rel[0] = 1
        ms.WriteByte(2); // rel[1] = 1
        return ms.ToArray();
    }

    private static byte[] BuildDenseWrapPayload(long minKey, uint count)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(1); // denseCount = 1
        ms.WriteByte(0); // sparseCount = 0
        ms.WriteByte(0); // strCount = 0
        WriteVarUInt64(ms, unchecked((ulong)((minKey << 1) ^ (minKey >> 63))));
        WriteVarUInt64(ms, count);
        ms.WriteByte(2); // defaultRelPc = 1
        for (uint i = 0; i < count; i++)
        {
            ms.WriteByte(2); // rel[i] = 1
        }

        return ms.ToArray();
    }

    private static byte[] SpliceSection(byte[] original, int lenByteOffset, int oldPayloadLen, byte[] newPayload)
    {
        Assert.True(newPayload.Length < 0x80);
        int oldEnd = lenByteOffset + 1 + oldPayloadLen;
        byte[] result = new byte[lenByteOffset + 1 + newPayload.Length + (original.Length - oldEnd)];
        Buffer.BlockCopy(original, 0, result, 0, lenByteOffset);
        result[lenByteOffset] = (byte)newPayload.Length;
        Buffer.BlockCopy(newPayload, 0, result, lenByteOffset + 1, newPayload.Length);
        Buffer.BlockCopy(original, oldEnd, result, lenByteOffset + 1 + newPayload.Length, original.Length - oldEnd);
        return result;
    }

    private static void WriteVarUInt64(Stream s, ulong value)
    {
        while (value >= 0x80UL)
        {
            s.WriteByte((byte)(value | 0x80UL));
            value >>= 7;
        }

        s.WriteByte((byte)value);
    }

    private static FunctionDescriptor MakeFunc(int id, string name, int entryPc, int insnCount, ushort intRegs, ushort strRegs) =>
        new(id, name, entryPc, insnCount, intRegs, strRegs, false, null, EventDirectiveFlags.None, [], []);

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
            if (available <= 0) return 0;
            int take = Math.Min(Math.Min(count, available), maxChunk);
            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
    }
}
