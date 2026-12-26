using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class PreprocessorAndLexerTests
{
    [Fact]
    public void Catalogs_ContainExactUpstreamCounts()
    {
        // SET is an internal assignment marker (not a user instruction keyword); +4 TINPUT*NF instructions = 307.
        Assert.Equal(330, BuiltinInstructionCatalog.All.Length);
        Assert.False(BuiltinInstructionCatalog.TryGet("SET", ignoreCase: true, allowScopedVarInstructions: true, out _));
        Assert.Equal(314, BuiltinMethodCatalog.All.Length);
        Assert.Equal(171, BuiltinVariableCatalog.All.Length);
        Assert.Equal(
            BuiltinVariableCatalog.All.Length,
            BuiltinVariableCatalog.All.Select(static s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Preprocessor_HandlesRenameCsv_ContinuationBraces_AndSpecialCommentPrefixes()
    {
        var renameDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HERO_SCORE"] = "120",
            ["BONUS_VAL"] = "30",
        };
        var options = CompilerOptions.Default with
        {
            UseRenameFile = true,
            ReplaceContinuationBR = "\" \"",
            SystemIgnoreTripleSymbol = false,
        };
        var externalDebug = new CompilerExternalContext
        {
            RenameDictionary = renameDict,
            IsDebugMode = true,
        };
        var externalRelease = externalDebug with { IsDebugMode = false };

        string erb = """
            @MAIN
            ; Normal comment ignored
            ;!; A:0 = [[HERO_SCORE]]
            ;^; A:0 += [[BONUS_VAL]]
            ;#; A:0 += 7
            {
                A:1 =
                A:0 * 2
            }
            """;

        ExecutedRun debugRun = CompilerTestHarness.CompileAndRun(erb, options: options, external: externalDebug);
        Assert.Equal(157L, debugRun.GetInt("A", 0));
        Assert.Equal(314L, debugRun.GetInt("A", 1));

        // In non-debug mode, ;#; acts as a comment while ;!; and ;^; remain executable
        ExecutedRun releaseRun = CompilerTestHarness.CompileAndRun(erb, options: options, external: externalRelease);
        Assert.Equal(150L, releaseRun.GetInt("A", 0));
        Assert.Equal(300L, releaseRun.GetInt("A", 1));
    }

    [Fact]
    public void Preprocessor_ContinuationBlock_IgnoresLeadingMiddleAndTrailingComments()
    {
        var options = CompilerOptions.Default with
        {
            ReplaceContinuationBR = "\" \"",
        };

        string erb = """
            @MAIN
            {
                ; Leading comment inside continuation block
                A:0 = 10 +
                ; Middle comment inside continuation block
                20
                ; Trailing comment inside continuation block
            }
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: options);
        Assert.Equal(30L, run.GetInt("A", 0));
    }

    [Fact]
    public void Preprocessor_ContinuationBlock_HandlesSpecialCommentPrefixesInDebugAndRelease()
    {
        var options = CompilerOptions.Default with
        {
            ReplaceContinuationBR = "\" \"",
            SystemIgnoreTripleSymbol = false,
        };
        var externalDebug = new CompilerExternalContext { IsDebugMode = true };
        var externalRelease = new CompilerExternalContext { IsDebugMode = false };

        string erb = """
            @MAIN
            {
                ;!; A:0 = 10
                ;^; + 20
                ;#; + 5
                ;!; }
            """;

        ExecutedRun debugRun = CompilerTestHarness.CompileAndRun(erb, options: options, external: externalDebug);
        Assert.Equal(35L, debugRun.GetInt("A", 0));

        ExecutedRun releaseRun = CompilerTestHarness.CompileAndRun(erb, options: options, external: externalRelease);
        Assert.Equal(30L, releaseRun.GetInt("A", 0));
    }

    [Fact]
    public void Preprocessor_ContinuationBlock_CommentOnlyBlock_EmitsNoStatement()
    {
        string erb = """
            @MAIN
            {
                ; comment line 1
                ; comment line 2
            }
            A:0 = 7
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, throwOnError: false);
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(7L, run.GetInt("A", 0));
    }

    [Fact]
    public void Preprocessor_EvaluatesSkipStart_IfMacro_IfDebug_AndResetsPerFile()
    {
        string erh = """
            #DEFINE FEATURE_ALPHA
            """;

        string erb1 = """
            @MAIN
            [SKIPSTART]
            THIS_IS_INVALID_SYNTAX @#$%
            [SKIPEND]
            [IF FEATURE_ALPHA]
                A:0 = 10
            [ELSE]
                A:0 = 99
            [ENDIF]
            [IF MISSING_MACRO]
                A:1 = 99
            [ELSEIF FEATURE_ALPHA]
                A:1 = 20
            [ENDIF]
            [IF_DEBUG]
                A:2 = 1
            [ELSE]
                A:2 = 2
            [ENDIF]
            [IF_NDEBUG]
                A:3 = 30
            [ENDIF]
            CALL SECOND_FILE
            """;

        string erb2 = """
            @SECOND_FILE
            A:4 = 44
            """;

        var vfs = new CompilerMemoryVfs()
            .AddFile("ERH/CONF.ERH", erh)
            .AddFile("ERB/01_MAIN.ERB", erb1)
            .AddFile("ERB/02_SECOND.ERB", erb2);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            external: new CompilerExternalContext { IsDebugMode = false });

        Assert.Equal(10L, run.GetInt("A", 0));
        Assert.Equal(20L, run.GetInt("A", 1));
        Assert.Equal(2L, run.GetInt("A", 2));
        Assert.Equal(30L, run.GetInt("A", 3));
        Assert.Equal(44L, run.GetInt("A", 4));
    }

    [Fact]
    public void Preprocessor_UnclosedSkipStartOrIf_ThrowsCompileException()
    {
        string unclosedSkip = """
            @MAIN
            [SKIPSTART]
            A:0 = 1
            """;

        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(unclosedSkip));
        Assert.Contains(ex.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Preprocessor_UnmatchedSkipEnd_EmitsWarningOnly_AndPreservesBlockState()
    {
        string erh = "#DEFINE FEATURE_ON\n";
        string erbWithStraySkipEnds = """
            @MAIN
            [SKIPSTART]
            BROKEN SYNTAX SKIPPED @#$%
            [SKIPEND]
            A:0 = 10
            [SKIPEND]
            A:1 = 20
            [IF FEATURE_OFF]
                [SKIPEND]
                A:2 = 999
            [ELSE]
                A:2 = 30
            [ENDIF]
            [IF FEATURE_ON]
                A:3 = 40
                [SKIPEND]
                A:4 = 50
            [ELSE]
                A:4 = 999
            [ENDIF]
            """;

        string erbClean = """
            @MAIN
            [SKIPSTART]
            BROKEN SYNTAX SKIPPED @#$%
            [SKIPEND]
            A:0 = 10
            A:1 = 20
            [IF FEATURE_OFF]
                A:2 = 999
            [ELSE]
                A:2 = 30
            [ENDIF]
            [IF FEATURE_ON]
                A:3 = 40
                A:4 = 50
            [ELSE]
                A:4 = 999
            [ENDIF]
            """;

        CompilationResult strayRes = CompilerTestHarness.CompileSingleErb(erbWithStraySkipEnds, erhSource: erh, throwOnError: true);
        Assert.DoesNotContain(strayRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var skipEndWarnings = strayRes.Diagnostics.Where(d => d.Code == "ERA1008").ToList();
        Assert.Equal(3, skipEndWarnings.Count);
        Assert.All(skipEndWarnings, w => Assert.Equal(DiagnosticSeverity.Warning, w.Severity));

        // Stray [SKIPEND] emits zero bytecode instructions (identical instruction stream to clean script).
        CompilationResult cleanRes = CompilerTestHarness.CompileSingleErb(erbClean, erhSource: erh, throwOnError: true);
        Assert.Equal(cleanRes.Module.Instructions.ToArray(), strayRes.Module.Instructions.ToArray());

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erbWithStraySkipEnds, erhSource: erh);
        Assert.Equal(10L, run.GetInt("A", 0));
        Assert.Equal(20L, run.GetInt("A", 1));
        Assert.Equal(30L, run.GetInt("A", 2));
        Assert.Equal(40L, run.GetInt("A", 3));
        Assert.Equal(50L, run.GetInt("A", 4));
    }

    [Fact]
    public void Lexer_ParsesHex_Binary_BitShift1pN_Exponent1eN_AndFullWidthSpaceSwitch()
    {
        string erb = """
            @MAIN
            A:0 = 0xFF
            A:1 = 0b101101
            A:2 = 1p5
            A:3 = 3p4
            A:4 = 2e3
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(255L, run.GetInt("A", 0));
        Assert.Equal(45L, run.GetInt("A", 1));
        Assert.Equal(32L, run.GetInt("A", 2));
        Assert.Equal(48L, run.GetInt("A", 3));
        Assert.Equal(2000L, run.GetInt("A", 4));

        // Full-width space after instruction: forbidden when SystemAllowFullSpace == false, allowed when true
        string fullSpaceErb = "@MAIN\nPRINTL\u3000HelloFullSpace";
        Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                fullSpaceErb,
                options: CompilerOptions.Default with { SystemAllowFullSpace = false }));

        ExecutedRun allowedRun = CompilerTestHarness.CompileAndRun(
            fullSpaceErb,
            options: CompilerOptions.Default with { SystemAllowFullSpace = true });
        Assert.Equal(["HelloFullSpace"], allowedRun.PrintedLines);
    }

    [Fact]
    public void FileDiscovery_HonorsSharpPriorityDirectory_AndSortWithFilename()
    {
        // Duplicate non-event function: first loaded file wins!
        // Subdirectory containing '#' loads BEFORE 'AAA_Normal' even alphabetically!
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/AAA_Normal/FUNC.ERB", "@PRIORITY_TARGET\nRETURN 100")
            .AddFile("ERB/ZZZ_#Patch/FUNC.ERB", "@PRIORITY_TARGET\nRETURN 777")
            .AddFile("ERB/RUNNER.ERB", "@MAIN\nCALL PRIORITY_TARGET\nA:0 = RESULT");

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            options: CompilerOptions.Default with { SearchSubdirectory = true, SortWithFilename = true });

        Assert.Equal(777L, run.GetInt("A", 0));
    }

    [Fact]
    public void Preprocessor_ErhFiles_EvaluateSkipStart_IfDebug_AndCrossFileIfMacros()
    {
        string erh1 = """
            [SKIPSTART]
            Block comment text without leading hash or semicolon
            THIS_IS_INVALID_ERH_SYNTAX @#$%
            [IF SHOULD_BE_IGNORED_INSIDE_SKIP]
            [SKIPEND]
            #DEFINE FEATURE_ALPHA
            """;

        string erh2 = """
            [IF FEATURE_ALPHA]
                #DIM CONST VAL_FROM_IF = 10
            [ELSE]
                #DIM CONST VAL_FROM_IF = 99
            [ENDIF]
            [IF MISSING_MACRO]
                #DIM CONST VAL_FROM_ELSEIF = 99
            [ELSEIF FEATURE_ALPHA]
                #DIM CONST VAL_FROM_ELSEIF = 20
            [ELSE]
                #DIM CONST VAL_FROM_ELSEIF = 88
            [ENDIF]
            [IF_DEBUG]
                #DIM CONST VAL_DEBUG = 1
            [ELSE]
                #DIM CONST VAL_DEBUG = 2
            [ENDIF]
            [IF_NDEBUG]
                #DIM CONST VAL_NDEBUG = 30
            [ELSE]
                #DIM CONST VAL_NDEBUG = 40
            [ENDIF]
            """;

        string erb = """
            @MAIN
            A:0 = VAL_FROM_IF
            A:1 = VAL_FROM_ELSEIF
            A:2 = VAL_DEBUG
            A:3 = VAL_NDEBUG
            """;

        var vfs = new CompilerMemoryVfs()
            .AddFile("ERH/01_FIRST.ERH", erh1)
            .AddFile("ERH/02_SECOND.ERH", erh2)
            .AddFile("ERB/MAIN.ERB", erb);

        ExecutedRun releaseRun = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            external: new CompilerExternalContext { IsDebugMode = false });

        Assert.Equal(10L, releaseRun.GetInt("A", 0));
        Assert.Equal(20L, releaseRun.GetInt("A", 1));
        Assert.Equal(2L, releaseRun.GetInt("A", 2));
        Assert.Equal(30L, releaseRun.GetInt("A", 3));

        ExecutedRun debugRun = CompilerTestHarness.CompileAndRunVfs(
            vfs,
            external: new CompilerExternalContext { IsDebugMode = true });

        Assert.Equal(10L, debugRun.GetInt("A", 0));
        Assert.Equal(20L, debugRun.GetInt("A", 1));
        Assert.Equal(1L, debugRun.GetInt("A", 2));
        Assert.Equal(40L, debugRun.GetInt("A", 3));
    }

    [Fact]
    public void Preprocessor_ErhFiles_PreserveRenameTokens_AndDoNotTreatDoubleBracketsAsDirectives()
    {
        var renameDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DECL_MACRO"] = "#DIM CONST RENAMED_CONST = 123",
        };

        string mappedErh = """
            [[DECL_MACRO]]
            """;
        string erb = """
            @MAIN
            A:0 = RENAMED_CONST
            """;

        // ERH files always apply _Rename.csv even when UseRenameFile is false
        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            erhSource: mappedErh,
            options: CompilerOptions.Default with { UseRenameFile = false },
            external: new CompilerExternalContext { RenameDictionary = renameDict });

        Assert.Equal(123L, run.GetInt("A", 0));

        // An unmapped [[TOKEN]] at column 1 must NOT be parsed as a preprocessor directive (no ERA1006/ERA1014);
        // instead it passes through to ErhCompiler and fails with ERA1501.
        string unmappedErh = """
            [[UNKNOWN_RENAME_TOKEN]]
            """;

        var ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\n", erhSource: unmappedErh));
        Assert.Contains(ex.Diagnostics, d => d.Code == "ERA1501");
        Assert.DoesNotContain(ex.Diagnostics, d => d.Code is "ERA1006" or "ERA1014");
    }

    [Fact]
    public void Preprocessor_ErhFiles_UnclosedSkipStartOrIf_ReportsErrorAndResetsPerFile()
    {
        string unclosedSkipErh = """
            [SKIPSTART]
            #DIM CONST SKIPPED_CONST = 1
            """;

        string validNextErh = """
            #DIM CONST NEXT_HEADER_CONST = 42
            """;

        string erb = """
            @MAIN
            A:0 = NEXT_HEADER_CONST
            """;

        var skipVfs = new CompilerMemoryVfs()
            .AddFile("ERH/01_UNCLOSED_SKIP.ERH", unclosedSkipErh)
            .AddFile("ERH/02_VALID.ERH", validNextErh)
            .AddFile("ERB/MAIN.ERB", erb);

        var compiler = new ErbProjectCompiler();
        CompilationResult skipResult = compiler.CompileProject(skipVfs, throwOnError: false);

        Assert.Contains(skipResult.Diagnostics, d => d.Code == "ERA1015" && d.Severity == DiagnosticSeverity.Error);
        // Subsequent .ERH file must not be swallowed by the unclosed [SKIPSTART] in the first file.
        Assert.True(skipResult.Symbols.TryResolveVariable("NEXT_HEADER_CONST", null, null, out _));

        string unclosedIfErh = """
            [IF MISSING_MACRO]
            #DIM CONST HIDDEN_CONST = 1
            """;

        var ifVfs = new CompilerMemoryVfs()
            .AddFile("ERH/01_UNCLOSED_IF.ERH", unclosedIfErh)
            .AddFile("ERH/02_VALID.ERH", validNextErh)
            .AddFile("ERB/MAIN.ERB", erb);

        CompilationResult ifResult = compiler.CompileProject(ifVfs, throwOnError: false);

        Assert.Contains(ifResult.Diagnostics, d => d.Code == "ERA1015" && d.Severity == DiagnosticSeverity.Error);
        // Subsequent .ERH file must not remain disabled by the unclosed [IF] in the first file.
        Assert.True(ifResult.Symbols.TryResolveVariable("NEXT_HEADER_CONST", null, null, out _));
    }
}
