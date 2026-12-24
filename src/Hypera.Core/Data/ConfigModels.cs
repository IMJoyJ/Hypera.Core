using Hypera.Configuration;

namespace Hypera.Data;

/// <summary>
/// Full upstream Emuera (EM+EE + legacy 1824) ConfigCode enumeration (125 items from upstream-catalog.md Section 4.1).
/// </summary>
public enum ConfigCode
{
    IgnoreCase,
    UseRenameFile,
    UseReplaceFile,
    UseMouse,
    UseMenu,
    UseDebugCommand,
    AllowMultipleInstances,
    AutoSave,
    UseKeyMacro,
    SizableWindow,
    TextDrawingMode,
    WindowX,
    WindowY,
    WindowPosX,
    WindowPosY,
    SetWindowPos,
    WindowMaximixed,
    MaxLog,
    PrintCPerLine,
    PrintCLength,
    FontName,
    FontSize,
    LineHeight,
    FPS,
    SkipFrame,
    ScrollHeight,
    InfiniteLoopAlertTime,
    DisplayWarningLevel,
    DisplayReport,
    ReduceArgumentOnLoad,
    IgnoreUncalledFunction,
    FunctionNotFoundWarning,
    FunctionNotCalledWarning,
    ChangeMasterNameIfDebug,
    ButtonWrap,
    SearchSubdirectory,
    SortWithFilename,
    LastKey,
    SaveDataNos,
    WarnBackCompatibility,
    AllowFunctionOverloading,
    WarnFunctionOverloading,
    TextEditor,
    EditorType,
    EditorArgument,
    WarnNormalFunctionOverloading,
    CompatiErrorLine,
    CompatiCALLNAME,
    UseSaveFolder,
    CompatiRAND,
    CompatiDRAWLINE,
    CompatiFunctionNoignoreCase,
    SystemAllowFullSpace,
    CompatiLinefeedAs1739,
    useLanguage,
    AllowLongInputByMouse,
    CompatiCallEvent,
    CompatiSPChara,
    SystemSaveInBinary,
    CompatiFuncArgOptional,
    CompatiFuncArgAutoConvert,
    SystemIgnoreTripleSymbol,
    TimesNotRigorousCalculation,
    SystemNoTarget,
    SystemIgnoreStringSet,
    ForbidUpdateCheck,
    UseERD,
    VarsizeDimConfig,
    CheckDuplicateIdentifier,
    ReplaceContinuationBR,
    PluginAvailableWarn,
    ZipSaveData,
    EnglishConfigOutput,
    EmueraLang,
    EmueraIcon,
    CBUseClipboard,
    CBIgnoreTags,
    CBReplaceTags,
    CBNewLinesOnly,
    CBClearBuffer,
    CBTriggerLeftClick,
    CBTriggerMiddleClick,
    CBTriggerDoubleLeftClick,
    CBTriggerAnyKeyWait,
    CBTriggerInputWait,
    CBMaxCB,
    CBBufferSize,
    CBScrollCount,
    CBMinTimer,
    RikaiEnabled,
    RikaiFilename,
    RikaiUseSeparateBoxes,
    Ctrl_Z_Enabled,
    DebugShowWindow,
    DebugWindowTopMost,
    DebugWindowWidth,
    DebugWindowHeight,
    DebugSetWindowPos,
    DebugWindowPosX,
    DebugWindowPosY,
    ForeColor,
    BackColor,
    FocusColor,
    LogColor,
    MoneyLabel,
    MoneyFirst,
    LoadLabel,
    MaxShopItem,
    DrawLineString,
    BarChar1,
    BarChar2,
    TitleMenuString0,
    TitleMenuString1,
    ComAbleDefault,
    TimeupLabel,
    pbandDef,
    RelationDef,
    ValidExtension,
    UseImageBuffer,
    RikaiColorBack,
    RikaiColorText,
    StainDefault,
    ExpLvDef,
    PalamLvDef,
    SystemSaveInUTF8,
}

public enum TextDrawingMode
{
    GRAPHICS = 0,
    TEXTRENDERER = 1,
    WINAPI = 2,
}

public enum ReduceArgumentOnLoadFlag
{
    YES = 0,
    ONCE = 1,
    NO = 2,
}

public enum DisplayWarningFlag
{
    IGNORE = 0,
    LATER = 1,
    ONCE = 2,
    DISPLAY = 3,
}

public enum TextEditorType
{
    SAKURA = 0,
    TERAPAD = 1,
    EMEDITOR = 2,
    USER_SETTING = 3,
}

public enum UseLanguage
{
    JAPANESE = 0,
    KOREAN = 1,
    CHINESE_HANS = 2,
    CHINESE_HANT = 3,
}

/// <summary>
/// Parsed setting.json payload (Emuera.NET JSON configuration).
/// </summary>
public sealed record SettingJsonData
{
    public bool UseScopedVariableInstruction { get; init; }
    public bool UseNewRandom { get; init; }
    public bool UseButtonFocusBackgroundColor { get; init; }
    public IReadOnlyList<string> ValidExtensions { get; init; } = ["txt"];
    public bool HasExplicitValidExtensions { get; init; }
}

/// <summary>
/// Result of loading the three-tier config cascade (_default.config -> emuera.config -> _fixed.config) + setting.json.
/// </summary>
public sealed record ConfigLoadResult(
    CompilerOptions CompilerOptions,
    RuntimeOptions RuntimeOptions,
    IReadOnlyDictionary<ConfigCode, object> RawValues,
    IReadOnlySet<ConfigCode> FixedKeys,
    SettingJsonData SettingJson);
