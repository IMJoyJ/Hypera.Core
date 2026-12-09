using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class Phase1CfgAndAdceTests
{
    private static CompilerOptions MakeOptions(
        BytecodeOptimizationProfile profile,
        bool adceElideBoundsChecks = false,
        bool skiaRealNumericProfile = false) =>
        new()
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = profile,
            AdceElideBoundsChecks = adceElideBoundsChecks,
            SkiaRealNumericProfile = skiaRealNumericProfile,
        };

    private static FunctionDescriptor GetFunction(BytecodeModule module, string name) =>
        module.Functions.First(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static ReadOnlySpan<Instruction> GetFunctionSlice(BytecodeModule module, string name)
    {
        FunctionDescriptor fn = GetFunction(module, name);
        return module.Instructions.AsSpan(fn.EntryPc, fn.InstructionCount);
    }

    private static (ModuleEmitBuilder Builder, UserFunctionSymbol Fn, Dictionary<string, int> ResolvedLabels) CreateSyntheticFunction(
        CompilerOptions options,
        Action<ModuleEmitBuilder> emitBody,
        int leadingInsns = 0)
    {
        var symbols = new SymbolTable(options);
        var builder = new ModuleEmitBuilder(symbols);
        for (int i = 0; i < leadingInsns; i++)
        {
            builder.Emit(Instruction.Simple(OpCode.ReturnVoid));
        }

        int entryPc = builder.CurrentPc;
        var fn = new UserFunctionSymbol
        {
            FunctionId = 0,
            Name = "SYNTH",
            HeaderSpan = SourceSpan.SingleLine(0, 1),
            FilePath = "ERB/SYNTH.ERB",
            DefinitionOrder = 0,
            IsEvent = false,
            IsSystem = false,
            PrivateVariables = new Dictionary<string, ResolvedVariable>(symbols.IdentifierComparer),
            DollarLabels = new Dictionary<string, int>(symbols.IdentifierComparer),
            DollarLabelSpans = new Dictionary<string, SourceSpan>(symbols.IdentifierComparer),
            EntryPc = entryPc,
            RestartBodyPc = entryPc,
        };

        emitBody(builder);
        return (builder, fn, new Dictionary<string, int>(symbols.IdentifierComparer));
    }

    [Fact]
    public void OpCodeTraits_ClassifiesPcImmediatesChasingAndTerminatorsAccurately()
    {
        OpCode[] expectedPcImmediate =
        [
            OpCode.Jump,
            OpCode.JumpIfTrue,
            OpCode.JumpIfFalse,
            OpCode.JumpIfCmpInt,
            OpCode.JumpIfCmpImm,
            OpCode.ForInit,
            OpCode.ForStep,
            OpCode.RepeatInit,
            OpCode.RepeatStep,
            OpCode.CatchEnter,
            OpCode.BeginDebugGuard,
        ];

        foreach (OpCode op in Enum.GetValues<OpCode>())
        {
            bool isPcImm = expectedPcImmediate.Contains(op);
            Assert.Equal(isPcImm, OpCodeTraits.HasPcImmediate(op));
            Assert.Equal(isPcImm && op != OpCode.BeginDebugGuard, OpCodeTraits.CanChaseJumpTarget(op));
        }

        Assert.False(OpCodeTraits.HasPcImmediate(OpCode.JumpTable));
        Assert.False(OpCodeTraits.CanChaseJumpTarget(OpCode.BeginDebugGuard));
        Assert.True(OpCodeTraits.CanChaseJumpTarget(OpCode.CatchEnter));

        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.Halt));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.Jump));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.JumpFunc));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.ReturnVoid));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.ReturnInt));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(OpCode.ReturnStr));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(OpCode.TryJumpFunc));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(OpCode.JumpFuncDynamic));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(OpCode.BeginSystemPhase));

        // SAVEGAME / LOADGAME resume on dialog cancellation, so they MUST NOT terminate fall-through!
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BeginSystemPhase, (int)SystemPhaseKind.SaveGame)));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BeginSystemPhase, (int)SystemPhaseKind.LoadGame)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BeginSystemPhase, (int)SystemPhaseKind.Quit)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BeginSystemPhase, (int)SystemPhaseKind.Shop)));

        // Non-try JUMPFORM terminates; TRYJUMPFORM (bit 16) can fall through.
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.JumpFuncDynamic, immediate: 0)));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.JumpFuncDynamic, immediate: 1 << 16)));

        // BuiltinInstruction THROW / QUIT / FORCE_QUIT / RESTART terminate; non-terminating instructions do not.
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.THROW)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.QUIT)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.FORCE_QUIT)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.QUIT_AND_RESTART)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.FORCE_QUIT_AND_RESTART)));
        Assert.True(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.RESTART)));
        Assert.False(OpCodeTraits.IsUnconditionalTerminator(Instruction.Simple(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.SKIPDISP)));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void StaticJumpCycle_TerminatesCompilationAndPreservesVmStepBudget(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @MAIN
            $A
            GOTO $B
            $B
            GOTO $A

            @CYCLE3
            GOTO $X
            $X
            GOTO $Y
            $Y
            GOTO $Z
            $Z
            GOTO $X
            """;

        CompilationResult res = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(profile));
        BytecodeVerifier.Verify(res.Module);

        FunctionDescriptor mainFn = GetFunction(res.Module, "MAIN");
        Assert.Equal(1, mainFn.InstructionCount);
        Instruction mainSelfJump = res.Module.Instructions[mainFn.EntryPc];
        Assert.Equal(OpCode.Jump, mainSelfJump.Op);
        Assert.Equal(mainFn.EntryPc, mainSelfJump.Immediate);

        FunctionDescriptor cycle3Fn = GetFunction(res.Module, "CYCLE3");
        Assert.Equal(1, cycle3Fn.InstructionCount);
        Instruction cycle3SelfJump = res.Module.Instructions[cycle3Fn.EntryPc];
        Assert.Equal(OpCode.Jump, cycle3SelfJump.Op);
        Assert.Equal(cycle3Fn.EntryPc, cycle3SelfJump.Immediate);

        // Executing against a finite step budget must yield cleanly (executed++ keeps ticking).
        var vfs = new CompilerMemoryVfs();
        var engine = new EmueraEngine(res.Module, vfs);
        engine.PushEntryFrame(mainFn);
        EngineStepStatus status = engine.Step(64);
        Assert.Equal(EngineStepStatus.Yielded, status);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void BeginDebugGuard_BeforeBackwardLoopJump_RecoversWhenAlwaysCaptureDebugPrintEnabled(BytecodeOptimizationProfile profile)
    {
        // DEBUGPRINTFORM is the very last line in WHILE, so its BeginDebugGuard.Immediate
        // lands directly on the WEND backward Jump. Pass B MUST NOT chase BeginDebugGuard.Immediate!
        const string erb = """
            @MAIN
            LOCAL:0 = 0
            LOCAL:1 = 0
            WHILE LOCAL:0 < 3
                LOCAL:0 += 1
                DEBUGPRINTFORM {1 / LOCAL:1}
            WEND
            A:0 = LOCAL:0
            """;

        CompilationResult res = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(profile));
        BytecodeVerifier.Verify(res.Module);

        FunctionDescriptor mainFn = GetFunction(res.Module, "MAIN");
        int guardCount = 0;
        for (int pc = mainFn.EntryPc; pc < mainFn.EntryPc + mainFn.InstructionCount; pc++)
        {
            Instruction insn = res.Module.Instructions[pc];
            if (insn.Op == OpCode.BeginDebugGuard)
            {
                guardCount++;
                Assert.True(
                    insn.Immediate > pc,
                    $"BeginDebugGuard at PC {pc} must keep an upper-bound Immediate > pc, got {insn.Immediate}.");
            }
        }

        Assert.Equal(1, guardCount);

        var engine = new EmueraEngine(res.Module, new CompilerMemoryVfs(), new RuntimeOptions { UseDebugCommand = false })
        {
            AlwaysCaptureDebugPrint = true,
        };
        var vars = (VariableStore)engine.Variables!;
        engine.PushEntryFrame(mainFn);
        EngineStepStatus status = engine.Step(100_000);
        Assert.Equal(EngineStepStatus.Completed, status);
        Assert.Null(engine.FaultException);
        Assert.True(vars.TryResolveSlot("A", out int aSlot));
        Assert.Equal(3L, vars.GetInt(aSlot, [0L]));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void GotoForm_DynamicJumpToLabelAfterReturn_RemainsReachableAndExecutes(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @MAIN
            LOCALS:0 = AFTER
            GOTOFORM %LOCALS:0%
            RETURN 1
            $AFTER
            A:0 = 42
            RETURN 42
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(profile));
        BytecodeVerifier.Verify(run.Compilation.Module);
        Assert.Equal(42L, run.GetInt("A", 0));
        Assert.Equal(42L, run.GetInt("RESULT", 0));

        if (profile != BytecodeOptimizationProfile.DebugUnoptimized)
        {
            // The unreachable RETURN 1 immediately after GOTOFORM's THROW must have been stripped.
            ReadOnlySpan<Instruction> slice = GetFunctionSlice(run.Compilation.Module, "MAIN");
            int returnCount = 0;
            for (int i = 0; i < slice.Length; i++)
            {
                if (slice[i].Op is OpCode.ReturnInt or OpCode.ReturnVoid)
                {
                    returnCount++;
                }
            }

            Assert.Equal(1, returnCount);
        }
    }

    [Fact]
    public void DeadEpilogueReturn_RemovedWhenUnreachable_KeptWhenTargetedByTrailingSifOrIf()
    {
        const string erb = """
            @ALWAYS_RET
            RETURN 7

            @ALWAYS_RETF
            #FUNCTION
            RETURNF 9

            @TRAILING_SIF
            SIF FLAG:0 == 1
                RETURN 1

            @TRAILING_IF
            IF FLAG:0 == 1
                RETURN 2
            ENDIF

            @SAVEGAME_FALLTHROUGH
            SAVEGAME
            A:0 = 99

            @MAIN
            FLAG:0 = 0
            CALL TRAILING_SIF
            A:1 = RESULT
            FLAG:0 = 1
            CALL TRAILING_SIF
            A:2 = RESULT
            FLAG:0 = 0
            CALL TRAILING_IF
            A:3 = RESULT
            FLAG:0 = 1
            CALL TRAILING_IF
            A:4 = RESULT
            CALL ALWAYS_RET
            A:5 = RESULT
            A:6 = ALWAYS_RETF()
            """;

        CompilationResult o0 = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        CompilationResult o1 = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        CompilationResult rel = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        BytecodeVerifier.Verify(o0.Module);
        BytecodeVerifier.Verify(o1.Module);
        BytecodeVerifier.Verify(rel.Module);

        // In O0, epilogue ReturnVoid is kept at the tail of ALWAYS_RET.
        Assert.Equal(OpCode.ReturnVoid, GetFunctionSlice(o0.Module, "ALWAYS_RET")[^1].Op);

        // In O1 and Release, dead trailing epilogues are removed for ALWAYS_RET and ALWAYS_RETF.
        foreach (BytecodeModule mod in new[] { o1.Module, rel.Module })
        {
            ReadOnlySpan<Instruction> retSlice = GetFunctionSlice(mod, "ALWAYS_RET");
            Assert.Equal(OpCode.ReturnInt, retSlice[^1].Op);
            Assert.DoesNotContain(retSlice.ToArray(), static i => i.Op == OpCode.ReturnVoid);

            ReadOnlySpan<Instruction> retfSlice = GetFunctionSlice(mod, "ALWAYS_RETF");
            Assert.Equal(1, retfSlice.ToArray().Count(static i => i.Op == OpCode.ReturnInt));

            // Trailing SIF and IF jump to the epilogue ReturnVoid, so it MUST be kept!
            Assert.Equal(OpCode.ReturnVoid, GetFunctionSlice(mod, "TRAILING_SIF")[^1].Op);
            Assert.Equal(OpCode.ReturnVoid, GetFunctionSlice(mod, "TRAILING_IF")[^1].Op);

            // Code after SAVEGAME (BeginSystemPhase SaveGame) MUST stay reachable!
            Instruction[] saveSlice = GetFunctionSlice(mod, "SAVEGAME_FALLTHROUGH").ToArray();
            Assert.Contains(saveSlice, static i => i.Op is OpCode.StoreStaticInt or OpCode.StoreStaticInt1D);
        }

        // End-to-end execution parity across all 3 profiles.
        foreach (BytecodeOptimizationProfile profile in new[]
        {
            BytecodeOptimizationProfile.DebugUnoptimized,
            BytecodeOptimizationProfile.DebugOptimized,
            BytecodeOptimizationProfile.Release,
        })
        {
            ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(profile));
            Assert.Equal(0L, run.GetInt("A", 1));
            Assert.Equal(1L, run.GetInt("A", 2));
            Assert.Equal(0L, run.GetInt("A", 3));
            Assert.Equal(2L, run.GetInt("A", 4));
            Assert.Equal(7L, run.GetInt("A", 5));
            Assert.Equal(9L, run.GetInt("A", 6));
        }
    }

    [Fact]
    public void LogicalNot_PlusJumpIf_FlipsDeadInt_PreservesReusedAndTarget_NeverFlipsReal()
    {
        CompilerOptions o1 = MakeOptions(BytecodeOptimizationProfile.DebugOptimized);

        // 1. Dead integer LogicalNot + JumpIfFalse -> JumpIfTrue with original src register.
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0: r0 = TARGET
                m.Emit(Instruction.Reg2(OpCode.LogicalNot, 1, 0));                 // pc 1: r1 = !r0
                m.Emit(Instruction.Reg1(OpCode.JumpIfFalse, 1, 4));                // pc 2: if !r1 goto 4
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 3: return r0
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 4: return
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.DoesNotContain(insns, static i => i.Op == OpCode.LogicalNot);
            Assert.Equal(OpCode.JumpIfTrue, insns[1].Op);
            Assert.Equal((ushort)0, insns[1].A);
            Assert.Equal(3, insns[1].Immediate);
        }

        // 2. Integer LogicalNot whose dst register is reused on the fall-through path -> NOT flipped.
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0
                m.Emit(Instruction.Reg2(OpCode.LogicalNot, 1, 0));                 // pc 1: r1 live at pc 3!
                m.Emit(Instruction.Reg1(OpCode.JumpIfFalse, 1, 4));                // pc 2
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 1));                     // pc 3: reads r1!
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 4
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Contains(insns, static i => i.Op == OpCode.LogicalNot);
            Assert.Equal(OpCode.JumpIfFalse, insns[2].Op);
            Assert.Equal((ushort)1, insns[2].A);
        }

        // 3. Integer LogicalNot whose dst register is reused on the TAKEN path -> NOT flipped.
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0
                m.Emit(Instruction.Reg2(OpCode.LogicalNot, 1, 0));                 // pc 1: r1 live at pc 4!
                m.Emit(Instruction.Reg1(OpCode.JumpIfTrue, 1, 4));                 // pc 2
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 3
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 1));                     // pc 4: reads r1!
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Contains(insns, static i => i.Op == OpCode.LogicalNot);
            Assert.Equal(OpCode.JumpIfTrue, insns[2].Op);
            Assert.Equal((ushort)1, insns[2].A);
        }

        // 4. JumpIfFalse at pc + 1 is itself a branch target -> NOT flipped.
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0
                m.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, 1, 1L));   // pc 1
                m.Emit(Instruction.Reg1(OpCode.JumpIfTrue, 0, 4));                 // pc 2: jumps directly to pc 4!
                m.Emit(Instruction.Reg2(OpCode.LogicalNot, 1, 0));                 // pc 3
                m.Emit(Instruction.Reg1(OpCode.JumpIfFalse, 1, 6));                // pc 4 (branch target!)
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 5
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 6
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Contains(insns, static i => i.Op == OpCode.LogicalNot);
        }

        // 5. LogicalNotReal with dead dst -> NEVER flipped (-0.0 IEEE-754 bit pattern is non-zero long!).
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0
                m.Emit(Instruction.Reg2(OpCode.LogicalNotReal, 1, 0));             // pc 1
                m.Emit(Instruction.Reg1(OpCode.JumpIfFalse, 1, 4));                // pc 2
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 3
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 4
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Contains(insns, static i => i.Op == OpCode.LogicalNotReal);
            Assert.Equal(OpCode.JumpIfFalse, insns[2].Op);
            Assert.Equal((ushort)1, insns[2].A);
        }

        // 6. End-to-end SkiaReal -0.0 semantics preserved across all three optimization profiles.
        const string realErb = """
            @MAIN
            LOCALF:1 = 0.0
            LOCALF:0 = -LOCALF:1
            IF !LOCALF:0
                A:0 = 1
            ELSE
                A:0 = 2
            ENDIF
            """;

        foreach (BytecodeOptimizationProfile profile in new[]
        {
            BytecodeOptimizationProfile.DebugUnoptimized,
            BytecodeOptimizationProfile.DebugOptimized,
            BytecodeOptimizationProfile.Release,
        })
        {
            ExecutedRun run = CompilerTestHarness.CompileAndRun(
                realErb,
                options: MakeOptions(profile, skiaRealNumericProfile: true));
            BytecodeVerifier.Verify(run.Compilation.Module);
            Assert.Equal(1L, run.GetInt("A", 0));
        }
    }

    [Fact]
    public void Peephole_JumpIfToPlus2FollowedByJump_FlipsOnlyWhenNextIsNotBranchTarget()
    {
        CompilerOptions o1 = MakeOptions(BytecodeOptimizationProfile.DebugOptimized);

        // Next instruction is NOT a target -> flip JumpIfTrue (pc+2); Jump T to JumpIfFalse T.
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 0
                m.Emit(Instruction.Reg1(OpCode.JumpIfTrue, 0, 3));                 // pc 1
                m.Emit(Instruction.Simple(OpCode.Jump, 4));                        // pc 2 (not a target)
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 3
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 4
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 1, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Equal(4, insns.Length);
            Assert.Equal(OpCode.JumpIfFalse, insns[1].Op);
            Assert.Equal(3, insns[1].Immediate);
        }

        // Next instruction IS a BeginDebugGuard upper bound -> MUST NOT flip/remove pc + 1!
        {
            (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
            {
                m.Emit(Instruction.Simple(OpCode.BeginDebugGuard, 3, aux: 0));     // pc 0 -> endPc = 3
                m.Emit(Instruction.Reg1(OpCode.LoadStaticInt, 0, m.TargetSlotId)); // pc 1
                m.Emit(Instruction.Reg1(OpCode.JumpIfTrue, 0, 4));                 // pc 2 -> 4
                m.Emit(Instruction.Simple(OpCode.Jump, 5));                        // pc 3 (BeginDebugGuard endPc!)
                m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 4
                m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 5
            });

            BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 1, strRegCount: 1);
            ImmutableArray<Instruction> insns = b.ToInstructionArray();
            Assert.Equal(OpCode.BeginDebugGuard, insns[0].Op);
            Assert.Equal(3, insns[0].Immediate);
            Assert.Equal(OpCode.Jump, insns[3].Op);
        }
    }

    [Fact]
    public void Tier1Adce_DeletesEmptyPureStaticIfAndSelectCase_InOptimizedProfilesOnly()
    {
        const string erb = """
            @EMPTY_IF
            IF FLAG:0 == 1
            ENDIF

            @EMPTY_SELECT
            SELECTCASE FLAG:0
                CASE 1
                CASE 2, 3
                CASEELSE
            ENDSELECT

            @MAIN
            CALL EMPTY_IF
            CALL EMPTY_SELECT
            """;

        CompilationResult o0 = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        CompilationResult o1 = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        CompilationResult rel = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        BytecodeVerifier.Verify(o0.Module);
        BytecodeVerifier.Verify(o1.Module);
        BytecodeVerifier.Verify(rel.Module);

        // DebugUnoptimized skips all passes.
        Assert.True(GetFunction(o0.Module, "EMPTY_IF").InstructionCount > 1);
        Assert.True(GetFunction(o0.Module, "EMPTY_SELECT").InstructionCount > 1);

        // DebugOptimized and Release collapse both empty pure static blocks to a single ReturnVoid.
        foreach (BytecodeModule mod in new[] { o1.Module, rel.Module })
        {
            ReadOnlySpan<Instruction> ifSlice = GetFunctionSlice(mod, "EMPTY_IF");
            Assert.Equal(1, ifSlice.Length);
            Assert.Equal(OpCode.ReturnVoid, ifSlice[0].Op);

            ReadOnlySpan<Instruction> selSlice = GetFunctionSlice(mod, "EMPTY_SELECT");
            Assert.Equal(1, selSlice.Length);
            Assert.Equal(OpCode.ReturnVoid, selSlice[0].Op);
        }
    }

    [Fact]
    public void Adce_NeverRemovesRandOrDivByZero_EvenWhenTier3Enabled()
    {
        const string randErb = """
            @MAIN
            RANDOMIZE 12345
            IF RAND:10 == 0
            ENDIF
            A:0 = RAND:1000000
            """;

        ExecutedRun o0Run = CompilerTestHarness.CompileAndRun(
            randErb,
            options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun relTier3Run = CompilerTestHarness.CompileAndRun(
            randErb,
            options: MakeOptions(BytecodeOptimizationProfile.Release, adceElideBoundsChecks: true));

        Assert.Equal(o0Run.GetInt("A", 0), relTier3Run.GetInt("A", 0));

        const string divErb = """
            @MAIN
            LOCAL:0 = 0
            IF (1 / LOCAL:0) == 1
            ENDIF
            """;

        Assert.Throws<DivideByZeroException>(() =>
            CompilerTestHarness.CompileAndRun(
                divErb,
                options: MakeOptions(BytecodeOptimizationProfile.Release, adceElideBoundsChecks: true)));
    }

    [Fact]
    public void Tier2Adce_Release_CollapsesMultiBranchEmptyCharaIf_CanonicalizesGuard_AndStillThrowsWhenTargetNegativeOne()
    {
        const string erb = """
            @KOJO_A
            IF TALENT:恋慕 || TALENT:服従
            ELSEIF CFLAG:3 >= 300
            ELSEIF ABL:0 > 5
            ENDIF

            @KOJO_B
            IF CFLAG:10 == 1
            ELSEIF EXP:2 >= 50
            ENDIF

            @KOJO_DEEP
            IF TALENT:0
            ELSEIF TALENT:1
            ELSEIF TALENT:2
            ELSEIF TALENT:3
            ELSEIF TALENT:4
            ELSEIF TALENT:5
            ELSEIF TALENT:6
            ELSEIF TALENT:7
            ELSEIF TALENT:8
            ELSEIF TALENT:9
            ELSEIF TALENT:10
            ELSEIF TALENT:11
            ELSEIF TALENT:12
            ELSEIF TALENT:13
            ELSEIF TALENT:14
            ENDIF

            @MAIN_OOB
            TARGET = -1
            CALL KOJO_A

            @MAIN_OK
            ADDVOIDCHARA
            TARGET = 0
            CALL KOJO_A
            CALL KOJO_DEEP
            A:0 = 123
            """;

        CompilerMemoryVfs MakeVfs() => new CompilerMemoryVfs()
            .AddFile("CSV/Talent.csv", "3,恋慕\n5,服従\n")
            .AddFile("ERB/MAIN.ERB", erb);

        CompilationResult rel = CompilerTestHarness.Compile(MakeVfs(), MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeVerifier.Verify(rel.Module);

        // KOJO_A, KOJO_B, and 15-branch KOJO_DEEP must all collapse to the exact same canonical 2-instruction v4 body:
        // LoadCharaInt1DImm r0, 0, 0, NO (aux: PackCharaAux(1, Target)); ReturnVoid.
        Instruction[] kojoA = GetFunctionSlice(rel.Module, "KOJO_A").ToArray();
        Instruction[] kojoB = GetFunctionSlice(rel.Module, "KOJO_B").ToArray();
        Instruction[] kojoDeep = GetFunctionSlice(rel.Module, "KOJO_DEEP").ToArray();

        Assert.Equal(2, kojoA.Length);
        Assert.Equal(OpCode.LoadCharaInt1DImm, kojoA[0].Op);
        Assert.Equal((ushort)0, kojoA[0].A);
        Assert.Equal((ushort)0, kojoA[0].B);
        Assert.Equal((ushort)0, kojoA[0].C);
        Assert.Equal(BytecodeAbi.PackCharaAux(1, ImplicitCharaKind.Target), kojoA[0].Aux);
        Assert.Equal(OpCode.ReturnVoid, kojoA[1].Op);

        Assert.Equal<Instruction>(kojoA, kojoB);
        Assert.Equal<Instruction>(kojoA, kojoDeep);

        // No ERA1901 diagnostic in Tier 2 Release (bounds check is preserved!).
        Assert.DoesNotContain(rel.Diagnostics, static d => d.Code == "ERA1901");

        // Running with TARGET == -1 MUST still throw ArgumentOutOfRangeException!
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CompilerTestHarness.CompileAndRunVfs(MakeVfs(), entryFunctionName: "MAIN_OOB", options: MakeOptions(BytecodeOptimizationProfile.Release)));

        // Running with a valid character succeeds cleanly.
        ExecutedRun okRun = CompilerTestHarness.CompileAndRunVfs(MakeVfs(), entryFunctionName: "MAIN_OK", options: MakeOptions(BytecodeOptimizationProfile.Release));
        Assert.Equal(123L, okRun.GetInt("A", 0));

        // DebugOptimized (Tier 1 only) also preserves OOB exception and does NOT run Tier 2 canonical collapse.
        CompilationResult o1 = CompilerTestHarness.Compile(MakeVfs(), MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        Assert.True(GetFunction(o1.Module, "KOJO_A").InstructionCount > 3);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CompilerTestHarness.CompileAndRunVfs(MakeVfs(), entryFunctionName: "MAIN_OOB", options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized)));
    }

    [Fact]
    public void Tier2Adce_Release_InvalidatesValidCharaMaskOnLoopBackEdgeMutation()
    {
        const string erb = """
            @MAIN
            ADDVOIDCHARA
            TARGET = 0
            IF TALENT:0
            ENDIF
            $LOOP
            IF TALENT:1
            ENDIF
            TARGET = -1
            GOTO $LOOP
            """;

        // Iteration 1 passes with TARGET == 0; TARGET becomes -1; iteration 2 MUST throw OOB!
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release)));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void Tier2Adce_DoesNotDeleteEmptyCaseBeforeSideEffectingCase(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @BUMP_FLAG
            #FUNCTION
            FLAG:0 += 1
            RETURNF 2

            @TEST_WITH_BODY, ARG:0
            SELECTCASE ARG:0
                CASE 1
                CASE BUMP_FLAG()
                    FLAG:1 += 1
            ENDSELECT

            @TEST_EMPTY_BODY, ARG:0
            SELECTCASE ARG:0
                CASE 1
                CASE BUMP_FLAG()
            ENDSELECT

            @MAIN
            FLAG:0 = 0
            FLAG:1 = 0
            CALL TEST_WITH_BODY, 1
            A:0 = FLAG:0
            A:1 = FLAG:1

            CALL TEST_WITH_BODY, 2
            A:2 = FLAG:0
            A:3 = FLAG:1

            CALL TEST_EMPTY_BODY, 1
            A:4 = FLAG:0

            CALL TEST_EMPTY_BODY, 2
            A:5 = FLAG:0
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(profile));
        BytecodeVerifier.Verify(run.Compilation.Module);

        Assert.Equal(0L, run.GetInt("A", 0)); // CASE 1 matched -> BUMP_FLAG() skipped!
        Assert.Equal(0L, run.GetInt("A", 1));
        Assert.Equal(1L, run.GetInt("A", 2)); // CASE 2 matched -> BUMP_FLAG() ran!
        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Equal(1L, run.GetInt("A", 4)); // Empty CASE 1 still guards empty CASE BUMP_FLAG()!
        Assert.Equal(2L, run.GetInt("A", 5));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void Tier2Adce_PreservesConditionallyReachedUnvalidatedElseIfChara(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @CHECK_COND, ARG:0
            ADDVOIDCHARA
            TARGET = 0
            MASTER = -1
            TALENT:TARGET:0 = ARG:0
            IF TALENT:TARGET:0
            ELSEIF TALENT:MASTER:0
            ENDIF
            A:0 = 77

            @MAIN_TAKEN
            CALL CHECK_COND, 1

            @MAIN_FALLTHROUGH
            CALL CHECK_COND, 0
            """;

        // When TALENT:TARGET:0 != 0, ELSEIF TALENT:MASTER:0 is skipped -> MUST NOT throw even though MASTER == -1!
        ExecutedRun taken = CompilerTestHarness.CompileAndRun(
            erb,
            entryFunctionName: "MAIN_TAKEN",
            options: MakeOptions(profile));
        BytecodeVerifier.Verify(taken.Compilation.Module);
        Assert.Equal(77L, taken.GetInt("A", 0));

        // When TALENT:TARGET:0 == 0, ELSEIF TALENT:MASTER:0 runs -> MUST throw ArgumentOutOfRangeException!
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CompilerTestHarness.CompileAndRun(
                erb,
                entryFunctionName: "MAIN_FALLTHROUGH",
                options: MakeOptions(profile)));
    }

    [Fact]
    public void Tier3Adce_ElidesEmptyCharaIfWithoutThrowing_AndEmitsSingleEra1901SummaryInfo()
    {
        const string erb = """
            @EMPTY_CHARA
            IF TALENT:0
            ENDIF

            @EMPTY_DYN_STATIC
            IF FLAG:(A:1) == 1
            ENDIF

            @MAIN
            TARGET = -1
            A:1 = -5
            CALL EMPTY_CHARA
            CALL EMPTY_DYN_STATIC
            A:0 = 55
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: MakeOptions(BytecodeOptimizationProfile.Release, adceElideBoundsChecks: true));
        BytecodeVerifier.Verify(run.Compilation.Module);

        Assert.Equal(55L, run.GetInt("A", 0));
        Assert.Equal(1, GetFunction(run.Compilation.Module, "EMPTY_CHARA").InstructionCount);
        Assert.Equal(1, GetFunction(run.Compilation.Module, "EMPTY_DYN_STATIC").InstructionCount);

        Diagnostic[] era1901 = run.Compilation.Diagnostics.Where(static d => d.Code == "ERA1901").ToArray();
        Assert.Single(era1901);
        Assert.Equal(DiagnosticSeverity.Info, era1901[0].Severity);

        // Pure Tier-1 elimination must NOT emit a spurious ERA1901 diagnostic even when AdceElideBoundsChecks is true.
        const string tier1OnlyErb = """
            @MAIN
            IF FLAG:0 == 1
            ENDIF
            """;
        CompilationResult tier1Res = CompilerTestHarness.CompileSingleErb(
            tier1OnlyErb,
            options: MakeOptions(BytecodeOptimizationProfile.Release, adceElideBoundsChecks: true));
        Assert.DoesNotContain(tier1Res.Diagnostics, static d => d.Code == "ERA1901");
    }

    [Fact]
    public void DebugOptimized_SourceMapRemapping_PreservesAccurateLinesAndCoalescesAdjacentRuns()
    {
        const string erb = "@MAIN\n" +
                           "IF FLAG:0 == 1\n" +
                           "ENDIF\n" +
                           "A:0 = 10\n" +
                           "GOTO $DONE\n" +
                           "A:2 = 999\n" +
                           "$DONE\n" +
                           "A:1 = 20\n" +
                           "RETURN 1\n";

        CompilationResult res = CompilerTestHarness.CompileSingleErb(
            erb,
            options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        BytecodeVerifier.Verify(res.Module);

        SourceMap map = res.Module.SourceMap;
        for (int i = 0; i < map.Runs.Count; i++)
        {
            Assert.InRange(map.Runs[i].StartPc, 0, res.Module.Instructions.Length - 1);
            if (i > 0)
            {
                Assert.True(map.Runs[i].StartPc > map.Runs[i - 1].StartPc);
                Assert.False(
                    map.Runs[i].FileId == map.Runs[i - 1].FileId && map.Runs[i].LineNo == map.Runs[i - 1].LineNo,
                    "Adjacent SourceMap runs with identical (FileId, LineNo) should be coalesced.");
            }
        }

        FunctionDescriptor mainFn = GetFunction(res.Module, "MAIN");
        var storeLines = new List<int>();
        for (int pc = mainFn.EntryPc; pc < mainFn.EntryPc + mainFn.InstructionCount; pc++)
        {
            if (res.Module.Instructions[pc].Op is OpCode.StoreStaticInt or OpCode.StoreStaticInt1D or OpCode.StoreStaticInt1DImm)
            {
                Assert.True(map.TryLookup(pc, out SourceLocation loc));
                storeLines.Add(loc.LineNo);
            }
        }

        Assert.Equal(new[] { 4, 8 }, storeLines);
    }

    [Fact]
    public void CatchEnter_ChasesJumpChain_AndPreservesLiveRegisterAcrossTryCallMiss()
    {
        CompilerOptions o1 = MakeOptions(BytecodeOptimizationProfile.DebugOptimized);

        // Register r0 is written between CatchEnter and TryCall, and read only at the CATCH target.
        // Backward liveness MUST propagate r0 from CATCH through TryCall so LoadIntImm r0, 42 is NOT deleted!
        (ModuleEmitBuilder b, UserFunctionSymbol fn, Dictionary<string, int> labels) = CreateSyntheticFunction(o1, m =>
        {
            m.Emit(Instruction.Simple(OpCode.CatchEnter, 4));                  // pc 0 -> pc 4 (pure Jump to pc 5)
            m.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 42L));  // pc 1: MUST survive!
            m.Emit(Instruction.Reg4(OpCode.TryCall, 1, 0, 0, 0, immediate: -1)); // pc 2: misses -> jumps to catch
            m.Emit(Instruction.Simple(OpCode.ReturnVoid));                     // pc 3
            m.Emit(Instruction.Simple(OpCode.Jump, 5));                        // pc 4: pure jump chain
            m.Emit(Instruction.Reg1(OpCode.ReturnInt, 0));                     // pc 5: CATCH reads r0!
        });

        BytecodeCfgOptimizer.OptimizeFunction(b, fn, [], labels, intRegCount: 2, strRegCount: 1);
        ImmutableArray<Instruction> insns = b.ToInstructionArray();

        Assert.Equal(OpCode.CatchEnter, insns[0].Op);
        Assert.Equal(OpCode.ReturnInt, insns[insns[0].Immediate].Op); // chased past the pure Jump!
        Assert.Contains(insns, static i => i.Op == OpCode.LoadIntImm && i.A == 0 && i.WideImmediate == 42L);
    }

    [Fact]
    public void SpilledCallArgs_OverSevenArguments_StayLiveUnderReleaseAdce()
    {
        const string erb = """
            @SUM10, ARG:0, ARG:1, ARG:2, ARG:3, ARG:4, ARG:5, ARG:6, ARG:7, ARG:8, ARG:9
            #FUNCTION
            RETURNF ARG:0 + ARG:1 + ARG:2 + ARG:3 + ARG:4 + ARG:5 + ARG:6 + ARG:7 + ARG:8 + ARG:9

            @MAIN
            A:0 = SUM10(1, 2, 3, 4, 5, 6, 7, 8, 9, 10)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeVerifier.Verify(run.Compilation.Module);
        Assert.Equal(55L, run.GetInt("A", 0));
    }

    [Fact]
    public void MalformedFunction_WithUnpatchedJumpAndThrowOnErrorFalse_SkipsOptimizerSafely()
    {
        const string erb = """
            @FIRST
            A:0 = 1

            @BROKEN
            GOTO $DOES_NOT_EXIST
            RETURN 1
            """;

        CompilationResult res = CompilerTestHarness.CompileSingleErb(
            erb,
            options: MakeOptions(BytecodeOptimizationProfile.Release),
            throwOnError: false);

        Assert.Contains(res.Diagnostics, static d => d.Code == "ERA1601" && d.Severity == DiagnosticSeverity.Error);
    }
}
