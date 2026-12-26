using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        /// <summary>Compiles a line that starts with the name of a declared extension instruction.</summary>
        private void CompileExtensionStatement(
            ExtensionDeclaration declaration,
            ReadOnlySpan<char> rawAfterName,
            PreprocessedLine line,
            int col1Based,
            int nameLength,
            SourceSpan lineSpan,
            SourceSpan afterName)
        {
            bool hasSpace = !rawAfterName.IsEmpty
                && (rawAfterName[0] is ' ' or '\t' || (_options.SystemAllowFullSpace && rawAfterName[0] == '\u3000'));
            if (!rawAfterName.IsEmpty && !hasSpace && IsCommentStartAt(rawAfterName, 0, _options.EnableSpecialCommentPrefixes, _isDebugMode))
            {
                rawAfterName = ReadOnlySpan<char>.Empty;
            }

            if (!declaration.IsStatement)
            {
                CompileBareMethodCallStatement(declaration.Name, rawAfterName, line, col1Based, lineSpan, storeResult: false);
                return;
            }

            if (!rawAfterName.IsEmpty && !hasSpace)
            {
                char sep = rawAfterName[0];
                if (sep == '\u3000')
                {
                    _diagnostics.ReportError(
                        "ERA1505",
                        $"Full-width space after instruction '{declaration.Name}' is forbidden when SystemAllowFullSpace is false.",
                        afterName,
                        _fn.FilePath,
                        null,
                        [declaration.Name]);
                }
                else
                {
                    _diagnostics.ReportError(
                        "ERA1506",
                        $"Unexpected character '{sep}' immediately after instruction '{declaration.Name}'.",
                        afterName,
                        _fn.FilePath,
                        null,
                        [declaration.Name, sep.ToString()]);
                }

                return;
            }

            ImmutableArray<ExprNode?> args = declaration.IsForm
                ? ParseExtensionFormArguments(declaration, rawAfterName, line, col1Based + nameLength, lineSpan)
                : ParseExtensionArguments(rawAfterName, line, col1Based + nameLength, lineSpan);

            args = _exprParser.BindExtensionArguments(declaration, args, lineSpan, _fn.FilePath, _diagnostics);
            _emitter.EmitExtensionCall(declaration, args, dstReturnReg: 0, isMethodCall: false);
        }

        private ImmutableArray<ExprNode?> ParseExtensionArguments(
            ReadOnlySpan<char> text,
            PreprocessedLine line,
            int col1Based,
            SourceSpan lineSpan)
        {
            var result = ImmutableArray.CreateBuilder<ExprNode?>();
            // The lexer drops a comment itself; it knows where string literals end.
            ReadOnlySpan<char> clean = TrimSpaces(text);
            if (clean.IsEmpty)
            {
                return [];
            }

            int lead = text.Length - TrimLeadingSpaces(text).Length;
            TokenStream ts = MakeStream(clean.ToString(), line, col1Based + lead, lineSpan);
            while (!ts.IsAtEnd)
            {
                if (ts.Match(ErbTokenKind.Comma))
                {
                    result.Add(null);
                    continue;
                }

                result.Add(_exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true));
                if (!ts.Match(ErbTokenKind.Comma))
                {
                    break;
                }
            }

            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1596", $"Unexpected token '{tok}' in argument list.", ts.Current.Span, _fn.FilePath, null, ["argument list", tok]);
            }

            return result.ToImmutable();
        }

        /// <summary>Everything after the comma that precedes the <c>FORM</c> parameter is FORM text.</summary>
        private ImmutableArray<ExprNode?> ParseExtensionFormArguments(
            ExtensionDeclaration declaration,
            ReadOnlySpan<char> text,
            PreprocessedLine line,
            int col1Based,
            SourceSpan lineSpan)
        {
            int before = declaration.Signature.Parameters.Length - 1;
            int start;
            ImmutableArray<ExprNode?> head = [];
            if (before == 0)
            {
                // As PRINTFORM does: only the separator goes, further spaces belong to the text.
                start = text.IsEmpty ? 0 : 1;
            }
            else
            {
                start = FindFormStart(text.ToString(), line, before);
                if (start < 0)
                {
                    return ParseExtensionArguments(text, line, col1Based, lineSpan);
                }

                head = ParseExtensionArguments(text[..(start - 1)], line, col1Based, lineSpan);
                while (start < text.Length && (text[start] is ' ' or '\t' || (_options.SystemAllowFullSpace && text[start] == '\u3000')))
                {
                    start++;
                }
            }

            var result = ImmutableArray.CreateBuilder<ExprNode?>(before + 1);
            result.AddRange(head);
            while (result.Count < before)
            {
                result.Add(null);
            }

            string form = text[start..].ToString();
            result.Add(form.Length == 0 && declaration.Signature.Parameters[before].IsOptional
                ? null
                : ParseFormString(form, line, col1Based + start, lineSpan));
            return result.ToImmutable();
        }

        /// <summary>
        /// Returns the position after the comma that ends the <paramref name="commas"/>th argument, or -1.
        /// The lexer that reads <c>CALL</c> arguments finds it, so FORM text begins where <c>CALL</c> would see the
        /// next argument.
        /// </summary>
        private int FindFormStart(string text, PreprocessedLine line, int commas)
        {
            // The arguments before the FORM text are parsed, and reported on, separately.
            var ignored = new DiagnosticBag();
            int pos = 0;
            while (commas > 0)
            {
                ImmutableArray<ErbToken> tokens = _lexer.TokenizeSlice(
                    text, ref pos, line.FileId, _fn.FilePath, line.LineNo, 1, ignored, LexModeFlags.None, stopChar: ',');
                if (pos >= text.Length)
                {
                    return -1;
                }

                pos++;
                commas--;

                // A macro may expand to several arguments.
                int depth = 0;
                foreach (ErbToken token in tokens)
                {
                    depth += token.Kind is ErbTokenKind.OpenParen or ErbTokenKind.OpenBracket ? 1
                        : token.Kind is ErbTokenKind.CloseParen or ErbTokenKind.CloseBracket ? -1
                        : 0;
                    if (depth == 0 && token.Kind == ErbTokenKind.Comma)
                    {
                        commas--;
                    }
                }
            }

            return pos;
        }
    }
}
