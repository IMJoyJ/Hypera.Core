using Hypera.Rendering;

namespace Hypera.Runtime;

public enum EngineStepStatus : byte
{
    Running = 0,
    Yielded = 1,
    WaitingInput = 2,
    Completed = 3,
    Faulted = 4,
    WaitingAsync = 5,
}

public enum InputRequestKind : byte
{
    IntValue = 0,
    StringValue = 1,
    AnyKey = 2,
    OneInt = 3,
    OneString = 4,
    MouseClick = 5,
    TimedWait = 6,
}

public sealed record ButtonDescriptor(
    long GenerationId,
    string Text,
    bool IsIntegerButton,
    long IntValue,
    string? StringValue,
    LogicalRect Bounds,
    uint? FocusColorRgba = null);

public sealed record InputRequest(
    long GenerationId,
    InputRequestKind Kind,
    long? TimeoutMilliseconds = null,
    string? TimeoutMessage = null,
    bool AllowMouseHitTest = true,
    IReadOnlyList<ButtonDescriptor>? ActiveButtons = null,
    bool CanSkipWithMessageSkip = false,
    bool DisplayTime = false,
    bool NoFocus = false,
    bool MouseExtended = false,
    bool SkipWithDefault = false,
    bool IsButtonOnly = false);

/// <summary>
/// Captures CBG button-map and HTML srcm color-pick hit-test slots written to RESULT:3, RESULT:4, and RESULT:6,
/// plus EmuEra WinForms MouseButtons bitflags (Left=0x100000, Right=0x200000, Middle=0x400000, X1=0x800000, X2=0x1000000)
/// and Shift/Ctrl/Alt modifier bits (bits 16/17/18) for INPUTMOUSEKEY and EM+EE extended mouse input.
/// </summary>
public readonly record struct InputHitTestSlots(
    bool HasHitColor,
    long Result3PrimaryColor,
    long Result4SecondaryColor,
    long Result6HoverOrAuxColor,
    int LogicalX,
    int LogicalY,
    int MouseButton = 0,
    int ModifierKeyBits = 0)
{
    public const int ShiftKeyBit = 1 << 16;
    public const int ControlKeyBit = 1 << 17;
    public const int AltKeyBit = 1 << 18;
    public const int ModifierKeyMask = ShiftKeyBit | ControlKeyBit | AltKeyBit;

    public const int MouseButtonLeft = 0x00100000;
    public const int MouseButtonRight = 0x00200000;
    public const int MouseButtonMiddle = 0x00400000;
    public const int MouseButtonX1 = 0x00800000;
    public const int MouseButtonX2 = 0x01000000;
    public const int MouseButtonMask =
        MouseButtonLeft | MouseButtonRight | MouseButtonMiddle | MouseButtonX1 | MouseButtonX2;

    /// <summary>
    /// Normalizes legacy small button codes (1=Left, 2=Right, 3/4=Middle) and zero defaults into
    /// EmuEra WinForms <c>MouseButtons</c> bitflags while passing through bitflags unchanged.
    /// </summary>
    public static int NormalizeMouseButton(int mouseButton, bool defaultToLeft = true) => mouseButton switch
    {
        0 => defaultToLeft ? MouseButtonLeft : 0,
        1 => MouseButtonLeft,
        2 => MouseButtonRight,
        3 or 4 => MouseButtonMiddle,
        _ => mouseButton,
    };

    /// <summary>
    /// Translates WinForms <c>MouseButtons</c> bitflags or legacy small button codes into EM+EE
    /// <c>MouseExtended</c> <c>RESULT:1</c> button codes (1=Left, 2=Right, 3=Middle), returning 0
    /// for unsupported buttons such as XButton1/XButton2.
    /// </summary>
    public static int ToMouseExtendedButtonCode(int mouseButton, bool defaultToLeft = true) => mouseButton switch
    {
        0 => defaultToLeft ? 1 : 0,
        MouseButtonLeft or 1 => 1,
        MouseButtonRight or 2 => 2,
        MouseButtonMiddle or 3 or 4 => 3,
        _ => 0,
    };
}

public sealed record InputResponse(
    long GenerationId,
    bool IsTimeout = false,
    long? IntValue = null,
    string? StringValue = null,
    InputHitTestSlots HitTest = default);
