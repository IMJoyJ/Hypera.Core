using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    private UserFunctionSymbol? ResolveActiveFunctionSymbol(CallFrame? frame)
    {
        if (frame is null)
        {
            return null;
        }

        if (_funcSymbolsById.TryGetValue(frame.FunctionId, out UserFunctionSymbol? byId))
        {
            return byId;
        }

        if (_module.TryGetFunctionById(frame.FunctionId, out FunctionDescriptor? fd) && fd is not null)
        {
            UserFunctionSymbol hydrated = EnsureFunctionHydrated(_module, _symbols, fd);
            _funcSymbolsById[frame.FunctionId] = hydrated;
            return hydrated;
        }

        return _symbols.TryResolveCallableFunction(frame.FunctionName);
    }

    private static SymbolTable RebuildSymbolTableFromModule(BytecodeModule module, CompilerExternalContext? externalContext = null)
    {
        // The game's names only; a plugin's own are looked up in a table of its own on top of this one.
        module = module.GameModule;
        CompilerExternalContext external = externalContext is not null
            ? externalContext with { ReplaceConfig = module.ReplaceConfig }
            : new CompilerExternalContext { ReplaceConfig = module.ReplaceConfig };
        var st = new SymbolTable(module.CompilerOptions, external);
        var dummyDiag = new DiagnosticBag();
        st.ImportExtensions(module.ExtensionImports);

        foreach (VariableSlotDescriptor g in module.StaticVariables)
        {
            if (g.Scope == VariableScopeKind.FunctionStatic || g.Name.Contains('@', StringComparison.Ordinal))
            {
                continue;
            }

            bool exists = st.TryResolveVariable(g.Name, null, null, out ResolvedVariable? existing) && existing is not null;
            if (exists && !g.IsGameDefined)
            {
                existing!.SlotId = g.SlotId;
                existing.Dimensions = g.Dimensions;
            }
            else
            {
                var rv = new ResolvedVariable
                {
                    SlotId = g.SlotId,
                    Name = g.Name,
                    ValueKind = g.ValueKind,
                    Scope = g.Scope,
                    ArrayRank = g.Dimensions.Length,
                    Dimensions = g.Dimensions,
                    IsCharaData = g.IsCharaData,
                    IsSavedata = g.IsSavedata,
                    IsGlobal = g.IsGlobal,
                    IsConst = g.IsConst,
                    DefaultIntValues = g.DefaultIntValues.IsDefault ? [] : g.DefaultIntValues,
                    DefaultStrValues = g.DefaultStrValues.IsDefault ? [] : g.DefaultStrValues,
                };
                if (!exists)
                {
                    st.TryAddGlobalUserVariable(rv, default, null, dummyDiag);
                }

                // A variable that the game declared keeps its name, whatever this engine has added under it since.
                if (g.IsGameDefined)
                {
                    st.RestoreGameVariable(rv);
                }

                rv.SlotId = g.SlotId;
            }
        }

        RestoreMacros(st, module);
        st.LazyFunctionHydrator = name =>
        {
            if (module.TryGetFunctionByName(name, out FunctionDescriptor? fd) && fd is not null)
            {
                return HydrateFunctionDescriptorLocked(module, st, fd);
            }

            return null;
        };

        return st;
    }

    private static void RestoreMacros(SymbolTable table, BytecodeModule module)
    {
        var lexer = new ErbLexer(module.CompilerOptions, isDebugMode: true);
        var ignored = new DiagnosticBag();
        for (int i = 0; i < module.DefinedMacros.Length && i < module.DefinedMacroBodies.Length; i++)
        {
            string body = module.DefinedMacroBodies[i];
            table.RestoreMacro(new DefineMacroSymbol(
                module.DefinedMacros[i],
                lexer.Tokenize(body, 0, "<macro>", 1, 1, ignored, LexModeFlags.AllowAssignment | LexModeFlags.DisableMacroExpansion),
                default,
                body));
        }
    }

    /// <summary>The compiler that sees the names of one plugin and, behind them, the game's.</summary>
    internal RuntimeDynamicCompiler For(Plugins.PluginUnit owner)
    {
        if (_owner is not null)
        {
            return _root!.For(owner);
        }

        if (!_owners.TryGetValue(owner, out RuntimeDynamicCompiler? compiler))
        {
            compiler = new RuntimeDynamicCompiler(this, owner, CreatePluginSymbolTable(owner));
            _owners.Add(owner, compiler);
        }

        return compiler;
    }

    private SymbolTable CreatePluginSymbolTable(Plugins.PluginUnit owner)
    {
        BytecodeModule module = _module;
        // Key names belong to one variable: the game's say nothing about a variable of the plugin with that name.
        KeywordIndexResolver? gameKeys = _symbols.External.KeywordResolver;
        KeywordIndexResolver? keys = gameKeys is null ? null : (string name, int dimension, string keyword, out long index) =>
        {
            index = 0;
            return !owner.Variables.ContainsKey(name) && gameKeys(name, dimension, keyword, out index);
        };
        var table = new SymbolTable(owner.Options, _symbols.External with { ReplaceConfig = owner.Package.Module.ReplaceConfig, KeywordResolver = keys });
        table.LayerOver(_symbols);
        table.ImportExtensions(owner.Package.Module.ExtensionImports);

        var diagnostics = new DiagnosticBag();
        foreach ((string name, string stored) in owner.Variables)
        {
            if (module.TryResolveStaticSlotId(stored, out int slotId) && module.TryGetStaticDescriptor(slotId) is { } g)
            {
                var variable = new ResolvedVariable
                {
                    SlotId = slotId,
                    Name = name,
                    ValueKind = g.ValueKind,
                    Scope = g.Scope,
                    ArrayRank = g.Dimensions.Length,
                    Dimensions = g.Dimensions,
                    IsCharaData = g.IsCharaData,
                    IsSavedata = g.IsSavedata,
                    IsGlobal = g.IsGlobal,
                    IsConst = g.IsConst,
                    DefaultIntValues = g.DefaultIntValues.IsDefault ? [] : g.DefaultIntValues,
                    DefaultStrValues = g.DefaultStrValues.IsDefault ? [] : g.DefaultStrValues,
                };
                table.TryAddGlobalUserVariable(variable, default, null, diagnostics);
                if (g.IsGameDefined)
                {
                    table.RestoreGameVariable(variable);
                }

                variable.SlotId = slotId;
            }
        }

        // The plugin's own macros only. A macro of the game would change what the plugin's text means.
        RestoreMacros(table, owner.Package.Module);
        table.LazyFunctionHydrator = name =>
        {
            if (!owner.TryGetNamedFunction(name, out int functionId))
            {
                return null;
            }

            FunctionDescriptor function = module.Functions[functionId];
            UserFunctionSymbol symbol = HydrateFunctionDescriptorLocked(module, table, function);
            table.AliasFunction(name, function.Name);
            return symbol;
        };

        return table;
    }

    private static UserFunctionSymbol EnsureFunctionHydrated(
        BytecodeModule module,
        SymbolTable st,
        FunctionDescriptor fd)
    {
        lock (st.LazySyncRoot)
        {
            if (st.TryGetFunctionsByName(fd.Name, out IReadOnlyList<UserFunctionSymbol> existing) && existing.Count > 0)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    if (existing[i].FunctionId == fd.FunctionId)
                    {
                        return existing[i];
                    }
                }
            }
            else if (module.TryGetFunctionByName(fd.Name, out FunctionDescriptor? primary)
                     && primary is not null
                     && primary.FunctionId != fd.FunctionId)
            {
                // Always hydrate the primary callable definition first so index 0 remains the callable target.
                HydrateFunctionDescriptorLocked(module, st, primary);
            }

            return HydrateFunctionDescriptorLocked(module, st, fd);
        }
    }

    private static UserFunctionSymbol HydrateFunctionDescriptorLocked(
        BytecodeModule module,
        SymbolTable st,
        FunctionDescriptor fd)
    {
        var dummyDiag = new DiagnosticBag();
        UserFunctionSymbol fn = st.RegisterFunction(
            fd.Name,
            default,
            "<module>",
            [],
            dummyDiag,
            explicitFunctionId: fd.FunctionId);
        fn.EntryPc = fd.EntryPc;
        fn.InstructionCount = fd.InstructionCount;
        fn.IntRegisterCount = fd.IntRegisterCount;
        fn.StrRegisterCount = fd.StrRegisterCount;
        fn.CountsArguments = true;
        fn.IsMethod = fd.IsMethodFunction;
        fn.MethodReturnKind = fd.MethodReturnKind;
        fn.EventFlags = fd.EventFlags;

        foreach (VariableSlotDescriptor lv in fd.LocalVariables)
        {
            // A linked name may carry a '~' and a number that tell it apart from another one.
            int nameEnd = lv.Name.AsSpan().IndexOfAny('@', '~');
            string shortName = nameEnd > 0 ? lv.Name[..nameEnd] : lv.Name;
            fn.PrivateVariables[shortName] = new ResolvedVariable
            {
                SlotId = lv.SlotId,
                Name = shortName,
                ValueKind = lv.ValueKind,
                Scope = lv.Scope,
                ArrayRank = Math.Max(1, lv.Dimensions.Length),
                Dimensions = lv.Dimensions,
                IsByRef = lv.Scope == VariableScopeKind.Reference,
                IsConst = lv.IsConst,
                DefaultIntValues = lv.DefaultIntValues.IsDefault ? [] : lv.DefaultIntValues,
                DefaultStrValues = lv.DefaultStrValues.IsDefault ? [] : lv.DefaultStrValues,
                OwnerFunctionName = fd.Name,
            };
        }

        fn.LocalArray = BuildFuncStaticFromModule(module, fn.Name, "LOCAL", VariableValueKind.Int);
        fn.LocalsArray = BuildFuncStaticFromModule(module, fn.Name, "LOCALS", VariableValueKind.Str);
        fn.ArgArray = BuildFuncStaticFromModule(module, fn.Name, "ARG", VariableValueKind.Int);
        fn.ArgsArray = BuildFuncStaticFromModule(module, fn.Name, "ARGS", VariableValueKind.Str);
        if (module.CompilerOptions.SkiaRealNumericProfile)
        {
            fn.LocalfArray = BuildFuncStaticFromModule(module, fn.Name, "LOCALF", VariableValueKind.Real);
            fn.ArgfArray = BuildFuncStaticFromModule(module, fn.Name, "ARGF", VariableValueKind.Real);
        }

        foreach (FunctionParameterDescriptor p in fd.Parameters)
        {
            int colon = p.Name.IndexOf(':');
            string baseName = colon > 0 ? p.Name[..colon] : p.Name;
            if (st.TryResolveVariable(baseName, null, fn, out ResolvedVariable? pv) && pv is not null)
            {
                ImmutableArray<ExprNode> subscripts = [];
                if (colon > 0)
                {
                    var subBuilder = ImmutableArray.CreateBuilder<ExprNode>();
                    ReadOnlySpan<char> tail = p.Name.AsSpan(colon + 1);
                    while (!tail.IsEmpty)
                    {
                        int nextColon = tail.IndexOf(':');
                        ReadOnlySpan<char> part = nextColon >= 0 ? tail[..nextColon] : tail;
                        if (long.TryParse(part, CultureInfo.InvariantCulture, out long subVal))
                        {
                            subBuilder.Add(new IntLiteralExpr(subVal, default));
                        }

                        if (nextColon < 0)
                        {
                            break;
                        }

                        tail = tail[(nextColon + 1)..];
                    }

                    subscripts = subBuilder.ToImmutable();
                }

                fn.Parameters.Add(new ParsedFunctionParameter(
                    new VariableAccessExpr(pv, subscripts, IsBareArrayReference: p.IsByRef, default),
                    p.HasDefaultValue,
                    p.DefaultIntValue,
                    p.DefaultStrValue ?? string.Empty,
                    default));
            }
        }

        return fn;
    }

    private static ResolvedVariable? BuildFuncStaticFromModule(
        BytecodeModule module,
        string fnName,
        string baseName,
        VariableValueKind valKind)
    {
        // A plugin's function has its statics under the plugin's rules and in the plugin's sizes.
        Plugins.PluginUnit? owner = null;
        string staticName = $"{baseName}@{fnName}";
        if (module.Linked is { } linked && linked.FunctionOwners.TryGetValue(fnName, out owner))
        {
            staticName = linked.ScopeVariableName(owner, $"{baseName}@{owner.ShortName(fnName)}");
        }

        if (module.TryResolveStaticSlotId(staticName, out int slotId) &&
            module.TryGetStaticDescriptor(slotId) is { } desc)
        {
            return new ResolvedVariable
            {
                SlotId = desc.SlotId,
                Name = baseName,
                OwnerFunctionName = fnName,
                ValueKind = valKind,
                Scope = VariableScopeKind.FunctionStatic,
                ArrayRank = 1,
                Dimensions = desc.Dimensions,
            };
        }

        int defaultSize = GetDefaultFunctionStaticSize(owner?.Package.Module ?? module, baseName);
        if (defaultSize <= 0)
        {
            return null;
        }

        // The stored name may carry a '~' and a number, and the slot is made under it.
        int ownerAt = staticName.IndexOf('@');
        return new ResolvedVariable
        {
            SlotId = -1,
            Name = staticName[..ownerAt],
            OwnerFunctionName = fnName,
            ValueKind = valKind,
            Scope = VariableScopeKind.FunctionStatic,
            ArrayRank = 1,
            Dimensions = [defaultSize],
        };
    }

    private static int GetDefaultFunctionStaticSize(BytecodeModule module, string baseName)
    {
        StringComparison cmp = module.CompilerOptions.IgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        FunctionStaticDefaultSizes defaults = module.DefaultFunctionStaticSizes;

        if (baseName.Equals("LOCAL", cmp)) return defaults.Local;
        if (baseName.Equals("LOCALS", cmp)) return defaults.Locals;
        if (baseName.Equals("ARG", cmp)) return defaults.Arg;
        if (baseName.Equals("ARGS", cmp)) return defaults.Args;
        if (module.CompilerOptions.SkiaRealNumericProfile && baseName.Equals("LOCALF", cmp)) return defaults.Localf;
        if (module.CompilerOptions.SkiaRealNumericProfile && baseName.Equals("ARGF", cmp)) return defaults.Argf;
        return 0;
    }
}
