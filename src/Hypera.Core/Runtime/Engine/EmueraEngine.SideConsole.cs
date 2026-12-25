using Hypera.Localization;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>
    /// Compiles and executes a Side Console expression, assignment, or multi-line ERB code block directly
    /// against this engine instance, reusing the attached <see cref="Compiler.RuntimeDynamicCompiler"/> when present.
    /// </summary>
    public SideConsoleExecutionResult ExecuteSideConsole(
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true)
    {
        using var language = EngineText.Use(Language, Module);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Compiler.RuntimeDynamicCompiler compiler = DynamicEvaluator as Compiler.RuntimeDynamicCompiler
            ?? new Compiler.RuntimeDynamicCompiler(Module);
        CallFrame? topFrame = _callStack.Count > 0 ? _callStack[^1] : null;
        if (topFrame?.Owner is { } owner)
        {
            compiler = compiler.For(owner);
        }

        return compiler.ExecuteSideConsole(this, topFrame, code, maxInstructions, captureUndoCheckpoint);
    }

    /// <summary>
    /// Executes a compiled <see cref="TransientCodeOverlay"/> atop the current engine state with strict
    /// instruction budget, optional pre-execution Undo checkpoint, console output capture, and full host-flow
    /// restoration so errors or unsupported interactive waits never fault the active game session.
    /// </summary>
    internal SideConsoleExecutionResult ExecuteTransientOverlay(
        TransientCodeOverlay overlay,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true,
        IReadOnlyList<string>? compileDiagnostics = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(overlay);

        maxInstructions = Math.Clamp(maxInstructions, 1_000, 10_000_000);
        IReadOnlyList<string> diags = compileDiagnostics ?? [];

        bool undoCaptured = false;
        if (captureUndoCheckpoint)
        {
            undoCaptured = CaptureUndoCheckpoint();
        }

        // Snapshot outer engine flow state so executing a side-console snippet never leaves the main game broken.
        EngineStepStatus savedStatus = Status;
        InputRequest? savedPendingInput = PendingInputRequest;
        PendingScriptInputMeta? savedPendingMeta = _pendingScriptInputMeta;
        Exception? savedFault = FaultException;
        bool savedRestartRequested = RestartRequested;
        Plugins.PluginTaskWait? savedWait = _services.Wait;
        var savedTasks = Tasks.All;
        int savedCallDepth = _callStack.Count;
        int savedEventDepth = _eventStack.Count;

        IReadOnlyList<string> beforeLines = ConsoleBuffer.GetAllPlainTextLines();
        int beforeLineCount = beforeLines.Count;

        FunctionDescriptor desc = overlay.Function;
        int localCount = desc.LocalVariables.Length;
        FrameLocalStorage[] localSlots = localCount > 0 ? new FrameLocalStorage[localCount] : [];
        for (int i = 0; i < localCount; i++)
        {
            VariableSlotDescriptor lv = desc.LocalVariables[i];
            if (lv.Scope == VariableScopeKind.FunctionDynamic)
            {
                localSlots[lv.SlotId] = FrameLocalStorage.CreateDynamic(lv.SlotId, lv);
            }
            else if (lv.Scope == VariableScopeKind.Reference)
            {
                localSlots[lv.SlotId] = FrameLocalStorage.CreateUnboundRef(lv.SlotId, lv.Name, lv.ValueKind, Math.Max(1, lv.Dimensions.Length));
            }
        }

        var frame = new CallFrame(
            functionId: -1,
            functionName: desc.Name,
            entryPc: desc.EntryPc,
            intRegisterCount: desc.IntRegisterCount,
            strRegisterCount: desc.StrRegisterCount,
            callerReturnRegister: 0,
            expectsStringReturn: false)
        {
            IsMethodFunction = false,
            DiscardCallerRegisterWrite = true,
            LocalSlots = localSlots,
            Code = overlay.Code with { Instructions = Wraps.Weave(overlay.Code, [desc]) },
            Owner = overlay.Code.Owner,
            ArgumentCount = _callStack.Count > 0 ? _callStack[^1].ArgumentCount : 0,
        };

        _callStack.Add(frame);
        Status = EngineStepStatus.Running;
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;

        try
        {
            int remainingBudget = maxInstructions;
            EngineStepStatus stepStatus = EngineStepStatus.Running;

            while (remainingBudget > 0 && _callStack.Count > savedCallDepth)
            {
                int slice = Math.Min(remainingBudget, 50_000);
                try
                {
                    stepStatus = VmDispatcher.ExecuteStep(this, slice, minCallDepth: savedCallDepth);
                }
                catch (FlowChangedException)
                {
                    // As when the block changes the flow itself.
                    stepStatus = EngineStepStatus.Completed;
                }
                remainingBudget -= slice;

                if (stepStatus is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync)
                {
                    UnwindTransientFrames(savedCallDepth, savedEventDepth, savedStatus, savedPendingInput, savedPendingMeta, savedFault, savedRestartRequested);
                    string partialOut = CaptureAppendedConsoleText(beforeLineCount);
                    RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_interrupted"), includeCallerLocation: false);
                    NotifyRedrawFlush();
                    return new SideConsoleExecutionResult(
                        Success: false,
                        ExecutedAsBlock: true,
                        OutputText: partialOut,
                        ResultInt: FastVariables?.Result,
                        ResultStr: FastVariables?.Results,
                        UndoCheckpointCaptured: undoCaptured,
                        InterruptedByInteractiveOrFlow: true,
                        ErrorMessage: EngineText.Of("diag.runtime.side_console_wait"),
                        Diagnostics: diags);
                }

                if (stepStatus == EngineStepStatus.Completed && _callStack.Count < savedCallDepth)
                {
                    // E.g. QUIT / BEGIN / FORCE_BEGIN unwound the outer call stack intentionally or accidentally.
                    FlushPendingLine();
                    NotifyRedrawFlush();
                    string flowOut = CaptureAppendedConsoleText(beforeLineCount);
                    RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_flow"), includeCallerLocation: false);
                    return new SideConsoleExecutionResult(
                        Success: true,
                        ExecutedAsBlock: true,
                        OutputText: flowOut,
                        ResultInt: FastVariables?.Result,
                        ResultStr: FastVariables?.Results,
                        UndoCheckpointCaptured: undoCaptured,
                        InterruptedByInteractiveOrFlow: true,
                        ErrorMessage: null,
                        Diagnostics: diags);
                }

                if (_callStack.Count <= savedCallDepth)
                {
                    break;
                }
            }

            if (_callStack.Count > savedCallDepth)
            {
                UnwindTransientFrames(savedCallDepth, savedEventDepth, savedStatus, savedPendingInput, savedPendingMeta, savedFault, savedRestartRequested);
                string partialOut = CaptureAppendedConsoleText(beforeLineCount);
                RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_budget", maxInstructions), includeCallerLocation: false);
                NotifyRedrawFlush();
                return new SideConsoleExecutionResult(
                    Success: false,
                    ExecutedAsBlock: true,
                    OutputText: partialOut,
                    ResultInt: FastVariables?.Result,
                    ResultStr: FastVariables?.Results,
                    UndoCheckpointCaptured: undoCaptured,
                    InterruptedByInteractiveOrFlow: false,
                    ErrorMessage: EngineText.Of("diag.runtime.side_console_budget", maxInstructions),
                    Diagnostics: diags);
            }

            // Normal completion: restore outer wait/flow status cleanly if the block did not replace the main stack.
            if (_callStack.Count == savedCallDepth && !RestartRequested)
            {
                Status = savedStatus;
                PendingInputRequest = savedPendingInput;
                _pendingScriptInputMeta = savedPendingMeta;
                FaultException = savedFault;
            }

            FlushPendingLine();
            NotifyRedrawFlush();
            string output = CaptureAppendedConsoleText(beforeLineCount);
            RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_executed", desc.InstructionCount), includeCallerLocation: false);

            return new SideConsoleExecutionResult(
                Success: true,
                ExecutedAsBlock: true,
                OutputText: output,
                ResultInt: FastVariables?.Result,
                ResultStr: FastVariables?.Results,
                UndoCheckpointCaptured: undoCaptured,
                InterruptedByInteractiveOrFlow: false,
                ErrorMessage: null,
                Diagnostics: diags);
        }
        catch (Exception ex)
        {
            UnwindTransientFrames(savedCallDepth, savedEventDepth, savedStatus, savedPendingInput, savedPendingMeta, savedFault, savedRestartRequested);
            FlushPendingLine();
            NotifyRedrawFlush();
            string partialOut = CaptureAppendedConsoleText(beforeLineCount);
            RecordDiagnostic("EVAL", EngineText.Of("diag.runtime.side_console_runtime_error", $"{ex.GetType().Name}: {ex.Message}"), includeCallerLocation: false);
            return new SideConsoleExecutionResult(
                Success: false,
                ExecutedAsBlock: true,
                OutputText: partialOut,
                ResultInt: FastVariables?.Result,
                ResultStr: FastVariables?.Results,
                UndoCheckpointCaptured: undoCaptured,
                InterruptedByInteractiveOrFlow: false,
                ErrorMessage: $"{ex.GetType().Name}: {ex.Message}",
                Diagnostics: diags);
        }
        finally
        {
            _services.Wait = savedWait;
            Tasks.ForgetStorage(added: id => !savedTasks.ContainsKey(id));
        }
    }

    private void UnwindTransientFrames(
        int savedCallDepth,
        int savedEventDepth,
        EngineStepStatus savedStatus,
        InputRequest? savedPendingInput,
        PendingScriptInputMeta? savedPendingMeta,
        Exception? savedFault,
        bool savedRestartRequested)
    {
        if (_callStack.Count > savedCallDepth)
        {
            for (int i = _callStack.Count - 1; i >= savedCallDepth; i--)
            {
                CallFrame popped = _callStack[i];
                _callStack.RemoveAt(i);
                if (popped.FunctionId >= 0)
                {
                    ReturnFrameToPool(popped);
                }
            }
        }

        if (_eventStack.Count > savedEventDepth)
        {
            _eventStack.RemoveRange(savedEventDepth, _eventStack.Count - savedEventDepth);
        }

        Status = savedStatus;
        PendingInputRequest = savedPendingInput;
        _pendingScriptInputMeta = savedPendingMeta;
        FaultException = savedFault;
        RestartRequested = savedRestartRequested;
    }

    private string CaptureAppendedConsoleText(int previousLineCount)
    {
        IReadOnlyList<string> afterLines = ConsoleBuffer.GetAllPlainTextLines();
        if (afterLines.Count <= previousLineCount)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        int start = Math.Max(0, previousLineCount);
        int count = Math.Min(afterLines.Count - start, 200);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.AppendLine();
            sb.Append(afterLines[start + i]);
        }

        if (afterLines.Count - start > count)
        {
            sb.AppendLine();
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"... (+{afterLines.Count - start - count} more line(s))"));
        }

        return sb.ToString();
    }
}
