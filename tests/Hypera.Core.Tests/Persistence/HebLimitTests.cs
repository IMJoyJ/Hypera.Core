using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Persistence;

/// <summary>A game that compiles without an error can be written to a file.</summary>
public sealed partial class HebLimitTests
{
    private static string Repeat(int count, Func<int, string> line) => string.Concat(Enumerable.Range(0, count).Select(line));

    private static CompilationResult Compile(string erb, string? erh = null, string? sizes = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/A.ERB", erb);
        if (erh is not null)
        {
            vfs.AddFile("ERB/A.ERH", erh);
        }

        if (sizes is not null)
        {
            vfs.AddFile("CSV/VariableSize.csv", sizes);
        }

        return new ErbProjectCompiler(CompilerOptions.Default with { IgnoreUncalledFunction = false })
            .CompileProject(vfs, throwOnError: false);
    }

    private static void AssertRefused(CompilationResult result, string code, string file, int line, string name)
    {
        Diagnostic error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains(name, StringComparison.Ordinal));
        Assert.Equal(code, error.Code);
        Assert.Equal(file, error.FilePath, ignoreCase: true);
        Assert.Equal(line, error.Span.StartLine);
        using var localizer = new HyperaLocalizer();
        foreach (string locale in new[] { "en", "ja", "zh-CN" })
        {
            string text = error.FormatMessage(localizer, locale);
            Assert.Contains(name, text, StringComparison.Ordinal);
            Assert.DoesNotContain("{", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("FLAG,200000000\n", "FLAG")]
    [InlineData("CFLAG,2000000\n", "CFLAG")]
    public void BuiltinArrayThatNoFileHolds_IsAnError(string sizes, string name) =>
        AssertRefused(Compile("@SYSTEM_TITLE\nQUIT\n", sizes: sizes), "ERA1132", "CSV/VariableSize.csv", 0, "'" + name + "'");

    [Fact]
    public void CharacterDataThatNoFileHolds_IsAnErrorAtTheDeclaration() => AssertRefused(
        Compile("@SYSTEM_TITLE\nQUIT\n", erh: Repeat(9, static i => $"#DIM CHARADATA C{i}, 1000000\n")),
        "ERA1133", "ERB/A.ERH", 8, "C7");

    [Fact]
    public void ParametersLocalsAndHandlersThatNoFileHolds_AreErrorsAtTheLine()
    {
        AssertRefused(
            Compile("@SYSTEM_TITLE\nQUIT\n@F(" + string.Join(",", Enumerable.Range(0, 4097).Select(static i => $"ARG:{i}")) + ")\n"),
            "ERA1134", "ERB/A.ERB", 3, "@F");
        AssertRefused(
            Compile("@SYSTEM_TITLE\n" + Repeat(65_536, static i => $"#DIM V{i}\n") + "QUIT\n"),
            "ERA1135", "ERB/A.ERB", 1, "@SYSTEM_TITLE");
        AssertRefused(
            Compile("@SYSTEM_TITLE\nQUIT\n" + Repeat(100_001, static _ => "@EVENTTRAIN\n")),
            "ERA1136", "ERB/A.ERB", 100_003, "@EVENTTRAIN");
    }

    [Fact]
    public void TextThatNoFileHolds_IsNamedByTheWriter()
    {
        CompilationResult result = Compile("@SYSTEM_TITLE\nPRINTL LONGTEXT" + new string('a', 17 * 1024 * 1024) + "\nQUIT\n");

        Exception refused = Assert.ThrowsAny<Exception>(() => BytecodeSerializer.Serialize(result.Module));

        Assert.Contains("'LONGTEXT", refused.Message, StringComparison.Ordinal);
    }
}
