using Hypera.Localization;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime.Database;
using Hypera.Runtime.Determinism;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

/// <summary>
/// Tracks pending script-level input validation metadata across stackless <see cref="OpCode.WaitInput"/> suspensions.
/// </summary>
internal sealed record PendingScriptInputMeta(
    InputRequestKind Kind,
    WaitInputFlags Flags,
    bool HasDefault,
    long DefaultInt,
    string DefaultStr,
    int? TargetRegister,
    string? TimeoutMessage = null,
    bool DisplayTime = false,
    bool NoFocus = false,
    bool MouseExtended = false,
    bool SkipWithDefault = false);

/// <summary>
/// Fully instance-isolated Hypera execution engine (zero static mutable game state).
/// Multiple <see cref="EmueraEngine"/> instances can run concurrently in the same process.
/// </summary>
public sealed partial class EmueraEngine : IDisposable
{
    private readonly List<CallFrame> _callStack = [];
    private readonly List<EventDispatchCursor> _eventStack = [];
    private readonly List<DisplayOperation> _displayOperations = [];
    private readonly List<ButtonDescriptor> _currentCycleButtons = [];
    private readonly IReadOnlyDictionary<string, int> _functionsByName;
    private readonly IReadOnlyDictionary<string, EventFunctionGroup> _eventGroupsByName;
    private readonly FunctionRuntimePlan?[] _functionPlans;

    private long _frameSequence;
    private long _inputGeneration;
    private long _buttonGeneration = 1;
    private PendingScriptInputMeta? _pendingScriptInputMeta;
    private IWritableUserStorage? _writableStorage;
    private EraSaveSnapshot? _memoryGlobalSnapshot;
    private IDatabaseBackendFactory? _databaseBackendFactory;
    private DatabaseSessionBridge? _databaseSession;
    private bool _disposed;

    public EmueraEngine(
        BytecodeModule module,
        IVirtualFileSystem fileSystem,
        RuntimeOptions? options = null,
        IVariableStore? variables = null,
        ICharacterStore? characters = null,
        IAudioBackend? audio = null,
        IDisplaySnapshotSink? displaySink = null,
        IDatabaseBackendFactory? databaseBackendFactory = null,
        INondeterministicBoundary? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(fileSystem);

        Module = module;
        FileSystem = fileSystem;
        Options = options ?? RuntimeOptions.Default;
        _databaseBackendFactory = databaseBackendFactory;
        _boundary = boundary ?? SystemNondeterministicBoundary.Default;

        CharacterStore? concreteChars = characters as CharacterStore;
        VariableStore? concreteVars = variables as VariableStore;

        if (variables is null && characters is null)
        {
            concreteChars = new CharacterStore(module.CompilerOptions, module.ReplaceConfig);
            concreteVars = new VariableStore(module, concreteChars, _boundary.ReadInitialRandomSeed());
            Variables = concreteVars;
            Characters = concreteChars;
        }
        else if (variables is null && concreteChars is not null)
        {
            concreteVars = new VariableStore(module, concreteChars, _boundary.ReadInitialRandomSeed());
            Variables = concreteVars;
            Characters = concreteChars;
        }
        else if (concreteVars is not null && characters is null)
        {
            Variables = concreteVars;
            Characters = concreteVars.Characters;
            concreteChars = concreteVars.Characters;
        }
        else
        {
            Variables = variables;
            Characters = characters;
        }

        FastVariables = concreteVars;
        FastCharacters = concreteChars;

        if (concreteVars is not null)
        {
            concreteVars.BindBoundary(_boundary);
            concreteVars.EnvironmentProvider = () => HostEnvironment;
            concreteVars.CurrentFileProvider = ResolveCurrentSourceFile;
            concreteVars.CurrentLineProvider = ResolveCurrentSourceLine;
            if (module.Linked is not null)
            {
                concreteVars.IsOwnVariableOfCaller = IsVariableOfRunningPlugin;
                concreteVars.CompatiRandOfCaller = () => (RunningPlugin?.Options ?? Module.CompilerOptions).CompatiRAND;
            }
            concreteVars.CurrentFunctionProvider = () => _callStack.Count > 0 ? _callStack[^1].ScriptFunctionName : string.Empty;
        }

        Audio = audio ?? new NullAudioBackend();
        DisplaySink = displaySink;
        Viewport = new LogicalViewport(
            Options.WindowX,
            Options.WindowY,
            Options.FontSize,
            Options.LineHeight);

        CurrentForeColorRgba = Options.ForeColorRgba;
        CurrentBackColorRgba = Options.BackColorRgba;
        CurrentFontName = Options.FontName;

        Fonts = new FontRegistry();
        int loadedFonts = Fonts.RegisterFromVfs(fileSystem);
        Glyphs = new GlyphMeasurer(Fonts);
        concreteVars?.ConfigureDrawLineOptions(Options, () => BuildLineString(null, Options.FontName));
        Sprites = new SpriteRegistry();
        int loadedSprites = Sprites.LoadResourcesFromVfs(fileSystem);
        Graphics = new GraphicsManager(Fonts, Glyphs, defaultFontName: Options.FontName, defaultFontSize: Options.FontSize);

        RecordDiagnostic(
            "INIT",
            $"Engine initialized: {module.Functions.Length:N0} functions, {module.Instructions.Length:N0} instructions, viewport {Viewport.LogicalWidth}x{Viewport.LogicalHeight}, font '{Options.FontName}' {Options.FontSize}px",
            includeCallerLocation: false);
        RecordDiagnostic(
            "FONT",
            loadedFonts > 0
                ? $"Loaded {loadedFonts} custom VFS font face(s), {Fonts.CustomFontCount} family alias(es): {string.Join(", ", Fonts.CustomFamilyNames.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))}"
                : "No custom VFS fonts loaded from 'font/'",
            includeCallerLocation: false);
        RecordDiagnostic(
            "INIT",
            $"Loaded {loadedSprites} resource sprite definition(s) from 'resources/*.csv'",
            includeCallerLocation: false);
        ConsoleBuffer = new VirtualConsoleBuffer(
            Viewport,
            Glyphs,
            Sprites,
            Options.FontName,
            Options.ForeColorRgba,
            Options.BackColorRgba,
            Options.FocusColorRgba,
            Options.MaxLog,
            Graphics);
        ConsoleBuffer.ButtonWrap = Options.ButtonWrap;
        ConsoleBuffer.ExpandTabs = Options.TextDrawingMode == TextDrawingMode.GRAPHICS;
        ConsoleBuffer.AutoButtonDetected = (caption, intValue) => RegisterButtonDescriptor(caption, isInt: true, intValue);
        SystemFlow = new SystemFlowController(this);

        _functionsByName = Wraps.FunctionsByName ?? module.GetEngineFunctionNameMap();
        _eventGroupsByName = module.GetEventGroupMap();
        _functionPlans = new FunctionRuntimePlan?[module.Functions.Length];
    }

    public BytecodeModule Module { get; }
    public IVirtualFileSystem FileSystem { get; }
    public RuntimeOptions Options { get; }
    public IVariableStore? Variables { get; }
    public ICharacterStore? Characters { get; }
    public IAudioBackend Audio { get; }
    public IDisplaySnapshotSink? DisplaySink { get; set; }
    public LogicalViewport Viewport { get; private set; }
    public event Action<DisplayFrameNotification>? FrameReady;
    public event Action? ExecutionResumed;
    public long CurrentFrameSequence => Volatile.Read(ref _frameSequence);

    public VariableStore? FastVariables { get; }
    public CharacterStore? FastCharacters { get; }
    public SystemFlowController SystemFlow { get; }
    public IDynamicEvaluator? DynamicEvaluator { get; set; }
    public ISharpPluginHost? SharpPluginHost { get; set; }
    public IWritableUserStorage? WritableStorage => _writableStorage;
    public WritableSaveDirectory? SaveDirectory => _writableStorage as WritableSaveDirectory;

    /// <summary>
    /// Optional host-registered database backend factory used when a script invokes any <c>SQL_*</c> builtin.
    /// Must be configured before the first <c>SQL_*</c> call initializes the session.
    /// </summary>
    public IDatabaseBackendFactory? DatabaseBackendFactory
    {
        get => _databaseBackendFactory;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_databaseSession is not null)
            {
                throw new InvalidOperationException(
                    "Cannot change DatabaseBackendFactory after a database session has already been initialized.");
            }

            _databaseBackendFactory = value;
        }
    }

    /// <summary>Active database backend for this engine instance, or <see langword="null"/> if no <c>SQL_*</c> builtin has been invoked yet.</summary>
    public IDatabaseBackend? DatabaseBackend => _databaseSession?.Backend;

    /// <summary>Active database session bridge for this engine instance, or <see langword="null"/> if not yet initialized.</summary>
    public DatabaseSessionBridge? DatabaseSession => _databaseSession;

    internal bool OwnsFileSystem { get; set; }

    /// <summary>
    /// Flushes dirty persistent database state back to the host's <see cref="IWritableUserStorage"/>.
    /// Safe to call mid-session (e.g., after each input turn); no-op when no database session has been initialized.
    /// </summary>
    public void FlushDatabaseStorage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _databaseSession?.FlushToWritableStorage();
    }

    internal DatabaseSessionBridge GetOrCreateDatabaseSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_databaseSession is not null)
        {
            return _databaseSession;
        }

        IDatabaseBackendFactory? factory = _databaseBackendFactory;
        if (factory is null)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.no_database"));
        }

        var context = new DatabaseBackendContext(
            FileSystem,
            _writableStorage,
            _writableStorage as WritableSaveDirectory,
            Module.CompilerOptions.IgnoreCase);
        IDatabaseBackend backend = factory.Create(context)
            ?? throw new InvalidOperationException(
                $"Database backend factory '{factory.GetType().FullName}' returned null from Create().");

        _databaseSession = new DatabaseSessionBridge(
            backend,
            FileSystem,
            _writableStorage,
            Module.CompilerOptions.IgnoreCase);
        return _databaseSession;
    }

    public FontRegistry Fonts { get; }
    public GlyphMeasurer Glyphs { get; }
    public SpriteRegistry Sprites { get; }
    public GraphicsManager Graphics { get; }
    public VirtualConsoleBuffer ConsoleBuffer { get; }

    public static EmueraEngine LoadFromDirectory(string gameDirectory, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromDirectory(gameDirectory, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromHepArchive(string hepFilePath, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromHepArchive(hepFilePath, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromZipArchive(string zipFilePath, HyperaGameLoadOptions? options = null)
    {
        HyperaGameHost host = HyperaGameHost.LoadFromZipArchive(zipFilePath, options);
        host.Engine.OwnsFileSystem = true;
        return host.Engine;
    }

    public static EmueraEngine LoadFromVfs(
        IVirtualFileSystem vfs,
        HyperaGameLoadOptions? options = null,
        BytecodeModule? preloadedModule = null) =>
        HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options, preloadedModule).Engine;

    public EngineStepStatus Status { get; private set; } = EngineStepStatus.Running;
    public InputRequest? PendingInputRequest { get; private set; }
    public Exception? FaultException { get; private set; }
    public IReadOnlyList<CallFrame> CallStack => _callStack;

    public long LastAwaitMilliseconds { get; internal set; }
    public int LastStepInstructionCount { get; private set; }
    public long RedrawFlushSequence { get; private set; }
    public bool RestartRequested { get; private set; }
    public bool IsSkipDisplay { get; internal set; }
    public int CurrentRedrawMode { get; internal set; } = 1;

    internal void SetRedrawMode(int rawMode)
    {
        // Emuera REDRAW flags: bit 0 controls automatic redraw (0=off, 1=on), bit 1 forces an immediate refresh.
        CurrentRedrawMode = (rawMode & 1) != 0 ? 1 : 0;
        if ((rawMode & 2) != 0 || CurrentRedrawMode != 0)
        {
            NotifyRedrawFlush();
            EmitSnapshotInternal(DisplayFrameReason.RedrawFlush);
        }
    }

    internal void NotifyRedrawFlush() => RedrawFlushSequence++;

    internal void AccumulateStepInstructions(int count)
    {
        if (count > 0)
        {
            LastStepInstructionCount += count;
        }
    }

    internal void EmitYieldFrame(long awaitMilliseconds, bool notifyRedrawFlush, DisplayFrameReason reason)
    {
        // An evaluation has no time to give away: the wait that the game is in goes on.
        if (_evaluations > 0)
        {
            return;
        }

        LastAwaitMilliseconds = awaitMilliseconds;
        Status = EngineStepStatus.Yielded;
        if (notifyRedrawFlush)
        {
            NotifyRedrawFlush();
        }

        EmitSnapshotInternal(reason);
    }
    public uint CurrentForeColorRgba { get; private set; }
    public uint CurrentBackColorRgba { get; private set; }
    public int CurrentFontStyle { get; internal set; }
    public string CurrentFontName { get; internal set; }
    public string CurrentAlignmentName { get; private set; } = "LEFT";

    public bool IsMouseSkip { get; set; }
    public bool IsMessageSkip { get; set; }
    public int MouseX { get; set; }
    public int MouseY { get; set; }
    public string HoveredButtonValue { get; set; } = string.Empty;
    public bool IsWindowActive { get; set; } = true;
    public string TextBoxText { get; set; } = string.Empty;
    public (int X, int Y, int Width)? TextBoxBounds { get; set; }
    public int AnimeTimerIntervalMs { get; set; } = 100;
    public long ElapsedAnimationMs
    {
        get => _elapsedAnimationMs;
        set
        {
            _elapsedAnimationMs = value;
            HostDrivesAnimationClock = true;
        }
    }

    private long _elapsedAnimationMs;
    internal bool HostDrivesAnimationClock { get; private set; }
    public bool BitmapCacheEnabledForNextLine { get; set; }
    public int ForceKanaMode { get; set; }
    public bool SkipLogEnabled { get; set; }
    public bool FlowInputEnabled { get; set; }
    public long FlowInputDefaultInt { get; set; }
    public bool FlowInputCanSkip { get; set; }
    public bool FlowInputForceSkip { get; set; }
    public bool FlowInputStringEnabled { get; set; }
    public string FlowInputDefaultStr { get; set; } = string.Empty;
    public string LastOutputLog { get; private set; } = string.Empty;
    public IReadOnlyDictionary<ConfigCode, object>? ConfigRawValues { get; private set; }

    /// <summary>The one answer to which instructions, constants, jump tables and source files belong to a frame.</summary>
    internal CodeSegment CodeOf(CallFrame frame) => frame.Code ?? Module.OwnCode;

    internal List<CallFrame> InternalCallStack => _callStack;
    internal bool HasActiveFrames => _callStack.Count > 0;
    internal IDynamicEvaluator ActiveDynamicEvaluator =>
        DynamicEvaluator is Compiler.RuntimeDynamicCompiler compiler && RunningPlugin is { } plugin
            ? compiler.For(plugin)
            : DynamicEvaluator ?? DefaultRuntimeDynamicEvaluator.Instance;

    /// <summary>The plugin whose function is on top of the call stack, or <see langword="null"/>.</summary>
    internal Plugins.PluginUnit? RunningPlugin => _callStack.Count > 0 ? _callStack[^1].Owner : null;

    private bool IsVariableOfRunningPlugin(string name)
    {
        if (RunningPlugin is not { } plugin)
        {
            return false;
        }

        CallFrame frame = _callStack[^1];
        if (frame.TryGetLocal(name, plugin.Options.IgnoreCase, out _) || plugin.Variables.ContainsKey(name))
        {
            return true;
        }

        // A static variable of the running function is stored as name@function.
        return (uint)frame.FunctionId < (uint)Module.Functions.Length
            && Module.Functions[frame.FunctionId] is { Segment: not null } function
            && function.Segment.Owner == plugin
            && plugin.Variables.ContainsKey($"{name}@{plugin.ShortName(function.Name)}");
    }

    /// <summary>The stored name of a variable that the running script names.</summary>
    internal string ScopedVariableName(string name) =>
        Module.Linked?.ScopeVariableName(RunningPlugin, name) ?? name;

    public void ConfigureSaveDirectory(WritableSaveDirectory saveDirectory) =>
        ConfigureWritableStorage(saveDirectory);

    public void ConfigureWritableStorage(IWritableUserStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _writableStorage = storage;
        Graphics.AttachWritableStorage(storage);
    }

    public void ApplyGameData(GameData gameData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireVariableStore().ApplyGameData(gameData);
    }

    /// <summary>
    /// Starts the standard Era game system flow (<c>BEGIN TITLE</c> or custom initial phase).
    /// </summary>
    public void StartSystemFlow(SystemPhaseKind initialPhase = SystemPhaseKind.Title)
    {
        using var language = EngineText.Use(Language, Module);
        ObjectDisposedException.ThrowIf(_disposed, this);
        SystemFlow.BeginPhase(initialPhase, isForceBegin: true);
        Status = EngineStepStatus.Running;
    }

    public void PushEntryFrame(FunctionDescriptor entryFunction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var language = EngineText.Use(Language, Module);
        ArgumentNullException.ThrowIfNull(entryFunction);

        if (Wraps.TopOf(entryFunction.FunctionId) is var top && top != entryFunction.FunctionId)
        {
            entryFunction = Module.Functions[top];
        }

        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(entryFunction);
        _callStack.Add(AcquireActivationFrame(plan, callerReturnReg: 0, expectsStrReturn: false, discardReturnReg: true));
        Status = EngineStepStatus.Running;
    }

    public EngineStepStatus Step(int maxInstructions = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var language = EngineText.Use(Language, Module);
        if (Status is EngineStepStatus.WaitingInput or EngineStepStatus.Completed or EngineStepStatus.Faulted)
        {
            return Status;
        }

        int budget = maxInstructions > 0 ? maxInstructions : Options.DefaultStepInstructionBudget;
        LastAwaitMilliseconds = 0L;
        LastStepInstructionCount = 0;
        Status = EngineStepStatus.Running;
        _services.HasRun = true;

        int passiveDebugRecoveries = 0;
        while (true)
        {
            try
            {
                EngineStepStatus nextStatus = VmDispatcher.ExecuteStep(this, budget);
                Status = nextStatus;
                if (nextStatus == EngineStepStatus.Completed)
                {
                    FlushPendingLine();
                    NotifyRedrawFlush();
                    EmitSnapshotInternal(DisplayFrameReason.Completed);
                }

                return Status;
            }
            catch (FlowChangedException) when (Status != EngineStepStatus.Completed)
            {
                // The next round runs what the change of flow left to do.
            }
            catch (FlowChangedException)
            {
                FlushPendingLine();
                NotifyRedrawFlush();
                EmitSnapshotInternal(DisplayFrameReason.Completed);
                return Status;
            }
            catch (Exception ex) when (passiveDebugRecoveries < 64 && TryRecoverFromPassiveDebugPrintFault(ex))
            {
                passiveDebugRecoveries++;
            }
            catch (Exception ex)
            {
                Exception fault = AttributeToPlugin(ex);
                FaultException = fault;
                Status = EngineStepStatus.Faulted;
                FlushPendingLine();
                RecordDiagnostic("FAULT", $"{ex.GetType().Name}: {fault.Message}", includeCallerLocation: true);
                NotifyRedrawFlush();
                EmitSnapshotInternal(DisplayFrameReason.Faulted);
                return Status;
            }
        }
    }

    /// <summary>A fault that happens in the code of a plugin says so; one of the game stays as it is.</summary>
    private Exception AttributeToPlugin(Exception fault) =>
        fault is not PluginFaultException && _callStack.Count > 0 && CurrentStatement() is var (frame, pc) && frame.Owner is { } plugin
            ? FaultOf(plugin, fault, frame, pc)
            : fault;

    private PluginFaultException FaultOf(Plugins.PluginUnit plugin, Exception fault, CallFrame frame, int pc)
    {
        SourceLocation at = SourceOf(frame, pc);
        return new(fault, plugin.Id, plugin.Package.Version.ToString(), at.DisplayName ?? string.Empty, at.LineNo);
    }

    private bool TryRecoverFromPassiveDebugPrintFault(Exception ex)
    {
        if (Options.UseDebugCommand || !AlwaysCaptureDebugPrint)
        {
            return false;
        }

        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            CallFrame guarded = _callStack[i];
            if (guarded.PassiveDebugGuardEndPc >= 0 && guarded.ProgramCounter <= guarded.PassiveDebugGuardEndPc)
            {
                int skipToPc = guarded.PassiveDebugGuardEndPc;
                guarded.PassiveDebugGuardEndPc = -1;
                guarded.ResetActiveStrForm();
                if (i < _callStack.Count - 1)
                {
                    _callStack.RemoveRange(i + 1, _callStack.Count - (i + 1));
                }

                guarded.ProgramCounter = skipToPc;
                RecordDiagnostic(
                    "DEBUGPRINT",
                    EngineText.Of("diag.runtime.debugprint_skipped", $"{ex.GetType().Name}: {ex.Message}"),
                    dedupeKey: null,
                    includeCallerLocation: true);
                return true;
            }
        }

        return false;
    }

    public void SubmitInput(InputResponse response)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var language = EngineText.Use(Language, Module);
        ArgumentNullException.ThrowIfNull(response);

        if (Status != EngineStepStatus.WaitingInput || PendingInputRequest is null)
        {
            throw new InvalidOperationException("Engine is not currently awaiting input.");
        }

        if (response.GenerationId != PendingInputRequest.GenerationId)
        {
            return; // Ignore stale out-of-generation input events safely.
        }

        // Capture undo checkpoint ONLY on manual (non-timeout) numeric/string INPUT* prompts
        // (never WAIT / TWAIT / AWAIT, and never timed-out TINPUT auto-advances like BREAK_BUTTON).
        EngineUndoCheckpoint? uncommittedCheckpoint = !response.IsTimeout && ShouldCaptureUndoCheckpoint(PendingInputRequest)
            ? PushUndoCheckpointBeforeInput()
            : null;
        bool prevTimeout = FastVariables?.LastInputWasTimeout ?? false;

        if (FastVariables is not null)
        {
            FastVariables.LastInputWasTimeout = response.IsTimeout;
            ApplyHitTestColorSlots(FastVariables, response.HitTest);
        }

        InputRequest acceptedRequest = PendingInputRequest;

        if (SystemFlow.IsAwaitingSystemInput)
        {
            CommitUndoCheckpoint(uncommittedCheckpoint);
            ApplyAskedConfig();
            _services.LastInput = (acceptedRequest, response);
            InputAccepted?.Invoke(acceptedRequest, response);
            PendingInputRequest = null;
            _pendingScriptInputMeta = null;
            AdvanceButtonGeneration();
            Status = EngineStepStatus.Running;
            SystemFlow.DeliverSystemInput(response);
            if (Status == EngineStepStatus.Running)
            {
                ExecutionResumed?.Invoke();
            }

            return;
        }

        if (_pendingScriptInputMeta is not null && !TryProcessScriptInput(response, _pendingScriptInputMeta))
        {
            // Invalid input (e.g. non-matching button in BINPUT/ONEBINPUT or empty non-numeric INPUT without default): stay in WaitingInput!
            if (FastVariables is not null)
            {
                FastVariables.LastInputWasTimeout = prevTimeout;
            }

            DiscardUncommittedCheckpoint(uncommittedCheckpoint);
            return;
        }

        CommitUndoCheckpoint(uncommittedCheckpoint);
        ApplyAskedConfig();
        _services.LastInput = (acceptedRequest, response);
        InputAccepted?.Invoke(acceptedRequest, response);

        bool shouldAdvanceGeneration = _pendingScriptInputMeta?.Kind != InputRequestKind.TimedWait;
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
        if (shouldAdvanceGeneration)
        {
            AdvanceButtonGeneration();
        }

        Status = EngineStepStatus.Running;
        ExecutionResumed?.Invoke();
    }

    public void AppendDisplayOperation(DisplayOperation operation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RecordDisplayOperation(operation);
    }

    private void RecordDisplayOperation(DisplayOperation operation)
    {
        if (operation.Kind is DisplayOperationKind.PrintTextSpan or DisplayOperationKind.PrintButtonSpan &&
            (ConsoleBuffer.TextOutlineWidth > 0 || ConsoleBuffer.TextBackgroundRgba != 0))
        {
            operation = operation with
            {
                OutlineColorRgba = ConsoleBuffer.TextOutlineRgba,
                OutlineWidth = ConsoleBuffer.TextOutlineWidth,
                BackgroundRgba = ConsoleBuffer.TextBackgroundRgba,
            };
        }

        _displayOperations.Add(operation);
        int cap = Math.Max(8192, Options.MaxLog * 4);
        if (_displayOperations.Count >= cap * 2)
        {
            _displayOperations.RemoveRange(0, cap);
        }
    }

    public DisplaySnapshot CaptureSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return BuildDisplaySnapshotWithSequence(Interlocked.Increment(ref _frameSequence));
    }

    private DisplaySnapshot BuildDisplaySnapshotWithSequence(long frameSequence) =>
        new(
            frameSequence,
            Viewport,
            CurrentBackColorRgba,
            [.. _displayOperations],
            PendingInputRequest);

    /// <summary>
    /// Where <paramref name="frame"/> is in the script, in the game or in the plugin that the frame belongs to.
    /// </summary>
    public bool TryGetSourceLocation(CallFrame frame, out SourceLocation location)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return CodeOf(frame).SourceMap.TryLookup(Math.Max(0, frame.ProgramCounter - 1), out location);
    }

    /// <summary>
    /// The fault that stopped the engine as a user reads it, with its place in the script, in the game or in a
    /// plugin; null while the engine has not faulted.
    /// </summary>
    public string? DescribeFault()
    {
        if (FaultException is not { } fault)
        {
            return null;
        }

        // A fault in a plugin names the plugin and the place itself.
        if (fault is PluginFaultException)
        {
            return fault.Message;
        }

        using var language = EngineText.Use(Language, Module);
        IReadOnlyList<SourceLocation> trace = GetSourceStackTrace();
        return trace.Count > 0
            ? EngineText.Of("diag.runtime.fault_at", fault.Message, trace[0].DisplayName, trace[0].LineNo)
            : fault.Message;
    }

    public IReadOnlyList<SourceLocation> GetSourceStackTrace()
    {
        var locations = new List<SourceLocation>(_callStack.Count);
        if (_callStack.Count > 0
            && CurrentStatement() is var (current, at)
            && current != _callStack[^1]
            && CodeOf(current).SourceMap.TryLookup(at, out SourceLocation statement))
        {
            locations.Add(statement);
        }

        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            CallFrame frame = _callStack[i];
            int pc = Math.Max(0, frame.ProgramCounter - 1);
            SourceMap sourceMap = CodeOf(frame).SourceMap;
            if (sourceMap.TryLookup(pc, out SourceLocation loc))
            {
                locations.Add(loc);
            }
            else if (TryResolveFunctionHeaderLocation(frame, out SourceLocation headerLoc))
            {
                locations.Add(headerLoc);
            }
        }

        return locations;
    }

    private string ResolveCurrentSourceFile()
    {
        if (_callStack.Count == 0) return string.Empty;
        (CallFrame frame, int pc) = CurrentStatement();
        return SourceOf(frame, pc).DisplayName ?? string.Empty;
    }

    private long ResolveCurrentSourceLine()
    {
        if (_callStack.Count == 0) return 0L;
        (CallFrame frame, int pc) = CurrentStatement();
        return SourceOf(frame, pc).LineNo;
    }

    private SourceLocation SourceOf(CallFrame frame, int pc) =>
        CodeOf(frame).SourceMap.TryLookup(pc, out SourceLocation at) || TryResolveFunctionHeaderLocation(frame, out at) ? at : default;

    private bool TryResolveFunctionHeaderLocation(CallFrame frame, out SourceLocation location)
    {
        if (Module.TryGetFunctionById(frame.FunctionId, out FunctionDescriptor? fd)
            && fd is not null
            && (fd.HeaderFileId >= 0 || fd.HeaderLineNo > 0))
        {
            if (fd.HeaderFileId >= 0 && CodeOf(frame).SourceMap.TryGetFile(fd.HeaderFileId, out SourceFileEntry file))
            {
                location = new SourceLocation(file.FileId, file.VirtualPath, file.DisplayName, fd.HeaderLineNo);
                return true;
            }

            if (fd.HeaderLineNo > 0)
            {
                location = new SourceLocation(fd.HeaderFileId, string.Empty, string.Empty, fd.HeaderLineNo);
                return true;
            }
        }

        location = default;
        return false;
    }

    internal void EmitSnapshotInternal(DisplayFrameReason reason = DisplayFrameReason.Manual)
    {
        long frameSeq = Interlocked.Increment(ref _frameSequence);
        IDisplaySnapshotSink? sink = DisplaySink;
        Action<DisplayFrameNotification>? frameReady = FrameReady;
        if (sink is null && frameReady is null)
        {
            return;
        }

        var notification = new DisplayFrameNotification(
            FrameSequence: frameSeq,
            FlushSequence: RedrawFlushSequence,
            Reason: reason,
            EngineStatus: Status,
            RedrawMode: CurrentRedrawMode,
            AwaitMilliseconds: LastAwaitMilliseconds,
            PendingInput: PendingInputRequest);

        if (sink is not null)
        {
            if (sink.RequiresSnapshotMaterialization)
            {
                DisplaySnapshot snapshot = BuildDisplaySnapshotWithSequence(frameSeq);
                sink.OnDisplaySnapshot(snapshot);
            }

            sink.OnFrameReady(notification);
        }

        frameReady?.Invoke(notification);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancelTasks();
        _services.Wake();
        _disposed = true;
        ClearUndoHistory();
        _databaseSession?.Dispose();
        _databaseSession = null;
        ReleaseDrawingResources();
        Audio.Dispose();
        if (OwnsFileSystem)
        {
            FileSystem.Dispose();
        }
    }

    /// <summary>Gives back the fonts, canvases and pictures, which is most of what an engine holds natively.</summary>
    internal void ReleaseDrawingResources()
    {
        // First: it waits for a host that is drawing a frame from the surfaces and sprites below.
        Glyphs.Dispose();
        Graphics.Dispose();
        Sprites.Dispose();
        Fonts.Dispose();
    }
}
