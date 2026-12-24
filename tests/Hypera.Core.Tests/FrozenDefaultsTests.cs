using System.Collections;
using System.Globalization;
using System.Reflection;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Runtime;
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
        Assert.DoesNotContain(Enum.GetValues<BuiltinMethodKind>(), BuiltinMethodBaseline.IsNewer);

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
