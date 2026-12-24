using System;
using System.Collections.Immutable;
using System.Linq;
using Hypera.Bytecode;
using Xunit;

namespace Hypera.Tests;

public sealed class ExtensionSignatureTests
{
    // Notation: "INT STR? REF REFS", a trailing "..." makes the last parameter repeat (zero or more).
    private static ExtensionSignature Sig(string parameters, string returns = "", string name = "FADE")
    {
        string[] parts = parameters.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool variadic = parts.Length > 0 && parts[^1].EndsWith("...", StringComparison.Ordinal);
        ImmutableArray<ExtensionParameter> list =
        [
            .. parts.Select(p => new ExtensionParameter(
                Kind(p.TrimEnd('.', '?')),
                p.EndsWith('?') || p.EndsWith("...", StringComparison.Ordinal))),
        ];
        return new ExtensionSignature(name, Kind(returns), list, variadic);
    }

    private static ExtensionValueKind Kind(string text) => text switch
    {
        "" => ExtensionValueKind.None,
        "INT" => ExtensionValueKind.Int,
        "STR" => ExtensionValueKind.Str,
        "REF" => ExtensionValueKind.IntRef,
        "REFS" => ExtensionValueKind.StrRef,
        _ => throw new ArgumentException(text),
    };

    [Theory]
    [InlineData("", "")]
    [InlineData("INT STR REF REFS", "INT STR REF REFS")]
    [InlineData("INT", "INT INT?")]
    [InlineData("INT INT?", "INT INT?")]
    [InlineData("INT INT", "INT INT?")]
    [InlineData("INT", "INT?")]
    [InlineData("", "INT?")]
    [InlineData("INT INT INT", "INT...")]
    [InlineData("INT INT?", "INT...")]
    [InlineData("INT...", "INT...")]
    [InlineData("STR INT...", "STR INT...")]
    [InlineData("INT INT...", "INT...")]
    [InlineData("INT? INT...", "INT...")]
    [InlineData("STR", "STR INT...")]
    public void CanBeServedBy_AcceptsProviderCoveringEveryCall(string declared, string provided) =>
        Assert.True(Sig(declared).CanBeServedBy(Sig(provided)));

    [Theory]
    // Game may pass more arguments than the provider takes.
    [InlineData("INT INT", "INT")]
    [InlineData("INT INT?", "INT")]
    [InlineData("INT...", "INT")]
    [InlineData("INT...", "INT? INT? INT?")]
    // Game may pass fewer arguments than the provider needs.
    [InlineData("INT", "INT INT")]
    [InlineData("INT INT?", "INT INT")]
    [InlineData("INT?", "INT")]
    [InlineData("INT...", "INT INT...")]
    // Wrong kind at some position.
    [InlineData("INT", "STR")]
    [InlineData("INT", "REF")]
    [InlineData("STR", "REFS")]
    [InlineData("INT STR?", "INT INT?")]
    [InlineData("INT...", "STR...")]
    [InlineData("INT INT STR", "INT...")]
    [InlineData("INT...", "INT STR? INT...")]
    [InlineData("STR INT...", "STR...")]
    public void CanBeServedBy_RejectsIncompatibleParameters(string declared, string provided) =>
        Assert.False(Sig(declared).CanBeServedBy(Sig(provided)));

    [Theory]
    [InlineData("", "INT")]
    [InlineData("INT", "")]
    [InlineData("INT", "STR")]
    public void CanBeServedBy_RejectsDifferentReturnKind(string declared, string provided) =>
        Assert.False(Sig("", declared).CanBeServedBy(Sig("", provided)));

    [Fact]
    public void CanBeServedBy_RejectsVariadicWithNothingToRepeat()
    {
        var broken = new ExtensionSignature("FADE", ExtensionValueKind.None, [], true);

        Assert.False(broken.CanBeServedBy(Sig("INT...")));
        Assert.False(Sig("INT").CanBeServedBy(broken));
    }

    [Fact]
    public void CanBeServedBy_IgnoresNameCaseAndParameterNames()
    {
        var game = new ExtensionSignature("fade", ExtensionValueKind.None, [new(ExtensionValueKind.Int, false, "color")], false);
        var plugin = new ExtensionSignature("FADE", ExtensionValueKind.None, [new(ExtensionValueKind.Int, false, "rgb")], false);

        Assert.True(game.CanBeServedBy(plugin));
        Assert.False(game.CanBeServedBy(plugin with { Name = "FLASH" }));
    }

    [Fact]
    public void ArgumentRange_FollowsOptionalAndVariadicParameters()
    {
        Assert.Equal((1, (int?)3), (Sig("INT STR? INT?").MinArguments, Sig("INT STR? INT?").MaxArguments));
        Assert.Equal((1, (int?)null), (Sig("STR INT...").MinArguments, Sig("STR INT...").MaxArguments));
    }

    [Fact]
    public void Equality_IgnoresNamesAndTheirLetterCase()
    {
        var first = new ExtensionSignature("fade", ExtensionValueKind.None, [new(ExtensionValueKind.Int, false, "color")], false);
        var second = new ExtensionSignature("FADE", ExtensionValueKind.None, [new(ExtensionValueKind.Int, false, "rgb")], false);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Equality_ComparesParameterContent()
    {
        ExtensionSignature first = Sig("INT STR?", name: "Fade");
        ExtensionSignature second = Sig("INT STR?", name: "FADE");

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, Sig("INT STR"));
        Assert.NotEqual(first, Sig("INT INT?"));
        Assert.NotEqual(first, Sig("INT STR?", "INT"));
    }
}
