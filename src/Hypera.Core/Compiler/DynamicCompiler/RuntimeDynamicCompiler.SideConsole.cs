using Hypera.Localization;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    /// <summary>
    /// Executes either a single expression / assignment (fast immediate evaluation with return-value echo)
    /// or a full multi-line ERB statement block (compiled via <see cref="ErbProjectCompiler"/> and executed
    /// inside an isolated <see cref="TransientCodeOverlay"/> frame with instruction budget and Undo protection).
    /// </summary>
    public SideConsoleExecutionResult ExecuteSideConsole(
        EmueraEngine engine,
        CallFrame? activeFrame,
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true)
    {
        using var language = EngineText.Use(engine?.Language, engine?.Module);
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(code))
        {
            return new SideConsoleExecutionResult(
                Success: true,
                ExecutedAsBlock: false,
                OutputText: string.Empty,
                ResultInt: null,
                ResultStr: null,
                UndoCheckpointCaptured: false,
                InterruptedByInteractiveOrFlow: false,
                ErrorMessage: null,
                Diagnostics: []);
        }

        string trimmed = code.Trim();
        bool hasMultipleLines = trimmed.IndexOfAny(['\r', '\n']) >= 0;

        // Single-line pure expression / quick assignment / PRINT* fast path (preserves active-frame local visibility
        // and echoes the evaluated value directly without requiring PRINTVL).
        if (!hasMultipleLines && !LooksLikeBlockOrStatementInstruction(trimmed))
        {
            try
            {
                bool isAssignment = LooksLikeSingleLineAssignment(trimmed);
                bool undoCaptured = isAssignment && captureUndoCheckpoint && engine.CaptureUndoCheckpoint();
                string value = ExecuteDebugCommand(engine, activeFrame, trimmed);
                engine.RecordDiagnostic("EVAL", $"{trimmed} => {value}", includeCallerLocation: false);
                return new SideConsoleExecutionResult(
                    Success: true,
                    ExecutedAsBlock: false,
                    OutputText: value,
                    ResultInt: long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long iv) ? iv : null,
                    ResultStr: value,
                    UndoCheckpointCaptured: undoCaptured,
                    InterruptedByInteractiveOrFlow: false,
                    ErrorMessage: null,
                    Diagnostics: []);
            }
            catch (Exception refused) when (EvaluationRefusedException.Is(refused))
            {
                // Not to be run again as a statement, where it would be done.
                engine.RecordDiagnostic("EVAL", $"{trimmed} => {refused.Message}", includeCallerLocation: false);
                return new SideConsoleExecutionResult(
                    Success: false,
                    ExecutedAsBlock: false,
                    OutputText: string.Empty,
                    ResultInt: null,
                    ResultStr: null,
                    UndoCheckpointCaptured: false,
                    InterruptedByInteractiveOrFlow: true,
                    ErrorMessage: refused.Message,
                    Diagnostics: []);
            }
            catch
            {
                // Fall through to full transient ERB block compiler so arbitrary single-line instructions
                // (e.g. ADDCHARA 1, CALL SHOW_STATUS, SWAPCHARA 0, 1, VARSET FLAG, 0) succeed seamlessly.
            }
        }

        var diagnostics = new DiagnosticBag();
        var compiler = new ErbProjectCompiler(_options);
        TransientCodeOverlay? overlay = compiler.CompileTransientScriptBlock(
            code,
            _symbols,
            _module,
            diagnostics,
            isDebugMode: true,
            owner: _owner);

        ImmutableArray<Diagnostic> diagItems = diagnostics.ToImmutableArray();
        var formattedDiags = new List<string>(diagItems.Length);
        foreach (Diagnostic d in diagItems)
        {
            formattedDiags.Add($"[{d.Severity}] {d.Code} (L{d.Span.StartLine}): {d.FormatMessage(HyperaLocalizer.Default, EngineText.Language)}");
        }

        if (overlay is null || diagnostics.HasErrors)
        {
            string firstError = formattedDiags.Count > 0
                ? string.Join(Environment.NewLine, formattedDiags)
                : EngineText.Of("diag.runtime.side_console_compile_failed");
            engine.RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_compile_error", firstError), includeCallerLocation: false);
            return new SideConsoleExecutionResult(
                Success: false,
                ExecutedAsBlock: true,
                OutputText: string.Empty,
                ResultInt: null,
                ResultStr: null,
                UndoCheckpointCaptured: false,
                InterruptedByInteractiveOrFlow: false,
                ErrorMessage: firstError,
                Diagnostics: formattedDiags);
        }

        return engine.ExecuteTransientOverlay(
            overlay,
            maxInstructions: maxInstructions,
            captureUndoCheckpoint: captureUndoCheckpoint,
            compileDiagnostics: formattedDiags);
    }

    private bool LooksLikeBlockOrStatementInstruction(string singleLine)
    {
        if (singleLine.Length == 0)
        {
            return false;
        }

        if (singleLine[0] is '#' or '$' or '{')
        {
            return true;
        }

        int i = 0;
        while (i < singleLine.Length && (char.IsLetterOrDigit(singleLine[i]) || singleLine[i] == '_'))
        {
            i++;
        }

        if (i == 0)
        {
            return false;
        }

        string head = singleLine[..i];

        // If followed directly by '(' without space, it could be a method/function expression (e.g. MAX(1,2)), not a statement.
        if (i < singleLine.Length && singleLine[i] == '(')
        {
            return false;
        }

        if (_symbols.TryGetExtension(head, out ExtensionDeclaration extension) && extension.IsStatement)
        {
            return true;
        }

        // Control-flow or scoped-var keywords always belong to the full block compiler.
        if (head.Equals("IF", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("SIF", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("FOR", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("WHILE", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("REPEAT", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("SELECTCASE", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("DO", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("CALL", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("CALLFORM", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("TRYCALL", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("TRYCALLFORM", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("TRYCCALL", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("TRYCCALLFORM", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("CALLEVENT", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("VARI", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("VARS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (BuiltinInstructionCatalog.TryGet(head, _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec) &&
            spec is not null)
        {
            // Let PRINT* continue to work identically via the full compiler or single-line path;
            // routing all recognized non-expression instructions (ADDCHARA, VARSET, SETCOLOR, HTML_PRINT, etc.)
            // directly to the full transient compiler gives 100% Emuera parity.
            return (spec.Traits & InstructionTraitFlags.IsPrint) == 0;
        }

        return false;
    }

    private bool LooksLikeSingleLineAssignment(string singleLine)
    {
        var diags = new DiagnosticBag();
        ImmutableArray<ErbToken> tokens = _lexer.Tokenize(singleLine, 0, "<side-console>", 1, 1, diags, LexModeFlags.AllowAssignment);
        if (FindTopLevelAssignmentToken(tokens) > 0)
        {
            return true;
        }

        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ErbTokenKind.Operator &&
                tokens[i].Operator is OperatorKind.Increment or OperatorKind.Decrement)
            {
                return true;
            }
        }

        return false;
    }
}
