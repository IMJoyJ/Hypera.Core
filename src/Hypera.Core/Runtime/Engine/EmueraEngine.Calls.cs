using System.Runtime.CompilerServices;
using Hypera.Localization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    // -------------------------------------------------------------------------
    // Internal Call, Event & Stack Unwinding Machinery
    // -------------------------------------------------------------------------

    internal VariableStore RequireVariableStore() =>
        FastVariables ?? throw new InvalidOperationException("Operation requires a concrete Hypera VariableStore.");

    internal IVariableStore RequireVariablesInterface() =>
        Variables ?? throw new InvalidOperationException("No IVariableStore is attached to this EmueraEngine.");

    internal ICharacterStore RequireCharactersInterface() =>
        Characters ?? throw new InvalidOperationException("No ICharacterStore is attached to this EmueraEngine.");

    internal bool FunctionExists(string name, Plugins.PluginUnit? asker) =>
        !string.IsNullOrWhiteSpace(name) &&
        (TryFindFunction(asker, name.Trim(), out _) || EventGroup(asker, name.Trim()) is not null);

    /// <summary>The event functions that a name means to <paramref name="asker"/>: its own first, then the game's.</summary>
    private EventFunctionGroup? EventGroup(Plugins.PluginUnit? asker, string name) =>
        asker is not null && asker.Events.TryGetValue(name, out EventFunctionGroup? own) ? own
        : _eventGroupsByName.GetValueOrDefault(name);

    /// <summary>A plugin finds its own functions first and then the game's; the game finds only its own.</summary>
    internal bool TryFindFunction(Plugins.PluginUnit? asker, string name, out int functionId) =>
        (asker is not null && asker.Functions.TryGetValue(name, out functionId))
        || (_functionsByName.TryGetValue(name, out functionId) && !IsClosedTo(asker, Module.Functions[functionId]));

    /// <summary>A game function that was compiled without its body does not exist for a plugin.</summary>
    private static bool IsClosedTo(Plugins.PluginUnit? asker, FunctionDescriptor function) =>
        asker is not null && (function.Attributes & FunctionAttributes.BodyOmitted) != 0;

    /// <summary>The fault for a plugin that needs a game function which the game keeps to itself, or null.</summary>
    internal Exception? NotOpened(Plugins.PluginUnit? asker, string name) =>
        asker is not null && _functionsByName.TryGetValue(name, out int functionId) && IsClosedTo(asker, Module.Functions[functionId])
            ? new KeyNotFoundException(EngineText.Of("diag.runtime.not_opened", Module.Functions[functionId].Name))
            : null;

    /// <summary>The name that the innermost synchronous call runs, or null when the script runs by itself.</summary>
    private string? _synchronousCall;

    private int _evaluations;

    /// <summary>
    /// Marks what follows as an evaluation that the host asks for. It leaves the game where it was, so an
    /// instruction that changes the flow or waits refuses to run.
    /// </summary>
    internal EvaluationScope Evaluating()
    {
        _evaluations++;
        return new(this);
    }

    internal readonly struct EvaluationScope(EmueraEngine engine) : IDisposable
    {
        public void Dispose() => engine._evaluations--;
    }

    /// <summary>Called before anything waits for the player: a synchronous call cannot be suspended.</summary>
    internal void RefuseWaitInSynchronousCall()
    {
        if (_synchronousCall is { } name)
        {
            throw new EvaluationRefusedException(EngineText.Of("diag.runtime.wait_in_synchronous_call", name));
        }
    }

    /// <summary>Called before the flow of the game changes.</summary>
    internal void RefuseFlowChangeInEvaluation()
    {
        if (_evaluations > 0)
        {
            throw new EvaluationRefusedException(EngineText.Of("diag.runtime.flow_in_evaluation"));
        }
    }

    /// <summary>
    /// Runs the function that <paramref name="call"/> names to its end, for a caller that needs the value now: a
    /// run-time string, <c>GETMETH</c> or the debug console. Such a caller cannot be suspended, so a wait for input
    /// is reported as an error. When the function changes the flow of the game, the caller ends with it.
    /// </summary>
    /// <exception cref="FlowChangedException">The function left nothing for the caller to return to.</exception>
    internal void RunSynchronousCall(CallFrame host, Instruction call)
    {
        string name = call.Op == OpCode.Call ? Module.Functions[call.Immediate].Name : ((BuiltinMethodKind)call.Immediate).ToString();
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.nested_too_deep", name));
        }

        int depthBefore = _callStack.Count;
        int eventsBefore = _eventStack.Count;
        string? outer = _synchronousCall;
        CodeSegment? hostCode = host.Code;
        int hostPc = host.ProgramCounter;
        bool flowChanged = false;
        _callStack.Add(host);
        try
        {
            _synchronousCall = name;
            Instruction woven = Wraps.Weave(call);
            if (woven.Op == Plugins.LinkOpCode.WrapSite || Wraps.LayerOf(woven.Immediate) is not null)
            {
                host.Code = new CodeSegment(host.Owner, [woven], [], [], [], [], [], SourceMap.Empty) { Source = [call] };
                host.ProgramCounter = 1;
            }

            if (woven.Op == Plugins.LinkOpCode.WrapSite)
            {
                RunWrapSite(host, woven.Immediate);
            }
            else
            {
                InvokeStaticCall(host, woven, isTry: false, isJump: false);
            }

            while (_callStack.Count > depthBefore + 1)
            {
                EngineStepStatus step = VmDispatcher.ExecuteStep(this, 100_000, minCallDepth: depthBefore + 1);
                if (step is EngineStepStatus.Faulted or EngineStepStatus.Completed)
                {
                    break;
                }
            }

            flowChanged = _callStack.Count <= depthBefore || _callStack[depthBefore] != host;
            if (flowChanged)
            {
                throw new FlowChangedException();
            }
        }
        catch (Exception ex) when (ex is not FlowChangedException && _callStack.Count > depthBefore && _callStack[^1].Owner is not null)
        {
            // Told here, while the frame of the plugin that knows the line is still there.
            throw AttributeToPlugin(ex);
        }
        finally
        {
            _synchronousCall = outer;
            host.Code = hostCode;
            host.ProgramCounter = hostPc;
            if (!flowChanged)
            {
                while (_callStack.Count > depthBefore)
                {
                    _callStack.RemoveAt(_callStack.Count - 1);
                }

                // An event that the function called and did not finish would hold up those below it.
                if (_eventStack.Count > eventsBefore)
                {
                    _eventStack.RemoveRange(eventsBefore, _eventStack.Count - eventsBefore);
                }
            }
        }
    }

    internal bool IsInsideMethodFunction()
    {
        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            if (_callStack[i].IsMethodFunction)
            {
                return true;
            }
        }

        return false;
    }

    internal void UnwindAllFramesForBegin()
    {
        _callStack.Clear();
        _eventStack.Clear();
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
        if (Status is EngineStepStatus.WaitingInput or EngineStepStatus.WaitingAsync)
        {
            Status = EngineStepStatus.Running;
        }
    }

    internal void ClearEventStack() => _eventStack.Clear();

    internal void HaltFromSystemQuit(bool restartRequested)
    {
        RefuseFlowChangeInEvaluation();
        RestartRequested = restartRequested;
        UnwindAllFramesForBegin();
        ForgetTasks();
        Status = EngineStepStatus.Completed;
    }

    internal SuspendedSystemSnapshot CaptureSuspendedSystemSnapshot(SystemFlowState flowState, SystemPhaseKind currentPhase)
    {
        var savedFrames = new List<CallFrame>(_callStack.Count);
        for (int i = 0; i < _callStack.Count; i++)
        {
            savedFrames.Add(_callStack[i].CloneSnapshot());
        }

        return new SuspendedSystemSnapshot(flowState, currentPhase, savedFrames, [.. _eventStack]);
    }

    internal void RestoreSuspendedSystemSnapshot(SuspendedSystemSnapshot snapshot)
    {
        _callStack.Clear();
        _callStack.AddRange(snapshot.SavedCallStack);
        _eventStack.Clear();
        _eventStack.AddRange(snapshot.SavedEventStack);
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
    }

    internal bool TryPushNamedFunction(string functionName)
    {
        if (!_functionsByName.TryGetValue(functionName, out int fnId))
        {
            return false;
        }

        FunctionDescriptor desc = Module.Functions[fnId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
        return true;
    }

    internal bool TryPushEventGroup(string eventName, Plugins.PluginUnit? asker = null)
    {
        if (Wraps.Events.Count > 0
            && !(asker?.Events.ContainsKey(eventName) ?? false)
            && Wraps.Events.TryGetValue(eventName, out Plugins.WrapChain? chain))
        {
            _callStack.Add(AcquireActivationFrame(
                GetOrCreateFunctionPlan(Module.Functions[chain.Top.FrameFunctionId]), 0, expectsStrReturn: false, discardReturnReg: true));
            return true;
        }

        return TryPushOwnEventGroup(eventName, asker);
    }

    private bool TryPushOwnEventGroup(string eventName, Plugins.PluginUnit? asker)
    {
        if (EventGroup(asker, eventName) is not { } grp || grp.OrderedHandlers.IsEmpty)
        {
            return false;
        }

        Plugins.PluginUnit? owner = asker is not null && asker.Events.ContainsKey(eventName) ? asker : null;
        var cursor = new EventDispatchCursor(owner?.LinkedName(eventName) ?? eventName, grp.OrderedHandlers, _callStack.Count)
        {
            FunctionBase = owner?.FunctionBase ?? 0,
        };
        if (!cursor.TryAdvance(0L, isFirstAdvance: true, out EventHandlerEntry first))
        {
            return false;
        }

        _eventStack.Add(cursor);
        PushEventHandlerFrame(first);
        return true;
    }

    internal void InvokeScriptCallEvent(string eventName, bool isJump = false)
    {
        Plugins.PluginUnit? asker = RunningPlugin;
        if (EventGroup(asker, eventName) is not null)
        {
            if (_callStack.Count > 0)
            {
                _callStack[^1].ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }
            }

            TryPushEventGroup(eventName, asker);
            return;
        }

        if (_functionsByName.ContainsKey(eventName))
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.callevent_not_event", eventName));
        }
    }

    internal void InvokeStaticCall(CallFrame caller, Instruction insn, bool isTry, bool isJump)
    {
        int fnId = insn.Immediate;
        if ((uint)fnId >= (uint)Module.Functions.Length)
        {
            HandleMissingCallTarget(caller, $"#<invalid:{fnId}>", isTry);
            return;
        }

        FunctionDescriptor target = Module.Functions[fnId];
        InvokeResolvedTarget(caller, insn, target, isJump);
    }

    internal void InvokeDynamicCall(CallFrame caller, Instruction insn, bool isJump)
    {
        ushort nameStrReg = (ushort)(insn.Immediate & 0xFFFF);
        bool isTry = (insn.Immediate & BytecodeAbi.DynamicCallTryBit) != 0;
        bool isMethodCall = (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0;

        string rawName = nameStrReg < caller.StrRegisters.Length ? caller.StrRegisters[nameStrReg] : string.Empty;
        string targetName = rawName.Length > 0 && (char.IsWhiteSpace(rawName[0]) || char.IsWhiteSpace(rawName[^1]))
            ? rawName.Trim()
            : rawName;
        if (targetName.Length > 0 && targetName[0] == '@')
        {
            targetName = targetName[1..];
        }

        InvokeNamedCall(caller, caller.Owner, insn, targetName, isTry, isMethodCall, isJump);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvokeNamedCall(
        CallFrame caller, Plugins.PluginUnit? asker, Instruction insn, string targetName, bool isTry, bool isMethodCall, bool isJump)
    {
        // Fast path: check normal functions FIRST (99.9%+ of CALLFORM/TRYCALLFORM calls),
        // only touching _eventGroupsByName if not found in _functionsByName.

        // A plugin's event functions come before a function of the game, as its other functions do.
        bool ownEvent = asker is not null && asker.Events.ContainsKey(targetName) && !asker.Functions.ContainsKey(targetName);
        if (!ownEvent && TryFindFunction(asker, targetName, out int fnId))
        {
            FunctionDescriptor target = Module.Functions[fnId];
            if (target.IsMethodFunction != isMethodCall)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, asker, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException(EngineText.Of("diag.runtime.function_kind_mismatch", targetName));
            }

            caller.ActiveCatchTargetPc = null;
            InvokeResolvedTarget(caller, insn, target, isJump);
            return;
        }

        if (EventGroup(asker, targetName) is not null)
        {
            if (!(asker?.Options ?? Module.CompilerOptions).CompatiCallEvent)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, asker, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException(EngineText.Of("diag.runtime.cannot_call_event", targetName));
            }

            if (!isMethodCall)
            {
                caller.ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }

                TryPushEventGroup(targetName, asker);
                return;
            }
        }

        HandleMissingCallTarget(caller, asker, targetName, isTry);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleMissingCallTarget(CallFrame caller, string targetName, bool isTry) =>
        HandleMissingCallTarget(caller, caller.Owner, targetName, isTry);

    private void HandleMissingCallTarget(CallFrame caller, Plugins.PluginUnit? asker, string targetName, bool isTry)
    {
        if (!isTry)
        {
            throw NotOpened(asker, targetName)
                ?? new KeyNotFoundException(EngineText.Of("diag.runtime.function_not_found", targetName));
        }

        // The game has the function, so going on without a word would leave the plugin's author guessing.
        if (asker is not null
            && _functionsByName.TryGetValue(targetName, out int closed)
            && IsClosedTo(asker, Module.Functions[closed]))
        {
            string name = Module.Functions[closed].Name;
            RecordDiagnostic("PLUGIN", EngineText.Of("diag.runtime.try_not_opened", name), dedupeKey: "PLUGIN:try:" + name);
        }

        if (caller.ActiveCatchTargetPc is int catchPc)
        {
            caller.ProgramCounter = catchPc;
            caller.ActiveCatchTargetPc = null;
        }
    }

    private void InvokeResolvedTarget(CallFrame caller, Instruction insn, FunctionDescriptor target, bool isJump)
    {
        caller.ActiveCatchTargetPc = null;
        bool expectsStr = (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0;
        ushort returnReg = isJump ? caller.CallerReturnRegister : insn.A;
        bool discardRegWrite = isJump ? caller.DiscardCallerRegisterWrite : false;

        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(target);
        CallFrame callee = AcquireActivationFrame(plan, returnReg, expectsStr, discardRegWrite);
        BindCallArguments(caller, callee, plan, insn);

        if (isJump)
        {
            EnterByJump(caller, callee);
        }
        else
        {
            _callStack.Add(callee);
        }
    }

    internal void CompleteCurrentFrameVoid()
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool isMethod = finished.IsMethodFunction;
        ReturnFrameToPool(finished);

        if (!isMethod && FastVariables is not null)
        {
            FastVariables.Result = 0L;
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    internal void CompleteCurrentFrameInt(long returnValue, bool syncResultArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultArray && FastVariables is not null)
        {
            FastVariables.Result = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && !expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.IntRegisters.Length)
            {
                caller.IntRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(returnValue);
    }

    internal void CompleteCurrentFrameStr(string returnValue, bool syncResultsArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultsArray && FastVariables is not null)
        {
            FastVariables.Results = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.StrRegisters.Length)
            {
                caller.StrRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    private void AdvanceEventStackIfMatchingDepth(long lastResult)
    {
        while (_eventStack.Count > 0 && _eventStack[^1].CallerStackDepth == _callStack.Count)
        {
            EventDispatchCursor cursor = _eventStack[^1];
            if (cursor.TryAdvance(lastResult, isFirstAdvance: false, out EventHandlerEntry nextHandler))
            {
                PushEventHandlerFrame(nextHandler);
                return;
            }

            _eventStack.RemoveAt(_eventStack.Count - 1);
        }
    }

    private void PushEventHandlerFrame(EventHandlerEntry entry)
    {
        FunctionDescriptor desc = Module.Functions[entry.FunctionId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
    }

    internal bool TryAdvanceEventsOrSystemFlow()
    {
        if (_eventStack.Count > 0)
        {
            AdvanceEventStackIfMatchingDepth(FastVariables?.Result ?? 0L);
            if (_callStack.Count > 0)
            {
                return true;
            }
        }

        if (SystemFlow.IsActive)
        {
            return SystemFlow.AdvanceWhenCallStackEmpty();
        }

        return false;
    }

    internal void InvokeSharpPlugin(CallFrame caller, Instruction insn)
    {
        var strConsts = CodeOf(caller).StringConstants;
        string methodName = (uint)insn.Immediate < (uint)strConsts.Length
            ? strConsts[insn.Immediate]
            : caller.StrRegisters[insn.A];

        if (caller.Owner is { } plugin)
        {
            throw new NotSupportedException(EngineText.Of("diag.runtime.plugin_callsharp", plugin.Id, methodName));
        }

        if (SharpPluginHost is null)
        {
            throw new NotSupportedException(EngineText.Of("diag.runtime.no_callsharp_host", methodName));
        }

        var w = new VmBuiltinExecutor.CallWindow(this, caller, insn);
        var args = new SharpPluginArgument[w.Count];
        for (int i = 0; i < w.Count; i++)
        {
            CallArgTag tag = w.GetTag(i);
            args[i] = tag == CallArgTag.Str
                ? new SharpPluginArgument(IsString: true, IntValue: 0L, StrValue: w.GetStr(i))
                : new SharpPluginArgument(IsString: false, IntValue: w.GetInt(i), StrValue: string.Empty);
        }

        SharpPluginHost.Invoke(methodName, args);
    }
}
