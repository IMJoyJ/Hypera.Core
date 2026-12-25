namespace Hypera.Compiler;

/// <summary>
/// How much one piece of source text may ask of the compiler. Script is untrusted input, and every limit is a
/// count, so that it is the same on every host.
/// </summary>
public static class CompileLimits
{
    /// <summary>
    /// What may stand inside one another, in units of <see cref="Nesting"/>: 64 calls, subscripts or FORM strings,
    /// 100 parentheses, 200 unary operators or ternary branches.
    /// </summary>
    public const int MaxNesting = 200;

    /// <summary>
    /// SELECTCASE, FOR, REPEAT and NOSKIP blocks inside one another. Each open one holds registers, and the
    /// time for SELECTCASE grows with the square of the depth.
    /// </summary>
    public const int MaxBlockNesting = 1024;

    /// <summary>Tokens of one line, macros expanded.</summary>
    public const int MaxLineTokens = 500_000;

    /// <summary>
    /// Tokens that macros add to one compilation, counting on each line only those past
    /// <see cref="FreeMacroTokensPerLine"/>.
    /// </summary>
    public const int MaxMacroTokens = 4_000_000;

    public const int FreeMacroTokensPerLine = 1_000;

    /// <summary>A longer constant text is not folded and is built when the script runs.</summary>
    public const int MaxFoldedStringLength = 1 << 20;

    /// <summary>Time that one compilation spends on constant regular expressions before it stops folding them.</summary>
    public static readonly TimeSpan MaxRegexTime = TimeSpan.FromSeconds(2);

    /// <summary>Folded texts above a kilobyte that one compilation may hold, in characters.</summary>
    public const int MaxFoldedTotal = 32 << 20;

    /// <summary>
    /// Characters that one compilation may copy while it folds texts above a kilobyte. A sum of many parts copies
    /// its beginning once for each part.
    /// </summary>
    public const long MaxFoldedCopies = 1L << 31;

    /// <summary>
    /// The longest text that a repetition or a FORM width may make when the script runs; more is a script error.
    /// </summary>
    public const int MaxScriptStringLength = 10_000_000;

    /// <summary>A left operand this tall is continued as a <see cref="ChainExpr"/>.</summary>
    internal const int ChainHeight = 64;

    /// <summary>The height of an expression tree, which is how deep the later passes recurse over it.</summary>
    internal const int MaxTreeHeight = 220;
}

/// <summary>Thrown out of a recursive lexer or parser and reported by its outermost call.</summary>
internal class LineLimitException : Exception;

internal sealed class NestingTooDeepException : LineLimitException;
internal sealed class TooManyRegistersException : LineLimitException;

internal sealed class TooManyTokensException : LineLimitException;

internal sealed class TooManyMacroTokensException : LineLimitException;

internal static class Nesting
{
    [ThreadStatic]
    private static int s_depth;

    public static bool IsOutermost => s_depth == 0;

    // Weights, after the stack that one level takes.
    public const int Operator = 1;
    public const int Parenthesis = 2;
    public const int Call = 3;

    public static void Enter(int weight)
    {
        if ((s_depth += weight) > CompileLimits.MaxNesting)
        {
            throw new NestingTooDeepException();
        }
    }

    public static void Exit(int weight) => s_depth -= weight;

    public static void Reset() => s_depth = 0;
}
