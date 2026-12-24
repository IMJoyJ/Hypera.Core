using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class DynamicCallByRefTests
{
    public static IEnumerable<object[]> AllProfiles()
    {
        yield return [BytecodeOptimizationProfile.DebugUnoptimized];
        yield return [BytecodeOptimizationProfile.DebugOptimized];
        yield return [BytecodeOptimizationProfile.Release];
    }

    private static CompilerOptions MakeOptions(BytecodeOptimizationProfile profile) =>
        new()
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = profile,
        };

    private static long GetInt1D(VariableStore vars, string name, int index = 0)
    {
        Assert.True(vars.TryResolveSlot(name, out int slot), $"Missing variable '{name}'.");
        return vars.GetInt(slot, [index]);
    }

    private static string GetStr1D(VariableStore vars, string name, int index = 0)
    {
        Assert.True(vars.TryResolveSlot(name, out int slot), $"Missing variable '{name}'.");
        return vars.GetStr(slot, [index]);
    }

    private static (EmueraEngine Engine, VariableStore Vars) RoundTripAndRun(
        CompilationResult compiled,
        string entryFunctionName = "MAIN",
        bool expectFault = false)
    {
        BytecodeVerifier.Verify(compiled.Module);
        byte[] bytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule reloaded = BytecodeSerializer.Deserialize(bytes);
        BytecodeVerifier.Verify(reloaded);

        var engine = new EmueraEngine(reloaded, new CompilerMemoryVfs()) { Language = "en" };
        var vars = (VariableStore)engine.Variables!;
        foreach (VariableSlotDescriptor desc in reloaded.StaticVariables)
        {
            if (desc.IsCharaData || desc.SlotId < 0)
            {
                continue;
            }

            if (desc.ValueKind != VariableValueKind.Str && !desc.DefaultIntValues.IsDefaultOrEmpty)
            {
                VariableSlotStorage slot = vars.GetSlotOrThrow(desc.SlotId);
                for (int i = 0; i < desc.DefaultIntValues.Length && i < slot.IntData!.Length; i++)
                {
                    slot.IntData[i] = desc.DefaultIntValues[i];
                }
            }
            else if (desc.ValueKind == VariableValueKind.Str && !desc.DefaultStrValues.IsDefaultOrEmpty)
            {
                VariableSlotStorage slot = vars.GetSlotOrThrow(desc.SlotId);
                for (int i = 0; i < desc.DefaultStrValues.Length && i < slot.StrData!.Length; i++)
                {
                    slot.StrData[i] = desc.DefaultStrValues[i];
                }
            }
        }

        FunctionDescriptor entry = reloaded.Functions.First(f => f.Name.Equals(entryFunctionName, StringComparison.OrdinalIgnoreCase));
        engine.PushEntryFrame(entry);

        EngineStepStatus st = EngineStepStatus.Running;
        for (int i = 0; i < 200 && st == EngineStepStatus.Running; i++)
        {
            st = engine.Step(100_000);
        }

        if (!expectFault)
        {
            Assert.True(st == EngineStepStatus.Completed, $"Expected Completed, got {st}: {engine.FaultException}");
        }

        return (engine, vars);
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void CallFormAndCallFormF_PassLocalLocalsDimMultiDimDynamicRefPassthroughAndChara(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @FILL_METHOD_2(SHIP_ID, PROP_ID, RVALUE)
            #FUNCTION
            #DIM SHIP_ID
            #DIM PROP_ID
            #DIM REF RVALUE
            RVALUE:0 = SHIP_ID * 100 + PROP_ID
            RVALUE:1 = RVALUE:0 + 7
            RETURNF 1

            @EQUIP_WRAPPER(EQUIP_ID, PROP_ID, SHIP_ID)
            #FUNCTION
            #DIM EQUIP_ID
            #DIM PROP_ID
            #DIM SHIP_ID
            VARSET LOCAL
            CALLFORMF FILL_METHOD_{EQUIP_ID}(SHIP_ID, PROP_ID, LOCAL)
            RETURNF LOCAL:0 * 1000 + LOCAL:1

            @WRITE_STR_1(OUT_S)
            #DIMS REF OUT_S
            OUT_S:0 '= "hello"
            OUT_S:1 '= "world"
            RETURN

            @WRITE_2D_1(MAT)
            #DIM REF MAT, ,
            MAT:1:2 = 777
            RETURN

            @WRITE_3D_1(CUBE)
            #DIM REF CUBE, , ,
            CUBE:1:0:1 = 888
            RETURN

            @WRITE_STR_2D_1(SGRID)
            #DIMS REF SGRID, ,
            SGRID:1:1 '= "grid-ok"
            RETURN

            @WRITE_DYN_1(D_ARR)
            #DIM REF D_ARR
            D_ARR:2 = 456
            RETURN

            @FORWARD_REF(X, PASS_ARR, PASS_MAT)
            #DIM X
            #DIM REF PASS_ARR
            #DIM REF PASS_MAT, ,
            CALLFORM WRITE_DYN_{X}, PASS_ARR
            CALLFORM WRITE_2D_{X}, PASS_MAT
            RETURN

            @NEXT_CID()
            #FUNCTION
            A:20 += 1
            RETURNF A:20 - 1

            @WRITE_CHARA_1(C_ARR)
            #DIM REF C_ARR
            C_ARR:4 = 999
            RETURN

            @MAIN
            #DIM MAT2D, 3, 4
            #DIM CUBE3D, 2, 2, 2
            #DIMS SGRID2D, 2, 2
            #DIM DYNAMIC DYN_ARR, 5
            ADDVOIDCHARA
            ADDVOIDCHARA
            TARGET = 0

            A:0 = EQUIP_WRAPPER(2, 5, 3)

            LOCAL = 1
            CALLFORM WRITE_STR_{LOCAL}, LOCALS
            STR:0 '= LOCALS:0
            STR:1 '= LOCALS:1

            CALLFORM WRITE_2D_{LOCAL}, MAT2D
            A:1 = MAT2D:1:2

            CALLFORM WRITE_3D_{LOCAL}, CUBE3D
            A:2 = CUBE3D:1:0:1

            CALLFORM WRITE_STR_2D_{LOCAL}, SGRID2D
            STR:2 '= SGRID2D:1:1

            CALLFORM WRITE_DYN_{LOCAL}, DYN_ARR
            A:3 = DYN_ARR:2

            DYN_ARR:2 = 0
            MAT2D:1:2 = 0
            CALL FORWARD_REF, 1, DYN_ARR, MAT2D
            A:4 = DYN_ARR:2
            A:5 = MAT2D:1:2

            ; Dynamic chara subscript with side effect must evaluate NEXT_CID() exactly ONCE (returning 0 -> chara 0, A:20 == 1)
            A:20 = 0
            CFLAG:0:4 = 11
            CFLAG:1:4 = 22
            CALLFORM WRITE_CHARA_{LOCAL}, CFLAG:(NEXT_CID()):4
            A:6 = CFLAG:0:4
            A:7 = CFLAG:1:4
            A:8 = A:20

            ; Explicit constant chara index 1 -> writes CFLAG:1:4
            CALLFORM WRITE_CHARA_{LOCAL}, CFLAG:1:4
            A:9 = CFLAG:1:4
            RETURN
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(profile));
        var (_, vars) = RoundTripAndRun(compiled);

        Assert.Equal(305312L, GetInt1D(vars, "A", 0));
        Assert.Equal("hello", GetStr1D(vars, "STR", 0));
        Assert.Equal("world", GetStr1D(vars, "STR", 1));
        Assert.Equal(777L, GetInt1D(vars, "A", 1));
        Assert.Equal(888L, GetInt1D(vars, "A", 2));
        Assert.Equal("grid-ok", GetStr1D(vars, "STR", 2));
        Assert.Equal(456L, GetInt1D(vars, "A", 3));
        Assert.Equal(456L, GetInt1D(vars, "A", 4));
        Assert.Equal(777L, GetInt1D(vars, "A", 5));
        Assert.Equal(999L, GetInt1D(vars, "A", 6));
        Assert.Equal(22L, GetInt1D(vars, "A", 7));
        Assert.Equal(1L, GetInt1D(vars, "A", 8));
        Assert.Equal(999L, GetInt1D(vars, "A", 9));
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void DynamicCall_DualValueAndByRef_PreservesLeftToRightValueSnapshot(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @BUMP_AND_GET(X)
            #FUNCTION
            #DIM REF X
            X:0 += 50
            RETURNF X:0

            @TARGET_0(VAL, SECOND)
            #DIM VAL
            #DIM SECOND
            A:0 = VAL
            A:1 = SECOND
            RETURN

            @TARGET_1(R_VAL, SECOND)
            #DIM REF R_VAL
            #DIM SECOND
            A:2 = R_VAL:0
            R_VAL:0 = SECOND + 5
            RETURN

            @CALLER(MODE)
            #DIM MODE
            #DIM NUM, 2
            NUM:0 = 10
            ; First arg NUM is evaluated BEFORE second arg BUMP_AND_GET(NUM) mutates NUM:0 from 10 to 60!
            ; Value target (MODE=0) must receive snapshot 10; ByRef target (MODE=1) aliases live NUM (60) and writes 65!
            CALLFORM TARGET_{MODE}, NUM, BUMP_AND_GET(NUM)
            RETURN NUM:0

            @MAIN
            CALL CALLER, 0
            A:3 = RESULT
            CALL CALLER, 1
            A:4 = RESULT
            RETURN
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(profile));
        var (_, vars) = RoundTripAndRun(compiled);

        Assert.Equal(10L, GetInt1D(vars, "A", 0));
        Assert.Equal(60L, GetInt1D(vars, "A", 1));
        Assert.Equal(60L, GetInt1D(vars, "A", 2));
        Assert.Equal(60L, GetInt1D(vars, "A", 3));
        Assert.Equal(65L, GetInt1D(vars, "A", 4));
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void DynamicCall_SpilledArgsAndPass4Pruning_TryCallListAndJumpFormWorkEndToEnd(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @SPILLED_9(P0, P1, P2, P3, P4, P5, P6, P7, R_OUT)
            #DIM P0
            #DIM P1
            #DIM P2
            #DIM P3
            #DIM P4
            #DIM P5
            #DIM P6
            #DIM P7
            #DIM REF R_OUT
            R_OUT:0 = P0 + P1 + P2 + P3 + P4 + P5 + P6 + P7
            RETURN

            @ONLY_DYN_BYREF_CALLER
            ; LOCAL is ONLY passed via dynamic CALLFORM with >7 args (spilled tag + ref window) and branching arg!
            A:10 = 1
            A:11 = 1
            CALLFORM SPILLED_{9}, 1, 2, 3, 4, 5, 6, 7, (A:10 && A:11), LOCAL
            A:0 = GETVAR("LOCAL@ONLY_DYN_BYREF_CALLER:0")
            RETURN

            @LIST_TARGET(R)
            #DIM REF R
            R:0 = 321
            RETURN

            @JUMP_TARGET(R)
            #DIM REF R
            R:1 = 654
            RETURN

            @JUMP_CALLER(R)
            #DIM REF R
            #DIMS DST = "JUMP_TARGET"
            JUMPFORM %DST%, R

            @EMPTY_UNUSED_1
            PRINTL a
            RETURN

            @EMPTY_UNUSED_2
            PRINTL b
            RETURN

            @MAIN
            #DIM BUF, 4
            CALL ONLY_DYN_BYREF_CALLER
            TRYCALLLIST
                FUNC MISSING_FN, BUF
                FUNC LIST_TARGET, BUF
            ENDFUNC
            A:1 = BUF:0
            CALL JUMP_CALLER, BUF
            A:2 = BUF:1
            RETURN
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(profile));
        if (profile == BytecodeOptimizationProfile.Release)
        {
            Assert.True((compiled.Module.ModuleFlags & BytecodeModuleFlags.PrunedDefaultFunctionStatics) != 0);
            Assert.DoesNotContain(compiled.Module.StaticVariables, v => v.Name.EndsWith("@EMPTY_UNUSED_1", StringComparison.Ordinal));
        }

        var (_, vars) = RoundTripAndRun(compiled);

        Assert.Equal(29L, GetInt1D(vars, "A", 0));
        Assert.Equal(321L, GetInt1D(vars, "A", 1));
        Assert.Equal(654L, GetInt1D(vars, "A", 2));
    }

    [Theory]
    [InlineData("LITERAL_TO_REF", "Missing by-reference argument")]
    [InlineData("CONST_TO_REF", "Missing by-reference argument")]
    [InlineData("RANK_MISMATCH", "dimension")]
    [InlineData("KIND_MISMATCH", "Cannot bind")]
    [InlineData("BARE_2D_TO_VALUE", "Cannot pass bare multi-dimensional array by value")]
    public void DynamicCall_InvalidByRefOrBareMultiDim_ThrowsClearRuntimeError(string entryFunc, string expectedErrorSubstr)
    {
        const string erb = """
            @EXPECT_INT_1D_REF(R)
            #DIM REF R
            R:0 = 1
            RETURN

            @EXPECT_INT_2D_REF(R)
            #DIM REF R, ,
            R:0:0 = 1
            RETURN

            @EXPECT_STR_1D_REF(R)
            #DIMS REF R
            R:0 '= "x"
            RETURN

            @EXPECT_VALUE(X)
            #DIM X
            A:0 = X
            RETURN

            @LITERAL_TO_REF
            #DIMS T = "EXPECT_INT_1D_REF"
            CALLFORM %T%, 42
            RETURN

            @CONST_TO_REF
            #DIM CONST C_ARR = 1, 2
            #DIMS T = "EXPECT_INT_1D_REF"
            CALLFORM %T%, C_ARR
            RETURN

            @RANK_MISMATCH
            #DIMS T = "EXPECT_INT_2D_REF"
            CALLFORM %T%, LOCAL
            RETURN

            @KIND_MISMATCH
            #DIMS T = "EXPECT_STR_1D_REF"
            CALLFORM %T%, LOCAL
            RETURN

            @BARE_2D_TO_VALUE
            #DIM MAT, 2, 2
            #DIMS T = "EXPECT_VALUE"
            CALLFORM %T%, MAT
            RETURN
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        var (engine, _) = RoundTripAndRun(compiled, entryFunctionName: entryFunc, expectFault: true);

        Assert.Equal(EngineStepStatus.Faulted, engine.Status);
        Assert.NotNull(engine.FaultException);
        Assert.Contains(expectedErrorSubstr, engine.FaultException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BytecodeVerifier_RejectsUnknownDynamicCallFlagAndOutOfBoundsRefWindow()
    {
        const string erb = """
            @CALLEE(R)
            #DIM REF R
            R:0 = 1
            RETURN

            @MAIN
            #DIMS T = "CALLEE"
            CALLFORM %T%, LOCAL
            RETURN
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        BytecodeModule valid = compiled.Module;
        int callPc = -1;
        for (int i = 0; i < valid.Instructions.Length; i++)
        {
            if (valid.Instructions[i].Op == OpCode.CallDynamic)
            {
                callPc = i;
                break;
            }
        }

        Assert.True(callPc >= 0);

        // 1. Unknown bit 18 in CallDynamic.Immediate must fail verification.
        ImmutableArray<Instruction>.Builder badFlagInsns = valid.Instructions.ToBuilder();
        badFlagInsns[callPc] = badFlagInsns[callPc] with { Immediate = badFlagInsns[callPc].Immediate | (1 << 18) };
        var badFlagMod = new BytecodeModule
        {
            Header = valid.Header,
            Instructions = badFlagInsns.ToImmutable(),
            Functions = valid.Functions,
            IntConstants = valid.IntConstants,
            StringConstants = valid.StringConstants,
            StaticVariables = valid.StaticVariables,
            SourceMap = valid.SourceMap,
            DenseIntJumpTables = valid.DenseIntJumpTables,
            SparseIntJumpTables = valid.SparseIntJumpTables,
            StringJumpTables = valid.StringJumpTables,
            CompilerOptions = valid.CompilerOptions,
            ModuleFlags = valid.ModuleFlags,
            DefaultFunctionStaticSizes = valid.DefaultFunctionStaticSizes,
        };
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badFlagMod));

        // 2. Shrinking IntRegisterCount below ref shadow window end must fail verification.
        ImmutableArray<FunctionDescriptor>.Builder badFns = valid.Functions.ToBuilder();
        int mainIdx = -1;
        for (int i = 0; i < badFns.Count; i++)
        {
            if (badFns[i].Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase))
            {
                mainIdx = i;
                break;
            }
        }

        Assert.True(mainIdx >= 0);
        int refBase = BytecodeAbi.GetDynamicCallRefWindowBase(valid.Instructions[callPc].B, valid.Instructions[callPc].D);
        badFns[mainIdx] = badFns[mainIdx] with { IntRegisterCount = (ushort)refBase };
        var badRegsMod = new BytecodeModule
        {
            Header = valid.Header,
            Instructions = valid.Instructions,
            Functions = badFns.ToImmutable(),
            IntConstants = valid.IntConstants,
            StringConstants = valid.StringConstants,
            StaticVariables = valid.StaticVariables,
            SourceMap = valid.SourceMap,
            DenseIntJumpTables = valid.DenseIntJumpTables,
            SparseIntJumpTables = valid.SparseIntJumpTables,
            StringJumpTables = valid.StringJumpTables,
            CompilerOptions = valid.CompilerOptions,
            ModuleFlags = valid.ModuleFlags,
            DefaultFunctionStaticSizes = valid.DefaultFunctionStaticSizes,
        };
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badRegsMod));
    }
}
