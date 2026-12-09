using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class Phase0RuntimePerfAndFixesTests
{
    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 40 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    private static BytecodeModule CloneWith(
        BytecodeModule source,
        ImmutableArray<VariableSlotDescriptor>? staticVariables = null,
        FunctionStaticDefaultSizes? defaultSizes = null)
    {
        ImmutableArray<VariableSlotDescriptor> vars = staticVariables ?? source.StaticVariables;
        return new BytecodeModule
        {
            Header = source.Header with { StaticVariableCount = (uint)vars.Length },
            CompilerOptions = source.CompilerOptions,
            ReplaceConfig = source.ReplaceConfig,
            Instructions = source.Instructions,
            IntConstants = source.IntConstants,
            StringConstants = source.StringConstants,
            Functions = source.Functions,
            EventGroups = source.EventGroups,
            StaticVariables = vars,
            DefinedMacros = source.DefinedMacros,
            SourceMap = source.SourceMap,
            DefaultFunctionStaticSizes = defaultSizes ?? source.DefaultFunctionStaticSizes,
        };
    }

    [Fact]
    public void BytecodeModule_UnifiedFunctionLookup_HandlesNormalAndEventFunctionsAndCaseRules()
    {
        const string erb = """
@EVENTFIRST
#LATER
RETURN

@EVENTFIRST
#PRI
RETURN

@AlphaFunc
RETURN 1
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult ciResult = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        BytecodeModule ciMod = ciResult.Module;

        Assert.True(ciMod.FunctionExists("AlphaFunc"));
        Assert.True(ciMod.FunctionExists("alphafunc"));
        Assert.True(ciMod.FunctionExists("EVENTFIRST"));
        Assert.True(ciMod.FunctionExists("eventfirst"));
        Assert.False(ciMod.FunctionExists("NO_SUCH_FUNC"));
        Assert.False(ciMod.FunctionExists(string.Empty));

        Assert.True(ciMod.TryGetFunctionByName("alphafunc", out FunctionDescriptor? alpha));
        Assert.NotNull(alpha);
        Assert.Equal("AlphaFunc", alpha.Name);

        // Event function lookup resolves without a separate full duplicate dictionary
        // and picks the lowest DefinitionOrder handler for primary hydration.
        Assert.True(ciMod.TryGetFunctionByName("eventfirst", out FunctionDescriptor? ev));
        Assert.NotNull(ev);
        Assert.Equal("EVENTFIRST", ev.Name);
        Assert.Equal(EventDirectiveFlags.Later, ev.EventFlags);

        // Engine function name map still excludes event group names.
        IReadOnlyDictionary<string, int> engineMap = ciMod.GetEngineFunctionNameMap();
        Assert.True(engineMap.ContainsKey("alphafunc"));
        Assert.False(engineMap.ContainsKey("EVENTFIRST"));

        // Case-sensitive function lookup respects CompatiFunctionNoIgnoreCase.
        var csOpts = CompilerOptions.Default with { CompatiFunctionNoIgnoreCase = true };
        CompilationResult csResult = new ErbProjectCompiler(csOpts).CompileProject(vfs, throwOnError: true);
        BytecodeModule csMod = csResult.Module;
        Assert.True(csMod.FunctionExists("AlphaFunc"));
        Assert.False(csMod.FunctionExists("alphafunc"));
        Assert.True(csMod.FunctionExists("EVENTFIRST"));
        Assert.False(csMod.FunctionExists("eventfirst"));
    }

    [Fact]
    public void VariableStore_StartupAndBuiltinLookups_DoNotBuildFullStaticNameIndex()
    {
        const string erb = """
#DIM COLD_GLOBAL_1, 100
#DIM COLD_GLOBAL_2, 100

@MAIN
LOCAL:0 = 1
RETURN

@HELPER_A
LOCAL:0 = 2
RETURN

@HELPER_B
LOCAL:0 = 3
RETURN
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        BytecodeModule module = compiled.Module;

        var store = new VariableStore(module);
        Assert.False(module.HasStaticNameIndex);

        // Resolving built-in static, character, constant CSV name, and function-local fallback names
        // must all hit _localNameToSlot without triggering BytecodeModule's full static name table.
        string[] builtins = ["TARGET", "RESULT", "RESULTS", "FLAG", "A", "STR", "CFLAG", "NAME", "ITEMPRICE", "ABLNAME", "LOCAL", "ARG"];
        foreach (string name in builtins)
        {
            Assert.True(store.TryResolveExistingSlot(name, out int slotId), $"Expected builtin '{name}' to resolve.");
            Assert.True(slotId >= 0);
        }

        Assert.False(module.HasStaticNameIndex);
        Assert.Equal(1L, store.GetInt("TARGET", 0));
        Assert.Equal(-1L, store.GetInt("ASSI", 0));
        Assert.False(module.HasStaticNameIndex);

        // Only looking up a cold user global lazily triggers the static name dictionary.
        Assert.True(store.TryResolveExistingSlot("COLD_GLOBAL_1", out _));
        Assert.True(module.HasStaticNameIndex);
    }

    [Fact]
    public void ExistVarAndGetVar_RejectNonexistentFunction_RespectZeroDefaultSizes_AndDoNotMaterialize()
    {
        const string erb = """
#DIM UNWRITTEN_GLOBAL, 64
#DIM UNWRITTEN_DEFAULT, 4 = 11, 22, 33, 44

@MAIN
RETURN

@EXISTING_FUNC
RETURN
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);

        // Omit LOCAL@EXISTING_FUNC and LOCALS@EXISTING_FUNC to verify lazy default function-static probing.
        ImmutableArray<VariableSlotDescriptor> stripped =
            [.. compiled.Module.StaticVariables.Where(static v =>
                !v.Name.Equals("LOCAL@EXISTING_FUNC", StringComparison.OrdinalIgnoreCase) &&
                !v.Name.Equals("LOCALS@EXISTING_FUNC", StringComparison.OrdinalIgnoreCase))];
        BytecodeModule module = CloneWith(compiled.Module, staticVariables: stripped);

        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        var evaluator = DefaultRuntimeDynamicEvaluator.Instance;
        VariableStore vars = engine.FastVariables!;
        FunctionDescriptor mainDesc = module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        var activeFrame = new CallFrame(mainDesc.FunctionId, mainDesc.Name, mainDesc.EntryPc, 1, 1);

        int slotCountBefore = vars.SlotCount;
        int materializedBefore = vars.MaterializedSlotCount;
        long dynVersionBefore = vars.DynamicSlotVersion;

        // 1. Nonexistent function returns 0 and allocates NO slot (both 1-arg and 2-arg cell EXISTVAR, even with active frame!).
        Assert.Equal(0L, evaluator.VariableExists(engine, activeFrame, "LOCAL@NONEXISTENT_FUNC"));
        Assert.Equal(0L, evaluator.VariableExists(engine, activeFrame, "LOCALS@NONEXISTENT_FUNC"));
        Assert.Equal(0L, evaluator.VariableCellExists(engine, activeFrame, "LOCAL@NONEXISTENT_FUNC:0", 1L));
        Assert.False(vars.TryResolveSlot("LOCAL@NONEXISTENT_FUNC", out _));
        Assert.Throws<KeyNotFoundException>(() => evaluator.GetVariableInt(engine, activeFrame, "LOCAL@NONEXISTENT_FUNC:0"));
        Assert.Equal(slotCountBefore, vars.SlotCount);
        Assert.Equal(materializedBefore, vars.MaterializedSlotCount);
        Assert.Equal(dynVersionBefore, vars.DynamicSlotVersion);

        // Also verify RuntimeDynamicCompiler.VariableExists rejects nonexistent functions without allocating.
        var dynCompiler = new RuntimeDynamicCompiler(module);
        Assert.Equal(0L, dynCompiler.VariableExists(engine, activeFrame, "LOCAL@NONEXISTENT_FUNC"));
        Assert.Equal(slotCountBefore, vars.SlotCount);
        Assert.Equal(dynVersionBefore, vars.DynamicSlotVersion);

        // 2. Existing function returns 1 (int) / 2 (str) WITHOUT materializing or allocating a dynamic slot.
        Assert.Equal(1L, evaluator.VariableExists(engine, activeFrame, "LOCAL@EXISTING_FUNC"));
        Assert.Equal(2L, evaluator.VariableExists(engine, activeFrame, "LOCALS@EXISTING_FUNC"));
        Assert.Equal(1L, dynCompiler.VariableExists(engine, activeFrame, "LOCAL@EXISTING_FUNC"));
        Assert.Equal(2L, dynCompiler.VariableExists(engine, activeFrame, "LOCALS@EXISTING_FUNC"));
        Assert.Equal(1L, evaluator.VariableCellExists(engine, activeFrame, "LOCAL@EXISTING_FUNC:999", 1L));
        Assert.Equal(0L, evaluator.VariableCellExists(engine, activeFrame, "LOCAL@EXISTING_FUNC:1000", 1L));
        Assert.Equal(0L, evaluator.GetVariableInt(engine, activeFrame, "LOCAL@EXISTING_FUNC:5"));
        Assert.Equal(string.Empty, evaluator.GetVariableStr(engine, activeFrame, "LOCALS@EXISTING_FUNC:5"));
        Assert.Throws<IndexOutOfRangeException>(() => evaluator.GetVariableInt(engine, activeFrame, "LOCAL@EXISTING_FUNC:1000"));
        Assert.False(vars.TryResolveExistingSlot("LOCAL@EXISTING_FUNC", out _));
        Assert.Equal(slotCountBefore, vars.SlotCount);
        Assert.Equal(materializedBefore, vars.MaterializedSlotCount);
        Assert.Equal(dynVersionBefore, vars.DynamicSlotVersion);

        // 3. Read-only GETVAR and EXISTVAR on unmaterialized static descriptor return default without materializing.
        Assert.True(vars.TryResolveExistingSlot("UNWRITTEN_GLOBAL", out int unwrittenId));
        Assert.True(vars.TryResolveExistingSlot("UNWRITTEN_DEFAULT", out int defaultId));
        Assert.Null(vars.TryGetMaterializedSlot(unwrittenId));
        Assert.Null(vars.TryGetMaterializedSlot(defaultId));

        Assert.Equal(1L, evaluator.VariableExists(engine, activeFrame, "UNWRITTEN_GLOBAL"));
        Assert.Equal(1L, evaluator.VariableCellExists(engine, activeFrame, "UNWRITTEN_GLOBAL:10", 1L));
        Assert.Equal(0L, evaluator.GetVariableInt(engine, activeFrame, "UNWRITTEN_GLOBAL:10"));
        Assert.Equal(33L, evaluator.GetVariableInt(engine, activeFrame, "UNWRITTEN_DEFAULT:2"));
        Assert.Equal(1L, dynCompiler.VariableCellExists(engine, activeFrame, "UNWRITTEN_GLOBAL:10", 1L));
        Assert.Null(vars.TryGetMaterializedSlot(unwrittenId));
        Assert.Null(vars.TryGetMaterializedSlot(defaultId));

        // 4. DefaultFunctionStaticSizes == 0 refuses auto-provisioning and returns 0 from EXISTVAR.
        BytecodeModule zeroDefaultsModule = CloneWith(
            compiled.Module,
            staticVariables: stripped,
            defaultSizes: new FunctionStaticDefaultSizes(Local: 0, Locals: 0, Arg: 0, Args: 0, Localf: 0, Argf: 0));
        using var zeroEngine = new EmueraEngine(zeroDefaultsModule, vfs, RuntimeOptions.Default);
        Assert.Equal(0L, evaluator.VariableExists(zeroEngine, activeFrame, "LOCAL@EXISTING_FUNC"));
        Assert.Equal(0L, evaluator.VariableExists(zeroEngine, activeFrame, "LOCALS@EXISTING_FUNC"));
        Assert.False(zeroEngine.FastVariables!.TryResolveSlot("LOCAL@EXISTING_FUNC", out _));
        Assert.False(zeroEngine.FastVariables.TryResolveSlot("LOCALS@EXISTING_FUNC", out _));

        // 5. Detached unit-test VariableStore (_module == null) preserves auto-provisioning.
        var detachedStore = new VariableStore();
        Assert.True(detachedStore.TryResolveSlot("LOCAL@ANY_UNIT_TEST_FN", out int detachedSlot));
        Assert.True(detachedSlot >= 0);
    }

    [Fact]
    public async Task SharedBytecodeModule_ConcurrentEngines_ShareImmutablePlanWithoutStateBleed()
    {
        const string erb = """
#DIM SESSION_ACC, 1

@MAIN
#DIM DYNAMIC LOOP_IDX
#DIM DYNAMIC TOTAL
FOR LOOP_IDX, 1, 21
    CALL COMPUTE_STEP, LOOP_IDX, A:0
    TOTAL += RESULT
NEXT
SESSION_ACC:0 = TOTAL
RETURN

@COMPUTE_STEP(VAL, FACTOR = 1)
#DIM DYNAMIC VAL
#DIM DYNAMIC FACTOR
#DIM DYNAMIC TMP
TMP = VAL * FACTOR
RETURN TMP
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        BytecodeModule sharedModule = compiled.Module;
        FunctionDescriptor mainDesc = sharedModule.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        FunctionDescriptor stepDesc = sharedModule.Functions.First(f => f.Name.Equals("COMPUTE_STEP", StringComparison.OrdinalIgnoreCase));

        const int sessionCount = 4;
        using var startGate = new ManualResetEventSlim(false);
        var engines = new EmueraEngine[sessionCount];
        try
        {
            for (int i = 0; i < sessionCount; i++)
            {
                engines[i] = new EmueraEngine(sharedModule, vfs, RuntimeOptions.Default);
                engines[i].FastVariables!.SetInt("A", i + 2, 0);
                engines[i].PushEntryFrame(mainDesc);
            }

            Task[] tasks = Enumerable.Range(0, sessionCount)
                .Select(idx => Task.Run(() =>
                {
                    startGate.Wait();
                    StepUntilNotRunning(engines[idx]);
                }))
                .ToArray();

            startGate.Set();
            await Task.WhenAll(tasks);

            // Sum(1..20) = 210
            SharedFunctionBindingPlan? moduleStepPlan = sharedModule.TryGetSharedFunctionPlan(stepDesc.FunctionId);
            Assert.NotNull(moduleStepPlan);

            for (int i = 0; i < sessionCount; i++)
            {
                Assert.Equal(EngineStepStatus.Completed, engines[i].Status);
                Assert.Equal(210L * (i + 2), engines[i].FastVariables!.GetInt("SESSION_ACC", 0));
                Assert.Same(moduleStepPlan, engines[i].TryGetCachedSharedPlanForTest(stepDesc.FunctionId));
            }
        }
        finally
        {
            for (int i = 0; i < sessionCount; i++)
            {
                engines[i]?.Dispose();
            }
        }
    }

    [Fact]
    public void RuntimeDynamicCompiler_Bare1DSubscriptFastPath_AndSharedCacheShadowingSafety()
    {
        const string erb = """
#DIM SHARED_VAL, 10
#DIM SHARED_IDX, 1
#DIM CONST SHARED_CONST_K = 2

@MAIN
SHARED_VAL:0 = 111
A:0 = 10
A:1 = 20
A:2 = 30
A:3 = 40
A:4 = 50
B:0 = 3
SHARED_IDX:0 = 1
STR:2 '= "two"
STR:4 '= "four"
RETURN

@CALLER_GLOBAL_1
RETURN

@CALLER_GLOBAL_2
#DIM DYNAMIC UNRELATED
RETURN

@CALLER_SHADOW_DYNAMIC
#DIM DYNAMIC SHARED_VAL, 10
#DIM DYNAMIC SHARED_IDX, 1
#DIM DYNAMIC SHARED_CONST_K, 1
RETURN

@CALLER_SHADOW_STATIC
#DIM SHARED_VAL, 10
RETURN
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        BytecodeModule module = compiled.Module;

        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        var dyn = new RuntimeDynamicCompiler(module).AttachTo(engine);
        FunctionDescriptor mainDesc = module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        engine.PushEntryFrame(mainDesc);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        FunctionDescriptor fGlobal1 = module.Functions.First(f => f.Name.Equals("CALLER_GLOBAL_1", StringComparison.OrdinalIgnoreCase));
        FunctionDescriptor fGlobal2 = module.Functions.First(f => f.Name.Equals("CALLER_GLOBAL_2", StringComparison.OrdinalIgnoreCase));
        FunctionDescriptor fShadowDyn = module.Functions.First(f => f.Name.Equals("CALLER_SHADOW_DYNAMIC", StringComparison.OrdinalIgnoreCase));
        FunctionDescriptor fShadowStatic = module.Functions.First(f => f.Name.Equals("CALLER_SHADOW_STATIC", StringComparison.OrdinalIgnoreCase));

        var frameG1 = new CallFrame(fGlobal1.FunctionId, fGlobal1.Name, fGlobal1.EntryPc, 1, 1);
        var frameG2 = new CallFrame(fGlobal2.FunctionId, fGlobal2.Name, fGlobal2.EntryPc, 1, 1)
        {
            LocalSlots = [FrameLocalStorage.CreateDynamic(0, fGlobal2.LocalVariables[0])],
        };
        var shadowDynSlots = new FrameLocalStorage[fShadowDyn.LocalVariables.Length];
        for (int i = 0; i < fShadowDyn.LocalVariables.Length; i++)
        {
            VariableSlotDescriptor lv = fShadowDyn.LocalVariables[i];
            shadowDynSlots[lv.SlotId] = FrameLocalStorage.CreateDynamic(lv.SlotId, lv);
        }

        var frameShadowDyn = new CallFrame(fShadowDyn.FunctionId, fShadowDyn.Name, fShadowDyn.EntryPc, 1, 1)
        {
            LocalSlots = shadowDynSlots,
        };
        Assert.True(frameShadowDyn.TryGetLocal("SHARED_VAL", true, out FrameLocalStorage? dynVal));
        Assert.True(frameShadowDyn.TryGetLocal("SHARED_IDX", true, out FrameLocalStorage? dynIdx));
        Assert.True(frameShadowDyn.TryGetLocal("SHARED_CONST_K", true, out FrameLocalStorage? dynK));
        dynVal!.IntArray![0] = 222L;
        dynIdx!.IntArray![0] = 4L;
        dynK!.IntArray![0] = 3L;

        var frameShadowStatic = new CallFrame(fShadowStatic.FunctionId, fShadowStatic.Name, fShadowStatic.EntryPc, 1, 1);
        Assert.True(engine.FastVariables!.TryResolveSlot("SHARED_VAL@CALLER_SHADOW_STATIC", out int staticValSlot));
        engine.FastVariables.SetInt1D(staticValSlot, 0, 333L);

        // 1. Bare 1D static subscript A:B hits Global1DStaticIntSub fast path AND shares FunctionId = -1 across callers!
        Assert.Equal(40L, dyn.GetVariableInt(engine, frameG1, "A:B"));
        Assert.Equal("Global1DStaticIntSub", dyn.TryGetDynamicVarFastKindName(-1, "A:B"));
        Assert.True(dyn.HasSharedDynamicVarCacheEntry("A:B"));
        int countAfterAB = dyn.DynamicVarCacheCount;

        // Caller with unrelated private #DIM reuses the exact same shared -1 entry!
        Assert.Equal(40L, dyn.GetVariableInt(engine, frameG2, "A:B"));
        Assert.Equal(countAfterAB, dyn.DynamicVarCacheCount);

        // Mutating B updates A:B result dynamically via fast path.
        engine.FastVariables.SetInt("B", 1L, 0);
        Assert.Equal(20L, dyn.GetVariableInt(engine, frameG1, "A:B"));

        // 2. Private #DIM DYNAMIC and private static #DIM SHARED_VAL MUST NOT be shadowed by shared -1 entry!
        Assert.Equal(111L, dyn.GetVariableInt(engine, frameG1, "SHARED_VAL:0"));
        Assert.True(dyn.HasSharedDynamicVarCacheEntry("SHARED_VAL:0"));
        Assert.Equal(222L, dyn.GetVariableInt(engine, frameShadowDyn, "SHARED_VAL:0"));
        Assert.Equal(333L, dyn.GetVariableInt(engine, frameShadowStatic, "SHARED_VAL:0"));
        Assert.Equal(111L, dyn.GetVariableInt(engine, frameG2, "SHARED_VAL:0"));

        // 3. Bare 1D #DIM DYNAMIC subscript shadowing global SHARED_IDX in STR:SHARED_IDX:
        //    Global callers share -1 (Global1DStaticStrSub -> "two"),
        //    while shadow caller compiles Global1DLocalStrSub under its own FunctionId (dynIdx=4 -> "four")!
        engine.FastVariables.SetInt("SHARED_IDX", 2L, 0);
        Assert.Equal("two", dyn.GetVariableStr(engine, frameG1, "STR:SHARED_IDX"));
        Assert.Equal("Global1DStaticStrSub", dyn.TryGetDynamicVarFastKindName(-1, "STR:SHARED_IDX"));
        Assert.Equal("four", dyn.GetVariableStr(engine, frameShadowDyn, "STR:SHARED_IDX"));
        Assert.Equal("Global1DLocalStrSub", dyn.TryGetDynamicVarFastKindName(fShadowDyn.FunctionId, "STR:SHARED_IDX"));
        Assert.Equal("two", dyn.GetVariableStr(engine, frameG2, "STR:SHARED_IDX"));

        // 4. Folded global #DIM CONST SHARED_CONST_K shadowed by private #DIM DYNAMIC SHARED_CONST_K:
        Assert.Equal(30L, dyn.GetVariableInt(engine, frameG1, "A:(SHARED_CONST_K + 0)"));
        Assert.Equal(40L, dyn.GetVariableInt(engine, frameShadowDyn, "A:(SHARED_CONST_K + 0)"));

        // 5. Function-scoped variables and __FUNCTION__/__LINE__/__FILE__ MUST NEVER cache under FunctionId = -1!
        engine.FastVariables.SetInt("LOCAL@CALLER_GLOBAL_1", 77L, 0);
        Assert.Equal(77L, dyn.GetVariableInt(engine, frameG1, "LOCAL:0"));
        Assert.False(dyn.HasSharedDynamicVarCacheEntry("LOCAL:0"));

        _ = dyn.GetVariableInt(engine, frameG1, "A:(STRLENS(__FUNCTION__) * 0)");
        Assert.False(dyn.HasSharedDynamicVarCacheEntry("A:(STRLENS(__FUNCTION__) * 0)"));

        _ = dyn.GetVariableInt(engine, frameG1, "A:(__LINE__ * 0)");
        Assert.False(dyn.HasSharedDynamicVarCacheEntry("A:(__LINE__ * 0)"));

        _ = dyn.GetVariableInt(engine, frameG1, "A:(STRLENS(__FILE__) * 0)");
        Assert.False(dyn.HasSharedDynamicVarCacheEntry("A:(STRLENS(__FILE__) * 0)"));
    }

    [Fact]
    public void VmDispatcher_HotSlotFastPaths_0DIntAnd1DStr_RespectUndoReadOnlyConstAndBounds()
    {
        const int scalarSlot = 0;
        const int strArrSlot = 1;
        const int constScalarSlot = 2;
        const int constStrSlot = 3;
        const int pagedStrSlot = 4;
        const int outIntSlot = 5;
        const int outStrSlot = 6;

        ImmutableArray<VariableSlotDescriptor> statics =
        [
            new VariableSlotDescriptor(scalarSlot, "HOT_INT", VariableValueKind.Int, VariableScopeKind.BuiltinStatic, []),
            new VariableSlotDescriptor(strArrSlot, "HOT_STR", VariableValueKind.Str, VariableScopeKind.BuiltinStatic, [8]),
            new VariableSlotDescriptor(constScalarSlot, "CONST_INT", VariableValueKind.Int, VariableScopeKind.BuiltinStatic, [], IsConst: true, DefaultIntValues: [99L]),
            new VariableSlotDescriptor(constStrSlot, "CONST_STR", VariableValueKind.Str, VariableScopeKind.BuiltinStatic, [4], IsConst: true, DefaultStrValues: ["fixed"]),
            new VariableSlotDescriptor(pagedStrSlot, "PAGED_STR", VariableValueKind.Str, VariableScopeKind.BuiltinStatic, [5000]),
            new VariableSlotDescriptor(outIntSlot, "OUT_INT", VariableValueKind.Int, VariableScopeKind.BuiltinStatic, []),
            new VariableSlotDescriptor(outStrSlot, "OUT_STR", VariableValueKind.Str, VariableScopeKind.BuiltinStatic, [4]),
        ];

        ushort modStatic = (ushort)VariableSlotOrigin.ModuleStatic;
        ImmutableArray<Instruction> instructions =
        [
            // Function 0 (pc 0..22): write initial values, wait for input (undo checkpoint), mutate, read back into OUT_*
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 42L),                    // 0
            Instruction.Reg1(OpCode.StoreStaticInt, a: 0, immediate: scalarSlot, aux: modStatic),          // 1
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 2L),                     // 2
            Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: 0),                                     // 3 ("before")
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 0, b: 1, immediate: strArrSlot, aux: modStatic),  // 4
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: 4500L),                  // 5
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 0, b: 2, immediate: pagedStrSlot, aux: modStatic),// 6
            Instruction.Simple(OpCode.WaitInput, aux: (ushort)InputRequestKind.IntValue),                  // 7
            // After input checkpoint: read paged "before", mutate 0D int & 1D dense/paged str, echo loaded values to OUT_*
            Instruction.Reg2(OpCode.LoadStaticStr1D, a: 1, b: 2, immediate: pagedStrSlot, aux: modStatic), // 8
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: 0L),                     // 9
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 1, b: 4, immediate: outStrSlot, aux: modStatic),  // 10 (OUT_STR:0 = "before")
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 777L),                   // 11
            Instruction.Reg1(OpCode.StoreStaticInt, a: 0, immediate: scalarSlot, aux: modStatic),          // 12
            Instruction.Reg1(OpCode.LoadStaticInt, a: 3, immediate: scalarSlot, aux: modStatic),           // 13
            Instruction.Reg1(OpCode.StoreStaticInt, a: 3, immediate: outIntSlot, aux: modStatic),          // 14 (OUT_INT = 777)
            Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: 1),                                     // 15 ("after")
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 0, b: 1, immediate: strArrSlot, aux: modStatic),  // 16
            Instruction.Reg2(OpCode.LoadStaticStr1D, a: 1, b: 1, immediate: strArrSlot, aux: modStatic),   // 17
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: 1L),                     // 18
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 1, b: 4, immediate: outStrSlot, aux: modStatic),  // 19 (OUT_STR:1 = "after")
            Instruction.Reg1(OpCode.LoadStrConst, a: 2, immediate: 2),                                     // 20 ("")
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 2, b: 2, immediate: pagedStrSlot, aux: modStatic),// 21
            Instruction.Reg2(OpCode.LoadStaticStr1D, a: 3, b: 2, immediate: pagedStrSlot, aux: modStatic), // 22
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: 2L),                     // 23
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 3, b: 4, immediate: outStrSlot, aux: modStatic),  // 24 (OUT_STR:2 = "")
            Instruction.Simple(OpCode.ReturnVoid),                                                         // 25

            // Function 1 (pc 26..28): attempt write to CONST_INT (must fault with InvalidOperationException)
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 123L),                   // 26
            Instruction.Reg1(OpCode.StoreStaticInt, a: 0, immediate: constScalarSlot, aux: modStatic),     // 27
            Instruction.Simple(OpCode.ReturnVoid),                                                         // 28

            // Function 2 (pc 29..32): attempt write to CONST_STR (must fault with InvalidOperationException)
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 0L),                     // 29
            Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: 1),                                     // 30
            Instruction.Reg2(OpCode.StoreStaticStr1D, a: 0, b: 1, immediate: constStrSlot, aux: modStatic),// 31
            Instruction.Simple(OpCode.ReturnVoid),                                                         // 32

            // Function 3 (pc 33..35): out-of-bounds LoadStaticStr1D (must fault with IndexOutOfRangeException)
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 99L),                    // 33
            Instruction.Reg2(OpCode.LoadStaticStr1D, a: 0, b: 1, immediate: strArrSlot, aux: modStatic),   // 34
            Instruction.Simple(OpCode.ReturnVoid),                                                         // 35
        ];

        var fnUndo = new FunctionDescriptor(0, "TEST_UNDO", 0, 26, 5, 4, false, null, EventDirectiveFlags.None, [], []);
        var fnConstInt = new FunctionDescriptor(1, "TEST_CONST_INT", 26, 3, 2, 1, false, null, EventDirectiveFlags.None, [], []);
        var fnConstStr = new FunctionDescriptor(2, "TEST_CONST_STR", 29, 4, 2, 2, false, null, EventDirectiveFlags.None, [], []);
        var fnOobStr = new FunctionDescriptor(3, "TEST_OOB_STR", 33, 3, 2, 2, false, null, EventDirectiveFlags.None, [], []);

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)instructions.Length, 4, 0, 3, (uint)statics.Length),
            Instructions = instructions,
            StringConstants = ["before", "after", string.Empty],
            Functions = [fnUndo, fnConstInt, fnConstStr, fnOobStr],
            StaticVariables = statics,
        };

        var vfs = new CompilerMemoryVfs();
        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default)
        {
            MaxUndoSteps = 4,
        };

        // 1. Run until INPUT, mutate hot dense 0D int + 1D dense/paged str, verify Load & Store outputs, then rollback via TryUndo().
        engine.PushEntryFrame(fnUndo);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(42L, engine.FastVariables!.GetInt0D(scalarSlot));
        Assert.Equal("before", engine.FastVariables.GetStr1D(strArrSlot, 2));
        Assert.Equal("before", engine.FastVariables.GetStr1D(pagedStrSlot, 4500));

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(777L, engine.FastVariables.GetInt0D(scalarSlot));
        Assert.Equal(777L, engine.FastVariables.GetInt0D(outIntSlot));
        Assert.Equal("after", engine.FastVariables.GetStr1D(strArrSlot, 2));
        Assert.Equal(string.Empty, engine.FastVariables.GetStr1D(pagedStrSlot, 4500));
        Assert.Equal("before", engine.FastVariables.GetStr1D(outStrSlot, 0));
        Assert.Equal("after", engine.FastVariables.GetStr1D(outStrSlot, 1));
        Assert.Equal(string.Empty, engine.FastVariables.GetStr1D(outStrSlot, 2));

        Assert.True(engine.TryUndo());
        Assert.Equal(42L, engine.FastVariables.GetInt0D(scalarSlot));
        Assert.Equal(0L, engine.FastVariables.GetInt0D(outIntSlot));
        Assert.Equal("before", engine.FastVariables.GetStr1D(strArrSlot, 2));
        Assert.Equal("before", engine.FastVariables.GetStr1D(pagedStrSlot, 4500));
        Assert.Equal(string.Empty, engine.FastVariables.GetStr1D(outStrSlot, 0));
        Assert.Equal(string.Empty, engine.FastVariables.GetStr1D(outStrSlot, 1));

        // 2. Const/read-only 0D StoreStaticInt faults without mutating.
        using var constIntEngine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        constIntEngine.PushEntryFrame(fnConstInt);
        Assert.Equal(EngineStepStatus.Faulted, constIntEngine.Step(100));
        Assert.IsType<InvalidOperationException>(constIntEngine.FaultException);
        Assert.Equal(99L, constIntEngine.FastVariables!.GetInt0D(constScalarSlot));

        // 3. Const/read-only 1D StoreStaticStr1D faults without mutating.
        using var constStrEngine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        constStrEngine.PushEntryFrame(fnConstStr);
        Assert.Equal(EngineStepStatus.Faulted, constStrEngine.Step(100));
        Assert.IsType<InvalidOperationException>(constStrEngine.FaultException);
        Assert.Equal("fixed", constStrEngine.FastVariables!.GetStr1D(constStrSlot, 0));

        // 4. Out-of-bounds 1D LoadStaticStr1D faults with IndexOutOfRangeException.
        using var oobEngine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        oobEngine.PushEntryFrame(fnOobStr);
        Assert.Equal(EngineStepStatus.Faulted, oobEngine.Step(100));
        Assert.IsType<IndexOutOfRangeException>(oobEngine.FaultException);
    }
}
