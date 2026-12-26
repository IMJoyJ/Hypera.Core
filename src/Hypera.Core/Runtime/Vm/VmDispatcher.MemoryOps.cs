using Hypera.Localization;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

internal static partial class VmDispatcher
{
    // -------------------------------------------------------------------------
    // Fast Inlined Static / FrameLocal / Character / Ref Slot Helpers
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadInt0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex0D()];
        }

        return fastVars is not null ? fastVars.GetInt0D(insn.Immediate) : engine.RequireVariablesInterface().GetInt(insn.Immediate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreInt0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex0D()] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt0D(insn.Immediate, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadStr0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex0D()];
        }

        return fastVars is not null ? fastVars.GetStr0D(insn.Immediate) : engine.RequireVariablesInterface().GetStr(insn.Immediate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreStr0D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex0D()] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr0D(insn.Immediate, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadInt1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex1D(idx0)];
        }

        return fastVars is not null ? fastVars.GetInt1D(insn.Immediate, idx0) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreInt1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex1D(idx0)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt1D(insn.Immediate, idx0, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadInt2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex2D(idx0, idx1)];
        }

        return fastVars is not null ? fastVars.GetInt2D(insn.Immediate, idx0, idx1) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0, idx1]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreInt2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex2D(idx0, idx1)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt2D(insn.Immediate, idx0, idx1, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0, idx1]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadInt3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.IntArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)];
        }

        return fastVars is not null ? fastVars.GetInt3D(insn.Immediate, idx0, idx1, idx2) : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0, idx1, idx2]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreInt3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2, long value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.IntArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)] = value;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetInt3D(insn.Immediate, idx0, idx1, idx2, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, value, [idx0, idx1, idx2]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadStr1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex1D(idx0)];
        }

        return fastVars is not null ? fastVars.GetStr1D(insn.Immediate, idx0) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreStr1D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex1D(idx0)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr1D(insn.Immediate, idx0, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadStr2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex2D(idx0, idx1)];
        }

        return fastVars is not null ? fastVars.GetStr2D(insn.Immediate, idx0, idx1) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0, idx1]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreStr2D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex2D(idx0, idx1)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr2D(insn.Immediate, idx0, idx1, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0, idx1]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadStr3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            return local.StrArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)];
        }

        return fastVars is not null ? fastVars.GetStr3D(insn.Immediate, idx0, idx1, idx2) : engine.RequireVariablesInterface().GetStr(insn.Immediate, [idx0, idx1, idx2]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreStr3D(EmueraEngine engine, VariableStore? fastVars, CallFrame frame, Instruction insn, long idx0, long idx1, long idx2, string value)
    {
        if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            local.StrArray![local.ComputeFlatIndex3D(idx0, idx1, idx2)] = value ?? string.Empty;
            return;
        }

        if (fastVars is not null)
        {
            fastVars.SetStr3D(insn.Immediate, idx0, idx1, idx2, value);
        }
        else
        {
            engine.RequireVariablesInterface().SetStr(insn.Immediate, value, [idx0, idx1, idx2]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EvaluateCmp(long lhs, long rhs, CmpPredicate predicate) => predicate switch
    {
        CmpPredicate.Eq => lhs == rhs,
        CmpPredicate.Ne => lhs != rhs,
        CmpPredicate.Lt => lhs < rhs,
        CmpPredicate.Le => lhs <= rhs,
        CmpPredicate.Gt => lhs > rhs,
        CmpPredicate.Ge => lhs >= rhs,
        _ => ThrowInvalidCmpPredicate(predicate),
    };

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThrowInvalidCmpPredicate(CmpPredicate predicate) =>
        throw new InvalidOperationException(EngineText.Of("diag.runtime.invalid_predicate", (ushort)predicate));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveCharaIndex(
        VariableStore? fastVars,
        EmueraEngine engine,
        long[] intRegs,
        ushort reg,
        ImplicitCharaKind kind)
    {
        if (kind == ImplicitCharaKind.Reg)
        {
            return checked((int)intRegs[reg]);
        }

        if (fastVars is not null)
        {
            return kind switch
            {
                ImplicitCharaKind.Target => checked((int)fastVars.Target),
                ImplicitCharaKind.Master => checked((int)fastVars.Master),
                ImplicitCharaKind.Player => checked((int)fastVars.Player),
                ImplicitCharaKind.Assi => checked((int)fastVars.Assi),
                _ => ThrowInvalidImplicitChara(kind),
            };
        }

        return ResolveImplicitCharaViaInterface(engine, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ResolveImplicitCharaViaInterface(EmueraEngine engine, ImplicitCharaKind kind)
    {
        string varName = kind switch
        {
            ImplicitCharaKind.Target => "TARGET",
            ImplicitCharaKind.Master => "MASTER",
            ImplicitCharaKind.Player => "PLAYER",
            ImplicitCharaKind.Assi => "ASSI",
            _ => throw new InvalidOperationException(EngineText.Of("diag.runtime.invalid_character_kind", (ushort)kind)),
        };
        IVariableStore vars = engine.RequireVariablesInterface();
        return vars.TryResolveSlot(varName, out int slotId)
            ? checked((int)vars.GetInt(slotId, [0]))
            : 0;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThrowInvalidImplicitChara(ImplicitCharaKind kind) =>
        throw new InvalidOperationException(EngineText.Of("diag.runtime.invalid_character_kind", (ushort)kind));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadCharaInt1D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        if (fastChars is not null)
        {
            return fastChars.GetInt1DOrScalar(charaIdx, insn.Immediate, intRegs[insn.C]);
        }

        bool isScalar0D = BytecodeAbi.UnpackCharaRank(insn.Aux) == 1;
        return engine.RequireCharactersInterface().GetInt(charaIdx, insn.Immediate, isScalar0D ? default : [intRegs[insn.C]]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaInt1D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long val = intRegs[insn.A];
        if (fastChars is not null)
        {
            fastChars.SetInt1DOrScalar(charaIdx, insn.Immediate, intRegs[insn.C], val);
            return;
        }

        bool isScalar0D = BytecodeAbi.UnpackCharaRank(insn.Aux) == 1;
        engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, isScalar0D ? default : [intRegs[insn.C]]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadCharaInt2D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long i0 = intRegs[insn.C];
        long i1 = intRegs[insn.D];
        return fastChars is not null
            ? fastChars.GetInt2D(charaIdx, insn.Immediate, i0, i1)
            : engine.RequireCharactersInterface().GetInt(charaIdx, insn.Immediate, [i0, i1]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaInt2D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long i0 = intRegs[insn.C];
        long i1 = intRegs[insn.D];
        long val = intRegs[insn.A];
        if (fastChars is not null)
        {
            fastChars.SetInt2D(charaIdx, insn.Immediate, i0, i1, val);
        }
        else
        {
            engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, [i0, i1]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadCharaStr1D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        ushort rankBits = BytecodeAbi.UnpackCharaRank(insn.Aux);
        if (rankBits == 2)
        {
            return fastChars is not null
                ? fastChars.GetStr2D(charaIdx, insn.Immediate, intRegs[insn.C], intRegs[insn.D])
                : engine.RequireCharactersInterface().GetStr(charaIdx, insn.Immediate, [intRegs[insn.C], intRegs[insn.D]]);
        }

        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : rankBits == 1;
        long subIdx = isScalar0D ? 0L : intRegs[insn.C];
        return fastChars is not null
            ? fastChars.GetStr1D(charaIdx, insn.Immediate, subIdx)
            : engine.RequireCharactersInterface().GetStr(charaIdx, insn.Immediate, isScalar0D ? default : [subIdx]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaStr1D(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs, string val)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        ushort rankBits = BytecodeAbi.UnpackCharaRank(insn.Aux);
        string safeVal = val ?? string.Empty;
        if (rankBits == 2)
        {
            if (fastChars is not null)
            {
                fastChars.SetStr2D(charaIdx, insn.Immediate, intRegs[insn.C], intRegs[insn.D], safeVal);
            }
            else
            {
                engine.RequireCharactersInterface().SetStr(charaIdx, insn.Immediate, safeVal, [intRegs[insn.C], intRegs[insn.D]]);
            }

            return;
        }

        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : rankBits == 1;
        long subIdx = isScalar0D ? 0L : intRegs[insn.C];
        if (fastChars is not null)
        {
            fastChars.SetStr1D(charaIdx, insn.Immediate, subIdx, safeVal);
        }
        else
        {
            engine.RequireCharactersInterface().SetStr(charaIdx, insn.Immediate, safeVal, isScalar0D ? default : [subIdx]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadCharaInt1DImm(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long elem = insn.C;
        if (fastChars is not null)
        {
            return fastChars.GetInt1DOrScalar(charaIdx, insn.Immediate, elem);
        }

        bool isScalar0D = BytecodeAbi.UnpackCharaRank(insn.Aux) == 1;
        return engine.RequireCharactersInterface().GetInt(charaIdx, insn.Immediate, isScalar0D ? default : [elem]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaInt1DImm(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long elem = insn.C;
        long val = intRegs[insn.A];
        if (fastChars is not null)
        {
            fastChars.SetInt1DOrScalar(charaIdx, insn.Immediate, elem, val);
            return;
        }

        bool isScalar0D = BytecodeAbi.UnpackCharaRank(insn.Aux) == 1;
        engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, isScalar0D ? default : [elem]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadCharaStr1DImm(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        ushort rankBits = BytecodeAbi.UnpackCharaRank(insn.Aux);
        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : rankBits == 1;
        long subIdx = isScalar0D ? 0L : insn.C;
        return fastChars is not null
            ? fastChars.GetStr1D(charaIdx, insn.Immediate, subIdx)
            : engine.RequireCharactersInterface().GetStr(charaIdx, insn.Immediate, isScalar0D ? default : [subIdx]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaStr1DImm(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs, string val)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.B, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        ushort rankBits = BytecodeAbi.UnpackCharaRank(insn.Aux);
        string safeVal = val ?? string.Empty;
        bool isScalar0D = fastChars is not null
            ? (fastChars.TryGetSchema(insn.Immediate, out CharacterSlotSchema? s) && s is { SubRank: 0 })
            : rankBits == 1;
        long subIdx = isScalar0D ? 0L : insn.C;
        if (fastChars is not null)
        {
            fastChars.SetStr1D(charaIdx, insn.Immediate, subIdx, safeVal);
        }
        else
        {
            engine.RequireCharactersInterface().SetStr(charaIdx, insn.Immediate, safeVal, isScalar0D ? default : [subIdx]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreCharaInt1DImmVal(EmueraEngine engine, VariableStore? fastVars, CharacterStore? fastChars, Instruction insn, long[] intRegs)
    {
        int charaIdx = ResolveCharaIndex(fastVars, engine, intRegs, insn.A, BytecodeAbi.UnpackImplicitChara(insn.Aux));
        long val = (short)insn.B;
        long elem = insn.C;
        if (fastChars is not null)
        {
            fastChars.SetInt1DOrScalar(charaIdx, insn.Immediate, elem, val);
            return;
        }

        bool isScalar0D = BytecodeAbi.UnpackCharaRank(insn.Aux) == 1;
        engine.RequireCharactersInterface().SetInt(charaIdx, insn.Immediate, val, isScalar0D ? default : [elem]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExecuteAddStoreStaticInt1DImmSlow(
        EmueraEngine engine,
        VariableStore? fastVars,
        CallFrame frame,
        Instruction insn,
        long[] intRegs,
        VariableSlotOrigin origin,
        bool isPrefix,
        bool discardDst,
        long delta,
        int idx0)
    {
        if (origin == VariableSlotOrigin.FrameLocal)
        {
            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
            if (local.ValueKind != VariableValueKind.Int)
            {
                throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", local.Name));
            }

            int flat = local.ComputeFlatIndex1D(idx0);
            long oldLocal = local.IntArray![flat];
            long newLocal = unchecked(oldLocal + delta);
            local.IntArray![flat] = newLocal;
            if (!discardDst)
            {
                intRegs[insn.A] = isPrefix ? newLocal : oldLocal;
            }

            return;
        }

        if (origin != VariableSlotOrigin.ModuleStatic)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.unsupported_slot_origin", origin));
        }

        if (fastVars is not null
            && fastVars.TryGetSlotValueKind(insn.Immediate, out VariableValueKind valueKind)
            && valueKind != VariableValueKind.Int)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.slot_not_integer", insn.Immediate));
        }

        long oldVal = fastVars is not null
            ? fastVars.GetInt1D(insn.Immediate, idx0)
            : engine.RequireVariablesInterface().GetInt(insn.Immediate, [idx0]);
        long newVal = unchecked(oldVal + delta);
        if (fastVars is not null)
        {
            fastVars.SetInt1D(insn.Immediate, idx0, newVal);
        }
        else
        {
            engine.RequireVariablesInterface().SetInt(insn.Immediate, newVal, [idx0]);
        }

        if (!discardDst)
        {
            intRegs[insn.A] = isPrefix ? newVal : oldVal;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExecuteFormatStr1(
        EmueraEngine engine,
        CallFrame frame,
        Instruction insn,
        long[] intRegs,
        string[] strRegs,
        ReadOnlySpan<string> strConsts)
    {
        BytecodeAbi.UnpackFormatStr1Aux(
            insn.Aux,
            out FormatStr1ValueKind valKind,
            out bool directPrint,
            out FormatStr1PrintKind printKind);

        PrintModifierFlags flags = (PrintModifierFlags)insn.D;
        if (directPrint)
        {
            bool isPrintKind = printKind is FormatStr1PrintKind.Print
                or FormatStr1PrintKind.PrintLine
                or FormatStr1PrintKind.PrintWait
                or FormatStr1PrintKind.PrintSingle
                or FormatStr1PrintKind.PrintColumn;
            if (isPrintKind && (flags & PrintModifierFlags.DebugOnly) != 0)
            {
                frame.PassiveDebugGuardEndPc = -1;
                if (!(engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint)
                    || printKind is not (FormatStr1PrintKind.Print or FormatStr1PrintKind.PrintLine))
                {
                    return false;
                }
            }
            else if (engine.IsSkipDisplay)
            {
                return false;
            }
        }

        string combined = strConsts[insn.Immediate];
        int prefixLen = insn.C;
        if ((uint)prefixLen > (uint)combined.Length)
        {
            throw new ArgumentOutOfRangeException(null, EngineText.Of("diag.runtime.print_prefix_length", prefixLen, combined.Length));
        }

        ReadOnlySpan<char> prefix = combined.AsSpan(0, prefixLen);
        ReadOnlySpan<char> suffix = combined.AsSpan(prefixLen);
        string formatted;
        switch (valKind)
        {
            case FormatStr1ValueKind.Str:
            {
                string valStr = strRegs[insn.B] ?? string.Empty;
                formatted = combined.Length == 0
                    ? valStr
                    : string.Concat(prefix, valStr.AsSpan(), suffix);
                break;
            }

            case FormatStr1ValueKind.Int:
            {
                Span<char> numBuf = stackalloc char[24];
                if (intRegs[insn.B].TryFormat(numBuf, out int written, provider: CultureInfo.InvariantCulture))
                {
                    formatted = string.Concat(prefix, numBuf[..written], suffix);
                }
                else
                {
                    formatted = string.Concat(prefix, intRegs[insn.B].ToString(CultureInfo.InvariantCulture).AsSpan(), suffix);
                }

                break;
            }

            case FormatStr1ValueKind.Real:
            {
                double dval = BitConverter.Int64BitsToDouble(intRegs[insn.B]);
                Span<char> realBuf = stackalloc char[32];
                if (dval.TryFormat(realBuf, out int written, provider: CultureInfo.InvariantCulture))
                {
                    formatted = string.Concat(prefix, realBuf[..written], suffix);
                }
                else
                {
                    formatted = string.Concat(prefix, dval.ToString(CultureInfo.InvariantCulture).AsSpan(), suffix);
                }

                break;
            }

            default:
                throw new InvalidOperationException(EngineText.Of("diag.runtime.invalid_value_kind", (ushort)valKind));
        }

        if (!directPrint)
        {
            strRegs[insn.A] = formatted;
            return false;
        }

        return VmBuiltinExecutor.ExecuteFormatStr1DirectPrint(engine, frame, printKind, flags, formatted);
    }

    private static void ExecuteBindRefSlot(EmueraEngine engine, CallFrame frame, Instruction insn, long[] intRegs, string[] strRegs)
    {
        FrameLocalStorage refSlot = frame.LocalSlots[insn.A];
        var origin = (VariableSlotOrigin)(insn.Aux & 0xFF);
        bool hasCharaIdx = (insn.Aux & 0x100) != 0;

        if (origin == VariableSlotOrigin.DynamicByName)
        {
            string targetName = strRegs[insn.B].Trim();
            if (frame.TryGetLocal(targetName, engine.Module.CompilerOptions.IgnoreCase, out FrameLocalStorage? localTarget) && localTarget is not null)
            {
                refSlot.CopyBindingFrom(localTarget);
                SetResultFast(engine, 1L);
                return;
            }

            VariableStore store = engine.RequireVariableStore();
            string resolved = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(store, frame, targetName, null);
            if (!store.TryResolveSlot(resolved, out int resolvedSlotId))
            {
                store.Result = 0L;
                return;
            }

            BindRefToGlobalOrCharaSlot(engine, refSlot, resolvedSlotId, hasCharaIdx ? checked((int)intRegs[insn.C]) : -1);
            store.Result = 1L;
            return;
        }

        if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
        {
            FrameLocalStorage srcLocal = frame.LocalSlots[insn.Immediate];
            refSlot.CopyBindingFrom(srcLocal);
            SetResultFast(engine, 1L);
            return;
        }

        int fixedChara = hasCharaIdx ? checked((int)intRegs[insn.B]) : -1;
        BindRefToGlobalOrCharaSlot(engine, refSlot, insn.Immediate, fixedChara);
        SetResultFast(engine, 1L);
    }

    internal static void BindRefToGlobalOrCharaSlot(
        EmueraEngine engine,
        FrameLocalStorage refSlot,
        int targetSlotId,
        int charaIndex,
        int expectedRank = 0)
    {
        VariableStore store = engine.RequireVariableStore();
        VariableSlotStorage slot = store.GetSlotOrThrow(targetSlotId);
        if (slot.IsConst || slot.CalcKind != BuiltinCalcKind.None)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.ref_to_constant", refSlot.Name, slot.Name));
        }

        if (slot.ValueKind != refSlot.ValueKind)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.ref_value_kind", refSlot.Name, refSlot.ValueKind, slot.Name, slot.ValueKind));
        }

        if (slot.IsCharaData)
        {
            int cIdx = charaIndex >= 0 ? charaIndex : checked((int)store.Target);
            CharacterStore chars = store.Characters;
            if (!chars.TryGetSchema(targetSlotId, out CharacterSlotSchema? schema) || schema is null)
            {
                throw new KeyNotFoundException(EngineText.Of("diag.runtime.no_character_schema", targetSlotId));
            }

            if (expectedRank > 0 && schema.SubRank != expectedRank)
            {
                throw new InvalidOperationException(EngineText.Of("diag.runtime.ref_dimension", refSlot.Name, refSlot.ValueKind, expectedRank, slot.Name, slot.ValueKind, schema.SubRank));
            }

            if (slot.ValueKind != VariableValueKind.Str)
            {
                refSlot.BindIntArray(chars.GetRawIntArray(cIdx, targetSlotId), 0, Math.Max(1, schema.SubRank), schema.Dim0, schema.Dim1, schema.Dim2);
            }
            else
            {
                refSlot.BindStrArray(chars.GetRawStrArray(cIdx, targetSlotId), 0, Math.Max(1, schema.SubRank), schema.Dim0, schema.Dim1, schema.Dim2);
            }

            return;
        }

        if (expectedRank > 0 && slot.Rank != expectedRank)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.ref_dimension", refSlot.Name, refSlot.ValueKind, expectedRank, slot.Name, slot.ValueKind, slot.Rank));
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            refSlot.BindIntArray(slot.IntData!, 0, Math.Max(1, slot.Rank), slot.Dim0, slot.Dim1, slot.Dim2);
        }
        else
        {
            refSlot.BindStrArray(slot.StrData!, 0, Math.Max(1, slot.Rank), slot.Dim0, slot.Dim1, slot.Dim2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeRefIndex(FrameLocalStorage refSlot, Instruction insn, long[] intRegs)
    {
        int dimCount = insn.Aux > 0 ? insn.Aux : refSlot.Rank;
        return dimCount switch
        {
            0 => refSlot.ComputeFlatIndex0D(),
            1 => refSlot.ComputeFlatIndex1D(intRegs[insn.B]),
            2 => refSlot.ComputeFlatIndex2D(intRegs[insn.B], intRegs[insn.C]),
            _ => refSlot.ComputeFlatIndex3D(intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetCountFast(EmueraEngine engine, VariableStore? fastVars)
    {
        if (fastVars is not null)
        {
            return fastVars.GetSlotOrThrow(fastVars.CountSlotId).IntData![0];
        }

        IVariableStore v = engine.RequireVariablesInterface();
        return v.TryResolveSlot("COUNT", out int slot) ? v.GetInt(slot, [0]) : 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetResultFast(EmueraEngine engine, long value)
    {
        if (engine.FastVariables is { } fastVars)
        {
            fastVars.Result = value;
            return;
        }

        IVariableStore v = engine.RequireVariablesInterface();
        if (v.TryResolveSlot("RESULT", out int slot))
        {
            v.SetInt(slot, value, [0]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCountFast(EmueraEngine engine, VariableStore? fastVars, long value)
    {
        if (fastVars is not null)
        {
            fastVars.GetSlotOrThrow(fastVars.CountSlotId).IntData![0] = value;
            return;
        }

        IVariableStore v = engine.RequireVariablesInterface();
        if (v.TryResolveSlot("COUNT", out int slot))
        {
            v.SetInt(slot, value, [0]);
        }
    }
}
