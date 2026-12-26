using System.Collections.Frozen;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Plugins;

internal enum WrapKind : byte
{
    Function,
    Event,
    Call,
    Action,
}

internal enum WrapSlot : byte
{
    Int0,
    Int1,
    Int2,
    Int3,
    ExtraInt,
    Text,
    ExtraText,
}

internal sealed record WrapTarget(string Name, WrapKind Kind, ImmutableArray<ExtensionValueKind> Parameters)
{
    public VariableValueKind? Returns { get; init; }

    public ImmutableArray<MethodOverloadSpec> Overloads { get; init; } = [];

    public bool HasWindow { get; init; }

    public int RequiredArguments { get; init; } = Parameters.Length;

    public int MaxArguments => Overloads.IsEmpty ? Parameters.Length : Overloads.Max(static o => o.ParameterKinds.Length);

    public bool TakesCount(int count) => Overloads.IsEmpty
        ? count >= RequiredArguments && count <= Parameters.Length
        : Overloads.Any(o => count >= o.MinArgs && count <= o.ParameterKinds.Length);
}

internal static class WrapTargets
{
    private const ExtensionValueKind Int = ExtensionValueKind.Int;
    private const ExtensionValueKind Str = ExtensionValueKind.Str;

    public const string CallForm = "CALLFORM";

    private static readonly FrozenDictionary<BuiltinInstructionKind, string> Instructions =
        new[]
        {
            BuiltinInstructionKind.PRINT_IMG,
            BuiltinInstructionKind.PRINT_RECT,
            BuiltinInstructionKind.PRINT_SPACE,
            BuiltinInstructionKind.SETBGIMAGE,
            BuiltinInstructionKind.REMOVEBGIMAGE,
            BuiltinInstructionKind.CLEARBGIMAGE,
            BuiltinInstructionKind.HPR_OVERLAY,
            BuiltinInstructionKind.HPR_TEXT_OUTLINE,
            BuiltinInstructionKind.HPR_TEXT_BGCOLOR,
            BuiltinInstructionKind.HPR_LAYER_TRANSFORM,
            BuiltinInstructionKind.HPR_AUDIO_FADE,
            BuiltinInstructionKind.HPR_AUDIO_PLAY,
        }.ToFrozenDictionary(static k => k, static k => k.ToString());

    private static readonly FrozenDictionary<BuiltinMethodKind, string> Methods =
        new[]
        {
            BuiltinMethodKind.SPRITEMOVE, BuiltinMethodKind.SPRITESETPOS, BuiltinMethodKind.SPRITECREATE,
            BuiltinMethodKind.SPRITEDISPOSE, BuiltinMethodKind.SPRITEDISPOSEALL, BuiltinMethodKind.SPRITEANIMECREATE,
            BuiltinMethodKind.SPRITEANIMEADDFRAME, BuiltinMethodKind.SETANIMETIMER,
            BuiltinMethodKind.GCREATE, BuiltinMethodKind.GCREATEFROMFILE, BuiltinMethodKind.GDISPOSE,
            BuiltinMethodKind.GCLEAR, BuiltinMethodKind.GFILLRECTANGLE, BuiltinMethodKind.GDRAWSPRITE,
            BuiltinMethodKind.GSETCOLOR, BuiltinMethodKind.GDRAWG, BuiltinMethodKind.GDRAWGWITHMASK,
            BuiltinMethodKind.GSETBRUSH, BuiltinMethodKind.GSETFONT, BuiltinMethodKind.GSETPEN,
            BuiltinMethodKind.GSAVE, BuiltinMethodKind.GLOAD, BuiltinMethodKind.GROTATE,
            BuiltinMethodKind.GDRAWGWITHROTATE, BuiltinMethodKind.GDRAWTEXT, BuiltinMethodKind.GDRAWLINE,
            BuiltinMethodKind.GDASHSTYLE,
            BuiltinMethodKind.CBGSETG, BuiltinMethodKind.CBGSETSPRITE, BuiltinMethodKind.CBGCLEAR,
            BuiltinMethodKind.CBGCLEARBUTTON, BuiltinMethodKind.CBGREMOVERANGE, BuiltinMethodKind.CBGREMOVEBMAP,
            BuiltinMethodKind.CBGSETBMAPG, BuiltinMethodKind.CBGSETBUTTONSPRITE,
        }.ToFrozenDictionary(static k => k, static k => k.ToString());

    private static readonly FrozenDictionary<string, WrapTarget> Builtin = All().ToFrozenDictionary(static t => t.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> Spellings = new Dictionary<string, string>
    {
        ["SETCOLORBYNAME"] = "SETCOLOR",
        ["SETBGCOLORBYNAME"] = "SETBGCOLOR",
        ["FONTBOLD"] = "FONTSTYLE",
        ["FONTITALIC"] = "FONTSTYLE",
        ["FONTREGULAR"] = "FONTSTYLE",
        ["BARL"] = "BAR",
        ["DRAWLINEFORM"] = "CUSTOMDRAWLINE",
        ["PRINTBUTTONC"] = "PRINTBUTTON",
        ["PRINTBUTTONLC"] = "PRINTBUTTON",
        ["TRYCALL"] = "TRYCALLFORM",
        ["TRYCCALL"] = "TRYCCALLFORM",
        ["TRYCALLLIST"] = "TRYCCALLFORM",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> Names => Builtin.Keys;

    public static WrapTarget? Find(string name) => Builtin.GetValueOrDefault(name);

    public static string? RunsAs(string name)
    {
        if (Spellings.TryGetValue(name, out string? canonical))
        {
            return canonical;
        }

        if (!BuiltinInstructionCatalog.CaseInsensitive.TryGetValue(name, out BuiltinInstructionSpec? spec)
            || (spec.Traits & InstructionTraitFlags.IsPrint) == 0
            || spec.IsDebugOnly)
        {
            return null;
        }

        string plain = spec.Name.Replace("FORM", string.Empty, StringComparison.Ordinal);
        return (spec.PrintFlags & PrintModifierFlags.SingleLine) != 0 ? "PRINTSINGLE"
            : plain.StartsWith("PRINTLC", StringComparison.Ordinal) ? "PRINTLC"
            : plain.StartsWith("PRINTC", StringComparison.Ordinal) ? "PRINTC"
            : (spec.PrintFlags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0 ? "PRINTW"
            : (spec.PrintFlags & PrintModifierFlags.NewLine) != 0 ? "PRINTL"
            : "PRINT";
    }

    public static string? TargetOf(in Instruction insn, bool catches)
    {
        switch (insn.Op)
        {
            case OpCode.SetColor:
                return insn.Aux == 0xFFFF ? "RESETCOLOR" : "SETCOLOR";
            case OpCode.SetBgColor:
                return insn.Aux == 0xFFFF ? "RESETBGCOLOR" : "SETBGCOLOR";
            case OpCode.SetStyle:
                return "FONTSTYLE";
            case OpCode.SetAlignment:
                return "ALIGNMENT";
            case OpCode.SetFont:
                return "SETFONT";
            case OpCode.Print:
            case OpCode.PrintLine:
            case OpCode.PrintWait:
            case OpCode.PrintSingle:
            case OpCode.PrintColumn:
            case OpCode.ReuseLastLine:
            case OpCode.HtmlPrint:
                return PrintTarget(insn.Op, (PrintModifierFlags)insn.Aux);
            case OpCode.FormatStr1:
                BytecodeAbi.UnpackFormatStr1Aux(insn.Aux, out _, out bool direct, out FormatStr1PrintKind kind);
                return direct ? PrintTarget(PrintOp(kind), (PrintModifierFlags)insn.D) : null;
            case OpCode.PrintButton:
                return "PRINTBUTTON";
            case OpCode.PrintBar:
                return "BAR";
            case OpCode.DrawLine:
                return insn.Aux == 0 ? "DRAWLINE" : "CUSTOMDRAWLINE";
            case OpCode.ClearLine:
                return "CLEARLINE";
            case OpCode.PrintImg:
                return "PRINT_IMG";
            case OpCode.PrintShape:
                return insn.Aux == 0 ? "PRINT_RECT" : "PRINT_SPACE";
            case OpCode.AudioOp:
                return AudioTarget((AudioSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux));
            case OpCode.BuiltinInstruction:
                return Instructions.GetValueOrDefault((BuiltinInstructionKind)insn.Immediate);
            case OpCode.BuiltinCallInt:
            case OpCode.BuiltinCallStr:
                return Methods.GetValueOrDefault((BuiltinMethodKind)insn.Immediate);
            case OpCode.CallDynamic:
                return (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0 ? null
                    : (insn.Immediate & BytecodeAbi.DynamicCallTryBit) == 0 ? CallForm
                    : catches ? "TRYCCALLFORM" : "TRYCALLFORM";
            case OpCode.TryCall:
                return catches ? "TRYCCALLFORM" : "TRYCALLFORM";
            default:
                return null;
        }
    }

    public static bool HasWindow(OpCode op) =>
        op is OpCode.AudioOp or OpCode.BuiltinInstruction or OpCode.BuiltinCallInt or OpCode.BuiltinCallStr;

    public static bool IsTextPrint(OpCode op) => op is OpCode.Print or OpCode.PrintLine or OpCode.PrintWait
        or OpCode.PrintSingle or OpCode.PrintColumn or OpCode.ReuseLastLine or OpCode.HtmlPrint;

    public static bool IsSkippedWithDisplay(in Instruction insn) =>
        insn.Op is OpCode.FormatStr1 or OpCode.PrintButton or OpCode.PrintBar
            or OpCode.DrawLine or OpCode.ClearLine or OpCode.PrintImg or OpCode.PrintShape
        || IsTextPrint(insn.Op)
        || (insn.Op == OpCode.BuiltinInstruction
            && (BuiltinInstructionKind)insn.Immediate is BuiltinInstructionKind.PRINT_IMG
                or BuiltinInstructionKind.PRINT_RECT
                or BuiltinInstructionKind.PRINT_SPACE);

    public static ReadOnlySpan<WrapSlot> SlotsOf(in Instruction insn)
    {
        switch (insn.Op)
        {
            case OpCode.SetColor:
            case OpCode.SetBgColor:
            case OpCode.SetStyle:
                return insn.Aux == 0xFFFF ? [] : [WrapSlot.Int0];
            case OpCode.ClearLine:
                return [WrapSlot.Int0];
            case OpCode.SetFont:
                return insn.Aux == 0xFFFF ? [] : [WrapSlot.Text];
            case OpCode.DrawLine:
                return insn.Aux == 0 ? [] : [WrapSlot.Text];
            case OpCode.HtmlPrint:
                return ((PrintModifierFlags)insn.Aux & PrintModifierFlags.HtmlIslandDepthReg) != 0
                    ? [WrapSlot.Text, WrapSlot.ExtraInt]
                    : [WrapSlot.Text];
            case OpCode.PrintButton:
                return (insn.Aux & 0x8000) != 0
                    ? [WrapSlot.Text, WrapSlot.ExtraText]
                    : [WrapSlot.Text, WrapSlot.ExtraInt];
            case OpCode.PrintBar:
                return [WrapSlot.Int0, WrapSlot.Int1, WrapSlot.Int2];
            case OpCode.PrintImg:
                return [WrapSlot.Text, WrapSlot.Int1, WrapSlot.Int2, WrapSlot.Int3];
            case OpCode.PrintShape:
                return insn.Aux == 0
                    ? [WrapSlot.Int0, WrapSlot.Int1, WrapSlot.Int2, WrapSlot.Int3]
                    : [WrapSlot.Int1, WrapSlot.Int1, WrapSlot.Int0, WrapSlot.Int1];
            default:
                return [WrapSlot.Text];
        }
    }

    public static OpCode PrintOp(FormatStr1PrintKind kind) => kind switch
    {
        FormatStr1PrintKind.Print => OpCode.Print,
        FormatStr1PrintKind.PrintLine => OpCode.PrintLine,
        FormatStr1PrintKind.PrintWait => OpCode.PrintWait,
        FormatStr1PrintKind.PrintSingle => OpCode.PrintSingle,
        FormatStr1PrintKind.PrintColumn => OpCode.PrintColumn,
        FormatStr1PrintKind.ReuseLastLine => OpCode.ReuseLastLine,
        _ => OpCode.HtmlPrint,
    };

    private static string? PrintTarget(OpCode op, PrintModifierFlags flags) => op switch
    {
        OpCode.HtmlPrint => (flags & PrintModifierFlags.HtmlIsland) != 0 ? "HTML_PRINT_ISLAND" : "HTML_PRINT",
        OpCode.ReuseLastLine => "REUSELASTLINE",
        _ when (flags & PrintModifierFlags.DebugOnly) != 0 => null,
        OpCode.Print => "PRINT",
        OpCode.PrintLine => "PRINTL",
        OpCode.PrintWait => "PRINTW",
        OpCode.PrintSingle => "PRINTSINGLE",
        _ => (flags & PrintModifierFlags.LeftAlignColumn) != 0 ? "PRINTLC" : "PRINTC",
    };

    private static string? AudioTarget(AudioSubOp op) => op switch
    {
        AudioSubOp.PlaySound => "PLAYSOUND",
        AudioSubOp.StopSound => "STOPSOUND",
        AudioSubOp.PlayBgm => "PLAYBGM",
        AudioSubOp.StopBgm => "STOPBGM",
        AudioSubOp.SetSoundVolume => "SETSOUNDVOLUME",
        AudioSubOp.SetBgmVolume => "SETBGMVOLUME",
        _ => null,
    };

    private static IEnumerable<WrapTarget> All()
    {
        static WrapTarget Action(string name, params ImmutableArray<ExtensionValueKind> parameters) => new(name, WrapKind.Action, parameters);
        static WrapTarget Window(string name, int required, params ImmutableArray<ExtensionValueKind> parameters) =>
            new(name, WrapKind.Action, parameters) { HasWindow = true, RequiredArguments = required };

        foreach (string name in new[] { "TRYCALLFORM", "TRYCCALLFORM", CallForm })
        {
            yield return new(name, WrapKind.Call, [Str]);
        }

        foreach (string name in new[]
        {
            "PRINT", "PRINTL", "PRINTW", "PRINTSINGLE", "PRINTC", "PRINTLC", "PRINTBUTTON", "CUSTOMDRAWLINE",
            "REUSELASTLINE", "HTML_PRINT", "HTML_PRINT_ISLAND", "ALIGNMENT", "SETFONT",
        })
        {
            yield return Action(name, Str);
        }

        foreach (string name in new[] { "SETCOLOR", "SETBGCOLOR", "FONTSTYLE", "CLEARLINE" })
        {
            yield return Action(name, Int);
        }

        foreach (string name in new[] { "RESETCOLOR", "RESETBGCOLOR", "DRAWLINE" })
        {
            yield return Action(name);
        }

        yield return Action("BAR", Int, Int, Int);
        yield return Window("PRINT_IMG", 1, Str, Str, Str, Int, Int, Int, Int);
        yield return Window("PRINT_RECT", 1, Int, Int, Int, Int, Int);
        yield return Window("PRINT_SPACE", 1, Int, Int);
        yield return Window("PLAYSOUND", 1, Str, Int, Int);
        yield return Window("STOPSOUND", 0, Int);
        yield return Window("PLAYBGM", 1, Str);
        yield return Window("STOPBGM", 0);
        yield return Window("SETSOUNDVOLUME", 1, Int);
        yield return Window("SETBGMVOLUME", 1, Int);
        yield return Window("SETBGIMAGE", 1, Str, Str, Str);
        yield return Window("REMOVEBGIMAGE", 0, Str);
        yield return Window("CLEARBGIMAGE", 0);
        yield return Window("HPR_OVERLAY", 0, Int, Int, Int);
        yield return Window("HPR_TEXT_OUTLINE", 0, Int, Int);
        yield return Window("HPR_TEXT_BGCOLOR", 0, Int, Int);
        yield return Window("HPR_LAYER_TRANSFORM", 0, Int, Int, Int, Int, Int, Int);
        yield return Window("HPR_AUDIO_FADE", 0, Int, Int, Int);
        yield return Window("HPR_AUDIO_PLAY", 2, Int, Str);

        foreach (BuiltinMethodSpec method in BuiltinMethodCatalog.All.Where(static m => Methods.ContainsKey(m.Kind)))
        {
            yield return new(method.Name, WrapKind.Action, [])
            {
                Returns = method.ReturnKind,
                Overloads = method.Overloads,
                HasWindow = true,
                RequiredArguments = method.Overloads.Min(static o => o.MinArgs),
            };
        }
    }
}
