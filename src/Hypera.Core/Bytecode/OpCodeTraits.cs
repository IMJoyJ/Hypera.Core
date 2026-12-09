using Hypera.Compiler;

namespace Hypera.Bytecode;

/// <summary>
/// Shared static opcode classification helpers for compiler optimization passes,
/// serializers, and <see cref="BytecodeVerifier"/>.
/// </summary>
public static class OpCodeTraits
{
    /// <summary>
    /// Returns <see langword="true"/> if <see cref="Instruction.Immediate"/> encodes a flat bytecode PC
    /// within the enclosing function for <paramref name="op"/>.
    /// Note: <see cref="OpCode.JumpTable"/> and <see cref="OpCode.JumpTableStr"/> store a table index into
    /// <see cref="BytecodeModule"/>'s typed jump-table arrays (<see cref="BytecodeModule.DenseIntJumpTables"/>,
    /// <see cref="BytecodeModule.SparseIntJumpTables"/>, <see cref="BytecodeModule.StringJumpTables"/>)
    /// rather than a flat PC, and therefore return <see langword="false"/>.
    /// </summary>
    public static bool HasPcImmediate(OpCode op) =>
        op is OpCode.Jump
            or OpCode.JumpIfTrue
            or OpCode.JumpIfFalse
            or OpCode.JumpIfCmpInt
            or OpCode.JumpIfCmpImm
            or OpCode.ForInit
            or OpCode.ForStep
            or OpCode.RepeatInit
            or OpCode.RepeatStep
            or OpCode.CatchEnter
            or OpCode.BeginDebugGuard;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="op"/> dispatches through one of
    /// <see cref="BytecodeModule"/>'s position-independent typed jump tables.
    /// </summary>
    public static bool IsJumpTable(OpCode op) =>
        op is OpCode.JumpTable or OpCode.JumpTableStr;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="op"/> unconditionally terminates sequential
    /// fall-through regardless of operand values.
    /// Operand-dependent terminators such as <see cref="OpCode.BeginSystemPhase"/> (where
    /// <see cref="SystemPhaseKind.SaveGame"/> and <see cref="SystemPhaseKind.LoadGame"/> suspend and resume
    /// at the following instruction), non-try <see cref="OpCode.JumpFuncDynamic"/>, and terminating
    /// <see cref="OpCode.BuiltinInstruction"/> ops (<c>THROW</c>, <c>QUIT</c>, etc.) are handled by
    /// <see cref="IsUnconditionalTerminator(in Instruction)"/>.
    /// </summary>
    public static bool IsUnconditionalTerminator(OpCode op) =>
        op is OpCode.Halt
            or OpCode.Jump
            or OpCode.JumpFunc
            or OpCode.ReturnVoid
            or OpCode.ReturnInt
            or OpCode.ReturnStr;

    /// <summary>
    /// Returns <see langword="true"/> if executing <paramref name="insn"/> can never fall through to
    /// <c>pc + 1</c> in the current activation frame.
    /// </summary>
    public static bool IsUnconditionalTerminator(in Instruction insn)
    {
        if (IsUnconditionalTerminator(insn.Op))
        {
            return true;
        }

        if (insn.Op == OpCode.BeginSystemPhase)
        {
            var phase = (SystemPhaseKind)(insn.Immediate != 0 ? insn.Immediate : (insn.Aux & 0xFF));
            return phase is not (SystemPhaseKind.SaveGame or SystemPhaseKind.LoadGame);
        }

        if (insn.Op == OpCode.JumpFuncDynamic)
        {
            // Bit 16 in Immediate marks TRYJUMPFORM / TRYCJUMPFORM, which can fall through on missing target.
            return (insn.Immediate & (1 << 16)) == 0;
        }

        if (insn.Op == OpCode.BuiltinInstruction)
        {
            return (BuiltinInstructionKind)insn.Immediate is BuiltinInstructionKind.THROW
                or BuiltinInstructionKind.QUIT
                or BuiltinInstructionKind.FORCE_QUIT
                or BuiltinInstructionKind.QUIT_AND_RESTART
                or BuiltinInstructionKind.FORCE_QUIT_AND_RESTART
                or BuiltinInstructionKind.RESTART
                or BuiltinInstructionKind.BEGIN
                or BuiltinInstructionKind.FORCE_BEGIN
                or BuiltinInstructionKind.DOTRAIN;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <see cref="Instruction.Immediate"/> is a control-flow PC target
    /// that may safely be chased through pure <see cref="OpCode.Jump"/> chains.
    /// Strictly returns <see langword="false"/> for <see cref="OpCode.BeginDebugGuard"/> because
    /// passive <c>DEBUGPRINT*</c> fault recovery checks <c>ProgramCounter &lt;= PassiveDebugGuardEndPc</c>
    /// as a PC upper bound rather than a pure jump target.
    /// <see cref="OpCode.CatchEnter"/> is safe to chase because <see cref="OpCode.Jump"/> does not alter
    /// <c>ActiveCatchTargetPc</c>.
    /// </summary>
    public static bool CanChaseJumpTarget(OpCode op) =>
        HasPcImmediate(op) && op != OpCode.BeginDebugGuard;
}
