using System.Globalization;
using Hypera.Bytecode;

namespace Hypera.Runtime.Inspection;

/// <summary>
/// Stateful Cheat-Engine-style value scanner over live Hypera variables (globals, character arrays, and active locals).
/// Supports exact/range/text first scan, unknown-value baseline capture, and multi-pass narrowing (<c>NextScan</c>)
/// without materializing untouched sparse arrays.
/// </summary>
public sealed class VariableScanSession
{
    private readonly List<VariableScanCandidate> _candidates = [];

    public int CandidateCount => _candidates.Count;

    public IReadOnlyList<VariableScanCandidate> Candidates => _candidates;

    public bool HasActiveScan { get; private set; }

    public void Reset()
    {
        _candidates.Clear();
        HasActiveScan = false;
    }

    /// <summary>
    /// Captures a baseline snapshot of live non-default (plus scalar) writable variables so the user can subsequently
    /// narrow by <see cref="VariableScanMode.Changed"/>, <see cref="VariableScanMode.Increased"/>, or <see cref="VariableScanMode.Decreased"/>.
    /// </summary>
    public VariableScanResult CaptureBaseline(
        EmueraEngine engine,
        bool includeGlobals = true,
        bool includeCharacters = true,
        bool includeLocals = true,
        int? onlyCharacterIndex = null,
        int maxResults = 20_000)
    {
        ArgumentNullException.ThrowIfNull(engine);
        maxResults = Math.Clamp(maxResults, 1, 100_000);
        _candidates.Clear();

        bool truncated = false;
        CollectCandidates(
            engine,
            new VariableScanQuery(
                Mode: VariableScanMode.Unchanged,
                IncludeGlobals: includeGlobals,
                IncludeCharacters: includeCharacters,
                IncludeLocals: includeLocals,
                OnlyCharacterIndex: onlyCharacterIndex),
            isBaselineCapture: true,
            maxResults,
            ref truncated);

        HasActiveScan = true;
        return new VariableScanResult(_candidates.Count, truncated, _candidates.ToArray());
    }

    /// <summary>
    /// Runs an initial scan across live writable variables matching <paramref name="query"/>.
    /// </summary>
    public VariableScanResult FirstScan(EmueraEngine engine, VariableScanQuery query, int maxResults = 500)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(query);
        maxResults = Math.Clamp(maxResults, 1, 50_000);

        if (query.Mode is VariableScanMode.Increased or VariableScanMode.Decreased or VariableScanMode.Changed or VariableScanMode.Unchanged)
        {
            return CaptureBaseline(
                engine,
                query.IncludeGlobals,
                query.IncludeCharacters,
                query.IncludeLocals,
                query.OnlyCharacterIndex,
                maxResults);
        }

        _candidates.Clear();
        bool truncated = false;
        CollectCandidates(engine, query, isBaselineCapture: false, maxResults, ref truncated);
        HasActiveScan = true;
        return new VariableScanResult(_candidates.Count, truncated, _candidates.ToArray());
    }

    /// <summary>
    /// Re-reads all tracked candidates and keeps only those matching <paramref name="query"/> against their previous/current values.
    /// </summary>
    public VariableScanResult NextScan(EmueraEngine engine, VariableScanQuery query, int maxResults = 500)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(query);
        if (!HasActiveScan)
        {
            return FirstScan(engine, query, maxResults);
        }

        maxResults = Math.Clamp(maxResults, 1, 50_000);
        var next = new List<VariableScanCandidate>(Math.Min(_candidates.Count, maxResults));
        bool truncated = false;

        for (int i = 0; i < _candidates.Count; i++)
        {
            VariableScanCandidate prev = _candidates[i];
            if (!TryReadCurrentValue(engine, prev, out long? curInt, out double? curReal, out string? curStr, out string curFormatted))
            {
                continue;
            }

            if (!MatchesNextScan(prev, query, curInt, curReal, curStr))
            {
                continue;
            }

            if (next.Count >= maxResults)
            {
                truncated = true;
                break;
            }

            next.Add(prev with
            {
                PreviousValue = prev.CurrentValue,
                CurrentValue = curFormatted,
                PreviousIntValue = prev.CurrentIntValue,
                CurrentIntValue = curInt,
                PreviousRealValue = prev.CurrentRealValue,
                CurrentRealValue = curReal,
                PreviousStrValue = prev.CurrentStrValue,
                CurrentStrValue = curStr,
            });
        }

        _candidates.Clear();
        _candidates.AddRange(next);
        return new VariableScanResult(_candidates.Count, truncated, _candidates.ToArray());
    }

    /// <summary>
    /// Refreshes the live current values of all tracked candidates without filtering any out.
    /// </summary>
    public VariableScanResult Refresh(EmueraEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        for (int i = _candidates.Count - 1; i >= 0; i--)
        {
            VariableScanCandidate prev = _candidates[i];
            if (!TryReadCurrentValue(engine, prev, out long? curInt, out double? curReal, out string? curStr, out string curFormatted))
            {
                _candidates.RemoveAt(i);
                continue;
            }

            _candidates[i] = prev with
            {
                CurrentValue = curFormatted,
                CurrentIntValue = curInt,
                CurrentRealValue = curReal,
                CurrentStrValue = curStr,
            };
        }

        return new VariableScanResult(_candidates.Count, false, _candidates.ToArray());
    }

    private void CollectCandidates(
        EmueraEngine engine,
        VariableScanQuery query,
        bool isBaselineCapture,
        int maxResults,
        ref bool truncated)
    {
        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return;
        }

        bool queryMatchesZero = !isBaselineCapture && QueryCanMatchZero(query);
        bool queryMatchesEmptyStr = !isBaselineCapture && QueryCanMatchEmptyString(query);
        var sparseIndices = new List<int>(256);

        if (query.IncludeGlobals && !truncated)
        {
            ScanGlobals(engine, vars, query, isBaselineCapture, queryMatchesZero, queryMatchesEmptyStr, sparseIndices, maxResults, ref truncated);
        }

        if (query.IncludeCharacters && !truncated)
        {
            ScanCharacters(engine, vars, query, isBaselineCapture, queryMatchesZero, queryMatchesEmptyStr, sparseIndices, maxResults, ref truncated);
        }

        if (query.IncludeLocals && !truncated)
        {
            ScanLocals(engine, query, isBaselineCapture, maxResults, ref truncated);
        }
    }

    private void ScanGlobals(
        EmueraEngine engine,
        VariableStore vars,
        VariableScanQuery query,
        bool isBaselineCapture,
        bool queryMatchesZero,
        bool queryMatchesEmptyStr,
        List<int> sparseIndices,
        int maxResults,
        ref bool truncated)
    {
        // The slots that exist, in slot order: the numbers have a wide gap between the game's and the plugins'.
        foreach (VariableSlotStorage slot in vars.EnumerateMaterializedSlots().OrderBy(static s => s.SlotId).ToList())
        {
            int slotId = slot.SlotId;
            if (slot.IsCharaData || slot.IsConst || slot.IsReadOnly || slot.CalcKind != BuiltinCalcKind.None)
            {
                continue;
            }

            if (slotId == vars.RandDataSlotId)
            {
                continue;
            }

            if (!IsKindCompatibleWithQuery(slot.ValueKind, query, isBaselineCapture))
            {
                continue;
            }

            VariableInspectorScope scope = slot.Scope == VariableScopeKind.FunctionStatic || slot.Name.Contains('@', StringComparison.Ordinal)
                ? VariableInspectorScope.FunctionStatic
                : VariableInspectorScope.Global;
            string? fnName = scope == VariableInspectorScope.FunctionStatic && slot.Name.IndexOf('@') is int at and > 0
                ? slot.Name[(at + 1)..]
                : null;

            if (slot.Rank == 0)
            {
                if (TryBuildGlobalCandidateIfMatches(engine, slot, scope, fnName, 0, query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                {
                    if (_candidates.Count >= maxResults) { truncated = true; return; }
                    _candidates.Add(cand);
                }

                continue;
            }

            bool needDense = (slot.ValueKind == VariableValueKind.Str && queryMatchesEmptyStr) ||
                             (slot.ValueKind != VariableValueKind.Str && queryMatchesZero);
            if (needDense)
            {
                int denseLimit = Math.Min(slot.TotalLength, 2048);
                for (int flat = 0; flat < denseLimit; flat++)
                {
                    if (TryBuildGlobalCandidateIfMatches(engine, slot, scope, fnName, flat, query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                    {
                        if (_candidates.Count >= maxResults) { truncated = true; return; }
                        _candidates.Add(cand);
                    }
                }
            }
            else
            {
                sparseIndices.Clear();
                slot.CollectNonDefaultFlatIndices(sparseIndices, maxResults - _candidates.Count + 64);
                for (int i = 0; i < sparseIndices.Count; i++)
                {
                    if (TryBuildGlobalCandidateIfMatches(engine, slot, scope, fnName, sparseIndices[i], query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                    {
                        if (_candidates.Count >= maxResults) { truncated = true; return; }
                        _candidates.Add(cand);
                    }
                }
            }
        }
    }

    private void ScanCharacters(
        EmueraEngine engine,
        VariableStore vars,
        VariableScanQuery query,
        bool isBaselineCapture,
        bool queryMatchesZero,
        bool queryMatchesEmptyStr,
        List<int> sparseIndices,
        int maxResults,
        ref bool truncated)
    {
        CharacterStore chars = vars.Characters;
        if (chars.Count == 0)
        {
            return;
        }

        int startChara = query.OnlyCharacterIndex.HasValue ? query.OnlyCharacterIndex.Value : 0;
        int endChara = query.OnlyCharacterIndex.HasValue ? query.OnlyCharacterIndex.Value + 1 : chars.Count;
        if (startChara < 0 || startChara >= chars.Count)
        {
            return;
        }

        endChara = Math.Min(endChara, chars.Count);
        for (int c = startChara; c < endChara; c++)
        {
            string charaLabel = EngineVariableInspector.FormatCharacterLabel(chars, c);
            ScanCharacterSchemas(engine, chars, c, charaLabel, chars.IntSlotSchemas, query, isBaselineCapture, queryMatchesZero, sparseIndices, maxResults, ref truncated);
            if (truncated) return;
            ScanCharacterSchemas(engine, chars, c, charaLabel, chars.StrSlotSchemas, query, isBaselineCapture, queryMatchesEmptyStr, sparseIndices, maxResults, ref truncated);
            if (truncated) return;
        }
    }

    private void ScanCharacterSchemas(
        EmueraEngine engine,
        CharacterStore chars,
        int charaIndex,
        string charaLabel,
        IReadOnlyList<CharacterSlotSchema> schemas,
        VariableScanQuery query,
        bool isBaselineCapture,
        bool needDenseForDefault,
        List<int> sparseIndices,
        int maxResults,
        ref bool truncated)
    {
        for (int s = 0; s < schemas.Count; s++)
        {
            CharacterSlotSchema schema = schemas[s];
            if (!IsKindCompatibleWithQuery(schema.ValueKind, query, isBaselineCapture))
            {
                continue;
            }

            if (schema.SubRank == 0)
            {
                if (TryBuildCharaCandidateIfMatches(engine, chars, charaIndex, charaLabel, schema, 0, query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                {
                    if (_candidates.Count >= maxResults) { truncated = true; return; }
                    _candidates.Add(cand);
                }

                continue;
            }

            if (needDenseForDefault)
            {
                int denseLimit = Math.Min(schema.TotalLength, 1024);
                for (int flat = 0; flat < denseLimit; flat++)
                {
                    if (TryBuildCharaCandidateIfMatches(engine, chars, charaIndex, charaLabel, schema, flat, query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                    {
                        if (_candidates.Count >= maxResults) { truncated = true; return; }
                        _candidates.Add(cand);
                    }
                }
            }
            else
            {
                sparseIndices.Clear();
                chars.CollectNonDefaultFlatIndices(charaIndex, schema, sparseIndices, maxResults - _candidates.Count + 64);
                for (int i = 0; i < sparseIndices.Count; i++)
                {
                    if (TryBuildCharaCandidateIfMatches(engine, chars, charaIndex, charaLabel, schema, sparseIndices[i], query, isBaselineCapture, out VariableScanCandidate? cand) && cand is not null)
                    {
                        if (_candidates.Count >= maxResults) { truncated = true; return; }
                        _candidates.Add(cand);
                    }
                }
            }
        }
    }

    private void ScanLocals(
        EmueraEngine engine,
        VariableScanQuery query,
        bool isBaselineCapture,
        int maxResults,
        ref bool truncated)
    {
        IReadOnlyList<CallFrame> stack = engine.CallStack;
        for (int f = stack.Count - 1; f >= 0; f--)
        {
            CallFrame frame = stack[f];
            foreach (FrameLocalStorage loc in frame.LocalSlots)
            {
                if (loc is null || string.IsNullOrEmpty(loc.Name) || (loc.Scope == VariableScopeKind.Reference && !loc.IsBoundRef))
                {
                    continue;
                }

                if (!IsKindCompatibleWithQuery(loc.ValueKind, query, isBaselineCapture))
                {
                    continue;
                }

                int cap = Math.Min(loc.TotalLength, 2048);
                for (int flat = 0; flat < cap; flat++)
                {
                    long? iv = null;
                    double? rv = null;
                    string? sv = null;
                    string formatted;
                    if (loc.ValueKind == VariableValueKind.Str)
                    {
                        sv = EngineVariableInspector.ReadFrameLocalStr(loc, flat);
                        formatted = sv;
                    }
                    else if (loc.ValueKind == VariableValueKind.Real)
                    {
                        rv = BitConverter.Int64BitsToDouble(EngineVariableInspector.ReadFrameLocalInt(loc, flat));
                        formatted = rv.Value.ToString("G", CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        iv = EngineVariableInspector.ReadFrameLocalInt(loc, flat);
                        formatted = iv.Value.ToString(CultureInfo.InvariantCulture);
                    }

                    if (!isBaselineCapture && !MatchesFirstScanValue(query, loc.ValueKind, iv, rv, sv))
                    {
                        continue;
                    }

                    if (_candidates.Count >= maxResults) { truncated = true; return; }

                    int[] indices = EngineVariableInspector.UnflattenIndices(flat, loc.Rank, loc.Dim0, loc.Dim1, loc.Dim2);
                    string coord = EngineVariableInspector.FormatCoordinateDisplay(VariableInspectorScope.FunctionLocal, loc.Name, null, frame.FunctionName, loc.Rank, indices);
                    _candidates.Add(new VariableScanCandidate(
                        Scope: VariableInspectorScope.FunctionLocal,
                        VariableName: loc.Name,
                        ValueKind: loc.ValueKind,
                        CharacterIndex: null,
                        CharacterLabel: null,
                        FunctionName: frame.FunctionName,
                        Indices: indices,
                        CoordinateDisplay: coord,
                        SemanticLabel: null,
                        PreviousValue: formatted,
                        CurrentValue: formatted,
                        PreviousIntValue: iv,
                        CurrentIntValue: iv,
                        PreviousRealValue: rv,
                        CurrentRealValue: rv,
                        PreviousStrValue: sv,
                        CurrentStrValue: sv));
                }
            }
        }
    }

    private static bool TryBuildGlobalCandidateIfMatches(
        EmueraEngine engine,
        VariableSlotStorage slot,
        VariableInspectorScope scope,
        string? fnName,
        int flat,
        VariableScanQuery query,
        bool isBaselineCapture,
        out VariableScanCandidate? candidate)
    {
        long? iv = null;
        double? rv = null;
        string? sv = null;
        string formatted;
        if (slot.ValueKind == VariableValueKind.Str)
        {
            sv = slot.ReadStrFlat(flat);
            formatted = sv;
        }
        else if (slot.ValueKind == VariableValueKind.Real)
        {
            rv = BitConverter.Int64BitsToDouble(slot.ReadIntFlat(flat));
            formatted = rv.Value.ToString("G", CultureInfo.InvariantCulture);
        }
        else
        {
            iv = slot.ReadIntFlat(flat);
            formatted = iv.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!isBaselineCapture && !MatchesFirstScanValue(query, slot.ValueKind, iv, rv, sv))
        {
            candidate = null;
            return false;
        }

        int[] indices = EngineVariableInspector.UnflattenIndices(flat, slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2);
        string coord = EngineVariableInspector.FormatCoordinateDisplay(scope, slot.Name, null, fnName, slot.Rank, indices);
        string? label = slot.Rank >= 1 ? EngineVariableInspector.ResolveSemanticLabel(engine, slot.Name, indices[0]) : null;
        candidate = new VariableScanCandidate(
            Scope: scope,
            VariableName: slot.Name,
            ValueKind: slot.ValueKind,
            CharacterIndex: null,
            CharacterLabel: null,
            FunctionName: fnName,
            Indices: indices,
            CoordinateDisplay: coord,
            SemanticLabel: label,
            PreviousValue: formatted,
            CurrentValue: formatted,
            PreviousIntValue: iv,
            CurrentIntValue: iv,
            PreviousRealValue: rv,
            CurrentRealValue: rv,
            PreviousStrValue: sv,
            CurrentStrValue: sv);
        return true;
    }

    private static bool TryBuildCharaCandidateIfMatches(
        EmueraEngine engine,
        CharacterStore chars,
        int charaIndex,
        string charaLabel,
        CharacterSlotSchema schema,
        int flat,
        VariableScanQuery query,
        bool isBaselineCapture,
        out VariableScanCandidate? candidate)
    {
        long? iv = null;
        double? rv = null;
        string? sv = null;
        string formatted;
        if (schema.ValueKind == VariableValueKind.Str)
        {
            sv = chars.ReadFlatStrNoAlloc(charaIndex, schema, flat);
            formatted = sv;
        }
        else if (schema.ValueKind == VariableValueKind.Real)
        {
            rv = BitConverter.Int64BitsToDouble(chars.ReadFlatIntNoAlloc(charaIndex, schema, flat));
            formatted = rv.Value.ToString("G", CultureInfo.InvariantCulture);
        }
        else
        {
            iv = chars.ReadFlatIntNoAlloc(charaIndex, schema, flat);
            formatted = iv.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!isBaselineCapture && !MatchesFirstScanValue(query, schema.ValueKind, iv, rv, sv))
        {
            candidate = null;
            return false;
        }

        int[] indices = EngineVariableInspector.UnflattenIndices(flat, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
        string coord = EngineVariableInspector.FormatCoordinateDisplay(VariableInspectorScope.Character, schema.Name, charaIndex, null, schema.SubRank, indices);
        string? label = schema.SubRank >= 1 ? EngineVariableInspector.ResolveSemanticLabel(engine, schema.Name, indices[0]) : null;
        candidate = new VariableScanCandidate(
            Scope: VariableInspectorScope.Character,
            VariableName: schema.Name,
            ValueKind: schema.ValueKind,
            CharacterIndex: charaIndex,
            CharacterLabel: charaLabel,
            FunctionName: null,
            Indices: indices,
            CoordinateDisplay: coord,
            SemanticLabel: label,
            PreviousValue: formatted,
            CurrentValue: formatted,
            PreviousIntValue: iv,
            CurrentIntValue: iv,
            PreviousRealValue: rv,
            CurrentRealValue: rv,
            PreviousStrValue: sv,
            CurrentStrValue: sv);
        return true;
    }

    private static bool TryReadCurrentValue(
        EmueraEngine engine,
        VariableScanCandidate cand,
        out long? curInt,
        out double? curReal,
        out string? curStr,
        out string formatted)
    {
        curInt = null;
        curReal = null;
        curStr = null;
        formatted = string.Empty;

        VariableStore? vars = engine.FastVariables;
        if (vars is null)
        {
            return false;
        }

        if (cand.Scope is VariableInspectorScope.Global or VariableInspectorScope.FunctionStatic)
        {
            if (!vars.TryResolveExistingSlot(cand.VariableName, out int slotId))
            {
                return false;
            }

            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (!EngineVariableInspector.TryFlattenIndices(cand.Indices, slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2, out int flat, out _))
            {
                return false;
            }

            if (slot.ValueKind == VariableValueKind.Str)
            {
                curStr = slot.ReadStrFlat(flat);
                formatted = curStr;
            }
            else if (slot.ValueKind == VariableValueKind.Real)
            {
                curReal = BitConverter.Int64BitsToDouble(slot.ReadIntFlat(flat));
                formatted = curReal.Value.ToString("G", CultureInfo.InvariantCulture);
            }
            else
            {
                curInt = slot.ReadIntFlat(flat);
                formatted = curInt.Value.ToString(CultureInfo.InvariantCulture);
            }

            return true;
        }

        if (cand.Scope == VariableInspectorScope.Character)
        {
            if (!cand.CharacterIndex.HasValue || cand.CharacterIndex.Value < 0 || cand.CharacterIndex.Value >= vars.Characters.Count)
            {
                return false;
            }

            CharacterSlotSchema? schema = EngineVariableInspector.FindCharacterSchema(vars.Characters, cand.VariableName);
            if (schema is null || !EngineVariableInspector.TryFlattenIndices(cand.Indices, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2, out int flat, out _))
            {
                return false;
            }

            if (schema.ValueKind == VariableValueKind.Str)
            {
                curStr = vars.Characters.ReadFlatStrNoAlloc(cand.CharacterIndex.Value, schema, flat);
                formatted = curStr;
            }
            else if (schema.ValueKind == VariableValueKind.Real)
            {
                curReal = BitConverter.Int64BitsToDouble(vars.Characters.ReadFlatIntNoAlloc(cand.CharacterIndex.Value, schema, flat));
                formatted = curReal.Value.ToString("G", CultureInfo.InvariantCulture);
            }
            else
            {
                curInt = vars.Characters.ReadFlatIntNoAlloc(cand.CharacterIndex.Value, schema, flat);
                formatted = curInt.Value.ToString(CultureInfo.InvariantCulture);
            }

            return true;
        }

        if (cand.Scope == VariableInspectorScope.FunctionLocal)
        {
            if (!EngineVariableInspector.TryResolveFrameLocal(engine, cand.VariableName, cand.FunctionName, out _, out FrameLocalStorage? loc) ||
                loc is null ||
                !EngineVariableInspector.TryFlattenIndices(cand.Indices, loc.Rank, loc.Dim0, loc.Dim1, loc.Dim2, out int flat, out _))
            {
                return false;
            }

            if (loc.ValueKind == VariableValueKind.Str)
            {
                curStr = EngineVariableInspector.ReadFrameLocalStr(loc, flat);
                formatted = curStr;
            }
            else if (loc.ValueKind == VariableValueKind.Real)
            {
                curReal = BitConverter.Int64BitsToDouble(EngineVariableInspector.ReadFrameLocalInt(loc, flat));
                formatted = curReal.Value.ToString("G", CultureInfo.InvariantCulture);
            }
            else
            {
                curInt = EngineVariableInspector.ReadFrameLocalInt(loc, flat);
                formatted = curInt.Value.ToString(CultureInfo.InvariantCulture);
            }

            return true;
        }

        return false;
    }

    private static bool IsKindCompatibleWithQuery(VariableValueKind kind, VariableScanQuery query, bool isBaselineCapture)
    {
        if (isBaselineCapture)
        {
            return true;
        }

        return query.Mode switch
        {
            VariableScanMode.ExactInt or VariableScanMode.RangeInt => kind == VariableValueKind.Int,
            VariableScanMode.ExactReal => kind == VariableValueKind.Real,
            VariableScanMode.ContainsText or VariableScanMode.ExactText => kind == VariableValueKind.Str,
            _ => true,
        };
    }

    private static bool QueryCanMatchZero(VariableScanQuery query) => query.Mode switch
    {
        VariableScanMode.ExactInt => query.IntValue == 0L,
        VariableScanMode.RangeInt => (query.IntValue ?? long.MinValue) <= 0L && (query.IntMaxValue ?? long.MaxValue) >= 0L,
        VariableScanMode.ExactReal => query.RealValue.HasValue && Math.Abs(query.RealValue.Value) <= query.RealTolerance,
        _ => false,
    };

    private static bool QueryCanMatchEmptyString(VariableScanQuery query) => query.Mode switch
    {
        VariableScanMode.ContainsText or VariableScanMode.ExactText => string.IsNullOrEmpty(query.TextValue),
        _ => false,
    };

    private static bool MatchesFirstScanValue(VariableScanQuery query, VariableValueKind kind, long? iv, double? rv, string? sv)
    {
        return query.Mode switch
        {
            VariableScanMode.ExactInt => kind == VariableValueKind.Int && query.IntValue.HasValue && iv == query.IntValue.Value,
            VariableScanMode.RangeInt => kind == VariableValueKind.Int && iv.HasValue &&
                                         iv.Value >= (query.IntValue ?? long.MinValue) &&
                                         iv.Value <= (query.IntMaxValue ?? long.MaxValue),
            VariableScanMode.ExactReal => kind == VariableValueKind.Real && query.RealValue.HasValue && rv.HasValue &&
                                          Math.Abs(rv.Value - query.RealValue.Value) <= Math.Max(0.0, query.RealTolerance),
            VariableScanMode.ContainsText => kind == VariableValueKind.Str && sv is not null &&
                                             sv.Contains(query.TextValue ?? string.Empty, query.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            VariableScanMode.ExactText => kind == VariableValueKind.Str &&
                                          string.Equals(sv ?? string.Empty, query.TextValue ?? string.Empty, query.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            _ => true,
        };
    }

    private static bool MatchesNextScan(VariableScanCandidate prev, VariableScanQuery query, long? curInt, double? curReal, string? curStr)
    {
        return query.Mode switch
        {
            VariableScanMode.Increased => prev.ValueKind switch
            {
                VariableValueKind.Int => curInt.HasValue && prev.CurrentIntValue.HasValue && curInt.Value > prev.CurrentIntValue.Value,
                VariableValueKind.Real => curReal.HasValue && prev.CurrentRealValue.HasValue && curReal.Value > prev.CurrentRealValue.Value,
                _ => false,
            },
            VariableScanMode.Decreased => prev.ValueKind switch
            {
                VariableValueKind.Int => curInt.HasValue && prev.CurrentIntValue.HasValue && curInt.Value < prev.CurrentIntValue.Value,
                VariableValueKind.Real => curReal.HasValue && prev.CurrentRealValue.HasValue && curReal.Value < prev.CurrentRealValue.Value,
                _ => false,
            },
            VariableScanMode.Changed => prev.ValueKind switch
            {
                VariableValueKind.Int => curInt != prev.CurrentIntValue,
                VariableValueKind.Real => curReal.HasValue && prev.CurrentRealValue.HasValue && Math.Abs(curReal.Value - prev.CurrentRealValue.Value) > Math.Max(0.0, query.RealTolerance),
                VariableValueKind.Str => !string.Equals(curStr ?? string.Empty, prev.CurrentStrValue ?? string.Empty, StringComparison.Ordinal),
                _ => false,
            },
            VariableScanMode.Unchanged => prev.ValueKind switch
            {
                VariableValueKind.Int => curInt == prev.CurrentIntValue,
                VariableValueKind.Real => curReal.HasValue && prev.CurrentRealValue.HasValue && Math.Abs(curReal.Value - prev.CurrentRealValue.Value) <= Math.Max(0.0, query.RealTolerance),
                VariableValueKind.Str => string.Equals(curStr ?? string.Empty, prev.CurrentStrValue ?? string.Empty, StringComparison.Ordinal),
                _ => false,
            },
            _ => MatchesFirstScanValue(query, prev.ValueKind, curInt, curReal, curStr),
        };
    }
}
