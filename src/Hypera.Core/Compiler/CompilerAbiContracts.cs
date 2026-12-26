using Hypera.Bytecode;

namespace Hypera.Compiler;

/// <summary>
/// 2-bit per-argument tag for register VM call windows.
/// Up to 8 arguments are packed inline in <see cref="Instruction.Aux"/> (or 7 for <see cref="OpCode.Call"/> family);
/// calls with more arguments also write tags into <c>IntRegisters[argBaseInt + argCount + i]</c>.
/// </summary>
public enum CallArgTag : byte
{
    Omitted = 0,
    Int = 1,
    Str = 2,
    ByRef = 3,
}

/// <summary>
/// Flags stored in <see cref="Instruction.Aux"/> for <c>Print*</c> opcodes.
/// </summary>
[Flags]
public enum PrintModifierFlags : ushort
{
    None = 0,
    NewLine = 1 << 0,          // L suffix
    WaitInput = 1 << 1,        // W suffix
    NoNewLineWait = 1 << 2,    // N suffix (PRINTN family)
    SingleLine = 1 << 3,       // PRINTSINGLE family
    LeftAlignColumn = 1 << 4,  // PRINTLC / PRINTBUTTONLC
    DefaultColor = 1 << 5,     // D suffix (ignore SETCOLOR)
    ForceKana = 1 << 6,        // K suffix
    PlainText = 1 << 7,        // PRINTPLAIN / PRINTPLAINFORM (no button parsing)
    DebugOnly = 1 << 8,        // DEBUGPRINT*
    HtmlIsland = 1 << 9,       // HTML_PRINT_ISLAND
    HtmlNoNewLine = 1 << 10,   // HTML_PRINT str, 1
    HtmlIslandDepthReg = 1 << 11, // HTML_PRINT_ISLAND str, depthExpr (stored in insn.B)
    ConstString = 1 << 12,        // Read literal directly from StringConstants[insn.Immediate]
    FromStrForm = 1 << 13,        // Consume formatted text directly from frame.FinishStrForm()
    RightAlignColumn = 1 << 14,   // PRINTBUTTONC
}

/// <summary>
/// Signed 64-bit integer comparison predicate encoded in <see cref="Instruction.Aux"/>
/// for <see cref="OpCode.CmpIntImm"/>, <see cref="OpCode.JumpIfCmpInt"/>, and <see cref="OpCode.JumpIfCmpImm"/>.
/// </summary>
public enum CmpPredicate : ushort
{
    Eq = 0,
    Ne = 1,
    Lt = 2,
    Le = 3,
    Gt = 4,
    Ge = 5,
}

/// <summary>
/// Character index source encoded in bits 2..4 of <see cref="Instruction.Aux"/> for character variable opcodes.
/// </summary>
public enum ImplicitCharaKind : ushort
{
    Reg = 0,
    Target = 1,
    Master = 2,
    Player = 3,
    Assi = 4,
}

/// <summary>
/// Value register kind encoded in <see cref="Instruction.Aux"/> for <see cref="OpCode.FormatStr1"/>.
/// </summary>
public enum FormatStr1ValueKind : ushort
{
    Str = 0,
    Int = 1,
    Real = 2,
}

/// <summary>
/// Direct console print target encoded in <see cref="Instruction.Aux"/> for <see cref="OpCode.FormatStr1"/>.
/// </summary>
public enum FormatStr1PrintKind : ushort
{
    Print = 0,
    PrintLine = 1,
    PrintWait = 2,
    PrintSingle = 3,
    PrintColumn = 4,
    ReuseLastLine = 5,
    HtmlPrint = 6,
}

/// <summary>
/// Flags stored in <see cref="Instruction.Aux"/> for <see cref="OpCode.StrFormAppendFormatted"/>.
/// </summary>
[Flags]
public enum StrFormFormatFlags : ushort
{
    IntRightAlign = 0,
    IsString = 1 << 0,
    LeftAlign = 1 << 1,
    IsReal = 1 << 2,
}

/// <summary>
/// Scope flags encoded in <see cref="Instruction.Aux"/> for variable load/store and <see cref="OpCode.BindRefSlot"/>.
/// </summary>
public enum VariableSlotOrigin : ushort
{
    ModuleStatic = 0,
    FrameLocal = 1,
    RefPassthrough = 2,
    DynamicByName = 3,
}

/// <summary>
/// Era system lifecycle phase target for <see cref="OpCode.BeginSystemPhase"/>.
/// </summary>
public enum SystemPhaseKind : ushort
{
    Unknown = 0,
    Title = 1,
    First = 2,
    Shop = 3,
    Train = 4,
    AfterTrain = 5,
    AblUp = 6,
    TurnEnd = 7,
    SaveGame = 8,
    LoadGame = 9,
    Quit = 10,
    QuitAndRestart = 11,
    ForceQuit = 12,
    ForceQuitAndRestart = 13,
}

/// <summary>
/// Sub-operation codes encoded in <see cref="Instruction.Aux"/> for <see cref="OpCode.AudioOp"/>.
/// </summary>
public enum AudioSubOp : ushort
{
    PlaySound = 1,
    StopSound = 2,
    PlayBgm = 3,
    StopBgm = 4,
    SetSoundVolume = 5,
    SetBgmVolume = 6,
}

/// <summary>
/// Sub-operation codes for <c>DT_*</c> built-in DataTable dispatch.
/// </summary>
public enum DataTableSubOp : ushort
{
    Create = 1,
    Exist = 2,
    Release = 3,
    NoCase = 4,
    Clear = 5,
    ColumnAdd = 6,
    ColumnNames = 7,
    ColumnExist = 8,
    ColumnRemove = 9,
    ColumnLength = 10,
    ColumnOptions = 11,
    RowAdd = 12,
    RowSet = 13,
    RowRemove = 14,
    RowLength = 15,
    CellGet = 16,
    CellIsNull = 17,
    CellGets = 18,
    CellSet = 19,
    Select = 20,
    ToXml = 21,
    FromXml = 22,
}

/// <summary>
/// Sub-operation codes for <c>XML_*</c> built-in XML dispatch.
/// </summary>
public enum XmlSubOp : ushort
{
    Document = 1,
    Release = 2,
    Exist = 3,
    ToStr = 4,
    Get = 5,
    GetByName = 6,
    Set = 7,
    SetByName = 8,
    AddNode = 9,
    AddNodeByName = 10,
    RemoveNode = 11,
    RemoveNodeByName = 12,
    Replace = 13,
    ReplaceByName = 14,
    AddAttribute = 15,
    AddAttributeByName = 16,
    RemoveAttribute = 17,
    RemoveAttributeByName = 18,
}

/// <summary>
/// Sub-operation codes for <c>MAP_*</c> built-in Map dispatch.
/// </summary>
public enum MapSubOp : ushort
{
    Create = 1,
    Exist = 2,
    Release = 3,
    Get = 4,
    Clear = 5,
    Size = 6,
    Has = 7,
    Set = 8,
    Remove = 9,
    GetKeys = 10,
    ToXml = 11,
    FromXml = 12,
}

/// <summary>
/// Metadata flags matching upstream <c>FunctionIdentifier</c> rules.
/// </summary>
[Flags]
public enum InstructionTraitFlags : uint
{
    None = 0,
    FlowControl = 0x00001,
    Extended = 0x00002,
    MethodSafe = 0x00004,
    DebugFunc = 0x00008,
    Partial = 0x00010,
    ForceSetArg = 0x00020,
    IsJump = 0x00040,
    IsTry = 0x00080,
    PrintNewLine = 0x00100,
    PrintWaitInput = 0x00200,
    PrintSingle = 0x00400,
    IsPrintDFunc = 0x00800,
    IsPrintKFunc = 0x01000,
    IsPrint = 0x02000,
    IsInput = 0x04000,
    IsTryC = 0x08000,
    IsPrintData = 0x10000,
}

/// <summary>
/// Shared helper routines for packing and unpacking <see cref="Instruction"/> call/ref ABI payloads.
/// </summary>
/// <remarks>
/// <para>
/// User call window: <c>Reg4(Call, dstReg, intBase, strBase, argCount, functionId,
/// PackUserCallAux(tags, expectsStr, isMethodCall))</c>. Argument <c>i</c> is in int register <c>intBase + i</c>
/// (tag <see cref="CallArgTag.Int"/>, or <see cref="CallArgTag.ByRef"/> with a <see cref="PackByRefTarget"/>
/// value) or str register <c>strBase + i</c>. Above <see cref="MaxInlineUserCallArgs"/> arguments, the tag of
/// every argument is also in int register <c>intBase + argCount + i</c>.
/// </para>
/// <para>
/// <see cref="OpCode.CallExtension"/> has exactly this layout, with the index into
/// <see cref="BytecodeModule.ExtensionImports"/> in place of the function id. That index never names a
/// function of the module.
/// </para>
/// </remarks>
public static class BytecodeAbi
{
    public const ushort StrFormImplicitBeginBit = 1 << 14;
    public const ushort CallExpectsStringReturnBit = 0x4000;
    public const ushort CallIsMethodBit = 0x8000;
    public const ushort CallInlineTagMask = 0x3FFF;
    public const int MaxInlineBuiltinArgs = 8;
    public const int MaxInlineUserCallArgs = 7;

    /// <summary>
    /// Bit 16 in <see cref="Instruction.Immediate"/> for <see cref="OpCode.CallDynamic"/> /
    /// <see cref="OpCode.JumpFuncDynamic"/> indicating <c>TRY*</c> missing-target tolerance.
    /// </summary>
    public const int DynamicCallTryBit = 1 << 16;

    /// <summary>
    /// Bit 17 in <see cref="Instruction.Immediate"/> for <see cref="OpCode.CallDynamic"/> /
    /// <see cref="OpCode.JumpFuncDynamic"/> indicating a trailing shadow register window in
    /// <c>IntRegisters</c> holding per-argument packed <see cref="PackByRefTarget"/> descriptors
    /// (or <see cref="NoDynamicByRefTarget"/> for non-addressable / omitted arguments).
    /// </summary>
    public const int DynamicCallHasRefWindowBit = 1 << 17;

    /// <summary>
    /// Sentinel value stored in a dynamic-call <c>ByRef</c> shadow register when the corresponding
    /// argument cannot be bound by reference. Because <see cref="PackByRefTarget"/> encodes
    /// <see cref="VariableSlotOrigin"/> (0..3) in bits 32..39, <c>-1L</c> (<c>origin == 0xFF</c>)
    /// can never collide with any valid packed target (including slot 0).
    /// </summary>
    public const long NoDynamicByRefTarget = -1L;

    public static bool HasDynamicCallRefWindow(in Instruction insn) =>
        insn.Op is OpCode.CallDynamic or OpCode.JumpFuncDynamic
        && (insn.Immediate & DynamicCallHasRefWindowBit) != 0;

    internal static bool HasRefWindow(in Instruction insn) =>
        HasDynamicCallRefWindow(in insn) || (insn.Op == OpCode.CallBase && (insn.Immediate & DynamicCallHasRefWindowBit) != 0);

    public static int GetDynamicCallRefWindowBase(ushort intBase, int argCount) =>
        intBase + (argCount > MaxInlineUserCallArgs ? argCount * 2 : argCount);

    public static ushort PackCharaAux(ushort rankBits, ImplicitCharaKind chara) =>
        (ushort)((rankBits & 0x3) | (((ushort)chara & 0x7) << 2));

    public static ushort UnpackCharaRank(ushort aux) => (ushort)(aux & 0x3);

    public static ImplicitCharaKind UnpackImplicitChara(ushort aux) =>
        (ImplicitCharaKind)((aux >> 2) & 0x7);

    public static ushort PackFormatStr1Aux(FormatStr1ValueKind valKind, bool directPrint, FormatStr1PrintKind printKind) =>
        (ushort)(((ushort)valKind & 0x3) | (directPrint ? 0x4 : 0) | (((ushort)printKind & 0xF) << 3));

    public static void UnpackFormatStr1Aux(
        ushort aux,
        out FormatStr1ValueKind valKind,
        out bool directPrint,
        out FormatStr1PrintKind printKind)
    {
        valKind = (FormatStr1ValueKind)(aux & 0x3);
        directPrint = (aux & 0x4) != 0;
        printKind = (FormatStr1PrintKind)((aux >> 3) & 0xF);
    }

    public static ushort PackAddStoreAux(VariableSlotOrigin origin, bool isPrefix, bool discardDst) =>
        (ushort)(((ushort)origin & 0x3) | (isPrefix ? 0x4 : 0) | (discardDst ? 0x8 : 0));

    public static void UnpackAddStoreAux(
        ushort aux,
        out VariableSlotOrigin origin,
        out bool isPrefix,
        out bool discardDst)
    {
        origin = (VariableSlotOrigin)(aux & 0x3);
        isPrefix = (aux & 0x4) != 0;
        discardDst = (aux & 0x8) != 0;
    }

    public static void PackInt32ToRegs(int value, out ushort lo, out ushort hi)
    {
        uint bits = unchecked((uint)value);
        lo = (ushort)(bits & 0xFFFFu);
        hi = (ushort)(bits >> 16);
    }

    public static int UnpackInt32FromRegs(ushort lo, ushort hi) =>
        unchecked((int)((uint)lo | ((uint)hi << 16)));

    public static ushort PackBuiltinArgTags(ReadOnlySpan<CallArgTag> tags)
    {
        ushort packed = 0;
        int limit = Math.Min(tags.Length, MaxInlineBuiltinArgs);
        for (int i = 0; i < limit; i++)
        {
            packed |= (ushort)(((int)tags[i] & 0b11) << (i * 2));
        }

        return packed;
    }

    public static CallArgTag UnpackBuiltinArgTag(ushort aux, int argIndex) =>
        (uint)argIndex < MaxInlineBuiltinArgs
            ? (CallArgTag)((aux >> (argIndex * 2)) & 0b11)
            : CallArgTag.Omitted;

    public static ushort PackUserCallAux(ReadOnlySpan<CallArgTag> tags, bool expectsStringReturn, bool isMethodCall)
    {
        ushort packed = 0;
        int limit = Math.Min(tags.Length, MaxInlineUserCallArgs);
        for (int i = 0; i < limit; i++)
        {
            packed |= (ushort)(((int)tags[i] & 0b11) << (i * 2));
        }

        if (expectsStringReturn)
        {
            packed |= CallExpectsStringReturnBit;
        }

        if (isMethodCall)
        {
            packed |= CallIsMethodBit;
        }

        return packed;
    }

    public static CallArgTag UnpackUserCallArgTag(ushort aux, int argIndex) =>
        (uint)argIndex < MaxInlineUserCallArgs
            ? (CallArgTag)(((aux & CallInlineTagMask) >> (argIndex * 2)) & 0b11)
            : CallArgTag.Omitted;

    public static long PackByRefTarget(int slotId, VariableSlotOrigin origin, int fixedIndex0 = -1) =>
        ((long)(uint)slotId) | ((long)(ushort)origin << 32) | ((long)(fixedIndex0 + 1) << 40);

    public static (int SlotId, VariableSlotOrigin Origin, int FixedIndex0) UnpackByRefTarget(long encoded)
    {
        int slotId = (int)(uint)(encoded & 0xFFFF_FFFFL);
        var origin = (VariableSlotOrigin)((encoded >> 32) & 0xFF);
        int fixedIdxPlusOne = (int)((encoded >> 40) & 0xFF_FFFF);
        return (slotId, origin, fixedIdxPlusOne - 1);
    }
}
