using System.Globalization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    internal const int MaxWrapNesting = 10_000;

    internal WrapTable Wraps => Module.Linked?.Wraps ?? WrapTable.None;

    internal WrapLayer? LayerOf(CallFrame frame) => Wraps.LayerOf(frame.FunctionId);

    internal bool TryRunWrappedMethod(CallFrame host, Instruction call)
    {
        if (Wraps.Weave(call).Op != LinkOpCode.WrapSite)
        {
            return false;
        }

        RunSynchronousCall(host, call);
        return true;
    }

    internal EngineStepStatus RunWrapSite(CallFrame origin, int chainIndex)
    {
        WrapChain chain = Wraps.Chains[chainIndex];
        int at = _callStack.Count - 1;
        int pc = origin.ProgramCounter - 1;
        Instruction site = CodeOf(origin).Source[pc];
        if (IsSkipDisplay && WrapTargets.IsSkippedWithDisplay(site.Op))
        {
            if (WrapTargets.IsTextPrint(site.Op) && ((PrintModifierFlags)site.Aux & PrintModifierFlags.FromStrForm) != 0)
            {
                _ = origin.FinishStrForm();
            }

            return EngineStepStatus.Running;
        }

        (WrapLayer layer, long depth) = Route(chain, at);
        bool isMethod = chain.Returns is not null;
        CallFrame frame = AcquireLayerFrame(layer, isMethod ? site.A : (ushort)0, chain.ReturnsText, discard: !isMethod);
        long[] state = frame.IntRegisters;
        state[WrapFrame.Origin] = state[WrapFrame.Source] = at;
        state[WrapFrame.OriginPc] = state[WrapFrame.SourcePc] = pc;
        state[WrapFrame.Entry] = layer.Index;
        state[WrapFrame.Depth] = depth;
        if (chain.Kind == WrapKind.Call)
        {
            state[WrapFrame.CatchPc] = origin.ActiveCatchTargetPc ?? -1;
            origin.ActiveCatchTargetPc = null;
        }

        if (chain.CapturesArguments)
        {
            CaptureSite(origin, site, frame);
        }

        _callStack.Add(frame);
        return StartLayer(frame, layer);
    }

    internal EngineStepStatus EnterWrap(CallFrame frame, int layerIndex)
    {
        WrapLayer top = Wraps.Layers[layerIndex];
        int at = _callStack.Count - 1;
        long flags = frame.IntRegisters[WrapFrame.Flags];
        long origin = -1;
        long originPc = 0;
        if (at > 0 && (!frame.DiscardCallerRegisterWrite || flags != 0))
        {
            CallFrame below = _callStack[at - 1];
            (origin, originPc) = LayerOf(below) is null
                ? (at - 1, below.ProgramCounter - 1)
                : (below.IntRegisters[WrapFrame.Origin], below.IntRegisters[WrapFrame.OriginPc]);
        }

        long[] state = frame.IntRegisters;
        state[WrapFrame.Value] = state[WrapFrame.BaseValue] = WrapFrame.NoValue;
        state[WrapFrame.Origin] = state[WrapFrame.Source] = origin;
        state[WrapFrame.OriginPc] = state[WrapFrame.SourcePc] = originPc;
        state[WrapFrame.CatchPc] = -1;
        (WrapLayer layer, state[WrapFrame.Depth]) = Route(top.Chain, at - 1);
        state[WrapFrame.Entry] = layer.Index;
        if (layer != top)
        {
            CallFrame other = AcquireLayerFrame(layer, frame.CallerReturnRegister, frame.ExpectsStringReturn, frame.DiscardCallerRegisterWrite);
            state.AsSpan(0, WrapFrame.Result).CopyTo(other.IntRegisters);
            _callStack[at] = other;
            ReturnFrameToPool(frame);
            frame = other;
        }

        return StartLayer(frame, layer);
    }

    internal EngineStepStatus CallBase(CallFrame handler, Instruction insn)
    {
        int at = _callStack.Count - 1;
        CallFrame? running = at > 0 ? _callStack[at - 1] : null;
        if (running is null || LayerOf(running) is not { IsBase: false } layer || handler.FunctionId != layer.HandlerId)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.no_base"));
        }

        WrapChain chain = layer.Chain;
        WrapLayer next = chain.Layers[layer.Index - 1];
        long[] state = running.IntRegisters;
        CallFrame frame = AcquireLayerFrame(next, 0, chain.ReturnsText, discard: false);
        long[] inner = frame.IntRegisters;
        state.AsSpan(WrapFrame.Origin, WrapFrame.Extra + 1 - WrapFrame.Origin).CopyTo(inner.AsSpan(WrapFrame.Origin));
        frame.StrRegisters[WrapFrame.Text] = running.StrRegisters[WrapFrame.Text];
        frame.StrRegisters[WrapFrame.ExtraText] = running.StrRegisters[WrapFrame.ExtraText];
        inner[WrapFrame.Flags] = WrapFrame.Nested;
        if (insn.D > 0)
        {
            inner[WrapFrame.Source] = at;
            inner[WrapFrame.SourcePc] = handler.ProgramCounter - 1;
            if (chain.CapturesArguments)
            {
                CaptureArguments(handler, insn, frame);
            }
        }

        if ((insn.Immediate & BytecodeAbi.DynamicCallTryBit) != 0)
        {
            string name = CalledName(handler.StrRegisters[insn.Immediate & 0xFFFF]);
            if (!name.Equals(frame.StrRegisters[WrapFrame.Text], StringComparison.OrdinalIgnoreCase))
            {
                frame.StrRegisters[WrapFrame.Text] = name;
                inner[WrapFrame.NamedBy] = layer.Owner!.Index + 1;
            }
        }

        ShowKeptResult(running);
        state[WrapFrame.Flags] |= WrapFrame.InBase | WrapFrame.BaseRan;
        _callStack.Add(frame);
        return StartLayer(frame, next);
    }

    internal void LeaveWrap(CallFrame frame)
    {
        WrapLayer layer = LayerOf(frame)!;
        WrapChain chain = layer.Chain;
        long[] state = frame.IntRegisters;
        long value = state[WrapFrame.Value];
        string text = frame.StrRegisters[WrapFrame.Value];
        if (!layer.IsBase)
        {
            bool baseRan = (state[WrapFrame.Flags] & WrapFrame.BaseRan) != 0;
            bool keeps = chain.Kind == WrapKind.Action || chain.Returns is not null
                || (value == WrapFrame.NoValue && (baseRan || chain.Kind == WrapKind.Call));
            if (keeps)
            {
                ShowKeptResult(frame);
            }

            if (value == WrapFrame.NoValue && chain.Returns is null)
            {
                value = state[WrapFrame.BaseValue];
            }
        }

        int at = _callStack.Count - 1;
        if ((state[WrapFrame.Flags] & WrapFrame.Nested) != 0)
        {
            CallFrame outer = _callStack[at - 2];
            _callStack.RemoveAt(at);
            ReturnFrameToPool(frame);
            ReturnToHandler(outer, chain, value, text);
            return;
        }

        if ((state[WrapFrame.Flags] & WrapFrame.Jumped) != 0)
        {
            _callStack.RemoveAt(at);
            ReturnFrameToPool(frame);
        }

        CompleteWrapped(value, text);
    }

    private void ReturnToHandler(CallFrame outer, WrapChain chain, long value, string text)
    {
        outer.IntRegisters[WrapFrame.BaseValue] = value;
        outer.StrRegisters[WrapFrame.BaseValue] = text;
        outer.IntRegisters[WrapFrame.Flags] &= ~WrapFrame.InBase;
        KeepResult(outer);
        if (chain.Returns is null || FastVariables is not { } vars)
        {
            return;
        }

        if (chain.ReturnsText)
        {
            vars.Results = text;
        }
        else
        {
            vars.Result = value == WrapFrame.NoValue ? 0L : value;
        }
    }

    private void CompleteWrapped(long value, string text)
    {
        CallFrame finished = _callStack[^1];
        if (finished.ExpectsStringReturn)
        {
            CompleteCurrentFrameStr(text, syncResultsArray: false);
        }
        else if (value != WrapFrame.NoValue || finished.IsMethodFunction)
        {
            CompleteCurrentFrameInt(value == WrapFrame.NoValue ? 0L : value, syncResultArray: false);
        }
        else
        {
            _callStack.RemoveAt(_callStack.Count - 1);
            ReturnFrameToPool(finished);
            AdvanceEventStackIfMatchingDepth(0L);
        }
    }

    private (WrapLayer Layer, long Depth) Route(WrapChain chain, int below)
    {
        for (int i = below; i >= 0; i--)
        {
            if (LayerOf(_callStack[i]) is { } layer && layer.Chain == chain)
            {
                long[] state = _callStack[i].IntRegisters;
                long depth = state[WrapFrame.Depth] + 1;
                if (depth > MaxWrapNesting)
                {
                    throw EndlessWrap(chain, i);
                }

                bool isInOwnCode = !layer.IsBase && (state[WrapFrame.Flags] & WrapFrame.InBase) == 0;
                return (chain.Layers[isInOwnCode ? layer.Index - 1 : (int)state[WrapFrame.Entry]], depth);
            }
        }

        return (chain.Top, 1);
    }

    private PluginFaultException EndlessWrap(WrapChain chain, int at)
    {
        while (LayerOf(_callStack[at]) is not { IsBase: false } layer || layer.Chain != chain)
        {
            at--;
        }

        PluginUnit plugin = LayerOf(_callStack[at])!.Owner!;
        var endless = new InvalidOperationException(EngineText.Of(
            "diag.runtime.endless_wrap", chain.Target, plugin.Id, MaxWrapNesting.ToString(CultureInfo.InvariantCulture)));
        return FaultOf(plugin, endless, _callStack[at + 1], _callStack[at + 1].ProgramCounter - 1);
    }

    private CallFrame AcquireLayerFrame(WrapLayer layer, ushort returnRegister, bool expectsStr, bool discard)
    {
        CallFrame frame = AcquireActivationFrame(
            GetOrCreateFunctionPlan(Module.Functions[layer.FrameFunctionId]), returnRegister, expectsStr, discard);
        frame.ProgramCounter = WrapFrame.EnteredPc;
        frame.IntRegisters[WrapFrame.Value] = WrapFrame.NoValue;
        frame.IntRegisters[WrapFrame.BaseValue] = WrapFrame.NoValue;
        frame.IntRegisters[WrapFrame.CatchPc] = -1;
        return frame;
    }

    private EngineStepStatus StartLayer(CallFrame frame, WrapLayer layer)
    {
        if (layer.IsBase)
        {
            return RunBase(frame, layer.Chain);
        }

        KeepResult(frame);
        FunctionDescriptor handler = Module.Functions[layer.HandlerId];
        PushFromLayer(frame, layer.Chain, handler, takesArguments: !handler.Parameters.IsEmpty);
        return EngineStepStatus.Running;
    }

    private void PushFromLayer(CallFrame frame, WrapChain chain, FunctionDescriptor function, bool takesArguments)
    {
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(function);
        CallFrame callee = AcquireActivationFrame(
            plan, WrapFrame.Value, function is { IsMethodFunction: true, MethodReturnKind: VariableValueKind.Str }, discardReturnReg: false);
        (CallFrame caller, Instruction window) = ArgumentsOf(frame, chain);
        if (takesArguments && window.Op != OpCode.Nop)
        {
            BindCallArguments(caller, callee, plan, window);
        }
        else
        {
            ResetFunctionArgStatics(plan);
            callee.ArgumentCount = window.D;
        }

        _callStack.Add(callee);
    }

    private (CallFrame Caller, Instruction Window) ArgumentsOf(CallFrame frame, WrapChain chain)
    {
        if (chain.CapturesArguments)
        {
            return (frame, Instruction.Reg4(
                OpCode.Call, 0, WrapFrame.Arguments, WrapFrame.Text, (ushort)chain.CapturedTags.Length, 0,
                BytecodeAbi.PackUserCallAux(chain.CapturedTags.AsSpan(), expectsStringReturn: false, isMethodCall: false)));
        }

        if (frame.IntRegisters[WrapFrame.Source] is >= 0 and var source)
        {
            CallFrame caller = _callStack[(int)source];
            Instruction window = CodeOf(caller).Source[(int)frame.IntRegisters[WrapFrame.SourcePc]];
            return (caller, window.Op == OpCode.CallBase ? window with { Op = OpCode.CallDynamic } : window);
        }

        return (frame, default);
    }

    private EngineStepStatus RunBase(CallFrame frame, WrapChain chain)
    {
        long[] state = frame.IntRegisters;
        CallFrame? origin = state[WrapFrame.Origin] < 0 ? null : _callStack[(int)state[WrapFrame.Origin]];
        frame.Owner = origin?.Owner;
        switch (chain.Kind)
        {
            case WrapKind.Function:
                PushFromLayer(frame, chain, Module.Functions[chain.FunctionId], takesArguments: true);
                return EngineStepStatus.Running;

            case WrapKind.Event:
                TryPushOwnEventGroup(chain.Target[1..], null);
                return EngineStepStatus.Running;

            case WrapKind.Call:
                CallFromOrigin(origin!, state, frame.StrRegisters[WrapFrame.Text]);
                return EngineStepStatus.Running;

            default:
                return RunNative(frame, CodeOf(origin!).Source[(int)state[WrapFrame.OriginPc]]);
        }
    }

    private void CallFromOrigin(CallFrame origin, long[] state, string name)
    {
        int pc = (int)state[WrapFrame.OriginPc];
        int catchPc = (int)state[WrapFrame.CatchPc];
        Instruction site = CodeOf(origin).Source[pc] with { A = WrapFrame.Value };
        origin.ProgramCounter = pc + 1;
        origin.ActiveCatchTargetPc = catchPc < 0 ? null : catchPc;
        bool isTry = site.Op == OpCode.TryCall || (site.Immediate & BytecodeAbi.DynamicCallTryBit) != 0;
        if (site.Op == OpCode.TryCall && site.Immediate >= 0 && name == ScriptNameOf(site.Immediate))
        {
            InvokeStaticCall(origin, site with { Immediate = Wraps.TopOf(site.Immediate) }, isTry, isJump: false);
            return;
        }

        if (state[WrapFrame.NamedBy] is > 0 and var namedBy)
        {
            if (TryFindFunction(Module.Linked!.Units[(int)namedBy - 1], name, out int named) && !Module.Functions[named].IsMethodFunction)
            {
                InvokeResolvedTarget(origin, site, Module.Functions[named], isJump: false);
                return;
            }

            if (origin.Owner is not null)
            {
                HandleMissingCallTarget(origin, name, isTry);
                return;
            }
        }

        InvokeNamedCall(origin, site, name, isTry, isMethodCall: false, isJump: false);
    }

    private EngineStepStatus RunNative(CallFrame frame, Instruction site)
    {
        if (!WrapTargets.HasWindow(site.Op))
        {
            return VmBuiltinExecutor.ExecuteConsoleOp(this, frame, FromLayerFrame(site))
                ? EngineStepStatus.WaitingInput
                : EngineStepStatus.Running;
        }

        long[] state = frame.IntRegisters;
        CallFrame source = _callStack[(int)state[WrapFrame.Source]];
        Instruction window = CodeOf(source).Source[(int)state[WrapFrame.SourcePc]];
        if (window.Op == OpCode.CallBase)
        {
            site = site with { B = window.B, C = window.C, D = window.D, Aux = (ushort)(window.Aux & BytecodeAbi.CallInlineTagMask) };
        }

        switch (site.Op)
        {
            case OpCode.AudioOp:
                VmBuiltinExecutor.ExecuteAudioOp(this, source, site);
                break;
            case OpCode.BuiltinInstruction:
                VmBuiltinExecutor.ExecuteBuiltinInstruction(this, source, site);
                break;
            case OpCode.BuiltinCallInt:
                state[WrapFrame.Value] = VmBuiltinExecutor.ExecuteBuiltinMethodInt(this, source, site);
                break;
            default:
                frame.StrRegisters[WrapFrame.Value] = VmBuiltinExecutor.ExecuteBuiltinMethodStr(this, source, site);
                break;
        }

        return EngineStepStatus.Running;
    }

    private void CaptureSite(CallFrame origin, Instruction site, CallFrame frame)
    {
        switch (site.Op)
        {
            case OpCode.CallDynamic:
                frame.StrRegisters[WrapFrame.Text] = CalledName(origin.StrRegisters[site.Immediate & 0xFFFF]);
                return;
            case OpCode.TryCall:
                frame.StrRegisters[WrapFrame.Text] = site.Immediate < 0 ? string.Empty : ScriptNameOf(site.Immediate);
                return;
            case OpCode.FormatStr1:
                VmDispatcher.FormatInto(this, origin, site, frame.StrRegisters, WrapFrame.Text);
                return;
        }

        ReadOnlySpan<WrapSlot> slots = WrapTargets.SlotsOf(in site);
        for (int i = 0; i < slots.Length; i++)
        {
            int register = i switch { 0 => site.A, 1 => site.B, 2 => site.C, _ => site.D };
            if (slots[i] is WrapSlot.Text or WrapSlot.ExtraText)
            {
                frame.StrRegisters[RegisterOf(slots[i])] = i == 0 && WrapTargets.IsTextPrint(site.Op)
                    ? VmBuiltinExecutor.ResolveConsolePrintText(this, origin, site, (PrintModifierFlags)site.Aux)
                    : origin.StrRegisters[register] ?? string.Empty;
            }
            else
            {
                frame.IntRegisters[RegisterOf(slots[i])] = origin.IntRegisters[register];
            }
        }
    }

    private static void CaptureArguments(CallFrame handler, Instruction insn, CallFrame frame)
    {
        for (int i = 0; i < insn.D; i++)
        {
            if (BytecodeAbi.UnpackUserCallArgTag(insn.Aux, i) == CallArgTag.Str)
            {
                frame.StrRegisters[WrapFrame.Text + i] = handler.StrRegisters[insn.C + i] ?? string.Empty;
            }
            else
            {
                frame.IntRegisters[WrapFrame.Arguments + i] = handler.IntRegisters[insn.B + i];
            }
        }
    }

    private static Instruction FromLayerFrame(Instruction site)
    {
        if (site.Op == OpCode.FormatStr1)
        {
            BytecodeAbi.UnpackFormatStr1Aux(site.Aux, out _, out _, out FormatStr1PrintKind kind);
            site = Instruction.Reg1(WrapTargets.PrintOp(kind), 0, aux: (ushort)((PrintModifierFlags)site.D & ~PrintModifierFlags.HtmlIslandDepthReg));
        }

        if (site.Op is OpCode.SetStyle or OpCode.SetFont)
        {
            site = site with { Aux = 0 };
        }

        ReadOnlySpan<WrapSlot> slots = WrapTargets.SlotsOf(in site);
        ushort Register(int operand, ReadOnlySpan<WrapSlot> slots, ushort written) =>
            operand < slots.Length ? (ushort)RegisterOf(slots[operand]) : written;

        return site with
        {
            A = Register(0, slots, site.A),
            B = Register(1, slots, site.B),
            C = Register(2, slots, site.C),
            D = Register(3, slots, site.D),
            Aux = WrapTargets.IsTextPrint(site.Op)
                ? (ushort)((PrintModifierFlags)site.Aux & ~(PrintModifierFlags.FromStrForm | PrintModifierFlags.ConstString))
                : site.Aux,
        };
    }

    private static int RegisterOf(WrapSlot slot) => slot switch
    {
        WrapSlot.Text => WrapFrame.Text,
        WrapSlot.ExtraText => WrapFrame.ExtraText,
        WrapSlot.ExtraInt => WrapFrame.Extra,
        _ => WrapFrame.Arguments + (int)slot,
    };

    private string ScriptNameOf(int functionId)
    {
        FunctionDescriptor function = Module.Functions[functionId];
        return function.Segment?.Owner?.ShortName(function.Name) ?? function.Name;
    }

    private static string CalledName(string? written)
    {
        string name = (written ?? string.Empty).Trim();
        return name.StartsWith('@') ? name[1..] : name;
    }

    private void KeepResult(CallFrame frame)
    {
        if (FastVariables is not { } vars)
        {
            return;
        }

        Span<long> numbers = frame.IntRegisters.AsSpan(WrapFrame.Result);
        vars.GetIntSpan(vars.ResultSlotId)[..numbers.Length].CopyTo(numbers);
        Span<string> texts = frame.StrRegisters.AsSpan(WrapFrame.Results);
        Span<string> current = vars.GetStrSpan(vars.ResultsSlotId);
        for (int i = 0; i < texts.Length; i++)
        {
            texts[i] = current[i] ?? string.Empty;
        }
    }

    private void ShowKeptResult(CallFrame frame)
    {
        if (FastVariables is not { } vars)
        {
            return;
        }

        frame.IntRegisters.AsSpan(WrapFrame.Result).CopyTo(vars.GetIntSpan(vars.ResultSlotId));
        frame.StrRegisters.AsSpan(WrapFrame.Results).CopyTo(vars.GetStrSpan(vars.ResultsSlotId));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterByJump(CallFrame caller, CallFrame callee)
    {
        if (LayerOf(callee) is not { } layer)
        {
            _callStack[^1] = callee;
            ReturnFrameToPool(caller);
            return;
        }

        if (IsInsideBaseOf(layer.Chain))
        {
            FunctionRuntimePlan plan = GetOrCreateFunctionPlan(Module.Functions[layer.Chain.FunctionId]);
            CallFrame plain = AcquireActivationFrame(
                plan, callee.CallerReturnRegister, callee.ExpectsStringReturn, callee.DiscardCallerRegisterWrite);
            BindCallArguments(caller, plain, plan, CodeOf(caller).Source[caller.ProgramCounter - 1]);
            ReturnFrameToPool(callee);
            _callStack[^1] = plain;
            ReturnFrameToPool(caller);
            return;
        }

        callee.IntRegisters[WrapFrame.Flags] = WrapFrame.Jumped;
        _callStack.Add(callee);
    }

    private bool IsInsideBaseOf(WrapChain chain)
    {
        int at = _callStack.Count - 2;
        while (at >= 0 && LayerOf(_callStack[at]) is { IsBase: true } layer)
        {
            if (layer.Chain == chain)
            {
                return true;
            }

            while ((_callStack[at].IntRegisters[WrapFrame.Flags] & WrapFrame.Nested) != 0)
            {
                at -= 2;
            }

            if ((_callStack[at].IntRegisters[WrapFrame.Flags] & WrapFrame.Jumped) == 0)
            {
                return false;
            }

            at -= 2;
        }

        return false;
    }

    private (CallFrame Frame, int Pc) CurrentStatement()
    {
        CallFrame top = _callStack[^1];
        return LayerOf(top) is not null && top.ProgramCounter >= WrapFrame.EnteredPc && top.IntRegisters[WrapFrame.Source] is >= 0 and var source
            ? (_callStack[(int)source], (int)top.IntRegisters[WrapFrame.SourcePc])
            : (top, Math.Max(0, top.ProgramCounter - 1));
    }
}
