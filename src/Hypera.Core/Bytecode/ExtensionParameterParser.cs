using System.Collections.Immutable;

namespace Hypera.Bytecode;

/// <summary>Why parameter text was rejected.</summary>
public enum ExtensionParameterError
{
    None,
    /// <summary>A type was expected: an empty item, or a trailing comma.</summary>
    MissingType,
    UnknownType,
    /// <summary>Only a repeating parameter may go without a name.</summary>
    MissingName,
    InvalidName,
    UnexpectedText,
    /// <summary>Only <c>INT</c> and <c>STR</c> can repeat.</summary>
    VariadicKind,
    /// <summary><c>?</c> on a repeating parameter, which already accepts zero arguments.</summary>
    VariadicOptional,
    VariadicNotLast,
    FormNotLast,
    /// <summary><c>FORM</c> in the parameters of an expression function.</summary>
    FormInFunction,
    RequiredAfterOptional,
    /// <summary><c>...</c> written after the name instead of the type.</summary>
    VariadicAfterName,
}

/// <param name="Reason">What is wrong.</param>
/// <param name="ParameterIndex">Zero-based number of the offending parameter.</param>
/// <param name="Position">Zero-based character offset in the string that was parsed.</param>
public readonly record struct ExtensionParameterParseError(ExtensionParameterError Reason, int ParameterIndex, int Position)
{
    /// <summary>The parameter as it was probably meant, when that is known.</summary>
    public string? Suggestion { get; init; }

    /// <summary>The reason in words, in English; the texts of the other languages are in the locale files.</summary>
    internal string Describe() => Reason switch
    {
        ExtensionParameterError.MissingType => "a type is expected",
        ExtensionParameterError.UnknownType => "unknown type; use INT, STR, FORM, REF or REFS",
        ExtensionParameterError.MissingName => "the parameter needs a name",
        ExtensionParameterError.InvalidName => "invalid parameter name",
        ExtensionParameterError.UnexpectedText => "unexpected text",
        ExtensionParameterError.VariadicKind => "only INT and STR can repeat",
        ExtensionParameterError.VariadicOptional => "a repeating parameter cannot take '?'",
        ExtensionParameterError.VariadicNotLast => "a repeating parameter must be last",
        ExtensionParameterError.FormNotLast => "FORM must be last",
        ExtensionParameterError.FormInFunction => "an expression function cannot take FORM",
        ExtensionParameterError.VariadicAfterName => $"'...' belongs to the type, not to the name; write {Suggestion}",
        _ => "a required parameter cannot follow an optional one",
    };
}

/// <param name="Parameter">A repeating parameter is optional.</param>
/// <param name="IsForm">Written as <c>FORM</c>. A way of writing only; the kind is <see cref="ExtensionValueKind.Str"/>.</param>
/// <param name="IsVariadic">Written with <c>...</c>.</param>
public readonly record struct ParsedExtensionParameter(ExtensionParameter Parameter, bool IsForm, bool IsVariadic);

/// <param name="Parameters">In declaration order.</param>
/// <param name="IsVariadic">The last parameter repeats.</param>
/// <param name="IsForm">The last parameter is written as <c>FORM</c>.</param>
public readonly record struct ParsedExtensionParameters(ImmutableArray<ExtensionParameter> Parameters, bool IsVariadic, bool IsForm);

/// <summary>
/// Parser for the parameter text of extension instructions, shared by ERH declarations and <c>plugin.json</c>.
/// One parameter is <c>TYPE [name[?]]</c> or <c>TYPE... [name]</c>. TYPE is <c>INT</c>, <c>STR</c>, <c>FORM</c>,
/// <c>REF</c> or <c>REFS</c> in any letter case.
/// </summary>
public static class ExtensionParameterParser
{
    /// <summary>Parses one parameter. Rules that involve other parameters are not checked here.</summary>
    public static bool TryParse(string text, out ParsedExtensionParameter parameter, out ExtensionParameterParseError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, 0, text.Length, 0, out parameter, out error);
    }

    /// <summary>
    /// Parses a comma-separated list, as written between the parentheses of a declaration, without the
    /// parentheses or comments. Blank text is an empty list. Only a statement may take <c>FORM</c>.
    /// </summary>
    public static bool TryParseList(
        string text,
        bool isStatement,
        out ParsedExtensionParameters parameters,
        out ExtensionParameterParseError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        var list = new ListBuilder(isStatement);
        if (!string.IsNullOrWhiteSpace(text))
        {
            int start = 0;
            for (int index = 0; start <= text.Length; index++)
            {
                int comma = text.IndexOf(',', start);
                int end = comma < 0 ? text.Length : comma;
                if (!TryParse(text, start, end, index, out ParsedExtensionParameter parsed, out error)
                    || !list.TryAdd(parsed, index, SkipSpaces(text, start, end), out error))
                {
                    parameters = default;
                    return false;
                }

                start = end + 1;
            }
        }

        parameters = list.Build();
        error = default;
        return true;
    }

    /// <summary>Parses one string per parameter, as in <c>plugin.json</c>. Error positions are within that string.</summary>
    public static bool TryParseList(
        IReadOnlyList<string> texts,
        bool isStatement,
        out ParsedExtensionParameters parameters,
        out ExtensionParameterParseError error)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var list = new ListBuilder(isStatement);
        for (int index = 0; index < texts.Count; index++)
        {
            string text = texts[index] ?? string.Empty;
            if (!TryParse(text, 0, text.Length, index, out ParsedExtensionParameter parsed, out error)
                || !list.TryAdd(parsed, index, SkipSpaces(text, 0, text.Length), out error))
            {
                parameters = default;
                return false;
            }
        }

        parameters = list.Build();
        error = default;
        return true;
    }

    private static bool TryParse(
        string text,
        int start,
        int end,
        int index,
        out ParsedExtensionParameter parameter,
        out ExtensionParameterParseError error)
    {
        parameter = default;
        error = default;

        int typeStart = SkipSpaces(text, start, end);
        int position = typeStart;
        while (position < end && char.IsLetter(text[position]))
        {
            position++;
        }

        if (typeStart == end)
        {
            error = new(ExtensionParameterError.MissingType, index, typeStart);
            return false;
        }

        ReadOnlySpan<char> type = text.AsSpan(typeStart, position - typeStart);
        bool isForm = type.Equals("FORM", StringComparison.OrdinalIgnoreCase);
        ExtensionValueKind kind =
            isForm || type.Equals("STR", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.Str
            : type.Equals("INT", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.Int
            : type.Equals("REF", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.IntRef
            : type.Equals("REFS", StringComparison.OrdinalIgnoreCase) ? ExtensionValueKind.StrRef
            : ExtensionValueKind.None;

        // The type word must end here: "INT2" and "INTx?" are not "INT" followed by something.
        bool isVariadic = text.AsSpan(position, end - position).StartsWith("...", StringComparison.Ordinal);
        if (kind == ExtensionValueKind.None
            || (position < end && !isVariadic && text[position] != '?' && !char.IsWhiteSpace(text[position])))
        {
            error = new(ExtensionParameterError.UnknownType, index, typeStart);
            return false;
        }

        if (isVariadic)
        {
            if (isForm || kind is not (ExtensionValueKind.Int or ExtensionValueKind.Str))
            {
                error = new(ExtensionParameterError.VariadicKind, index, position);
                return false;
            }

            position += 3;
            if (position < end && text[position] == '?')
            {
                error = new(ExtensionParameterError.VariadicOptional, index, position);
                return false;
            }

            if (position < end && !char.IsWhiteSpace(text[position]))
            {
                error = new(ExtensionParameterError.UnexpectedText, index, position);
                return false;
            }
        }

        position = SkipSpaces(text, position, end);
        string? name = null;
        bool isOptional = isVariadic;
        if (position < end)
        {
            if (text[position] == '?')
            {
                error = new(ExtensionParameterError.MissingName, index, position);
                return false;
            }

            int nameStart = position;
            while (position < end && (char.IsLetterOrDigit(text[position]) || text[position] == '_'))
            {
                position++;
            }

            if (!isVariadic && kind is ExtensionValueKind.Int or ExtensionValueKind.Str && !isForm)
            {
                // "INT v..." and "INT ...v" both mean "INT... v".
                ReadOnlySpan<char> written = text.AsSpan(nameStart, end - nameStart).Trim();
                if (written.StartsWith("...") || written.EndsWith("..."))
                {
                    string meant = written.Trim('.').Trim().ToString();
                    error = new(ExtensionParameterError.VariadicAfterName, index, written.StartsWith("...") ? nameStart : position)
                    {
                        Suggestion = $"{type.ToString().ToUpperInvariant()}... {meant}".TrimEnd(),
                    };
                    return false;
                }
            }

            if (position == nameStart || char.IsDigit(text[nameStart]))
            {
                error = new(ExtensionParameterError.InvalidName, index, nameStart);
                return false;
            }

            name = text[nameStart..position];
            if (position < end && text[position] == '?')
            {
                if (isVariadic)
                {
                    error = new(ExtensionParameterError.VariadicOptional, index, position);
                    return false;
                }

                isOptional = true;
                position++;
            }

            position = SkipSpaces(text, position, end);
            if (position < end)
            {
                error = new(ExtensionParameterError.UnexpectedText, index, position);
                return false;
            }
        }
        else if (!isVariadic)
        {
            error = new(ExtensionParameterError.MissingName, index, position);
            return false;
        }

        parameter = new(new ExtensionParameter(kind, isOptional, name), isForm, isVariadic);
        return true;
    }

    private static int SkipSpaces(string text, int position, int end)
    {
        while (position < end && char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        return position;
    }

    private sealed class ListBuilder(bool isStatement)
    {
        private readonly ImmutableArray<ExtensionParameter>.Builder _parameters = ImmutableArray.CreateBuilder<ExtensionParameter>();
        private bool _isVariadic;
        private bool _isForm;
        private bool _hasOptional;
        private int _lastIndex;
        private int _lastPosition;

        public bool TryAdd(in ParsedExtensionParameter parsed, int index, int position, out ExtensionParameterParseError error)
        {
            if (_isVariadic || _isForm)
            {
                ExtensionParameterError reason = _isVariadic
                    ? ExtensionParameterError.VariadicNotLast
                    : ExtensionParameterError.FormNotLast;
                error = new(reason, _lastIndex, _lastPosition);
                return false;
            }

            if (parsed.IsForm && !isStatement)
            {
                error = new(ExtensionParameterError.FormInFunction, index, position);
                return false;
            }

            if (_hasOptional && !parsed.Parameter.IsOptional)
            {
                error = new(ExtensionParameterError.RequiredAfterOptional, index, position);
                return false;
            }

            _parameters.Add(parsed.Parameter);
            _isVariadic = parsed.IsVariadic;
            _isForm = parsed.IsForm;
            _hasOptional |= parsed.Parameter.IsOptional;
            (_lastIndex, _lastPosition) = (index, position);
            error = default;
            return true;
        }

        public ParsedExtensionParameters Build() => new(_parameters.ToImmutable(), _isVariadic, _isForm);
    }
}
