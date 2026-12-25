using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Persistence;

/// <summary>
/// What had to be right in HEB v5 before the first file was published.
/// </summary>
public sealed class HebV5RepairTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("hypera_heb5r_").FullName;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private static CompilationResult CompileResult(string erb, string? erh = null, CompilerOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        if (erh is not null)
        {
            vfs.AddFile("ERB/HEAD.ERH", erh);
        }

        return new ErbProjectCompiler(options ?? CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
    }

    private static BytecodeModule Compile(string erb, string? erh = null, CompilerOptions? options = null) =>
        CompileResult(erb, erh, options).Module;

    private static BytecodeModule Reload(BytecodeModule module) =>
        BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(module).AsSpan(), null, verify: true);

    private static string Run(BytecodeModule module, HyperaEnvironment? host = null)
    {
        var characters = new CharacterStore(module.CompilerOptions);
        var engine = new EmueraEngine(
            module, new CompilerMemoryVfs(), variables: new VariableStore(module, characters, 1), characters: characters);
        new RuntimeDynamicCompiler(module).AttachTo(engine);
        engine.HostEnvironment = host ?? HyperaEnvironment.Unknown;
        module.TryGetFunctionByName("SYSTEM_TITLE", out FunctionDescriptor? title);
        engine.PushEntryFrame(title!);
        engine.Step(1_000_000);
        return string.Join('\n', engine.ConsoleBuffer.GetAllPlainTextLines()) + $"\n[{engine.Status}]";
    }

    private static BytecodeModule With(
        BytecodeModule m,
        ImmutableArray<Instruction>? instructions = null,
        ImmutableArray<FunctionDescriptor>? functions = null,
        ImmutableArray<VariableSlotDescriptor>? variables = null,
        ImmutableArray<string>? strings = null,
        ImmutableArray<string>? macros = null,
        ImmutableArray<string>? macroBodies = null,
        ImmutableArray<ExtensionImport>? imports = null) => new()
        {
            Header = BytecodeModuleHeader.Create(
                (uint)(instructions ?? m.Instructions).Length,
                (uint)(functions ?? m.Functions).Length,
                (uint)m.IntConstants.Length,
                (uint)(strings ?? m.StringConstants).Length,
                (uint)(variables ?? m.StaticVariables).Length,
                m.Header.Flags),
            ModuleFlags = m.ModuleFlags,
            CompilerOptions = m.CompilerOptions,
            ReplaceConfig = m.ReplaceConfig,
            Instructions = instructions ?? m.Instructions,
            DenseIntJumpTables = m.DenseIntJumpTables,
            SparseIntJumpTables = m.SparseIntJumpTables,
            StringJumpTables = m.StringJumpTables,
            IntConstants = m.IntConstants,
            StringConstants = strings ?? m.StringConstants,
            Functions = functions ?? m.Functions,
            EventGroups = m.EventGroups,
            StaticVariables = variables ?? m.StaticVariables,
            DefinedMacros = macros ?? m.DefinedMacros,
            DefinedMacroBodies = macroBodies ?? m.DefinedMacroBodies,
            ExtensionImports = imports ?? m.ExtensionImports,
            RequiredFeatures = m.RequiredFeatures,
            SourceMap = m.SourceMap,
            DefaultFunctionStaticSizes = m.DefaultFunctionStaticSizes,
        };

    private static BytecodeModule WithVariable(BytecodeModule m, string name, Func<VariableSlotDescriptor, VariableSlotDescriptor> change)
    {
        VariableSlotDescriptor old = m.StaticVariables.Single(v => v.Name == name);
        return With(m, variables: m.StaticVariables.Replace(old, change(old)));
    }

    /// <summary>A module that may be damaged is written without the check, and the reader must refuse it.</summary>
    private static InvalidDataException Refused(BytecodeModule module)
    {
        InvalidDataException reading = Assert.Throws<InvalidDataException>(
            () => BytecodeSerializer.Deserialize(BytecodeSerializer.SerializeUnchecked(module).AsSpan()));
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(module, output));
        Assert.Equal(0, output.Length);
        return reading;
    }

    [Theory]
    [InlineData("PRINTFORMSL \"{KM}\"", "5")]
    [InlineData("PRINTFORML %STRFORM(\"{NESTED} {CALLED} {INDEXED}\")%", "6 14 9")]
    [InlineData("SETVAR \"SLOT\", KM + 1\nPRINTFORML {GETVAR(\"SLOT\")} {A:5}", "6 6")]
    [InlineData("PRINTFORML %STRFORM(\"{NOTHING 8}{COMMENTED}\")%", "83")]
    public void RunTimeText_SeesTheSameMacrosFromTheFileAsFromSource(string statement, string expected)
    {
        const string header = "#DEFINE KM 5\n#DEFINE NESTED KM + 1\n#DEFINE CALLED TWICE(KM + 2)\n#DEFINE SLOT A:KM\n"
            + "#DEFINE INDEXED (SLOT + 3)\n#DEFINE NOTHING\n#DEFINE COMMENTED 3 ;#; + 100\n";
        CompilationResult compiled = CompileResult(
            $"@SYSTEM_TITLE\nA:5 = 6\n{statement}\nQUIT\n@TWICE(X)\n#FUNCTION\n#DIM X\nRETURNF X * 2\n", header);

        string source = Run(compiled.Module);
        Assert.Contains(expected, source);
        Assert.Equal(source, Run(Reload(compiled.Module)));
        Assert.Equal(string.Join(' ', compiled.Module.DefinedMacros), string.Join(' ', Reload(compiled.Module).DefinedMacros));
    }

    [Theory]
    [InlineData("PRINTFORML %STRFORM(\"{CLAMP2(5)}\")%")]
    [InlineData("PRINTFORML {GETMETH(\"CLAMP2\", 0, 5)}")]
    [InlineData("PRINTFORML {VIAMACRO}")]
    public void FunctionsThatOnlyRunTimeTextOrAMacroCalls_KeepTheirBodies(string statement)
    {
        BytecodeModule module = Compile(
            $"@SYSTEM_TITLE\n{statement}\nQUIT\n@CLAMP2(X)\n#FUNCTION\n#DIM X\nRETURNF X * 2\n",
            statement.Contains("VIAMACRO", StringComparison.Ordinal) ? "#DEFINE VIAMACRO CLAMP2(5)\n" : null,
            CompilerOptions.Default with { IgnoreUncalledFunction = true });

        Assert.StartsWith("10\n", Run(Reload(module)));
    }

    [Theory]
    [InlineData("TARGET")]
    [InlineData("MASTER")]
    [InlineData("PALAMLV")]
    [InlineData("EXPLV")]
    public void ABuiltInThatTheEngineWrites_MayNotBeCharacterData(string name)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTFORML {TARGET}{MASTER}{PALAMLV:1}{EXPLV:1}\nQUIT\n");
        BytecodeModule damaged = WithVariable(module, name, v => v with { IsCharaData = true });

        Assert.Contains(name, Refused(damaged).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OpCode.BuiltinInstruction)]
    [InlineData(OpCode.BuiltinCallInt)]
    [InlineData(OpCode.BuiltinCallStr)]
    public void UnknownBuiltInNumbers_AreRefusedAtLoad(OpCode op)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTL x\nQUIT\n");
        foreach (int number in new[] { 0, 5000, 65_537 })
        {
            var unknown = new Instruction(op, 0, 0, 0, 0, 0, number);
            Assert.Contains("unknown built-in number", Refused(With(module, module.Instructions.SetItem(0, unknown))).Message);
        }
    }

    [Theory]
    [InlineData(OpCode.BeginSystemPhase, 0, 0, 200)]
    [InlineData(OpCode.BeginSystemPhase, 0x0100, 0, 1)]
    [InlineData(OpCode.PrintLine, 0x4000, 0, 0)]
    [InlineData(OpCode.FormatStr1, 0, 0x4000, 0)]
    [InlineData(OpCode.JumpIfCmpImm, 9, 0, 0)]
    [InlineData(OpCode.CmpIntImm, 6, 0, 0)]
    public void ReservedOperands_AreRefusedAtLoadWithoutTheVerifier(OpCode op, int aux, int d, int immediate)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTL x\nQUIT\n");
        var reserved = new Instruction(op, (ushort)aux, 0, 0, 0, (ushort)d, immediate);

        Assert.Contains("A newer Hypera may have written this file.", Refused(With(module, module.Instructions.SetItem(0, reserved))).Message);
    }

    [Fact]
    public void APluginInstructionNamedLikeANewBuiltInOne_IsStillReportedAsMissing()
    {
        BytecodeModule module = Compile(
            "@SYSTEM_TITLE\nPRINTFORML {HPR_HASINSTR(\"BLINK\")}\n", erh: "#HPR_INSTR BLINK()\n");
        ExtensionImport import = Assert.Single(module.ExtensionImports);
        BytecodeModule later = With(
            module,
            strings: [.. module.StringConstants.Select(static s => s == "BLINK" ? "CLEARLINE" : s)],
            imports: [import with { Signature = import.Signature with { Name = "CLEARLINE" } }]);

        Assert.StartsWith("0\n", Run(later), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void AGapInTheLocalSlotsOfAFunction_IsRefusedAtLoad(int slot)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\n#DIM DYNAMIC d\nd = 1\nQUIT\n");
        FunctionDescriptor title = module.Functions.Single(static f => f.Name == "SYSTEM_TITLE");
        VariableSlotDescriptor local = title.LocalVariables.Single(static v => v.Name == "d");
        FunctionDescriptor gapped = title with { LocalVariables = title.LocalVariables.Replace(local, local with { SlotId = slot }) };

        Assert.Contains("has slot", Refused(With(module, functions: module.Functions.Replace(title, gapped))).Message);
    }

    [Fact]
    public void ReservedValuesAndBytesAfterTheEnd_AreRefused()
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nQUIT\n"));
        // Header, an empty extension area, six sizes, the option bits, then the mode byte.
        int mode = BytecodeModuleHeader.SizeInBytes + 4;
        for (int i = 0; i < 6; i++)
        {
            while ((heb[mode++] & 0x80) != 0)
            {
            }
        }

        mode += 4;
        Assert.Equal(0, heb[mode] & 0x80);

        byte[] Patch(params byte[] bytes) => [.. heb[..mode], .. bytes, .. heb[(mode + 1)..]];
        BytecodeSerializer.Deserialize(Patch((byte)(heb[mode] | 0x80), 0x07).AsSpan());
        byte[][] reserved =
        [
            Patch((byte)(heb[mode] | 2)),
            Patch((byte)(heb[mode] | 0x0C)),
            Patch((byte)(heb[mode] | 0x60)),
            Patch((byte)(heb[mode] | 0x80), 0x18),
            Patch((byte)(heb[mode] | 0x80), 0x20),
            Patch((byte)(heb[mode] | 0x80), 0x80),
            [.. heb, 0],
        ];
        Assert.All(reserved, bytes => Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(bytes.AsSpan())));
    }

    [Theory]
    [InlineData("FEAT", 2, 0)]
    [InlineData("FEAT", 1, 0)]
    [InlineData("EXTI", 2, 0)]
    [InlineData("FNAT", 1, 3)]
    [InlineData("FEAT", 1, 3)]
    public void AKnownSectionInAnotherForm_IsRefused(string tag, int version, int flags)
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nQUIT\n"));
        var section = new byte[17];
        Encoding.ASCII.GetBytes(tag, section);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(4), (ushort)flags);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(6), (ushort)version);
        section[8] = 1;
        int area = BytecodeModuleHeader.SizeInBytes;
        byte[] patched = [.. heb[..area], 1, 0, 0, 0, .. section, .. heb[(area + 4)..]];

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(patched.AsSpan()));
        Assert.IsType<BytecodeCompatibilityException>(ex.InnerException);
    }

    [Fact]
    public void UnknownHeaderFlags_AskForANewerHypera()
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nQUIT\n"));
        heb[7] |= 1;

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(heb.AsSpan()));
        var refusal = Assert.IsType<BytecodeCompatibilityException>(ex.InnerException);
        Assert.Equal(BytecodeIncompatibility.UnknownHeaderFlags, refusal.Reason);
        Assert.Contains("newer Hypera", ex.Message);
    }

    [Fact]
    public void SizesThatWouldExhaustMemory_AreRefused()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n");
        int free = module.StaticVariables.Max(static v => v.SlotId) + 1;
        VariableSlotDescriptor Chara(int slot, string name, int size) => new(
            slot, name, VariableValueKind.Int, VariableScopeKind.CharacterDim, [size], IsCharaData: true, IsGameDefined: true);

        Refused(With(module, variables: module.StaticVariables.Add(Chara(free, "BIGC", 50_000_000))));
        Refused(With(module, variables: module.StaticVariables.AddRange(
            Enumerable.Range(0, 9).Select(i => Chara(free + i, $"C{i}", 1_000_000)))));
        Refused(With(module, variables: module.StaticVariables.Add(Chara(0x3FFFFFF0, "FAR", 1))));
    }

    [Fact]
    public void NamesAndReferencesThatDecodeToMoreThanTheirBytes_AreRefused()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nCALL F\nQUIT\n@F\n#DIM V\nV = 1\n");
        var options = new BytecodeReadOptions { MaxScopedNameTextLength = 1, MaxStaticLocalReferenceCount = 0 };
        byte[] heb = BytecodeSerializer.Serialize(module);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(heb.AsSpan(), options));
        Assert.Contains("names of its static variables", ex.Message);
        ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(
            heb.AsSpan(), options with { MaxScopedNameTextLength = 1000 }));
        Assert.Contains("refer to their static variables", ex.Message);
    }

    [Fact]
    public void PartlyOverlappingBodies_AreRefused_AndIdenticalOnesAreNot()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTL a\nPRINTL b\nQUIT\n@F\nPRINTL c\n");
        FunctionDescriptor title = module.Functions.Single(static f => f.Name == "SYSTEM_TITLE");
        FunctionDescriptor other = module.Functions.Single(static f => f.Name == "F");

        Reload(With(module, functions: module.Functions.Replace(
            other, other with { EntryPc = title.EntryPc, InstructionCount = title.InstructionCount })));
        BytecodeModule overlapping = With(module, functions: module.Functions.Replace(
            other, other with { EntryPc = title.EntryPc + 1, InstructionCount = title.InstructionCount - 1 }));
        Assert.Contains("overlap", Refused(overlapping).Message);
    }

    [Fact]
    public void APrivateConstant_StillSaysThatTheGameDeclaredItWhenReadBack()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\n#DIM CONST X = 5\nPRINTFORML {X}\nQUIT\n");
        static VariableSlotDescriptor Local(BytecodeModule m) =>
            m.Functions.Single(static f => f.Name == "SYSTEM_TITLE").LocalVariables.Single(static v => v.Name == "X");

        Assert.True(Local(module).IsGameDefined);
        Assert.True(Local(Reload(module)).IsGameDefined);
    }

    [Fact]
    public void ADeserializedModule_IsIdentifiedByTheBytesOfItsFile()
    {
        byte[] plain = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nQUIT\n"));
        const int area = BytecodeModuleHeader.SizeInBytes;
        byte[] section = new byte[16 + 3];
        Encoding.ASCII.GetBytes("NEWS", section);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(section.AsSpan(8), 3);
        byte[] heb = [.. plain[..(area + 4)], .. section, .. plain[(area + 4)..]];
        BinaryPrimitives.WriteUInt32LittleEndian(heb.AsSpan(area), BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(area)) + 1);
        string file = Convert.ToHexStringLower(SHA256.HashData(heb));

        Assert.Equal(file, SaveStateGameIdentity.ComputeModuleFingerprint(BytecodeSerializer.Deserialize(heb.AsSpan())));
        using var stream = new MemoryStream(heb);
        Assert.Equal(file, SaveStateGameIdentity.ComputeModuleFingerprint(BytecodeSerializer.Deserialize(stream)));
    }

    [Fact]
    public void AnUnknownBuiltInVariable_IsRefusedByName()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTFORML {DAY}\nQUIT\n");
        byte[] later = BytecodeSerializer.SerializeUnchecked(WithVariable(module, "DAY", static v => v with { Name = "ZZNEWBUILTIN" }));

        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(later.AsSpan()));
        Assert.Contains("ZZNEWBUILTIN", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    [InlineData(-1)]
    public void AnUnknownAudioOperation_IsRefusedAtLoad(int operation)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nSTOPBGM\nQUIT\n");
        int at = Enumerable.Range(0, module.Instructions.Length).First(i => module.Instructions[i].Op == OpCode.AudioOp);
        Instruction later = module.Instructions[at] with { Immediate = operation };

        Assert.Contains("audio operation", Refused(With(module, module.Instructions.SetItem(at, later))).Message);
    }

    [Theory]
    [InlineData(OpCode.YieldFrame)]
    [InlineData(OpCode.GraphicsCreate)]
    [InlineData(OpCode.GraphicsDispose)]
    [InlineData(OpCode.GraphicsClear)]
    [InlineData(OpCode.GraphicsDrawSprite)]
    [InlineData(OpCode.GraphicsDrawText)]
    [InlineData(OpCode.GraphicsDrawRect)]
    [InlineData(OpCode.GraphicsCompose)]
    [InlineData(OpCode.SpriteCreate)]
    [InlineData(OpCode.SpriteDispose)]
    [InlineData(OpCode.CbgSetGraphics)]
    [InlineData(OpCode.CbgSetButtonMap)]
    [InlineData(OpCode.CbgSetSprite)]
    [InlineData(OpCode.CbgClear)]
    public void AnOperationThatNoCompilerEmits_IsRefusedAtLoad(OpCode op)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTL x\nQUIT\n");

        Assert.Contains(op.ToString(), Refused(With(module, module.Instructions.SetItem(0, Instruction.Simple(op)))).Message);
    }

    [Fact]
    public void FunctionsThatShareABody_MustHaveTheSameFrameLocals()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nPRINTL a\nQUIT\n@F\nPRINTL c\n");
        FunctionDescriptor title = module.Functions.Single(static f => f.Name == "SYSTEM_TITLE");
        FunctionDescriptor other = module.Functions.Single(static f => f.Name == "F");
        var local = new VariableSlotDescriptor(0, "L", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, []);
        BytecodeModule shared = With(module, functions: module.Functions.Replace(other, title with
        {
            FunctionId = other.FunctionId,
            Name = other.Name,
            LocalVariables = [.. title.LocalVariables, local],
        }));

        Assert.False(BytecodeVerifier.TryVerify(shared, BytecodeReadOptions.Default, out string? error));
        Assert.Contains("frame-local", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ManyJumpsThroughOneLargeTable_AreVerifiedWithoutRescanningIt()
    {
        const int Count = 60_000;
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n");
        ImmutableArray<Instruction> code =
            [.. Enumerable.Repeat(Instruction.Reg1(OpCode.JumpTable, 0), Count), Instruction.Simple(OpCode.ReturnVoid)];
        var jumps = new BytecodeModule
        {
            Header = module.Header,
            CompilerOptions = module.CompilerOptions,
            Instructions = code,
            DenseIntJumpTables = [new DenseIntJumpTable(0, 1, [.. Enumerable.Repeat(1, Count)])],
            Functions = [new FunctionDescriptor(0, "F", 0, code.Length, 1, 1, false, null, default, [], [])],
        };

        var watch = Stopwatch.StartNew();
        Assert.True(BytecodeVerifier.TryVerify(jumps, new BytecodeReadOptions { MaxDecodeParallelism = 1 }, out string? error), error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public void MacroTextIsLimited_AndTheWriterRefusesWhatTheReaderWould()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n", "#DEFINE LONG 1\n");

        Refused(With(module, macroBodies: [new string('1', 70_000)]));
        Refused(With(module, macros: [.. Enumerable.Range(0, 200).Select(static i => $"M{i}")],
            macroBodies: [.. Enumerable.Repeat(new string('1', 60_000), 200)]));
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(With(module, macroBodies: []), output));
    }

    [Fact]
    public void EveryVariableSaysWhetherTheGameDeclaredIt()
    {
        BytecodeModule module = Reload(Compile(
            "@SYSTEM_TITLE\nCALL F(1)\nQUIT\n@F(ARG)\n#DIM P\n#DIM CONST K = 3\nLOCAL = ARG + K + P + GG + CC + ZZ\n",
            "#DIM GG\n#DIM CONST ZZ = 0\n#DIM CHARADATA CC\n"));

        Assert.Equal(
            ["CC", "GG", "K@F", "P@F", "ZZ"],
            module.StaticVariables.Where(static v => v.IsGameDefined).Select(static v => v.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("ABS")]
    [InlineData("PRINTL")]
    [InlineData("DEFER")]
    [InlineData("TARGET")]
    [InlineData("HPR_ENV_NETWORK")]
    public void AGameVariableWinsOverANameThatTheEngineAddedLater(string later)
    {
        // What an engine that has since added this name sees: the game's variable already has it, and the file
        // lists no built-in of that name. What the engine itself does under the name must not reach the variable.
        BytecodeModule module = Compile(
            "@SYSTEM_TITLE\nSCORE:1 = 42\nPRINTFORML {GETVAR(\"SCORE:1\")} {GETVAR(\"SCORE:0\")}\nQUIT\n", "#DIM SAVEDATA SCORE, 3\n");
        module = With(module, variables: module.StaticVariables.RemoveAll(v => v.Name == later));
        BytecodeModule renamed = With(
            WithVariable(module, "SCORE", v => v with { Name = later }),
            strings: [.. module.StringConstants.Select(s => s.Replace("SCORE", later, StringComparison.Ordinal))]);

        Assert.StartsWith("42 0\n", Run(Reload(renamed)));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void TheNetworkVariable_IsAskedOfTheHostThatRunsTheFile(BytecodeOptimizationProfile profile)
    {
        BytecodeModule module = Reload(Compile(
            "@SYSTEM_TITLE\nPRINTFORML {HPR_ENV_NETWORK}\nIF HPR_ENV_NETWORK\nPRINTL online\nENDIF\nQUIT\n",
            options: CompilerOptions.Default with { OptimizationProfile = profile }));

        Assert.StartsWith("0\n[", Run(module));
        Assert.StartsWith("1\nonline\n", Run(module, new HyperaEnvironment(NetworkAllowed: true)));
    }

    [Fact]
    public void UnknownEventFlagsAndBooleans_AreRefused()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n@EVENTTRAIN\n#PRI\nPRINTL a\n");
        FunctionDescriptor handler = module.Functions.Single(static f => f.Name == "EVENTTRAIN");
        Refused(With(module, functions: module.Functions.Replace(
            handler, handler with { EventFlags = handler.EventFlags | (EventDirectiveFlags)0x40 })));

        byte[] heb = BytecodeSerializer.Serialize(module);
        byte[] label = Encoding.UTF8.GetBytes(module.ReplaceConfig.MoneyLabel);
        int moneyFirst = heb.AsSpan().IndexOf([(byte)label.Length, .. label]) + 1 + label.Length;
        Assert.InRange(heb[moneyFirst], 0, 1);
        heb[moneyFirst] = 2;
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(heb.AsSpan()));
    }

    [Fact]
    public void AGameFunctionWinsOverAMethodThatTheEngineAddedLater()
    {
        BytecodeModule module = Compile(
            "@SYSTEM_TITLE\nCALLF ABZ(1)\nQUIT\n@ABZ(X)\n#FUNCTION\n#DIM X\nRETURNF 100\n",
            options: CompilerOptions.Default with { AllowFunctionOverloading = false });
        FunctionDescriptor old = module.Functions.Single(static f => f.Name == "ABZ");
        module = Reload(With(module, functions: module.Functions.Replace(old, old with { Name = "ABS" })));
        var engine = new EmueraEngine(module, new CompilerMemoryVfs());
        module.TryGetFunctionByName("SYSTEM_TITLE", out FunctionDescriptor? title);
        engine.PushEntryFrame(title!);

        // ABS existed when the game was published, so the built-in is what its text meant.
        Assert.Equal(3, new RuntimeDynamicCompiler(module).EvaluateIntExpression(engine, null, "ABS(-3)"));
        var later = new RuntimeDynamicCompiler(module) { MethodIsNewerThanGame = static kind => kind == BuiltinMethodKind.ABS };
        Assert.Equal(100, later.AttachTo(engine).EvaluateIntExpression(engine, null, "ABS(-3)"));
    }

    [Fact]
    public void DataFilesAreReadAsTheGameWasCompiled()
    {
        const string script = "@SYSTEM_TITLE\nPRINTFORML [%MONEYLABEL%]\nQUIT\n";
        string game = Folder("packed", script, ("_Replace.csv", "お金の単位,GOLD\n"));
        byte[] heb;
        using (HyperaGameHost source = HyperaGameHost.LoadFromDirectory(game))
        {
            heb = BytecodeSerializer.Serialize(source.Module);
        }

        // Without the file in the package, the table that the module carries is used.
        File.Delete(Path.Combine(game, "CSV", "_Replace.csv"));
        File.WriteAllBytes(Path.Combine(game, "game.heb"), heb);
        Assert.Contains("[GOLD]", Output(game));

        // A module compiled to ignore the file ignores it, whatever the configuration now says.
        string ignoring = Folder("ignoring", script, ("_Replace.csv", "お金の単位,GOLD\n"));
        File.WriteAllBytes(Path.Combine(ignoring, "game.heb"), BytecodeSerializer.Serialize(
            Compile(script, options: CompilerOptions.Default with { UseReplaceFile = false })));
        Assert.DoesNotContain("GOLD", Output(ignoring));
    }

    [Fact]
    public void FallingBackToSource_IsAnnounced()
    {
        string game = Folder("damaged", "@SYSTEM_TITLE\nPRINTL from source\nQUIT\n");
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nPRINTL from file\nQUIT\n"));
        heb[4] = 4;
        File.WriteAllBytes(Path.Combine(game, "game.heb"), heb);

        using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(game, new HyperaGameLoadOptions { AutoStartSystemFlow = false, Language = "en" });
        Assert.Equal((ushort)4, host.PrebuiltBytecodeFallback?.FoundVersion);
        // In the player's language, not in the program's.
        Assert.Contains(
            host.Engine.ConsoleBuffer.GetAllPlainTextLines(),
            static line => line == HyperaLocalizer.Default.Format("diag.heb.fallback_to_source", "en", null, "4"));
        using var shared = HyperaGameHost.LoadFromDirectory(game, new HyperaGameLoadOptions { SharedPackage = host.CreateSharedPackage() });
        Assert.NotNull(shared.PrebuiltBytecodeFallback);
    }

    [Fact]
    public void AParameterThatTheOptimiserDrops_KeepsItsKindAndDefault()
    {
        BytecodeModule module = Compile(
            "@SYSTEM_TITLE\n#DIM V\nCALL F(, , , V)\nQUIT\n@F(ARG:1 = 7, ARGS:1 = \"text\", X = 3, R)\n#DIM DYNAMIC X\n#DIM REF R\nPRINTL a\n",
            options: CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.Release });
        ImmutableArray<FunctionParameterDescriptor> compiled = module.Functions.Single(static f => f.Name == "F").Parameters;

        Assert.Equal([-1, -1], compiled.Take(2).Select(static p => p.RegisterOrSlotIndex));
        Assert.Equal(compiled.ToArray(), Reload(module).Functions.Single(static f => f.Name == "F").Parameters.ToArray());
        Assert.Equal((VariableValueKind.Int, 7L), (compiled[0].ValueKind, compiled[0].DefaultIntValue));
        Assert.Equal((VariableValueKind.Str, "text"), (compiled[1].ValueKind, compiled[1].DefaultStrValue));
        Assert.True(compiled[3].IsByRef);
        Assert.True(compiled[3].RegisterOrSlotIndex >= 0);
    }

    [Fact]
    public void ASampleIsNotAddedForAGameThatFaults()
    {
        string game = Folder("faulty", "@SYSTEM_TITLE\nTHROW broken\n");
        string corpus = Path.Combine(_work, "corpus");
        Directory.CreateDirectory(corpus);

        Assert.Throws<InvalidOperationException>(() => HebCorpus.Add(corpus, "faulty", game));
        Assert.Empty(Directory.EnumerateFileSystemEntries(corpus));
    }

    private string Folder(string name, string erb, params (string Name, string Text)[] csv)
    {
        string game = Path.Combine(_work, name);
        Directory.CreateDirectory(Path.Combine(game, "ERB"));
        Directory.CreateDirectory(Path.Combine(game, "CSV"));
        File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), erb);
        foreach ((string file, string text) in csv)
        {
            File.WriteAllText(Path.Combine(game, "CSV", file), text, new UTF8Encoding(true));
        }

        return game;
    }

    private static string Output(string game)
    {
        using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(game, new HyperaGameLoadOptions { AutoStartSystemFlow = true });
        host.Engine.Step(1_000_000);
        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }
}
