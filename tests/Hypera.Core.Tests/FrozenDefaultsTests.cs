using System.Collections;
using System.Globalization;
using System.Reflection;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Runtime;
using System.Text.RegularExpressions;
using Hypera.VirtualFs;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests;

/// <summary>
/// What a published <c>.heb</c> file takes from the engine instead of from itself.
/// </summary>
public sealed class FrozenDefaultsTests
{
    private const string Why =
        "OLD GAMES CHANGE WITH THIS LINE. A published .heb has no source code and takes this value from the engine, " +
        "so every game that was already published behaves differently after your change. Do not simply edit the " +
        "fixture. Keep the old value for files without an engine stamp: write a stamp into a new optional section of " +
        ".heb and choose by it (see the remarks on BytecodeSerializer). A new name (instruction, method, built-in " +
        "variable, reserved word, event) must lose to the same name in an old file; a new built-in method must also " +
        "be reported by BuiltinMethodBaseline.IsNewer. A reader limit may only be raised. Only when nothing that " +
        "was published can tell the difference, update Fixtures/frozen-defaults.txt.";

    [Fact]
    public void DefaultsThatPublishedGamesRelyOn_MatchTheFrozenFixture()
    {
        using Stream stream = typeof(FrozenDefaultsTests).Assembly.GetManifestResourceStream("frozen-defaults.txt")!;
        using var reader = new StreamReader(stream);
        var frozen = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        HashSet<string> actual = Current().ToHashSet(StringComparer.Ordinal);

        string[] problems =
        [
            .. frozen.Except(actual).Order(StringComparer.Ordinal).Select(static line => "was:    " + line),
            .. actual.Except(frozen).Order(StringComparer.Ordinal).Select(static line => "is now: " + line),
        ];
        Assert.True(problems.Length == 0, Why + Environment.NewLine + string.Join(Environment.NewLine, problems.Take(60)));
    }

    [Fact]
    public void EveryPresentMethodCountsAsKnownToPublishedGames() =>
        Assert.Equal(
            Enum.GetValues<BuiltinMethodKind>().Where(static kind => kind is > BuiltinMethodKind.HPR_ARGCOUNT and < BuiltinMethodKind.ResolveKeywordIndex),
            Enum.GetValues<BuiltinMethodKind>().Where(BuiltinMethodBaseline.IsNewer));

    private static IEnumerable<string> Current()
    {
        foreach (BuiltinVariableSpec v in BuiltinVariableCatalog.All.Concat(BuiltinVariableCatalog.SkiaRealProfileVariables))
        {
            yield return $"variable {Text(v)}";
        }

        // Start values of a new game without _Replace.csv.
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@SYSTEM_TITLE\nQUIT\n");
        BytecodeModule module = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs).Module;
        var variables = new VariableStore(module, new CharacterStore(module.CompilerOptions), 1);
        foreach (string name in new[] { "ASSI", "TARGET", "MASTER", "PLAYER", "NEXTCOM", "PREVCOM", "PBAND", "EJAC" })
        {
            yield return $"start {name} {variables.GetInt(name)}";
        }

        yield return $"start PALAMLV {Text(Enumerable.Range(0, 20).Select(i => variables.GetInt("PALAMLV", i)))}";
        yield return $"start EXPLV {Text(Enumerable.Range(0, 20).Select(i => variables.GetInt("EXPLV", i)))}";
        yield return $"start EMUERA_VERSION {variables.GetStr("EMUERA_VERSION")}";

        GameData data = CsvGameDataLoader.Default.Load(new CompilerMemoryVfs());
        foreach ((string name, int[] dimensions) in data.VariableSizes)
        {
            yield return $"csv size {name} {Text(dimensions)}";
        }

        foreach ((string name, CsvNameTable table) in data.NameTables)
        {
            yield return $"csv table {name} {table.Length}";
        }

        var reserved = (IEnumerable<string>)typeof(CsvGameDataLoader)
            .GetField("ReservedCsvStems", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (string stem in reserved)
        {
            yield return $"csv reserved {stem}";
        }

        foreach ((var code, var value) in ConfigLoader.Default.Load(new CompilerMemoryVfs()).RawValues)
        {
            yield return $"config {code} {Text(value)}";
        }

        foreach (string line in Properties("runtime", RuntimeOptions.Default)
            .Concat(Properties("replace", ReplaceConfiguration.Default))
            .Concat(Properties("limit", BytecodeReadOptions.Default)))
        {
            yield return line;
        }

        foreach (FieldInfo field in typeof(BytecodeAbi).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            yield return $"abi {field.Name} {Text(field.GetRawConstantValue())}";
        }

        foreach (OpCode op in Enum.GetValues<OpCode>().Where(OpCodeTraits.HasPcImmediate))
        {
            yield return $"jump operand {op}";
        }

        foreach (BuiltinInstructionSpec instruction in BuiltinInstructionCatalog.All)
        {
            yield return $"instruction name {instruction.Name}";
        }

        foreach (BuiltinMethodSpec method in BuiltinMethodCatalog.All.Concat(BuiltinMethodCatalog.SkiaRealProfileMethods))
        {
            yield return $"method name {method.Name}";
        }

        foreach (string set in new[] { "ReservedKeywordsCaseInsensitive", "ScopedVarForbiddenKeywordsCaseInsensitive" })
        {
            var words = (IEnumerable<string>)typeof(SymbolTable).GetField(set, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (string word in words)
            {
                yield return $"reserved word {word}";
            }
        }

        foreach (string line in Layouts().Concat(Random()).Concat(Tables()))
        {
            yield return line;
        }
    }

    /// <summary>
    /// How operands are packed into instructions. A published file holds the packed numbers, so a changed bit makes
    /// every published game execute something else, although a game compiled today behaves the same.
    /// </summary>
    private static IEnumerable<string> Layouts()
    {
        foreach (ImplicitCharaKind chara in Enum.GetValues<ImplicitCharaKind>())
        {
            yield return $"layout chara {chara} {BytecodeAbi.PackCharaAux(3, chara)}";
        }

        foreach (bool flag in new[] { false, true })
        {
            yield return $"layout form {flag} {BytecodeAbi.PackFormatStr1Aux((FormatStr1ValueKind)1, flag, default)}";
            yield return $"layout prefix {flag} {BytecodeAbi.PackAddStoreAux(default, flag, discardDst: false)}";
            yield return $"layout discard {flag} {BytecodeAbi.PackAddStoreAux(default, isPrefix: false, flag)}";
        }

        yield return $"layout form value {BytecodeAbi.PackFormatStr1Aux((FormatStr1ValueKind)2, false, default)}";
        yield return $"layout form print {BytecodeAbi.PackFormatStr1Aux(default, false, (FormatStr1PrintKind)5)}";
        yield return $"layout add origin {BytecodeAbi.PackAddStoreAux((VariableSlotOrigin)3, false, false)}";

        BytecodeAbi.PackInt32ToRegs(0x12345678, out ushort lo, out ushort hi);
        yield return $"layout int32 {lo} {hi}";

        CallArgTag[] tags =
        [
            (CallArgTag)1, (CallArgTag)2, (CallArgTag)3, default, (CallArgTag)3, (CallArgTag)2, (CallArgTag)1, (CallArgTag)2,
        ];
        yield return $"layout builtin arguments {BytecodeAbi.PackBuiltinArgTags(tags)}";
        yield return $"layout call arguments {BytecodeAbi.PackUserCallAux(tags, false, false)}";
        yield return $"layout call returning text {BytecodeAbi.PackUserCallAux([], true, false)}";
        yield return $"layout method call {BytecodeAbi.PackUserCallAux([], false, true)}";
        yield return $"layout by reference {BytecodeAbi.PackByRefTarget(0x01020304, (VariableSlotOrigin)2, 7)}";
        yield return $"layout reference window {BytecodeAbi.GetDynamicCallRefWindowBase(10, 3)} "
            + $"{BytecodeAbi.GetDynamicCallRefWindowBase(10, 9)}";
    }

    /// <summary>
    /// The numbers that a seed gives. A game that seeds RAND shows other things, and a replay or a save state of a
    /// published game goes another way, when one of these changes.
    /// </summary>
    private static IEnumerable<string> Random()
    {
        foreach (bool useNew in new[] { false, true })
        {
            foreach (long seed in new long[] { 0, 1, 42, -1, 0x1234567890 })
            {
                var random = new SfmtRandom(seed) { UseNewRandom = useNew };
                string draws = Text(Enumerable.Range(0, 8).Select(_ => random.NextInt64(1_000_000)).ToArray());
                string ranged = Text(Enumerable.Range(0, 4).Select(_ => random.NextInt64(-50, 50)).ToArray());
                random.Randomize(seed + 1);
                yield return $"random {(useNew ? "new" : "sfmt")} {seed} {draws} {ranged} {random.NextInt64(1_000_000)}";
            }

            // Far enough to reach the second block of the generator.
            var far = new SfmtRandom(7) { UseNewRandom = useNew };
            long last = 0;
            for (int i = 0; i < 2000; i++)
            {
                last = far.NextInt64(long.MaxValue);
            }

            yield return $"random {(useNew ? "new" : "sfmt")} 2000th {last}";
        }
    }

    /// <summary>
    /// What else the engine decides by a name or a number that no file holds.
    /// </summary>
    private static IEnumerable<string> Tables()
    {
        // A built-in that becomes calculated replaces what published games store in it.
        MethodInfo calculated = typeof(VariableStore)
            .GetMethod("ResolveCalcKind", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (BuiltinVariableSpec v in BuiltinVariableCatalog.All.Concat(BuiltinVariableCatalog.SkiaRealProfileVariables))
        {
            yield return $"calculated {v.Name} {calculated.Invoke(null, [v.Name])}";
        }

        // A new event or system function makes the engine call a function that a published game uses for itself.
        foreach (string list in new[] { "EventFunctionNames", "SystemFunctionNames" })
        {
            var names = (string[])typeof(SymbolTable).GetField(list, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (string name in names)
            {
                yield return $"{list} {name}";
            }
        }

        // Packages without UseLanguage in their configuration are read and measured with these.
        yield return $"code page default {ConfigLoader.Default.Load(new CompilerMemoryVfs()).RuntimeOptions.LanguageCodePage}";
        foreach (UseLanguage language in Enum.GetValues<UseLanguage>())
        {
            var vfs = new CompilerMemoryVfs().AddFile("emuera.config", $"内部で使用する東アジア言語:{language}\n");
            yield return $"code page {language} {ConfigLoader.Default.Load(vfs).RuntimeOptions.LanguageCodePage}";
        }

        // COM40 and the like are called by number.
        foreach (string regex in new[] { "ComFuncRegex", "ComAbleFuncRegex", "AblUpFuncRegex" })
        {
            var pattern = (Regex)typeof(SymbolTable).GetMethod(regex, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            yield return $"{regex} {pattern} {pattern.Options & RegexOptions.IgnoreCase}";
        }

        // A CSV file of a package without a byte order mark is read as Japanese or Chinese by what its bytes allow.
        byte[][] unmarked = [[0x82, 0xA0, 0x82, 0xA2], [0xC4, 0xE3, 0xBA, 0xC3], [0xB0, 0xA1]];
        foreach (byte[] bytes in unmarked)
        {
            yield return $"text {Convert.ToHexString(bytes)} {EncodingDetector.Default.Decode(bytes, out _)}";
        }

        // GETCONFIG and GETCONFIGS take the key by any of these names.
        var keys = (IReadOnlyDictionary<string, ConfigCode>)typeof(ConfigLoader)
            .GetField("KeyMap", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach ((string name, ConfigCode code) in keys)
        {
            yield return $"config key {name} {code}";
        }

        // Which file of CSV/ fills which table.
        var tables = (IEnumerable)typeof(CsvGameDataLoader)
            .GetField("NameCsvSpecs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (object table in tables)
        {
            yield return $"csv file {table}";
        }

        var aliases = (IReadOnlyDictionary<string, string>)typeof(CsvGameDataLoader)
            .GetField("AlsStemToTableKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach ((string stem, string table) in aliases)
        {
            yield return $"alias file {stem} {table}";
        }

        foreach (string extension in SourceFolderFiles.DataExtensions)
        {
            yield return $"data beside scripts {extension}";
        }
    }

    private static IEnumerable<string> Properties(string group, object options) => options.GetType()
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(static p => p.Name is not ("SoftLimitApprovalCallback" or "MaxDecodeParallelism"))
        .Select(p => $"{group} {p.Name} {Text(p.GetValue(options))}");

    private static string Text(object? value) => value switch
    {
        null => "null",
        string s => s.Replace("\n", "\\n", StringComparison.Ordinal),
        BuiltinVariableSpec v => string.Join(' ', v.GetType().GetProperties()
            .Where(static p => p.Name != "EqualityContract")
            .Select(p => $"{p.Name}={Text(p.GetValue(v))}")),
        IEnumerable items => "[" + string.Join(',', items.Cast<object?>().Select(Text)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };
}
