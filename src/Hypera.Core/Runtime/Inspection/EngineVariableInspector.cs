using Hypera.Localization;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Data;

namespace Hypera.Runtime.Inspection;

/// <summary>
/// Core live variable inspector and editor for an <see cref="EmueraEngine"/> instance.
/// Provides non-materializing enumeration of globals, character arrays (<c>CHARADATA</c>), active call-frame locals,
/// and function-static slots, CSV/ERD semantic label lookup, and Undo-guarded live writes.
/// </summary>
public static class EngineVariableInspector
{
    private const int DefaultNonDefaultCap = 10_000;

    /// <summary>
    /// Lists all live characters currently present in the engine's <see cref="CharacterStore"/>.
    /// </summary>
    public static IReadOnlyList<CharacterRosterEntry> GetCharacters(EmueraEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CharacterStore? chars = engine.FastCharacters;
        VariableStore? vars = engine.FastVariables;
        if (chars is null || chars.Count == 0)
        {
            return [];
        }

        long targetIdx = vars is not null && vars.TargetSlotId >= 0 ? vars.GetInt0D(vars.TargetSlotId) : -1L;
        long masterIdx = vars is not null && vars.MasterSlotId >= 0 ? vars.GetInt0D(vars.MasterSlotId) : -1L;
        long assiIdx = vars is not null && vars.AssiSlotId >= 0 ? vars.GetInt0D(vars.AssiSlotId) : -1L;

        var list = new List<CharacterRosterEntry>(chars.Count);
        for (int i = 0; i < chars.Count; i++)
        {
            long no = chars.GetCharacterNo(i);
            string name = chars.NameSlotId >= 0 ? chars.GetStr0D(i, chars.NameSlotId) : string.Empty;
            string callName = chars.CallNameSlotId >= 0 ? chars.GetStr0D(i, chars.CallNameSlotId) : string.Empty;
            list.Add(new CharacterRosterEntry(
                Index: i,
                No: no,
                Name: name,
                CallName: callName,
                IsTarget: i == targetIdx,
                IsMaster: i == masterIdx,
                IsAssi: i == assiIdx));
        }

        return list;
    }

    /// <summary>
    /// Lists inspectable variables in the requested scope without forcing full allocation of untouched sparse arrays.
    /// </summary>
    public static IReadOnlyList<VariableSummaryEntry> ListVariables(
        EmueraEngine engine,
        VariableInspectorScope? scopeFilter = null,
        string? search = null,
        int? characterIndex = null,
        bool includeReadOnly = false,
        bool nonDefaultOnly = false)
    {
        ArgumentNullException.ThrowIfNull(engine);
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return [];
        }

        string needle = search?.Trim() ?? string.Empty;
        var results = new List<VariableSummaryEntry>();

        if (!scopeFilter.HasValue || scopeFilter.Value == VariableInspectorScope.Global)
        {
            CollectGlobalVariables(engine, vars, needle, includeReadOnly, nonDefaultOnly, results);
        }

        if (!scopeFilter.HasValue || scopeFilter.Value == VariableInspectorScope.Character)
        {
            CollectCharacterVariables(engine, vars, needle, characterIndex, nonDefaultOnly, results);
        }

        if (!scopeFilter.HasValue || scopeFilter.Value == VariableInspectorScope.FunctionLocal)
        {
            CollectFunctionLocalVariables(engine, needle, includeReadOnly, nonDefaultOnly, results);
        }

        if (!scopeFilter.HasValue || scopeFilter.Value == VariableInspectorScope.FunctionStatic)
        {
            CollectFunctionStaticVariables(engine, vars, needle, includeReadOnly, nonDefaultOnly, results);
        }

        results.Sort(static (a, b) =>
        {
            int sc = a.Scope.CompareTo(b.Scope);
            if (sc != 0) return sc;
            int nc = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return nc != 0 ? nc : string.Compare(a.FunctionName, b.FunctionName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    /// <summary>
    /// Inspects a paginated slice of elements inside a specific variable, enriching each cell with CSV/ERD labels.
    /// </summary>
    public static VariableElementsPage? InspectVariable(
        EmueraEngine engine,
        string variableName,
        VariableInspectorScope scope = VariableInspectorScope.Global,
        int? characterIndex = null,
        string? functionName = null,
        bool nonDefaultOnly = false,
        string? filter = null,
        int offset = 0,
        int limit = 200)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return null;
        }

        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 2000);
        string trimmedName = variableName.Trim();
        string needle = filter?.Trim() ?? string.Empty;

        return scope switch
        {
            VariableInspectorScope.Global => InspectGlobalOrStaticVariable(engine, trimmedName, VariableInspectorScope.Global, nonDefaultOnly, needle, offset, limit),
            VariableInspectorScope.FunctionStatic => InspectGlobalOrStaticVariable(engine, BuildStaticLookupName(trimmedName, functionName), VariableInspectorScope.FunctionStatic, nonDefaultOnly, needle, offset, limit),
            VariableInspectorScope.Character => InspectCharacterVariable(engine, trimmedName, characterIndex, nonDefaultOnly, needle, offset, limit),
            VariableInspectorScope.FunctionLocal => InspectFunctionLocalVariable(engine, trimmedName, functionName, nonDefaultOnly, needle, offset, limit),
            _ => null,
        };
    }

    /// <summary>
    /// Performs a validated, Undo-guarded live mutation on a scalar or indexed variable element.
    /// </summary>
    public static VariableMutationResult TrySetValue(
        EmueraEngine engine,
        VariableInspectorScope scope,
        string variableName,
        ReadOnlySpan<int> indices,
        string rawValue,
        int? characterIndex = null,
        string? functionName = null,
        bool captureUndoCheckpoint = true)
    {
        using var language = EngineText.Use(engine?.Language, engine?.Module);
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_empty_name"), null, null, false);
        }

        string trimmedName = variableName.Trim();
        rawValue ??= string.Empty;

        try
        {
            return scope switch
            {
                VariableInspectorScope.Global => TrySetGlobalOrStatic(engine, trimmedName, indices, rawValue, captureUndoCheckpoint),
                VariableInspectorScope.FunctionStatic => TrySetGlobalOrStatic(engine, BuildStaticLookupName(trimmedName, functionName), indices, rawValue, captureUndoCheckpoint),
                VariableInspectorScope.Character => TrySetCharacterValue(engine, trimmedName, characterIndex, indices, rawValue, captureUndoCheckpoint),
                VariableInspectorScope.FunctionLocal => TrySetFunctionLocalValue(engine, trimmedName, functionName, indices, rawValue, captureUndoCheckpoint),
                _ => new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_scope", scope), null, null, false),
            };
        }
        catch (Exception ex)
        {
            return new VariableMutationResult(false, ex.Message, null, null, false);
        }
    }

    /// <summary>
    /// Resolves a human-readable CSV/ERD semantic label for a variable element without allocating untouched slots.
    /// </summary>
    public static string? ResolveSemanticLabel(EmueraEngine engine, string variableName, int index, int dimension = 1)
    {
        ArgumentNullException.ThrowIfNull(engine);
        VariableStore? vars = engine.FastVariables;
        if (vars is null || string.IsNullOrWhiteSpace(variableName) || index < 0)
        {
            return null;
        }

        string upper = variableName.Trim().ToUpperInvariant();
        int dim1Based = dimension <= 0 ? 1 : dimension;

        // 1. Explicit ERD definition (zero allocation)
        if (vars.ErdIndexToName.TryGetValue((upper, dim1Based), out Dictionary<long, string>? erdRev) &&
            erdRev.TryGetValue(index, out string? erdLabel) &&
            !string.IsNullOrEmpty(erdLabel))
        {
            return erdLabel;
        }

        // 2. CDFLAG dim1/dim2 special tables
        if (string.Equals(upper, "CDFLAG", StringComparison.Ordinal))
        {
            string cdTable = dim1Based == 2 ? "CDFLAGNAME2" : "CDFLAGNAME1";
            if (TryLookupCsvTable(vars, cdTable, index, out string? cdLabel))
            {
                return cdLabel;
            }
        }

        // 3. RELATION -> Chara template name
        if (string.Equals(upper, "RELATION", StringComparison.Ordinal) &&
            vars.Characters.Templates.TryGetValue(index, out CharacterTemplate? tmpl))
        {
            if (!string.IsNullOrEmpty(tmpl.Name)) return tmpl.Name;
            if (!string.IsNullOrEmpty(tmpl.CallName)) return tmpl.CallName;
        }

        // 4. Built-in associated CSV *NAME table (look up metadata without materializing slot)
        string? assocTable = ResolveAssociatedCsvTableName(vars, upper);
        if (!string.IsNullOrEmpty(assocTable) &&
            !string.Equals(assocTable, "STR", StringComparison.OrdinalIgnoreCase))
        {
            string normalized = assocTable.EndsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
                                assocTable.EndsWith("NAME1", StringComparison.OrdinalIgnoreCase) ||
                                assocTable.EndsWith("NAME2", StringComparison.OrdinalIgnoreCase)
                ? assocTable.ToUpperInvariant()
                : assocTable.ToUpperInvariant() + "NAME";

            if (TryLookupCsvTable(vars, normalized, index, out string? csvLabel))
            {
                return csvLabel;
            }

            if (!string.Equals(assocTable, normalized, StringComparison.OrdinalIgnoreCase) &&
                TryLookupCsvTable(vars, assocTable.ToUpperInvariant(), index, out string? directLabel))
            {
                return directLabel;
            }
        }

        return null;
    }

    internal static string FormatCoordinateDisplay(
        VariableInspectorScope scope,
        string variableName,
        int? characterIndex,
        string? functionName,
        int rank,
        ReadOnlySpan<int> indices)
    {
        var sb = new StringBuilder(32);
        if (scope == VariableInspectorScope.FunctionLocal && !string.IsNullOrEmpty(functionName))
        {
            sb.Append('@').Append(functionName).Append("::").Append(variableName);
        }
        else
        {
            sb.Append(variableName);
        }

        if (scope == VariableInspectorScope.Character && characterIndex.HasValue)
        {
            sb.Append(':').Append(characterIndex.Value.ToString(CultureInfo.InvariantCulture));
        }

        for (int i = 0; i < rank && i < indices.Length; i++)
        {
            sb.Append(':').Append(indices[i].ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    internal static string FormatCharacterLabel(CharacterStore chars, int characterIndex)
    {
        if ((uint)characterIndex >= (uint)chars.Count)
        {
            return $"#{characterIndex}";
        }

        long no = chars.GetCharacterNo(characterIndex);
        string name = chars.NameSlotId >= 0 ? chars.GetStr0D(characterIndex, chars.NameSlotId) : string.Empty;
        string callName = chars.CallNameSlotId >= 0 ? chars.GetStr0D(characterIndex, chars.CallNameSlotId) : string.Empty;
        string display = !string.IsNullOrWhiteSpace(callName) ? callName : name;
        return string.IsNullOrWhiteSpace(display)
            ? $"[{characterIndex}] NO.{no}"
            : $"[{characterIndex}] {display} (NO.{no})";
    }

    internal static int[] UnflattenIndices(int flat, int rank, int dim0, int dim1, int dim2)
    {
        return rank switch
        {
            <= 0 => [],
            1 => [flat],
            2 => [flat / Math.Max(1, dim1), flat % Math.Max(1, dim1)],
            _ =>
            [
                flat / Math.Max(1, dim1 * dim2),
                (flat / Math.Max(1, dim2)) % Math.Max(1, dim1),
                flat % Math.Max(1, dim2),
            ],
        };
    }

    internal static bool TryFlattenIndices(ReadOnlySpan<int> indices, int rank, int dim0, int dim1, int dim2, out int flat, out string? error)
    {
        flat = 0;
        error = null;
        if (rank <= 0)
        {
            if (indices.Length == 0 || (indices.Length == 1 && indices[0] == 0))
            {
                return true;
            }

            error = EngineText.Of("diag.runtime.inspector_scalar");
            return false;
        }

        if (indices.Length == 0)
        {
            // Emuera convention: omitting subscripts on an array variable addresses index [0, ...].
            flat = 0;
            return true;
        }

        if (indices.Length != rank)
        {
            error = EngineText.Of("diag.runtime.inspector_subscript_count", rank, indices.Length);
            return false;
        }

        if (rank == 1)
        {
            if ((uint)indices[0] >= (uint)dim0)
            {
                error = EngineText.Of("diag.runtime.inspector_range1", indices[0], dim0 - 1);
                return false;
            }

            flat = indices[0];
            return true;
        }

        if (rank == 2)
        {
            if ((uint)indices[0] >= (uint)dim0 || (uint)indices[1] >= (uint)dim1)
            {
                error = EngineText.Of("diag.runtime.inspector_range2", indices[0], indices[1], dim0, dim1);
                return false;
            }

            flat = (indices[0] * dim1) + indices[1];
            return true;
        }

        if ((uint)indices[0] >= (uint)dim0 || (uint)indices[1] >= (uint)dim1 || (uint)indices[2] >= (uint)dim2)
        {
            error = EngineText.Of("diag.runtime.inspector_range3", indices[0], indices[1], indices[2], dim0, dim1, dim2);
            return false;
        }

        flat = (((indices[0] * dim1) + indices[1]) * dim2) + indices[2];
        return true;
    }

    internal static bool TryParseIntValue(string raw, out long value)
    {
        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        return long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    internal static bool TryParseRealValue(string raw, out double value)
    {
        if (double.TryParse(raw.AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            return true;
        }

        value = 0.0;
        return false;
    }

    internal static string FormatNumericValue(VariableValueKind kind, long rawBits)
    {
        if (kind == VariableValueKind.Real)
        {
            return BitConverter.Int64BitsToDouble(rawBits).ToString("G", CultureInfo.InvariantCulture);
        }

        return rawBits.ToString(CultureInfo.InvariantCulture);
    }

    // =========================================================================
    // Scope Collection Helpers (Zero-Materialization Fast Path)
    // =========================================================================

    private static void CollectGlobalVariables(
        EmueraEngine engine,
        VariableStore vars,
        string needle,
        bool includeReadOnly,
        bool nonDefaultOnly,
        List<VariableSummaryEntry> results)
    {
        var seenSlotIds = new HashSet<int>();
        BytecodeModule? module = vars.BoundModule;

        if (module is not null)
        {
            foreach (VariableSlotDescriptor desc in module.StaticVariables)
            {
                if (desc.SlotId < 0 || desc.IsCharaData || desc.Scope == VariableScopeKind.FunctionStatic ||
                    desc.Name.Contains('@', StringComparison.Ordinal))
                {
                    continue;
                }

                if (!seenSlotIds.Add(desc.SlotId))
                {
                    continue;
                }

                VariableSummaryEntry? entry = BuildGlobalSummary(engine, vars, desc.SlotId, desc, VariableInspectorScope.Global, null, includeReadOnly);
                if (entry is not null && MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
                {
                    results.Add(entry);
                }
            }
        }

        foreach ((string name, int slotId) in vars.LocalNameToSlot)
        {
            if (name.Contains('@', StringComparison.Ordinal) || !seenSlotIds.Add(slotId))
            {
                continue;
            }

            VariableSlotStorage? mat = vars.TryGetMaterializedSlot(slotId);
            if (mat is null || mat.IsCharaData || mat.Scope == VariableScopeKind.FunctionStatic)
            {
                continue;
            }

            VariableSummaryEntry? entry = BuildSummaryFromMaterializedSlot(mat, VariableInspectorScope.Global, null, includeReadOnly);
            if (entry is not null && MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
            {
                results.Add(entry);
            }
        }
    }

    private static void CollectCharacterVariables(
        EmueraEngine engine,
        VariableStore vars,
        string needle,
        int? characterIndex,
        bool nonDefaultOnly,
        List<VariableSummaryEntry> results)
    {
        CharacterStore chars = vars.Characters;
        int resolvedChara = ResolveCharacterIndex(vars, characterIndex);

        foreach (CharacterSlotSchema schema in chars.IntSlotSchemas)
        {
            VariableSummaryEntry entry = BuildCharacterSummary(chars, schema, resolvedChara);
            if (MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
            {
                results.Add(entry);
            }
        }

        foreach (CharacterSlotSchema schema in chars.StrSlotSchemas)
        {
            VariableSummaryEntry entry = BuildCharacterSummary(chars, schema, resolvedChara);
            if (MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
            {
                results.Add(entry);
            }
        }
    }

    private static void CollectFunctionLocalVariables(
        EmueraEngine engine,
        string needle,
        bool includeReadOnly,
        bool nonDefaultOnly,
        List<VariableSummaryEntry> results)
    {
        IReadOnlyList<CallFrame> stack = engine.CallStack;
        if (stack.Count == 0)
        {
            return;
        }

        for (int f = stack.Count - 1; f >= 0; f--)
        {
            CallFrame frame = stack[f];
            FrameLocalStorage[] locals = frame.LocalSlots;
            for (int i = 0; i < locals.Length; i++)
            {
                FrameLocalStorage loc = locals[i];
                if (loc is null || string.IsNullOrEmpty(loc.Name))
                {
                    continue;
                }

                if (loc.Scope == VariableScopeKind.Reference && !loc.IsBoundRef)
                {
                    continue;
                }

                VariableSummaryEntry entry = BuildFrameLocalSummary(frame.FunctionName, loc);
                if (!includeReadOnly && entry.IsReadOnly)
                {
                    continue;
                }

                if (MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
                {
                    results.Add(entry);
                }
            }
        }
    }

    private static void CollectFunctionStaticVariables(
        EmueraEngine engine,
        VariableStore vars,
        string needle,
        bool includeReadOnly,
        bool nonDefaultOnly,
        List<VariableSummaryEntry> results)
    {
        var seenSlotIds = new HashSet<int>();
        BytecodeModule? module = vars.BoundModule;

        if (module is not null)
        {
            foreach (VariableSlotDescriptor desc in module.StaticVariables)
            {
                if (desc.SlotId < 0 || desc.IsCharaData)
                {
                    continue;
                }

                if (desc.Scope != VariableScopeKind.FunctionStatic && !desc.Name.Contains('@', StringComparison.Ordinal))
                {
                    continue;
                }

                if (!seenSlotIds.Add(desc.SlotId))
                {
                    continue;
                }

                string? fnName = ExtractFunctionSuffix(desc.Name);
                VariableSummaryEntry? entry = BuildGlobalSummary(engine, vars, desc.SlotId, desc, VariableInspectorScope.FunctionStatic, fnName, includeReadOnly);
                if (entry is not null && MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
                {
                    results.Add(entry);
                }
            }
        }

        foreach ((string name, int slotId) in vars.LocalNameToSlot)
        {
            if (!name.Contains('@', StringComparison.Ordinal) || !seenSlotIds.Add(slotId))
            {
                continue;
            }

            VariableSlotStorage? mat = vars.TryGetMaterializedSlot(slotId);
            if (mat is null || mat.IsCharaData)
            {
                continue;
            }

            string? fnName = ExtractFunctionSuffix(mat.Name);
            VariableSummaryEntry? entry = BuildSummaryFromMaterializedSlot(mat, VariableInspectorScope.FunctionStatic, fnName, includeReadOnly);
            if (entry is not null && MatchesSummaryFilter(engine, entry, needle, nonDefaultOnly))
            {
                results.Add(entry);
            }
        }
    }

    private static VariableSummaryEntry? BuildGlobalSummary(
        EmueraEngine engine,
        VariableStore vars,
        int slotId,
        VariableSlotDescriptor desc,
        VariableInspectorScope scope,
        string? functionName,
        bool includeReadOnly)
    {
        VariableSlotStorage? mat = vars.TryGetMaterializedSlot(slotId);
        if (mat is not null)
        {
            return BuildSummaryFromMaterializedSlot(mat, scope, functionName, includeReadOnly);
        }

        BuiltinVariableSpec? builtinSpec = null;
        if (!desc.IsGameDefined)
        {
            BuiltinVariableCatalog.TryGet(desc.Name, ignoreCase: true, out builtinSpec);
        }

        bool isCalc = builtinSpec is { IsCalc: true };
        bool isReadOnly = desc.IsConst || (builtinSpec?.IsReadOnly ?? false) || isCalc;
        if (!includeReadOnly && isReadOnly)
        {
            return null;
        }

        int[] dims = desc.Dimensions.IsDefaultOrEmpty ? [] : [.. desc.Dimensions];
        int rank = dims.Length;
        int total = ComputeTotalLength(dims);
        int nonDef = CountDescriptorDefaults(desc);
        string? preview = null;
        if (rank == 0 || (rank == 1 && total >= 1 && !isCalc))
        {
            preview = desc.ValueKind == VariableValueKind.Str
                ? (!desc.DefaultStrValues.IsDefaultOrEmpty ? desc.DefaultStrValues[0] ?? string.Empty : string.Empty)
                : FormatNumericValue(desc.ValueKind, !desc.DefaultIntValues.IsDefaultOrEmpty ? desc.DefaultIntValues[0] : 0L);
        }
        else if (isCalc)
        {
            preview = TryReadCalcPreview(vars, slotId, desc.ValueKind);
        }

        return new VariableSummaryEntry(
            Name: desc.Name,
            Scope: scope,
            ValueKind: desc.ValueKind,
            Rank: rank,
            Dimensions: dims,
            TotalLength: total,
            IsReadOnly: isReadOnly,
            IsConst: desc.IsConst,
            IsCharaData: false,
            IsSavedata: desc.IsSavedata,
            IsGlobal: desc.IsGlobal,
            NonDefaultCount: nonDef,
            PreviewValue: preview,
            FunctionName: functionName);
    }

    private static VariableSummaryEntry? BuildSummaryFromMaterializedSlot(
        VariableSlotStorage slot,
        VariableInspectorScope scope,
        string? functionName,
        bool includeReadOnly)
    {
        bool isReadOnly = slot.IsConst || slot.IsReadOnly || slot.CalcKind != BuiltinCalcKind.None;
        if (!includeReadOnly && isReadOnly)
        {
            return null;
        }

        int[] dims = ExtractDimensions(slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2);
        int nonDef = slot.CalcKind == BuiltinCalcKind.None
            ? slot.CountNonDefaultElements(DefaultNonDefaultCap)
            : 0;

        string? preview = null;
        if ((slot.Rank == 0 || (slot.Rank == 1 && slot.TotalLength >= 1)) && slot.CalcKind == BuiltinCalcKind.None)
        {
            preview = slot.ValueKind == VariableValueKind.Str
                ? slot.ReadStrFlat(0)
                : FormatNumericValue(slot.ValueKind, slot.ReadIntFlat(0));
        }

        return new VariableSummaryEntry(
            Name: slot.Name,
            Scope: scope,
            ValueKind: slot.ValueKind,
            Rank: slot.Rank,
            Dimensions: dims,
            TotalLength: slot.TotalLength,
            IsReadOnly: isReadOnly,
            IsConst: slot.IsConst,
            IsCharaData: false,
            IsSavedata: slot.IsSavedata,
            IsGlobal: slot.IsGlobal,
            NonDefaultCount: nonDef,
            PreviewValue: preview,
            FunctionName: functionName);
    }

    private static VariableSummaryEntry BuildCharacterSummary(CharacterStore chars, CharacterSlotSchema schema, int resolvedChara)
    {
        int[] dims = ExtractDimensions(schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
        int nonDef = resolvedChara >= 0 ? chars.CountNonDefaultElements(resolvedChara, schema, DefaultNonDefaultCap) : 0;
        string? preview = null;
        if (resolvedChara >= 0 && (schema.SubRank == 0 || (schema.SubRank == 1 && schema.TotalLength >= 1)))
        {
            preview = schema.ValueKind == VariableValueKind.Str
                ? chars.ReadFlatStrNoAlloc(resolvedChara, schema, 0)
                : FormatNumericValue(schema.ValueKind, chars.ReadFlatIntNoAlloc(resolvedChara, schema, 0));
        }

        return new VariableSummaryEntry(
            Name: schema.Name,
            Scope: VariableInspectorScope.Character,
            ValueKind: schema.ValueKind,
            Rank: schema.SubRank,
            Dimensions: dims,
            TotalLength: schema.TotalLength,
            IsReadOnly: false,
            IsConst: false,
            IsCharaData: true,
            IsSavedata: schema.IsSavedata,
            IsGlobal: false,
            NonDefaultCount: nonDef,
            PreviewValue: preview,
            FunctionName: null);
    }

    private static VariableSummaryEntry BuildFrameLocalSummary(string functionName, FrameLocalStorage loc)
    {
        int[] dims = ExtractDimensions(loc.Rank, loc.Dim0, loc.Dim1, loc.Dim2);
        int nonDef = CountFrameLocalNonDefault(loc);
        string? preview = null;
        if (loc.Rank == 0 || (loc.Rank == 1 && loc.TotalLength >= 1))
        {
            preview = loc.ValueKind == VariableValueKind.Str
                ? ReadFrameLocalStr(loc, 0)
                : FormatNumericValue(loc.ValueKind, ReadFrameLocalInt(loc, 0));
        }

        return new VariableSummaryEntry(
            Name: loc.Name,
            Scope: VariableInspectorScope.FunctionLocal,
            ValueKind: loc.ValueKind,
            Rank: loc.Rank,
            Dimensions: dims,
            TotalLength: loc.TotalLength,
            IsReadOnly: false,
            IsConst: false,
            IsCharaData: false,
            IsSavedata: false,
            IsGlobal: false,
            NonDefaultCount: nonDef,
            PreviewValue: preview,
            FunctionName: functionName);
    }

    private static bool MatchesSummaryFilter(EmueraEngine engine, VariableSummaryEntry entry, string needle, bool nonDefaultOnly)
    {
        if (nonDefaultOnly && entry.NonDefaultCount <= 0)
        {
            return false;
        }

        if (string.IsNullOrEmpty(needle))
        {
            return true;
        }

        if (entry.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(entry.FunctionName) && entry.FunctionName.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Also match against associated CSV/ERD semantic label names (e.g. searching "体力" finds BASE / MAXBASE)
        if (entry.Rank >= 1 && HasMatchingSemanticLabel(engine, entry.Name, needle))
        {
            return true;
        }

        return false;
    }

    private static bool HasMatchingSemanticLabel(EmueraEngine engine, string variableName, string needle)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return false;
        }

        string upper = variableName.ToUpperInvariant();
        if (vars.ErdIndexToName.TryGetValue((upper, 1), out Dictionary<long, string>? erdRev))
        {
            foreach (string lbl in erdRev.Values)
            {
                if (!string.IsNullOrEmpty(lbl) && lbl.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string? assocTable = ResolveAssociatedCsvTableName(vars, upper);
        if (!string.IsNullOrEmpty(assocTable) && !string.Equals(assocTable, "STR", StringComparison.OrdinalIgnoreCase))
        {
            string normalized = assocTable.EndsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
                                assocTable.EndsWith("NAME1", StringComparison.OrdinalIgnoreCase) ||
                                assocTable.EndsWith("NAME2", StringComparison.OrdinalIgnoreCase)
                ? assocTable.ToUpperInvariant()
                : assocTable.ToUpperInvariant() + "NAME";
            if (vars.CsvNameTables.TryGetValue(normalized, out CsvNameTable? table))
            {
                ReadOnlySpan<string> names = table.TrimmedNames;
                for (int i = 0; i < names.Length; i++)
                {
                    if (!string.IsNullOrEmpty(names[i]) && names[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // =========================================================================
    // Element Pagination Inspection
    // =========================================================================

    private static VariableElementsPage? InspectGlobalOrStaticVariable(
        EmueraEngine engine,
        string lookupName,
        VariableInspectorScope scope,
        bool nonDefaultOnly,
        string needle,
        int offset,
        int limit)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null || !vars.TryResolveExistingSlot(lookupName, out int slotId))
        {
            return null;
        }

        VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
        if (slot.IsCharaData)
        {
            return null;
        }

        string? fnName = scope == VariableInspectorScope.FunctionStatic ? ExtractFunctionSuffix(slot.Name) : null;
        VariableSummaryEntry summary = BuildSummaryFromMaterializedSlot(slot, scope, fnName, includeReadOnly: true)!;
        bool isReadOnly = summary.IsReadOnly;

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            string calcVal = TryReadCalcPreview(vars, slotId, slot.ValueKind) ?? string.Empty;
            var single = new VariableElementEntry(
                Scope: scope,
                VariableName: slot.Name,
                ValueKind: slot.ValueKind,
                CharacterIndex: null,
                CharacterLabel: null,
                FunctionName: fnName,
                Indices: [],
                CoordinateDisplay: slot.Name,
                SemanticLabel: null,
                FormattedValue: calcVal,
                IntValue: slot.ValueKind == VariableValueKind.Int && long.TryParse(calcVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv) ? iv : null,
                RealValue: slot.ValueKind == VariableValueKind.Real && double.TryParse(calcVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double rv) ? rv : null,
                StrValue: slot.ValueKind == VariableValueKind.Str ? calcVal : null,
                IsReadOnly: true);
            return new VariableElementsPage(summary, 1, 0, limit, [single]);
        }

        if (slot.Rank == 0)
        {
            VariableElementEntry elem = BuildGlobalSlotElement(engine, slot, scope, fnName, flat: 0, isReadOnly);
            bool include = (!nonDefaultOnly || !IsElementDefault(elem)) && MatchesElementFilter(elem, needle);
            return include
                ? new VariableElementsPage(summary, 1, 0, limit, offset == 0 ? [elem] : [])
                : new VariableElementsPage(summary, 0, offset, limit, []);
        }

        // Fast path: non-default-only without filter -> sparse index enumeration
        if (nonDefaultOnly && string.IsNullOrEmpty(needle))
        {
            var sparse = new List<int>();
            slot.CollectNonDefaultFlatIndices(sparse, Math.Min(slot.TotalLength, offset + limit + 1000));
            int total = sparse.Count < offset + limit + 1000
                ? sparse.Count
                : slot.CountNonDefaultElements(DefaultNonDefaultCap);
            var page = new List<VariableElementEntry>(Math.Min(limit, Math.Max(0, sparse.Count - offset)));
            for (int i = offset; i < sparse.Count && page.Count < limit; i++)
            {
                page.Add(BuildGlobalSlotElement(engine, slot, scope, fnName, sparse[i], isReadOnly));
            }

            return new VariableElementsPage(summary, total, offset, limit, page);
        }

        // General path: iterate candidate flat indices with filtering
        if (nonDefaultOnly)
        {
            var sparse = new List<int>();
            slot.CollectNonDefaultFlatIndices(sparse, DefaultNonDefaultCap);
            return PaginateFilteredFlatIndices(
                summary,
                sparse,
                flat => BuildGlobalSlotElement(engine, slot, scope, fnName, flat, isReadOnly),
                needle,
                offset,
                limit);
        }

        if (string.IsNullOrEmpty(needle))
        {
            int end = Math.Min(slot.TotalLength, offset + limit);
            var page = new List<VariableElementEntry>(Math.Max(0, end - offset));
            for (int flat = offset; flat < end; flat++)
            {
                page.Add(BuildGlobalSlotElement(engine, slot, scope, fnName, flat, isReadOnly));
            }

            return new VariableElementsPage(summary, slot.TotalLength, offset, limit, page);
        }

        return PaginateFilteredRange(
            summary,
            slot.TotalLength,
            flat => BuildGlobalSlotElement(engine, slot, scope, fnName, flat, isReadOnly),
            needle,
            offset,
            limit);
    }

    private static VariableElementsPage? InspectCharacterVariable(
        EmueraEngine engine,
        string variableName,
        int? characterIndex,
        bool nonDefaultOnly,
        string needle,
        int offset,
        int limit)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return null;
        }

        CharacterStore chars = vars.Characters;
        int resolvedChara = ResolveCharacterIndex(vars, characterIndex);
        if (resolvedChara < 0)
        {
            return null;
        }

        CharacterSlotSchema? schema = FindCharacterSchema(chars, variableName);
        if (schema is null)
        {
            return null;
        }

        string charaLabel = FormatCharacterLabel(chars, resolvedChara);
        VariableSummaryEntry summary = BuildCharacterSummary(chars, schema, resolvedChara);

        if (schema.SubRank == 0)
        {
            VariableElementEntry elem = BuildCharacterElement(engine, chars, resolvedChara, charaLabel, schema, flat: 0);
            bool include = (!nonDefaultOnly || !IsElementDefault(elem)) && MatchesElementFilter(elem, needle);
            return include
                ? new VariableElementsPage(summary, 1, 0, limit, offset == 0 ? [elem] : [])
                : new VariableElementsPage(summary, 0, offset, limit, []);
        }

        if (nonDefaultOnly && string.IsNullOrEmpty(needle))
        {
            var sparse = new List<int>();
            chars.CollectNonDefaultFlatIndices(resolvedChara, schema, sparse, Math.Min(schema.TotalLength, offset + limit + 1000));
            int total = sparse.Count < offset + limit + 1000
                ? sparse.Count
                : chars.CountNonDefaultElements(resolvedChara, schema, DefaultNonDefaultCap);
            var page = new List<VariableElementEntry>(Math.Min(limit, Math.Max(0, sparse.Count - offset)));
            for (int i = offset; i < sparse.Count && page.Count < limit; i++)
            {
                page.Add(BuildCharacterElement(engine, chars, resolvedChara, charaLabel, schema, sparse[i]));
            }

            return new VariableElementsPage(summary, total, offset, limit, page);
        }

        if (nonDefaultOnly)
        {
            var sparse = new List<int>();
            chars.CollectNonDefaultFlatIndices(resolvedChara, schema, sparse, DefaultNonDefaultCap);
            return PaginateFilteredFlatIndices(
                summary,
                sparse,
                flat => BuildCharacterElement(engine, chars, resolvedChara, charaLabel, schema, flat),
                needle,
                offset,
                limit);
        }

        if (string.IsNullOrEmpty(needle))
        {
            int end = Math.Min(schema.TotalLength, offset + limit);
            var page = new List<VariableElementEntry>(Math.Max(0, end - offset));
            for (int flat = offset; flat < end; flat++)
            {
                page.Add(BuildCharacterElement(engine, chars, resolvedChara, charaLabel, schema, flat));
            }

            return new VariableElementsPage(summary, schema.TotalLength, offset, limit, page);
        }

        return PaginateFilteredRange(
            summary,
            schema.TotalLength,
            flat => BuildCharacterElement(engine, chars, resolvedChara, charaLabel, schema, flat),
            needle,
            offset,
            limit);
    }

    private static VariableElementsPage? InspectFunctionLocalVariable(
        EmueraEngine engine,
        string variableName,
        string? functionName,
        bool nonDefaultOnly,
        string needle,
        int offset,
        int limit)
    {
        if (!TryResolveFrameLocal(engine, variableName, functionName, out CallFrame? frame, out FrameLocalStorage? loc) ||
            frame is null || loc is null)
        {
            return null;
        }

        VariableSummaryEntry summary = BuildFrameLocalSummary(frame.FunctionName, loc);
        if (loc.Rank == 0)
        {
            VariableElementEntry elem = BuildFrameLocalElement(frame.FunctionName, loc, 0);
            bool include = (!nonDefaultOnly || !IsElementDefault(elem)) && MatchesElementFilter(elem, needle);
            return include
                ? new VariableElementsPage(summary, 1, 0, limit, offset == 0 ? [elem] : [])
                : new VariableElementsPage(summary, 0, offset, limit, []);
        }

        var matching = new List<VariableElementEntry>();
        int totalMatched = 0;
        for (int flat = 0; flat < loc.TotalLength; flat++)
        {
            VariableElementEntry elem = BuildFrameLocalElement(frame.FunctionName, loc, flat);
            if (nonDefaultOnly && IsElementDefault(elem)) continue;
            if (!MatchesElementFilter(elem, needle)) continue;
            if (totalMatched >= offset && matching.Count < limit)
            {
                matching.Add(elem);
            }

            totalMatched++;
        }

        return new VariableElementsPage(summary, totalMatched, offset, limit, matching);
    }

    // =========================================================================
    // Write / Mutation Implementation
    // =========================================================================

    private static VariableMutationResult TrySetGlobalOrStatic(
        EmueraEngine engine,
        string lookupName,
        ReadOnlySpan<int> indices,
        string rawValue,
        bool captureUndoCheckpoint)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_no_store"), null, null, false);
        }

        if (!vars.TryResolveExistingSlot(lookupName, out int slotId))
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_not_found", lookupName), null, null, false);
        }

        VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
        if (slot.IsCharaData)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_character_scope", slot.Name), null, null, false);
        }

        if (slot.IsConst || slot.IsReadOnly || slot.CalcKind != BuiltinCalcKind.None)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_read_only", slot.Name), null, null, false);
        }

        if (!TryFlattenIndices(indices, slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2, out int flat, out string? indexErr))
        {
            return new VariableMutationResult(false, indexErr, null, null, false);
        }

        string prev;
        string next;
        bool undoCaptured = false;

        if (slot.ValueKind == VariableValueKind.Str)
        {
            prev = slot.ReadStrFlat(flat);
            next = rawValue;
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            slot.WriteStrFlat(flat, next);
        }
        else if (slot.ValueKind == VariableValueKind.Real)
        {
            if (!TryParseRealValue(rawValue, out double parsedReal))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_real", rawValue), null, null, false);
            }

            prev = FormatNumericValue(VariableValueKind.Real, slot.ReadIntFlat(flat));
            next = parsedReal.ToString("G", CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            slot.WriteIntFlat(flat, BitConverter.DoubleToInt64Bits(parsedReal));
        }
        else
        {
            if (!TryParseIntValue(rawValue, out long parsedInt))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_integer", rawValue), null, null, false);
            }

            prev = slot.ReadIntFlat(flat).ToString(CultureInfo.InvariantCulture);
            next = parsedInt.ToString(CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            slot.WriteIntFlat(flat, parsedInt);
        }

        string coord = FormatCoordinateDisplay(VariableInspectorScope.Global, slot.Name, null, null, slot.Rank, indices);
        engine.RecordDiagnostic("INSPECT", $"Edited {coord}: '{prev}' -> '{next}'", includeCallerLocation: false);
        return new VariableMutationResult(true, null, prev, next, undoCaptured);
    }

    private static VariableMutationResult TrySetCharacterValue(
        EmueraEngine engine,
        string variableName,
        int? characterIndex,
        ReadOnlySpan<int> indices,
        string rawValue,
        bool captureUndoCheckpoint)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_no_store"), null, null, false);
        }

        CharacterStore chars = vars.Characters;
        int resolvedChara = ResolveCharacterIndex(vars, characterIndex);
        if (resolvedChara < 0 || resolvedChara >= chars.Count)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_character_index", characterIndex?.ToString(CultureInfo.InvariantCulture) ?? "<none>", chars.Count), null, null, false);
        }

        CharacterSlotSchema? schema = FindCharacterSchema(chars, variableName);
        if (schema is null)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_no_character_variable", variableName), null, null, false);
        }

        if (!TryFlattenIndices(indices, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2, out int flat, out string? indexErr))
        {
            return new VariableMutationResult(false, indexErr, null, null, false);
        }

        string prev;
        string next;
        bool undoCaptured = false;

        if (schema.ValueKind == VariableValueKind.Str)
        {
            prev = chars.ReadFlatStrNoAlloc(resolvedChara, schema, flat);
            next = rawValue;
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            chars.WriteFlatStr(resolvedChara, schema, flat, next);
        }
        else if (schema.ValueKind == VariableValueKind.Real)
        {
            if (!TryParseRealValue(rawValue, out double parsedReal))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_real", rawValue), null, null, false);
            }

            prev = FormatNumericValue(VariableValueKind.Real, chars.ReadFlatIntNoAlloc(resolvedChara, schema, flat));
            next = parsedReal.ToString("G", CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            chars.WriteFlatInt(resolvedChara, schema, flat, BitConverter.DoubleToInt64Bits(parsedReal));
        }
        else
        {
            if (!TryParseIntValue(rawValue, out long parsedInt))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_integer", rawValue), null, null, false);
            }

            prev = chars.ReadFlatIntNoAlloc(resolvedChara, schema, flat).ToString(CultureInfo.InvariantCulture);
            next = parsedInt.ToString(CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            chars.WriteFlatInt(resolvedChara, schema, flat, parsedInt);
        }

        string coord = FormatCoordinateDisplay(VariableInspectorScope.Character, schema.Name, resolvedChara, null, schema.SubRank, indices);
        engine.RecordDiagnostic("INSPECT", $"Edited {coord}: '{prev}' -> '{next}'", includeCallerLocation: false);
        return new VariableMutationResult(true, null, prev, next, undoCaptured);
    }

    private static VariableMutationResult TrySetFunctionLocalValue(
        EmueraEngine engine,
        string variableName,
        string? functionName,
        ReadOnlySpan<int> indices,
        string rawValue,
        bool captureUndoCheckpoint)
    {
        if (!TryResolveFrameLocal(engine, variableName, functionName, out CallFrame? frame, out FrameLocalStorage? loc) ||
            frame is null || loc is null)
        {
            return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_no_local", variableName), null, null, false);
        }

        if (!TryFlattenIndices(indices, loc.Rank, loc.Dim0, loc.Dim1, loc.Dim2, out int flat, out string? indexErr))
        {
            return new VariableMutationResult(false, indexErr, null, null, false);
        }

        string prev;
        string next;
        bool undoCaptured = false;

        if (loc.ValueKind == VariableValueKind.Str)
        {
            prev = ReadFrameLocalStr(loc, flat);
            next = rawValue;
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            WriteFrameLocalStr(loc, flat, next);
        }
        else if (loc.ValueKind == VariableValueKind.Real)
        {
            if (!TryParseRealValue(rawValue, out double parsedReal))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_real", rawValue), null, null, false);
            }

            prev = FormatNumericValue(VariableValueKind.Real, ReadFrameLocalInt(loc, flat));
            next = parsedReal.ToString("G", CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            WriteFrameLocalInt(loc, flat, BitConverter.DoubleToInt64Bits(parsedReal));
        }
        else
        {
            if (!TryParseIntValue(rawValue, out long parsedInt))
            {
                return new VariableMutationResult(false, EngineText.Of("diag.runtime.inspector_bad_integer", rawValue), null, null, false);
            }

            prev = ReadFrameLocalInt(loc, flat).ToString(CultureInfo.InvariantCulture);
            next = parsedInt.ToString(CultureInfo.InvariantCulture);
            if (captureUndoCheckpoint)
            {
                undoCaptured = engine.CaptureUndoCheckpoint();
            }

            WriteFrameLocalInt(loc, flat, parsedInt);
        }

        string coord = FormatCoordinateDisplay(VariableInspectorScope.FunctionLocal, loc.Name, null, frame.FunctionName, loc.Rank, indices);
        engine.RecordDiagnostic("INSPECT", $"Edited {coord}: '{prev}' -> '{next}'", includeCallerLocation: false);
        return new VariableMutationResult(true, null, prev, next, undoCaptured);
    }

    // =========================================================================
    // Low-Level Element Builders & Internal Utilities
    // =========================================================================

    private static VariableElementEntry BuildGlobalSlotElement(
        EmueraEngine engine,
        VariableSlotStorage slot,
        VariableInspectorScope scope,
        string? functionName,
        int flat,
        bool isReadOnly)
    {
        int[] indices = UnflattenIndices(flat, slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2);
        string? label = slot.Rank >= 1 ? ResolveSemanticLabel(engine, slot.Name, indices[0], dimension: 1) : null;
        string coord = FormatCoordinateDisplay(scope, slot.Name, null, functionName, slot.Rank, indices);

        if (slot.ValueKind == VariableValueKind.Str)
        {
            string s = slot.ReadStrFlat(flat);
            return new VariableElementEntry(scope, slot.Name, slot.ValueKind, null, null, functionName, indices, coord, label, s, null, null, s, isReadOnly);
        }

        long raw = slot.ReadIntFlat(flat);
        if (slot.ValueKind == VariableValueKind.Real)
        {
            double d = BitConverter.Int64BitsToDouble(raw);
            return new VariableElementEntry(scope, slot.Name, slot.ValueKind, null, null, functionName, indices, coord, label, d.ToString("G", CultureInfo.InvariantCulture), null, d, null, isReadOnly);
        }

        return new VariableElementEntry(scope, slot.Name, slot.ValueKind, null, null, functionName, indices, coord, label, raw.ToString(CultureInfo.InvariantCulture), raw, null, null, isReadOnly);
    }

    private static VariableElementEntry BuildCharacterElement(
        EmueraEngine engine,
        CharacterStore chars,
        int charaIndex,
        string charaLabel,
        CharacterSlotSchema schema,
        int flat)
    {
        int[] indices = UnflattenIndices(flat, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
        string? label = schema.SubRank >= 1 ? ResolveSemanticLabel(engine, schema.Name, indices[0], dimension: 1) : null;
        if (schema.SubRank == 2)
        {
            string? label2 = ResolveSemanticLabel(engine, schema.Name, indices[1], dimension: 2);
            if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(label2))
            {
                label = $"{label} / {label2}";
            }
            else if (!string.IsNullOrEmpty(label2))
            {
                label = label2;
            }
        }

        string coord = FormatCoordinateDisplay(VariableInspectorScope.Character, schema.Name, charaIndex, null, schema.SubRank, indices);
        if (schema.ValueKind == VariableValueKind.Str)
        {
            string s = chars.ReadFlatStrNoAlloc(charaIndex, schema, flat);
            return new VariableElementEntry(VariableInspectorScope.Character, schema.Name, schema.ValueKind, charaIndex, charaLabel, null, indices, coord, label, s, null, null, s, false);
        }

        long raw = chars.ReadFlatIntNoAlloc(charaIndex, schema, flat);
        if (schema.ValueKind == VariableValueKind.Real)
        {
            double d = BitConverter.Int64BitsToDouble(raw);
            return new VariableElementEntry(VariableInspectorScope.Character, schema.Name, schema.ValueKind, charaIndex, charaLabel, null, indices, coord, label, d.ToString("G", CultureInfo.InvariantCulture), null, d, null, false);
        }

        return new VariableElementEntry(VariableInspectorScope.Character, schema.Name, schema.ValueKind, charaIndex, charaLabel, null, indices, coord, label, raw.ToString(CultureInfo.InvariantCulture), raw, null, null, false);
    }

    private static VariableElementEntry BuildFrameLocalElement(string functionName, FrameLocalStorage loc, int flat)
    {
        int[] indices = UnflattenIndices(flat, loc.Rank, loc.Dim0, loc.Dim1, loc.Dim2);
        string coord = FormatCoordinateDisplay(VariableInspectorScope.FunctionLocal, loc.Name, null, functionName, loc.Rank, indices);

        if (loc.ValueKind == VariableValueKind.Str)
        {
            string s = ReadFrameLocalStr(loc, flat);
            return new VariableElementEntry(VariableInspectorScope.FunctionLocal, loc.Name, loc.ValueKind, null, null, functionName, indices, coord, null, s, null, null, s, false);
        }

        long raw = ReadFrameLocalInt(loc, flat);
        if (loc.ValueKind == VariableValueKind.Real)
        {
            double d = BitConverter.Int64BitsToDouble(raw);
            return new VariableElementEntry(VariableInspectorScope.FunctionLocal, loc.Name, loc.ValueKind, null, null, functionName, indices, coord, null, d.ToString("G", CultureInfo.InvariantCulture), null, d, null, false);
        }

        return new VariableElementEntry(VariableInspectorScope.FunctionLocal, loc.Name, loc.ValueKind, null, null, functionName, indices, coord, null, raw.ToString(CultureInfo.InvariantCulture), raw, null, null, false);
    }

    private static VariableElementsPage PaginateFilteredFlatIndices(
        VariableSummaryEntry summary,
        List<int> flatIndices,
        Func<int, VariableElementEntry> builder,
        string needle,
        int offset,
        int limit)
    {
        var page = new List<VariableElementEntry>(Math.Min(limit, flatIndices.Count));
        int total = 0;
        for (int i = 0; i < flatIndices.Count; i++)
        {
            VariableElementEntry elem = builder(flatIndices[i]);
            if (!MatchesElementFilter(elem, needle)) continue;
            if (total >= offset && page.Count < limit)
            {
                page.Add(elem);
            }

            total++;
        }

        return new VariableElementsPage(summary, total, offset, limit, page);
    }

    private static VariableElementsPage PaginateFilteredRange(
        VariableSummaryEntry summary,
        int totalLength,
        Func<int, VariableElementEntry> builder,
        string needle,
        int offset,
        int limit)
    {
        // Fast path: exact numeric index jump (e.g. searching "42" in a 100,000-element array)
        if (summary.Rank == 1 &&
            int.TryParse(needle, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exactIdx) &&
            (uint)exactIdx < (uint)totalLength)
        {
            VariableElementEntry exact = builder(exactIdx);
            return new VariableElementsPage(summary, 1, 0, limit, offset == 0 ? [exact] : []);
        }

        // Cap linear scan over giant sparse arrays to stay instantaneous in interactive UI.
        int scanCap = Math.Min(totalLength, 50_000);
        var page = new List<VariableElementEntry>(limit);
        int total = 0;
        for (int flat = 0; flat < scanCap; flat++)
        {
            VariableElementEntry elem = builder(flat);
            if (!MatchesElementFilter(elem, needle)) continue;
            if (total >= offset && page.Count < limit)
            {
                page.Add(elem);
            }

            total++;
        }

        return new VariableElementsPage(summary, total, offset, limit, page);
    }

    private static bool IsElementDefault(VariableElementEntry elem) =>
        elem.ValueKind switch
        {
            VariableValueKind.Str => string.IsNullOrEmpty(elem.StrValue),
            VariableValueKind.Real => !elem.RealValue.HasValue || elem.RealValue.Value == 0.0,
            _ => !elem.IntValue.HasValue || elem.IntValue.Value == 0L,
        };

    private static bool MatchesElementFilter(VariableElementEntry elem, string needle)
    {
        if (string.IsNullOrEmpty(needle))
        {
            return true;
        }

        if (elem.CoordinateDisplay.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(elem.SemanticLabel) && elem.SemanticLabel.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(elem.FormattedValue) && elem.FormattedValue.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    internal static int ResolveCharacterIndex(VariableStore vars, int? requestedIndex)
    {
        CharacterStore chars = vars.Characters;
        if (chars.Count == 0)
        {
            return -1;
        }

        if (requestedIndex.HasValue)
        {
            return requestedIndex.Value >= 0 && requestedIndex.Value < chars.Count ? requestedIndex.Value : -1;
        }

        if (vars.TargetSlotId >= 0)
        {
            long target = vars.GetInt0D(vars.TargetSlotId);
            if (target >= 0 && target < chars.Count)
            {
                return (int)target;
            }
        }

        return 0;
    }

    internal static CharacterSlotSchema? FindCharacterSchema(CharacterStore chars, string variableName)
    {
        foreach (CharacterSlotSchema s in chars.IntSlotSchemas)
        {
            if (string.Equals(s.Name, variableName, StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
        }

        foreach (CharacterSlotSchema s in chars.StrSlotSchemas)
        {
            if (string.Equals(s.Name, variableName, StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
        }

        return null;
    }

    internal static bool TryResolveFrameLocal(
        EmueraEngine engine,
        string variableName,
        string? functionName,
        out CallFrame? frame,
        out FrameLocalStorage? storage)
    {
        IReadOnlyList<CallFrame> stack = engine.CallStack;
        for (int f = stack.Count - 1; f >= 0; f--)
        {
            CallFrame candidate = stack[f];
            if (!string.IsNullOrEmpty(functionName) &&
                !string.Equals(candidate.FunctionName, functionName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (FrameLocalStorage loc in candidate.LocalSlots)
            {
                if (loc is not null &&
                    string.Equals(loc.Name, variableName, StringComparison.OrdinalIgnoreCase) &&
                    (loc.Scope != VariableScopeKind.Reference || loc.IsBoundRef))
                {
                    frame = candidate;
                    storage = loc;
                    return true;
                }
            }
        }

        frame = null;
        storage = null;
        return false;
    }

    internal static long ReadFrameLocalInt(FrameLocalStorage loc, int flat)
    {
        int idx = loc.Offset + flat;
        return loc.IntArray is not null && (uint)idx < (uint)loc.IntArray.Length ? loc.IntArray[idx] : 0L;
    }

    internal static string ReadFrameLocalStr(FrameLocalStorage loc, int flat)
    {
        int idx = loc.Offset + flat;
        return loc.StrArray is not null && (uint)idx < (uint)loc.StrArray.Length ? loc.StrArray[idx] ?? string.Empty : string.Empty;
    }

    private static void WriteFrameLocalInt(FrameLocalStorage loc, int flat, long value)
    {
        int idx = loc.Offset + flat;
        if (loc.IntArray is null || (uint)idx >= (uint)loc.IntArray.Length)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.no_local_backing", loc.Name, flat));
        }

        loc.IntArray[idx] = value;
    }

    private static void WriteFrameLocalStr(FrameLocalStorage loc, int flat, string value)
    {
        int idx = loc.Offset + flat;
        if (loc.StrArray is null || (uint)idx >= (uint)loc.StrArray.Length)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.no_local_backing", loc.Name, flat));
        }

        loc.StrArray[idx] = value ?? string.Empty;
    }

    private static int CountFrameLocalNonDefault(FrameLocalStorage loc)
    {
        int count = 0;
        if (loc.ValueKind == VariableValueKind.Str)
        {
            for (int i = 0; i < loc.TotalLength; i++)
            {
                if (!string.IsNullOrEmpty(ReadFrameLocalStr(loc, i))) count++;
            }
        }
        else
        {
            for (int i = 0; i < loc.TotalLength; i++)
            {
                if (ReadFrameLocalInt(loc, i) != 0L) count++;
            }
        }

        return count;
    }

    private static string? ResolveAssociatedCsvTableName(VariableStore vars, string upperVarName)
    {
        if (BuiltinVariableCatalog.TryGet(upperVarName, ignoreCase: true, out BuiltinVariableSpec? spec) &&
            spec is not null &&
            !string.IsNullOrEmpty(spec.AssociatedCsvNameTable))
        {
            return spec.AssociatedCsvNameTable;
        }

        if (vars.TryResolveExistingSlot(upperVarName, out int slotId) &&
            vars.TryGetMaterializedSlot(slotId) is { } slot &&
            !string.IsNullOrEmpty(slot.AssociatedCsvNameTable))
        {
            return slot.AssociatedCsvNameTable;
        }

        return null;
    }

    private static bool TryLookupCsvTable(VariableStore vars, string tableKey, int index, out string? label)
    {
        if (vars.CsvNameTables.TryGetValue(tableKey, out CsvNameTable? table))
        {
            ReadOnlySpan<string> names = table.TrimmedNames;
            if ((uint)index < (uint)names.Length && !string.IsNullOrEmpty(names[index]))
            {
                label = names[index];
                return true;
            }
        }

        label = null;
        return false;
    }

    private static string BuildStaticLookupName(string variableName, string? functionName)
    {
        if (variableName.Contains('@', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(functionName))
        {
            return variableName;
        }

        return $"{variableName}@{functionName.Trim()}";
    }

    private static string? ExtractFunctionSuffix(string slotName)
    {
        int at = slotName.IndexOf('@');
        return at > 0 && at + 1 < slotName.Length ? slotName[(at + 1)..] : null;
    }

    private static int[] ExtractDimensions(int rank, int d0, int d1, int d2) => rank switch
    {
        <= 0 => [],
        1 => [d0],
        2 => [d0, d1],
        _ => [d0, d1, d2],
    };

    private static int ComputeTotalLength(int[] dims)
    {
        if (dims.Length == 0) return 1;
        long total = 1;
        for (int i = 0; i < dims.Length; i++)
        {
            total *= Math.Max(1, dims[i]);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    private static int CountDescriptorDefaults(VariableSlotDescriptor desc)
    {
        int count = 0;
        if (desc.ValueKind == VariableValueKind.Str)
        {
            if (!desc.DefaultStrValues.IsDefaultOrEmpty)
            {
                foreach (string? s in desc.DefaultStrValues)
                {
                    if (!string.IsNullOrEmpty(s)) count++;
                }
            }
        }
        else if (!desc.DefaultIntValues.IsDefaultOrEmpty)
        {
            foreach (long v in desc.DefaultIntValues)
            {
                if (v != 0L) count++;
            }
        }

        return count;
    }

    private static string? TryReadCalcPreview(VariableStore vars, int slotId, VariableValueKind kind)
    {
        try
        {
            return kind == VariableValueKind.Str
                ? vars.GetStr(slotId)
                : FormatNumericValue(kind, vars.GetInt(slotId));
        }
        catch
        {
            return null;
        }
    }
}
