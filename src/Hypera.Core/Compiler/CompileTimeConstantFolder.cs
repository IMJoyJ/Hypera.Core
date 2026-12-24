using System.Text;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

/// <summary>
/// Result of attempting to fold an <see cref="ExprNode"/> to a compile-time constant literal.
/// </summary>
public readonly record struct ConstantFoldResult(
    ExprNode? FoldedExpr,
    SourceSpan FailureSpan,
    string? FailureReason)
{
    public bool IsSuccess => FoldedExpr is not null;

    public static ConstantFoldResult FromLiteral(ExprNode literal) =>
        new(literal, default, null);

    public static ConstantFoldResult Fail(SourceSpan span, string reason) =>
        new(null, span, reason);
}

/// <summary>
/// Lightweight, allocation-minimal compile-time constant folder for <c>#DIM</c>/<c>#DIMS</c> initializers,
/// array dimensions, <c>#LOCALSIZE</c>/<c>#LOCALSSIZE</c>, and <c>@Function</c> default parameters.
/// Evaluates pure literals, operators, <c>#DIM(S) CONST</c> references, <c>GAMEBASE_*</c> / config / replace
/// constants, foldable <c>FORM</c> strings, and upstream <c>CanRestructure=true</c> built-in methods purely
/// at compile time with zero runtime overhead.
/// </summary>
public sealed partial class CompileTimeConstantFolder
{
    private const int MaxFoldDepth = 64;
    private const int MaxStrFormDepth = 8;
    private const string TextTooLong = "string constant exceeds maximum allowed length";
    private const string RegexTooSlow = "the regular expressions of this compilation take too long";

    private static readonly IReadOnlyDictionary<ConfigCode, object> DefaultConfigValues =
        ConfigLoader.CreateDefaultConfigValues();

    private readonly SymbolTable _symbols;
    private readonly ConfigLoadResult _config;
    private readonly GameBaseData _gameBase;
    private readonly ErbLexer? _lexer;
    private readonly ExpressionParser? _expressionParser;
    private readonly Func<GameData>? _lazyGameDataProvider;

    private GameData? _cachedGameData;
    private RegexCache? _regexCache;
    private (string Code, string Message, string Subject)? _gameValue;

    public CompileTimeConstantFolder(
        SymbolTable symbols,
        ConfigLoadResult? config = null,
        GameBaseData? gameBase = null,
        ErbLexer? lexer = null,
        ExpressionParser? expressionParser = null,
        Func<GameData>? lazyGameDataProvider = null,
        GameData? preloadedGameData = null)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        _symbols = symbols;
        _config = config ?? CreateDefaultConfigResult(symbols.Options);
        _cachedGameData = preloadedGameData;
        _gameBase = gameBase ?? preloadedGameData?.GameBase ?? GameBaseData.Default;
        _lexer = lexer;
        _expressionParser = expressionParser;
        _lazyGameDataProvider = lazyGameDataProvider;
    }

    public ConstantFoldResult TryFold(
        ExprNode expr,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ArgumentNullException.ThrowIfNull(expr);
        _gameValue = null;
        return FoldCore(expr, activeFunction, filePath, lineNo, depth: 0, strFormDepth: 0);
    }

    /// <summary>
    /// If the last <see cref="TryFold"/> failed because a plugin unit needs a value that only the game has,
    /// reports why and returns true, so that the caller does not add its own, less specific error.
    /// </summary>
    internal bool ReportGameValue(DiagnosticBag diagnostics, SourceSpan span, string? filePath)
    {
        if (_gameValue is not { } value)
        {
            return false;
        }

        _gameValue = null;
        diagnostics.ReportError(value.Code, string.Format(System.Globalization.CultureInfo.InvariantCulture, value.Message, value.Subject), span, filePath, null, [value.Subject]);
        return true;
    }

    private ConstantFoldResult RefuseGameValue(SourceSpan span, (string Code, string Message) kind, string subject)
    {
        _gameValue = (kind.Code, kind.Message, subject);
        return ConstantFoldResult.Fail(span, $"'{subject}' is only known when the game runs");
    }

    private static readonly (string, string) GameSize =
        ("ERA1930", "The size of '{0}' is decided by the game, so a plugin cannot use it where a constant is required.");
    private static readonly (string, string) GameCsv =
        ("ERA1931", "'{0}' reads the game's CSV data, so a plugin cannot use it where a constant is required.");
    private static readonly (string, string) GameBaseValue =
        ("ERA1932", "'{0}' comes from the game's GameBase.csv, so a plugin cannot use it where a constant is required.");
    private static readonly (string, string) GameSetting =
        ("ERA1933", "'{0}' depends on the game's settings, so a plugin cannot use it where a constant is required.");
    private static readonly (string, string) GameSymbol =
        ("ERA1934", "The plugin does not define '{0}' and the game might, so a plugin cannot test for it where a constant is required.");

    public bool TryFoldInt(
        ExprNode expr,
        out long value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is IntLiteralExpr il)
        {
            value = il.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = 0L;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected integer constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    public bool TryFoldReal(
        ExprNode expr,
        out double value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is RealLiteralExpr rl)
        {
            value = rl.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        if (res.FoldedExpr is IntLiteralExpr il)
        {
            value = (double)il.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = 0.0;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected numeric constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    public bool TryFoldStr(
        ExprNode expr,
        out string value,
        out SourceSpan failureSpan,
        out string? failureReason,
        UserFunctionSymbol? activeFunction = null,
        string? filePath = null,
        int lineNo = 0)
    {
        ConstantFoldResult res = TryFold(expr, activeFunction, filePath, lineNo);
        if (res.FoldedExpr is StrLiteralExpr sl)
        {
            value = sl.Value;
            failureSpan = default;
            failureReason = null;
            return true;
        }

        value = string.Empty;
        if (res.IsSuccess)
        {
            failureSpan = expr.Span;
            failureReason = $"expected string constant, got {res.FoldedExpr!.ValueKind}";
            return false;
        }

        failureSpan = res.FailureSpan;
        failureReason = res.FailureReason;
        return false;
    }

    private ConstantFoldResult FoldCore(
        ExprNode expr,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        if (depth >= MaxFoldDepth)
        {
            return ConstantFoldResult.Fail(expr.Span, "constant expression nesting depth exceeded");
        }

        switch (expr)
        {
            case IntLiteralExpr il:
                return ConstantFoldResult.FromLiteral(il);

            case RealLiteralExpr rl:
                return ConstantFoldResult.FromLiteral(rl);

            case StrLiteralExpr sl:
                return ConstantFoldResult.FromLiteral(sl);

            case CastExpr cast:
            {
                ConstantFoldResult inner = FoldCore(cast.Operand, activeFunction, filePath, lineNo, depth + 1, strFormDepth);
                if (!inner.IsSuccess)
                {
                    return inner;
                }

                if (cast.Kind == CastKind.IntToReal && inner.FoldedExpr is IntLiteralExpr cil)
                {
                    return ConstantFoldResult.FromLiteral(new RealLiteralExpr((double)cil.Value, cast.Span));
                }

                if (cast.Kind == CastKind.RealToInt && inner.FoldedExpr is RealLiteralExpr crl)
                {
                    return ConstantFoldResult.FromLiteral(new IntLiteralExpr(ExpressionParser.TruncateDoubleToInt64(crl.Value), cast.Span));
                }

                return ConstantFoldResult.Fail(cast.Span, $"cannot fold cast '{cast.Kind}' on '{inner.FoldedExpr?.ValueKind}'");
            }

            case UnaryExpr unary:
                return FoldUnary(unary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case BinaryExpr binary:
                return FoldBinary(binary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case TernaryExpr ternary:
                return FoldTernary(ternary, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case VariableAccessExpr varAccess:
                return FoldVariableAccess(varAccess, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case StrFormExpr strForm:
                return FoldStrForm(strForm, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case KeywordSubscriptExpr kwSub:
                return FoldKeywordSubscript(kwSub, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case BuiltinMethodCallExpr builtinCall:
                return FoldBuiltinCall(builtinCall, activeFunction, filePath, lineNo, depth + 1, strFormDepth);

            case UserMethodCallExpr userCall:
                return ConstantFoldResult.Fail(userCall.Span, $"user function '@{userCall.FunctionName}' cannot be evaluated at compile time");

            case IncDecExpr incDec:
                return ConstantFoldResult.Fail(incDec.Span, $"increment/decrement on '{incDec.Target.Variable.Name}' cannot be evaluated at compile time");

            default:
                return ConstantFoldResult.Fail(expr.Span, $"expression node '{expr.GetType().Name}' is not a compile-time constant");
        }
    }

    /// <summary>A method can lengthen its text, and calls inside one another multiply that.</summary>
    private ConstantFoldResult FoldBuiltinCall(
        BuiltinMethodCallExpr call,
        UserFunctionSymbol? activeFunction,
        string? filePath,
        int lineNo,
        int depth,
        int strFormDepth)
    {
        // These run a pattern that the source gives, and one pattern can take for ever.
        bool matches = call.Method.Kind is BuiltinMethodKind.REGEXPMATCH or BuiltinMethodKind.REPLACE
            or BuiltinMethodKind.STRCOUNT or BuiltinMethodKind.FINDELEMENT or BuiltinMethodKind.FINDLASTELEMENT;
        if (matches && _symbols.RegexTimeSpent > CompileLimits.MaxRegexTime)
        {
            return ConstantFoldResult.Fail(call.Span, RegexTooSlow);
        }

        long started = matches ? Stopwatch.GetTimestamp() : 0;
        ConstantFoldResult result;
        try
        {
            result = FoldBuiltinMethod(call, activeFunction, filePath, lineNo, depth, strFormDepth);
        }
        catch (RegexMatchTimeoutException)
        {
            result = ConstantFoldResult.Fail(call.Span, RegexTooSlow);
        }

        if (matches)
        {
            _symbols.RegexTimeSpent += Stopwatch.GetElapsedTime(started);
        }

        return result.FoldedExpr is StrLiteralExpr text && !_symbols.MayFold(text.Value.Length)
            ? ConstantFoldResult.Fail(call.Span, TextTooLong)
            : result;
    }

    private string BuildCompileTimeLineString(string pattern)
    {
        RuntimeOptions rt = _config.RuntimeOptions;
        int cols = Math.Max(1, rt.WindowX / Math.Max(1, rt.FontSize / 2));
        int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(pattern, rt.LanguageCodePage));
        int repeatCount = Math.Max(1, cols / unitWidth);
        if (repeatCount == 1)
        {
            return pattern;
        }

        var sb = new StringBuilder(repeatCount * pattern.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(pattern);
        }

        return sb.ToString();
    }

    private static string ExtractFileName(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return string.Empty;
        }

        int sep = filePath.LastIndexOfAny(['/', '\\']);
        return sep < 0 ? filePath : filePath[(sep + 1)..];
    }

    private static ResolvedVariable? ExtractVariableReference(ExprNode node) =>
        node switch
        {
            VariableAccessExpr va => va.Variable,
            IntLiteralExpr { ConstArraySource: { } constIntRef } => constIntRef.Variable,
            RealLiteralExpr { ConstArraySource: { } constRealRef } => constRealRef.Variable,
            StrLiteralExpr { ConstArraySource: { } constStrRef } => constStrRef.Variable,
            _ => null,
        };

    private static bool LiteralsEqual(ExprNode? a, ExprNode? b) =>
        (a, b) switch
        {
            (IntLiteralExpr ia, IntLiteralExpr ib) => ia.Value == ib.Value,
            (RealLiteralExpr ra, RealLiteralExpr rb) => ra.Value == rb.Value,
            (StrLiteralExpr sa, StrLiteralExpr sb) => string.Equals(sa.Value, sb.Value, StringComparison.Ordinal),
            _ => false,
        };

    private GameData? GetGameData() =>
        _cachedGameData ??= _lazyGameDataProvider?.Invoke();

    private RegexCache GetRegexCache() =>
        _regexCache ??= new RegexCache(matchTimeout: TimeSpan.FromMilliseconds(500));

    private static ConfigLoadResult CreateDefaultConfigResult(CompilerOptions options) =>
        new(
            options,
            RuntimeOptions.Default,
            DefaultConfigValues,
            new HashSet<ConfigCode>(),
            new SettingJsonData());
}
