using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Bytecode;

/// <summary>
/// Feature and encoding flags stored in <see cref="BytecodeModuleHeader.Flags"/> and
/// <see cref="BytecodeModule.ModuleFlags"/> for HEB modules.
/// Reserved bits <c>8..15</c> are hard-rejected during deserialization and verification.
/// </summary>
[Flags]
public enum BytecodeModuleFlags : ushort
{
    None = 0,
    IsReleaseBuild = 1 << 0,
    HasLineSourceMap = 1 << 1,
    CompactAosInstructions = 1 << 2,
    HasMergedFunctions = 1 << 3,
    PrunedDefaultFunctionStatics = 1 << 4,
    DebugStatementsStripped = 1 << 5,
    HasJumpTablesSection = 1 << 6,
    IsOptimized = 1 << 7,
    KnownMask = 0x00FF,
}

/// <summary>
/// Binary header for Hypera Executable Bytecode (.heb) modules.
/// Magic bytes: "HEBC" (0x43424548 in little-endian).
/// </summary>
public readonly record struct BytecodeModuleHeader(
    uint Magic,
    ushort Version,
    ushort Flags,
    uint InstructionCount,
    uint FunctionCount,
    uint IntConstantCount,
    uint StringConstantCount,
    uint StaticVariableCount)
{
    public const uint ExpectedMagic = 0x43424548u; // "HEBC" in little-endian ASCII
    /// <summary>Format version this engine writes.</summary>
    public const ushort CurrentVersion = 5;

    /// <summary>
    /// Oldest format version this engine reads. It stays 5: published packages carry no source, so every later
    /// engine reads every v5 file.
    /// </summary>
    public const ushort LowestReadableVersion = 5;
    public const int SizeInBytes = 28;

    public bool HasUnknownFlags => (Flags & ~(ushort)BytecodeModuleFlags.KnownMask) != 0;

    public bool IsValid => Magic == ExpectedMagic
        && Version is >= LowestReadableVersion and <= CurrentVersion
        && !HasUnknownFlags;

    public static BytecodeModuleHeader Create(
        uint instructionCount,
        uint functionCount,
        uint intConstantCount,
        uint stringConstantCount,
        uint staticVariableCount,
        ushort flags = 0) =>
        new(
            ExpectedMagic,
            CurrentVersion,
            flags,
            instructionCount,
            functionCount,
            intConstantCount,
            stringConstantCount,
            staticVariableCount);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination span must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], InstructionCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], FunctionCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], IntConstantCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], StringConstantCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..28], StaticVariableCount);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out BytecodeModuleHeader header)
    {
        if (source.Length < SizeInBytes)
        {
            header = default;
            return false;
        }

        header = new BytecodeModuleHeader(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            Version: BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            Flags: BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            InstructionCount: BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            FunctionCount: BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            IntConstantCount: BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]),
            StringConstantCount: BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]),
            StaticVariableCount: BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]));

        return header.IsValid;
    }
}

public enum VariableValueKind : byte
{
    Int = 0,
    Str = 1,
    Real = 2,
}

public enum VariableScopeKind : byte
{
    BuiltinStatic = 0,
    GlobalDim = 1,
    GlobalDimSavedata = 2,
    CharacterDim = 3,
    FunctionStatic = 4,
    FunctionDynamic = 5,
    Reference = 6,
    Constant = 7,
}

[Flags]
public enum EventDirectiveFlags : byte
{
    None = 0,
    Pri = 1 << 0,    // #PRI
    Later = 1 << 1,  // #LATER
    Only = 1 << 2,   // #ONLY
    Single = 1 << 3, // #SINGLE
}

[method: JsonConstructor]
public sealed record VariableSlotDescriptor(
    int SlotId,
    string Name,
    VariableValueKind ValueKind,
    VariableScopeKind Scope,
    ImmutableArray<int> Dimensions,
    bool IsCharaData = false,
    bool IsSavedata = false,
    bool IsGlobal = false,
    bool IsConst = false,
    ImmutableArray<long> DefaultIntValues = default,
    ImmutableArray<string> DefaultStrValues = default,
    bool IsGameDefined = false)
{
    /// <summary>Set by the linker for a plugin's variable; <see langword="null"/> for the game's and the engine's.</summary>
    internal Plugins.PluginUnit? Owner { get; init; }

    public VariableSlotDescriptor(
        int SlotId,
        string Name,
        VariableValueKind ValueKind,
        VariableScopeKind Scope,
        ImmutableArray<int> Dimensions,
        bool IsCharaData,
        bool IsSavedata,
        bool IsGlobal,
        bool IsConst,
        ImmutableArray<long> DefaultIntValues,
        ImmutableArray<string> DefaultStrValues)
        : this(
            SlotId,
            Name,
            ValueKind,
            Scope,
            Dimensions,
            IsCharaData,
            IsSavedata,
            IsGlobal,
            IsConst,
            DefaultIntValues,
            DefaultStrValues,
            IsGameDefined: false)
    {
    }

    public void Deconstruct(
        out int SlotId,
        out string Name,
        out VariableValueKind ValueKind,
        out VariableScopeKind Scope,
        out ImmutableArray<int> Dimensions,
        out bool IsCharaData,
        out bool IsSavedata,
        out bool IsGlobal,
        out bool IsConst,
        out ImmutableArray<long> DefaultIntValues,
        out ImmutableArray<string> DefaultStrValues)
    {
        SlotId = this.SlotId;
        Name = this.Name;
        ValueKind = this.ValueKind;
        Scope = this.Scope;
        Dimensions = this.Dimensions;
        IsCharaData = this.IsCharaData;
        IsSavedata = this.IsSavedata;
        IsGlobal = this.IsGlobal;
        IsConst = this.IsConst;
        DefaultIntValues = this.DefaultIntValues;
        DefaultStrValues = this.DefaultStrValues;
    }
}

/// <summary>
/// Properties of a compiled function that matter to plugins.
/// </summary>
[Flags]
public enum FunctionAttributes : byte
{
    None = 0,
    Exported = 1,
    BodyOmitted = 2,
}

public sealed record FunctionParameterDescriptor(
    string Name,
    VariableValueKind ValueKind,
    bool IsByRef,
    int RegisterOrSlotIndex,
    bool HasDefaultValue = false,
    long DefaultIntValue = 0,
    string? DefaultStrValue = null);

public sealed record FunctionDescriptor(
    int FunctionId,
    string Name,
    int EntryPc,
    int InstructionCount,
    ushort IntRegisterCount,
    ushort StrRegisterCount,
    bool IsMethodFunction,
    VariableValueKind? MethodReturnKind,
    EventDirectiveFlags EventFlags,
    ImmutableArray<FunctionParameterDescriptor> Parameters,
    ImmutableArray<VariableSlotDescriptor> LocalVariables)
{
    public int HeaderFileId { get; init; } = -1;
    public int HeaderLineNo { get; init; } = 0;
    public int ArgSlotId { get; init; } = -1;
    public int ArgsSlotId { get; init; } = -1;
    public int ArgfSlotId { get; init; } = -1;
    public FunctionAttributes Attributes { get; init; }

    /// <summary>Set by the linker for a plugin's function; <see langword="null"/> for the module's own code.</summary>
    internal Runtime.CodeSegment? Segment { get; init; }
}

public readonly record struct EventHandlerEntry(
    int FunctionId,
    EventDirectiveFlags Flags,
    int DefinitionOrder);

public sealed record EventFunctionGroup(
    string EventName,
    ImmutableArray<EventHandlerEntry> OrderedHandlers);

public readonly record struct FunctionStaticDefaultSizes(
    int Local = 1000,
    int Locals = 100,
    int Arg = 1000,
    int Args = 100,
    int Localf = 1000,
    int Argf = 1000)
{
    public FunctionStaticDefaultSizes()
        : this(1000, 100, 1000, 100, 1000, 1000)
    {
    }

    public static FunctionStaticDefaultSizes Default { get; } = new(1000, 100, 1000, 100, 1000, 1000);
}

/// <summary>
/// Immutable compiled bytecode module (.heb) shareable across concurrent <see cref="Runtime.EmueraEngine"/> instances.
/// Mutable execution state lives exclusively inside each engine's heap frames and variable stores.
/// </summary>
public sealed class BytecodeModule
{
    private StaticSlotIndex? _staticSlotIndex;
    private FunctionLookupIndex? _functionLookupIndex;
    private Dictionary<string, int>? _engineFunctionNameMap;
    private Dictionary<string, EventFunctionGroup>? _eventGroupMap;
    private Runtime.SharedFunctionBindingPlan?[]? _sharedFunctionPlans;
    private Lazy<string>? _gameFingerprint;
    private CompilerOptions _compilerOptions = CompilerOptions.Default;
    private Runtime.CodeSegment? _ownCode;

    /// <summary>Set when the module holds a game together with plugins. Such a module exists only in memory.</summary>
    internal Plugins.LinkedPlugins? Linked { get; init; }

    /// <summary>The game without plugins: this module itself when nothing is linked.</summary>
    internal BytecodeModule GameModule => Linked?.Game ?? this;

    /// <summary>The module's own code, which in a linked module is the game's.</summary>
    internal Runtime.CodeSegment OwnCode => _ownCode ?? LazyInitializer.EnsureInitialized(
        ref _ownCode,
        () => new Runtime.CodeSegment(
            null,
            Instructions,
            IntConstants,
            StringConstants,
            DenseIntJumpTables,
            SparseIntJumpTables,
            StringJumpTables,
            SourceMap)
        {
            Source = GameModule.Instructions,
        });

    public required BytecodeModuleHeader Header { get; init; }
    public BytecodeModuleFlags ModuleFlags { get; init; }
    public CompilerOptions CompilerOptions { get => _compilerOptions; init => _compilerOptions = value; }
    public ReplaceConfiguration ReplaceConfig { get; init; } = ReplaceConfiguration.Default;
    public ImmutableArray<Instruction> Instructions { get; init; } = [];
    public ImmutableArray<DenseIntJumpTable> DenseIntJumpTables { get; init; } = ImmutableArray<DenseIntJumpTable>.Empty;
    public ImmutableArray<SparseIntJumpTable> SparseIntJumpTables { get; init; } = ImmutableArray<SparseIntJumpTable>.Empty;
    public ImmutableArray<StringJumpTable> StringJumpTables { get; init; } = ImmutableArray<StringJumpTable>.Empty;
    public ImmutableArray<long> IntConstants { get; init; } = [];
    public ImmutableArray<string> StringConstants { get; init; } = [];
    public ImmutableArray<FunctionDescriptor> Functions { get; init; } = [];
    public ImmutableArray<EventFunctionGroup> EventGroups { get; init; } = [];
    public ImmutableArray<VariableSlotDescriptor> StaticVariables { get; init; } = [];
    public ImmutableArray<string> DefinedMacros { get; init; } = [];

    /// <summary>
    /// Replacement text of every <c>#DEFINE</c>, in the order of <see cref="DefinedMacros"/>. Text that a game
    /// reads while it runs (<c>STRFORM</c>, <c>GETVAR</c>, ...) expands macros with it.
    /// </summary>
    public ImmutableArray<string> DefinedMacroBodies { get; init; } = [];
    public ImmutableArray<ExtensionImport> ExtensionImports { get; init; } = [];
    public ImmutableArray<string> RequiredFeatures { get; init; } = [];
    public SourceMap SourceMap { get; init; } = SourceMap.Empty;
    public FunctionStaticDefaultSizes DefaultFunctionStaticSizes { get; init; } = FunctionStaticDefaultSizes.Default;

    /// <summary>
    /// Identity of the game for save states and replays: the SHA-256 of the <c>.heb</c> bytes the game was loaded
    /// from, so that it survives engine updates. A module compiled in memory has no such bytes and is identified
    /// by what this engine would write.
    /// </summary>
    internal string GameFingerprint => Linked is { } linked ? linked.Game.GameFingerprint : LazyInitializer.EnsureInitialized(
        ref _gameFingerprint,
        () => new Lazy<string>(() => Persistence.SaveStateGameIdentity.HashSerialized(this))).Value;

    internal void SetGameFingerprint(Lazy<string> fingerprint) => GameModule._gameFingerprint = fingerprint;

    internal void RestoreCompilerOptions(CompilerOptions options) => _compilerOptions = options;

    public static BytecodeModule Empty { get; } = new()
    {
        Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
    };

    // A linked module asks the game's indexes first and builds none of its own for the game's part.

    /// <summary>The highest slot number of the game. Plugin slots are numbered apart, see <see cref="Linked"/>.</summary>
    internal int MaxStaticSlotId => Linked is { } linked ? linked.Game.MaxStaticSlotId : GetStaticSlotIndex().MaxSlotId;

    internal bool HasStaticNameIndex => Volatile.Read(ref GameModule._staticSlotIndex)?.HasNameToSlot == true;

    internal IReadOnlyCollection<string> StaticVariableNames => Linked is { } linked
        ? [.. linked.Game.StaticVariableNames, .. linked.SlotsByName.Keys]
        : GetStaticSlotIndex().GetNameToSlot(this).Keys;

    internal VariableSlotDescriptor? TryGetStaticDescriptor(int slotId) => Linked is { } linked
        ? slotId >= Plugins.LinkedPlugins.FirstPluginSlot ? linked.TryGetDescriptor(slotId) : linked.Game.TryGetStaticDescriptor(slotId)
        : GetStaticSlotIndex().TryGetBySlotId(this, slotId);

    internal bool TryResolveStaticSlotId(string name, out int slotId) => Linked is { } linked
        ? linked.Game.TryResolveStaticSlotId(name, out slotId) || linked.SlotsByName.TryGetValue(name, out slotId)
        : GetStaticSlotIndex().GetNameToSlot(this).TryGetValue(name, out slotId);

    internal bool TryGetFunctionById(int functionId, out FunctionDescriptor? descriptor) =>
        GetFunctionLookupIndex().TryGetById(this, functionId, out descriptor);

    internal bool FunctionExists(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return GetEngineFunctionNameMap().ContainsKey(name)
            || GetEventGroupMap().ContainsKey(name);
    }

    internal bool TryGetFunctionByName(string name, out FunctionDescriptor? descriptor)
    {
        if (string.IsNullOrEmpty(name))
        {
            descriptor = null;
            return false;
        }

        if (GetEngineFunctionNameMap().TryGetValue(name, out int fnIndex))
        {
            descriptor = Functions[fnIndex];
            return true;
        }

        if (GetEventGroupMap().TryGetValue(name, out EventFunctionGroup? grp))
        {
            if (!grp.OrderedHandlers.IsDefaultOrEmpty)
            {
                EventHandlerEntry first = grp.OrderedHandlers[0];
                for (int i = 1; i < grp.OrderedHandlers.Length; i++)
                {
                    EventHandlerEntry candidate = grp.OrderedHandlers[i];
                    if (candidate.DefinitionOrder < first.DefinitionOrder)
                    {
                        first = candidate;
                    }
                }

                if (TryGetFunctionById(first.FunctionId, out descriptor) && descriptor is not null)
                {
                    return true;
                }
            }

            StringComparison cmp = (CompilerOptions.IgnoreCase && !CompilerOptions.CompatiFunctionNoIgnoreCase)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = 0; i < Functions.Length; i++)
            {
                if (string.Equals(Functions[i].Name, name, cmp))
                {
                    descriptor = Functions[i];
                    return true;
                }
            }
        }

        descriptor = null;
        return false;
    }

    internal Runtime.SharedFunctionBindingPlan GetOrCreateSharedFunctionPlan(
        FunctionDescriptor desc,
        Func<FunctionDescriptor, BytecodeModule, Runtime.SharedFunctionBindingPlan> factory)
    {
        int fnId = desc.FunctionId;
        int len = Functions.Length;
        if ((uint)fnId >= (uint)len || !ReferenceEquals(Functions[fnId], desc))
        {
            return factory(desc, this);
        }

        Runtime.SharedFunctionBindingPlan?[]? plans = Volatile.Read(ref _sharedFunctionPlans);
        if (plans is null)
        {
            var allocated = new Runtime.SharedFunctionBindingPlan?[len];
            plans = Interlocked.CompareExchange(ref _sharedFunctionPlans, allocated, null) ?? allocated;
        }

        Runtime.SharedFunctionBindingPlan? existing = Volatile.Read(ref plans[fnId]);
        if (existing is not null)
        {
            return existing;
        }

        Runtime.SharedFunctionBindingPlan created = factory(desc, this);
        return Interlocked.CompareExchange(ref plans[fnId], created, null) ?? created;
    }

    internal Runtime.SharedFunctionBindingPlan? TryGetSharedFunctionPlan(int functionId)
    {
        Runtime.SharedFunctionBindingPlan?[]? plans = Volatile.Read(ref _sharedFunctionPlans);
        if (plans is null || (uint)functionId >= (uint)plans.Length)
        {
            return null;
        }

        return Volatile.Read(ref plans[functionId]);
    }

    internal IReadOnlyDictionary<string, int> GetEngineFunctionNameMap()
    {
        // Only the game's names: a plugin's functions are found through its own map.
        if (Linked is { } linked)
        {
            return linked.Game.GetEngineFunctionNameMap();
        }

        Dictionary<string, int>? map = Volatile.Read(ref _engineFunctionNameMap);
        if (map is not null)
        {
            return map;
        }

        StringComparer funcCmp = (CompilerOptions.IgnoreCase && !CompilerOptions.CompatiFunctionNoIgnoreCase)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        IReadOnlyDictionary<string, EventFunctionGroup> eventMap = GetEventGroupMap();
        bool hasEvents = eventMap.Count > 0;
        var created = new Dictionary<string, int>(Functions.Length, funcCmp);
        bool hasEventFlaggedNonEvent = false;
        for (int i = 0; i < Functions.Length; i++)
        {
            FunctionDescriptor fn = Functions[i];
            if (hasEvents && eventMap.ContainsKey(fn.Name))
            {
                continue;
            }

            if (fn.EventFlags == EventDirectiveFlags.None)
            {
                created.TryAdd(fn.Name, i);
            }
            else
            {
                hasEventFlaggedNonEvent = true;
            }
        }

        // Fallback: allow lookup of any non-event function by name if not already mapped
        if (hasEventFlaggedNonEvent)
        {
            for (int i = 0; i < Functions.Length; i++)
            {
                FunctionDescriptor fn = Functions[i];
                if (hasEvents && eventMap.ContainsKey(fn.Name))
                {
                    continue;
                }

                created.TryAdd(fn.Name, i);
            }
        }

        Dictionary<string, int>? existing = Interlocked.CompareExchange(ref _engineFunctionNameMap, created, null);
        return existing ?? created;
    }

    internal IReadOnlyDictionary<string, EventFunctionGroup> GetEventGroupMap()
    {
        if (Linked is { } linked)
        {
            return linked.Game.GetEventGroupMap();
        }

        Dictionary<string, EventFunctionGroup>? map = Volatile.Read(ref _eventGroupMap);
        if (map is not null)
        {
            return map;
        }

        StringComparer funcCmp = (CompilerOptions.IgnoreCase && !CompilerOptions.CompatiFunctionNoIgnoreCase)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var created = new Dictionary<string, EventFunctionGroup>(EventGroups.Length, funcCmp);
        foreach (EventFunctionGroup grp in EventGroups)
        {
            created[grp.EventName] = grp;
        }

        Dictionary<string, EventFunctionGroup>? existing = Interlocked.CompareExchange(ref _eventGroupMap, created, null);
        return existing ?? created;
    }

    private FunctionLookupIndex GetFunctionLookupIndex()
    {
        FunctionLookupIndex? idx = Volatile.Read(ref _functionLookupIndex);
        if (idx is not null)
        {
            return idx;
        }

        var created = new FunctionLookupIndex(Functions);
        FunctionLookupIndex? existing = Interlocked.CompareExchange(ref _functionLookupIndex, created, null);
        return existing ?? created;
    }

    private sealed class FunctionLookupIndex
    {
        private readonly bool _isDenseById;
        private readonly Dictionary<int, FunctionDescriptor>? _byId;

        public FunctionLookupIndex(ImmutableArray<FunctionDescriptor> funcs)
        {
            bool dense = true;
            for (int i = 0; i < funcs.Length; i++)
            {
                if (funcs[i].FunctionId != i)
                {
                    dense = false;
                    break;
                }
            }

            _isDenseById = dense;
            if (!dense && funcs.Length > 0)
            {
                var map = new Dictionary<int, FunctionDescriptor>(funcs.Length);
                for (int i = 0; i < funcs.Length; i++)
                {
                    map[funcs[i].FunctionId] = funcs[i];
                }

                _byId = map;
            }
        }

        public bool TryGetById(BytecodeModule module, int functionId, out FunctionDescriptor? descriptor)
        {
            if (functionId < 0)
            {
                descriptor = null;
                return false;
            }

            if (_isDenseById)
            {
                ImmutableArray<FunctionDescriptor> funcs = module.Functions;
                if ((uint)functionId < (uint)funcs.Length)
                {
                    descriptor = funcs[functionId];
                    return true;
                }

                descriptor = null;
                return false;
            }

            if (_byId is not null && _byId.TryGetValue(functionId, out FunctionDescriptor? found))
            {
                descriptor = found;
                return true;
            }

            descriptor = null;
            return false;
        }
    }

    private StaticSlotIndex GetStaticSlotIndex()
    {
        StaticSlotIndex? idx = Volatile.Read(ref _staticSlotIndex);
        if (idx is not null)
        {
            return idx;
        }

        var created = new StaticSlotIndex(StaticVariables);
        StaticSlotIndex? existing = Interlocked.CompareExchange(ref _staticSlotIndex, created, null);
        return existing ?? created;
    }

    private sealed class StaticSlotIndex
    {
        private readonly bool _isDenseSequential;
        private readonly Dictionary<int, VariableSlotDescriptor>? _sparseBySlotId;
        private Dictionary<string, int>? _nameToSlot;

        public StaticSlotIndex(ImmutableArray<VariableSlotDescriptor> vars)
        {
            int maxId = -1;
            bool dense = true;
            for (int i = 0; i < vars.Length; i++)
            {
                int id = vars[i].SlotId;
                if (id != i)
                {
                    dense = false;
                }

                if (id > maxId)
                {
                    maxId = id;
                }
            }

            MaxSlotId = maxId;
            _isDenseSequential = dense;
            if (!dense && vars.Length > 0)
            {
                var map = new Dictionary<int, VariableSlotDescriptor>(vars.Length);
                for (int i = 0; i < vars.Length; i++)
                {
                    map[vars[i].SlotId] = vars[i];
                }

                _sparseBySlotId = map;
            }
        }

        public int MaxSlotId { get; }

        public bool HasNameToSlot => Volatile.Read(ref _nameToSlot) is not null;

        public VariableSlotDescriptor? TryGetBySlotId(BytecodeModule module, int slotId)
        {
            if (slotId < 0)
            {
                return null;
            }

            if (_isDenseSequential)
            {
                ImmutableArray<VariableSlotDescriptor> vars = module.StaticVariables;
                return (uint)slotId < (uint)vars.Length ? vars[slotId] : null;
            }

            return _sparseBySlotId is not null && _sparseBySlotId.TryGetValue(slotId, out VariableSlotDescriptor? desc)
                ? desc
                : null;
        }

        public Dictionary<string, int> GetNameToSlot(BytecodeModule module)
        {
            Dictionary<string, int>? map = Volatile.Read(ref _nameToSlot);
            if (map is not null)
            {
                return map;
            }

            StringComparer cmp = module.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            ImmutableArray<VariableSlotDescriptor> vars = module.StaticVariables;
            var created = new Dictionary<string, int>(vars.Length, cmp);
            for (int i = 0; i < vars.Length; i++)
            {
                VariableSlotDescriptor d = vars[i];
                created.TryAdd(d.Name, d.SlotId);
            }

            Dictionary<string, int>? existing = Interlocked.CompareExchange(ref _nameToSlot, created, null);
            return existing ?? created;
        }
    }
}
