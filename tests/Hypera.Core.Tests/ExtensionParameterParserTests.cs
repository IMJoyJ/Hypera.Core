using System.Linq;
using Hypera.Bytecode;
using Xunit;

namespace Hypera.Tests;

public sealed class ExtensionParameterParserTests
{
    // Result notation: the kind of each parameter, "?" optional; then " ..." for variadic and " form" for FORM.
    private static string Describe(ParsedExtensionParameters parsed) =>
        string.Join(' ', parsed.Parameters.Select(p => p.Kind + (p.IsOptional ? "?" : "")))
        + (parsed.IsVariadic ? " ..." : "")
        + (parsed.IsForm ? " form" : "");

    [Theory]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData("INT color, INT alpha, INT ms?", "Int Int Int?")]
    [InlineData("str a, ref b, Refs c", "Str IntRef StrRef")]
    [InlineData("STR...", "Str? ...")]
    [InlineData("INT a?, INT... rest", "Int? Int? ...")]
    [InlineData("INT 色, FORM 文章", "Int Str form")]
    [InlineData("INT a?, form text?", "Int? Str? form")]
    public void TryParseList_AcceptsDeclarations(string text, string expected)
    {
        Assert.True(ExtensionParameterParser.TryParseList(text, true, out ParsedExtensionParameters parsed, out var error), error.ToString());
        Assert.Equal(expected, Describe(parsed));
    }

    [Theory]
    [InlineData("INT a,", ExtensionParameterError.MissingType, 1, 6)]
    [InlineData("INT a, LONG b", ExtensionParameterError.UnknownType, 1, 7)]
    [InlineData("INT2 a", ExtensionParameterError.UnknownType, 0, 0)]
    [InlineData("INT? a", ExtensionParameterError.MissingName, 0, 3)]
    [InlineData("INT", ExtensionParameterError.MissingName, 0, 3)]
    [InlineData("INT 1a", ExtensionParameterError.InvalidName, 0, 4)]
    [InlineData("INT ?", ExtensionParameterError.MissingName, 0, 4)]
    [InlineData("INT...a", ExtensionParameterError.UnexpectedText, 0, 6)]
    [InlineData("INT a b", ExtensionParameterError.UnexpectedText, 0, 6)]
    [InlineData("REF... a", ExtensionParameterError.VariadicKind, 0, 3)]
    [InlineData("FORM... a", ExtensionParameterError.VariadicKind, 0, 4)]
    [InlineData("INT...?", ExtensionParameterError.VariadicOptional, 0, 6)]
    [InlineData("INT... a?", ExtensionParameterError.VariadicOptional, 0, 8)]
    [InlineData("INT..., INT a", ExtensionParameterError.VariadicNotLast, 0, 0)]
    [InlineData("INT a, FORM b, INT c", ExtensionParameterError.FormNotLast, 1, 7)]
    [InlineData("INT a?, INT b", ExtensionParameterError.RequiredAfterOptional, 1, 8)]
    public void TryParseList_ReportsWhereAndWhy(string text, ExtensionParameterError reason, int index, int position)
    {
        Assert.False(ExtensionParameterParser.TryParseList(text, true, out _, out ExtensionParameterParseError error));
        Assert.Equal(new ExtensionParameterParseError(reason, index, position), error);
    }

    [Fact]
    public void TryParseList_AllowsFormOnlyInStatements()
    {
        Assert.False(ExtensionParameterParser.TryParseList("FORM text", false, out _, out ExtensionParameterParseError error));
        Assert.Equal(ExtensionParameterError.FormInFunction, error.Reason);
    }

    [Fact]
    public void TryParseList_OneStringPerParameter_AppliesTheSameRules()
    {
        Assert.True(ExtensionParameterParser.TryParseList(["INT color", "STR..."], true, out ParsedExtensionParameters parsed, out _));
        Assert.Equal("Int Str? ...", Describe(parsed));
        Assert.Equal("color", parsed.Parameters[0].Name);

        Assert.False(ExtensionParameterParser.TryParseList(["INT a?", " INT b"], true, out _, out var error));
        Assert.Equal(new ExtensionParameterParseError(ExtensionParameterError.RequiredAfterOptional, 1, 1), error);

        // A comma does not split a single parameter.
        Assert.False(ExtensionParameterParser.TryParseList(["INT a, INT b"], true, out _, out error));
        Assert.Equal(new ExtensionParameterParseError(ExtensionParameterError.UnexpectedText, 0, 5), error);
    }
}
