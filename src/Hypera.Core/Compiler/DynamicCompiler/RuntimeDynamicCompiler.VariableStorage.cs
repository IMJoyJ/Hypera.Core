using Hypera.Localization;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    // =========================================================================
    // Variable Access & Built-in / User Method Dispatch Helpers
    // =========================================================================

    private int EvalSubscripts(ImmutableArray<ExprNode> exprs, Span<long> dst, EmueraEngine engine, CallFrame? frame)
    {
        int count = Math.Min(exprs.Length, dst.Length);
        for (int i = 0; i < count; i++)
        {
            dst[i] = EvalIntNode(exprs[i], engine, frame);
        }

        return count;
    }

    private long ReadVariableInt(VariableAccessExpr va, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        return ReadResolvedVariableInt(va.Variable, subs[..n], engine, frame);
    }

    private string ReadVariableStr(VariableAccessExpr va, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        return ReadResolvedVariableStr(va.Variable, subs[..n], engine, frame);
    }

    private void WriteVariableInt(VariableAccessExpr va, long value, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        WriteResolvedVariableInt(va.Variable, subs[..n], value, engine, frame);
    }

    private void WriteVariableStr(VariableAccessExpr va, string value, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        WriteResolvedVariableStr(va.Variable, subs[..n], value, engine, frame);
    }

    private long ReadResolvedVariableInt(ResolvedVariable v, ReadOnlySpan<long> subs, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope == VariableScopeKind.Constant && v.DefaultIntValues.Length > 0)
        {
            int idx = subs.Length > 0 ? (int)subs[0] : 0;
            return (uint)idx < (uint)v.DefaultIntValues.Length ? v.DefaultIntValues[idx] : 0L;
        }

        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            return local.IntArray![local.ComputeFlatIndex(subs)];
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                return rem.Length switch
                {
                    0 => fc.GetInt0D(charaIdx, v.SlotId),
                    1 => fc.GetInt1D(charaIdx, v.SlotId, rem[0]),
                    2 => fc.GetInt2D(charaIdx, v.SlotId, rem[0], rem[1]),
                    _ => fc.GetInt(charaIdx, v.SlotId, rem),
                };
            }

            return engine.RequireCharactersInterface().GetInt(charaIdx, v.SlotId, rem);
        }

        int slotId = v.SlotId;
        if (slotId < 0 && !TryResolveVirtualFuncStaticForRead(v, subs, engine, out slotId))
        {
            return 0L;
        }

        if (engine.FastVariables is VariableStore fv)
        {
            return subs.Length switch
            {
                0 => fv.GetInt0D(slotId),
                1 => fv.GetInt1D(slotId, subs[0]),
                2 => fv.GetInt2D(slotId, subs[0], subs[1]),
                _ => fv.GetInt(slotId, subs),
            };
        }

        return engine.RequireVariablesInterface().GetInt(slotId, subs);
    }

    private string ReadResolvedVariableStr(ResolvedVariable v, ReadOnlySpan<long> subs, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope == VariableScopeKind.Constant && v.DefaultStrValues.Length > 0)
        {
            int idx = subs.Length > 0 ? (int)subs[0] : 0;
            return (uint)idx < (uint)v.DefaultStrValues.Length ? v.DefaultStrValues[idx] : string.Empty;
        }

        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            return local.StrArray![local.ComputeFlatIndex(subs)];
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                return rem.Length switch
                {
                    0 => fc.GetStr0D(charaIdx, v.SlotId),
                    1 => fc.GetStr1D(charaIdx, v.SlotId, rem[0]),
                    _ => fc.GetStr(charaIdx, v.SlotId, rem),
                };
            }

            return engine.RequireCharactersInterface().GetStr(charaIdx, v.SlotId, rem);
        }

        int slotId = v.SlotId;
        if (slotId < 0 && !TryResolveVirtualFuncStaticForRead(v, subs, engine, out slotId))
        {
            return string.Empty;
        }

        if (engine.FastVariables is VariableStore fv)
        {
            return subs.Length switch
            {
                0 => fv.GetStr0D(slotId),
                1 => fv.GetStr1D(slotId, subs[0]),
                _ => fv.GetStr(slotId, subs),
            };
        }

        return engine.RequireVariablesInterface().GetStr(slotId, subs);
    }

    private void WriteResolvedVariableInt(ResolvedVariable v, ReadOnlySpan<long> subs, long value, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            local.IntArray![local.ComputeFlatIndex(subs)] = value;
            return;
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                switch (rem.Length)
                {
                    case 0: fc.SetInt0D(charaIdx, v.SlotId, value); return;
                    case 1: fc.SetInt1D(charaIdx, v.SlotId, rem[0], value); return;
                    case 2: fc.SetInt2D(charaIdx, v.SlotId, rem[0], rem[1], value); return;
                    default: fc.SetInt(charaIdx, v.SlotId, value, rem); return;
                }
            }

            engine.RequireCharactersInterface().SetInt(charaIdx, v.SlotId, value, rem);
            return;
        }

        int slotId = v.SlotId >= 0 ? v.SlotId : ResolveVirtualFuncStaticForWrite(v, subs, engine);
        if (engine.FastVariables is VariableStore fv)
        {
            switch (subs.Length)
            {
                case 0: fv.SetInt0D(slotId, value); return;
                case 1: fv.SetInt1D(slotId, subs[0], value); return;
                case 2: fv.SetInt2D(slotId, subs[0], subs[1], value); return;
                default: fv.SetInt(slotId, value, subs); return;
            }
        }

        engine.RequireVariablesInterface().SetInt(slotId, value, subs);
    }

    private void WriteResolvedVariableStr(ResolvedVariable v, ReadOnlySpan<long> subs, string value, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            local.StrArray![local.ComputeFlatIndex(subs)] = value;
            return;
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                switch (rem.Length)
                {
                    case 0: fc.SetStr0D(charaIdx, v.SlotId, value); return;
                    case 1: fc.SetStr1D(charaIdx, v.SlotId, rem[0], value); return;
                    default: fc.SetStr(charaIdx, v.SlotId, value, rem); return;
                }
            }

            engine.RequireCharactersInterface().SetStr(charaIdx, v.SlotId, value, rem);
            return;
        }

        int slotId = v.SlotId >= 0 ? v.SlotId : ResolveVirtualFuncStaticForWrite(v, subs, engine);
        if (engine.FastVariables is VariableStore fv)
        {
            switch (subs.Length)
            {
                case 0: fv.SetStr0D(slotId, value); return;
                case 1: fv.SetStr1D(slotId, subs[0], value); return;
                default: fv.SetStr(slotId, value, subs); return;
            }
        }

        engine.RequireVariablesInterface().SetStr(slotId, value, subs);
    }

    private static bool TryResolveVirtualFuncStaticForRead(
        ResolvedVariable v,
        ReadOnlySpan<long> subs,
        EmueraEngine engine,
        out int slotId)
    {
        if (v.Scope != VariableScopeKind.FunctionStatic || string.IsNullOrEmpty(v.OwnerFunctionName))
        {
            throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", v.Name));
        }

        string qualifiedName = $"{v.Name}@{v.OwnerFunctionName}";
        if (engine.FastVariables is VariableStore fv)
        {
            if (fv.TryResolveExistingSlot(qualifiedName, out slotId))
            {
                return true;
            }

            ValidateVirtualFuncStaticBounds(v, qualifiedName, subs);
            slotId = -1;
            return false;
        }

        if (engine.RequireVariablesInterface().TryResolveSlot(qualifiedName, out slotId))
        {
            return true;
        }

        throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", qualifiedName));
    }

    private static int ResolveVirtualFuncStaticForWrite(
        ResolvedVariable v,
        ReadOnlySpan<long> subs,
        EmueraEngine engine)
    {
        if (v.Scope != VariableScopeKind.FunctionStatic || string.IsNullOrEmpty(v.OwnerFunctionName))
        {
            throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", v.Name));
        }

        string qualifiedName = $"{v.Name}@{v.OwnerFunctionName}";
        if (engine.FastVariables is VariableStore fv)
        {
            if (fv.TryResolveExistingSlot(qualifiedName, out int existingId))
            {
                return existingId;
            }

            ValidateVirtualFuncStaticBounds(v, qualifiedName, subs);
            if (fv.TryResolveSlot(qualifiedName, out int slotId))
            {
                return slotId;
            }
        }
        else if (engine.RequireVariablesInterface().TryResolveSlot(qualifiedName, out int ifaceSlotId))
        {
            return ifaceSlotId;
        }

        throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", qualifiedName));
    }

    private static void ValidateVirtualFuncStaticBounds(ResolvedVariable v, string qualifiedName, ReadOnlySpan<long> subs)
    {
        int dim0 = v.Dimensions.IsDefaultOrEmpty ? 0 : v.Dimensions[0];
        if (dim0 <= 0)
        {
            throw new IndexOutOfRangeException(EngineText.Of("diag.runtime.zero_capacity", qualifiedName));
        }

        if (subs.Length > 1)
        {
            throw new ArgumentException(EngineText.Of("diag.runtime.one_subscript_only", qualifiedName, subs.Length));
        }

        long idx0 = subs.Length == 1 ? subs[0] : 0L;
        if ((ulong)idx0 >= (ulong)dim0)
        {
            throw new IndexOutOfRangeException(EngineText.Of("diag.runtime.subscript_out_of_range", idx0, qualifiedName, dim0 - 1));
        }
    }
}
