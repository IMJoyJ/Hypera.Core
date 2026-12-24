using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErhCompiler
{
    /// <summary>Parses <c>NAME(parameters)</c> after <c>#HPR_INSTR</c>, <c>#HPR_FUNC</c> or <c>#HPR_FUNCS</c>.</summary>
    private void ParseExtensionDeclaration(
        PreprocessedLine line,
        int pos,
        string directive,
        ExtensionValueKind returnKind,
        DiagnosticBag diagnostics)
    {
        void Error(string code, string message, int column, string[] args, string? key = null) =>
            diagnostics.ReportError(code, message, line.CreateSpan(column, 1), line.FilePath, line.RawLineText, [.. args], key);

        directive = "#" + directive.ToUpperInvariant();
        if (line.FilePath?.EndsWith(".ERH", StringComparison.OrdinalIgnoreCase) != true)
        {
            Error("ERA1921", $"'{directive}' is only allowed in an .ERH file.", 0, [directive]);
            return;
        }

        // A declaration holds no string literals, so the first ';' starts a comment.
        int comment = line.Text.IndexOf(';', pos);
        int end = comment < 0 ? line.Text.Length : comment;

        int nameStart = pos;
        string name = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
        if (name.Length == 0 || char.IsAsciiDigit(name[0]))
        {
            Error("ERA1910", $"A name is expected after '{directive}'.", nameStart, [directive]);
            return;
        }

        SourceSpan nameSpan = line.CreateSpan(nameStart, pos - nameStart);
        _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);
        if (pos >= end || line.Text[pos] != '(')
        {
            Error("ERA1911", $"'(' is expected after '{name}'.", Math.Min(pos, end), [name]);
            return;
        }

        int open = pos;
        int close = line.Text.IndexOf(')', open + 1);
        if (close < 0 || close >= end)
        {
            Error("ERA1912", $"')' is missing in the declaration of '{name}'.", end, [name]);
            return;
        }

        for (int i = close + 1; i < end; i++)
        {
            if (!char.IsWhiteSpace(line.Text[i]))
            {
                Error("ERA1914", $"Unexpected text after the declaration of '{name}'.", i, [name]);
                return;
            }
        }

        string parameterText = line.Text[(open + 1)..close];
        if (!ExtensionParameterParser.TryParseList(
                parameterText,
                returnKind == ExtensionValueKind.None,
                out ParsedExtensionParameters parsed,
                out ExtensionParameterParseError error))
        {
            string number = (error.ParameterIndex + 1).ToString();
            Error(
                "ERA1913",
                $"Parameter {number} of '{name}' is wrong: {error.Describe()}.",
                open + 1 + error.Position,
                [name, number, error.Suggestion ?? string.Empty],
                $"diag.ERA1913.{error.Reason}");
            return;
        }

        var signature = new ExtensionSignature(name, returnKind, parsed.Parameters, parsed.IsVariadic);
        _symbols.DeclareExtension(new ExtensionDeclaration(signature, parsed.IsForm, nameSpan, line.FilePath), diagnostics);
    }
}
