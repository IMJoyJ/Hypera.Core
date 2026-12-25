using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Plugins;

/// <summary>What the engine runs for a game and its enabled plugins, and who runs which instruction.</summary>
/// <param name="Module">The linked module, or the game module itself when no plugin serves anything.</param>
/// <param name="Binding">The report of <see cref="PluginBinder.Bind"/>.</param>
public sealed record PluginLinkResult(BytecodeModule Module, BindingReport Binding);

/// <summary>
/// Puts a game and its plugins into one module in memory. The game's arrays are shared and keep their numbers;
/// each plugin's code is a segment of its own, its functions follow the game's and its variables are numbered
/// from <see cref="LinkedPlugins.FirstPluginSlot"/>.
/// </summary>
public static class PluginLinker
{
    /// <param name="gameModule">The game's own module.</param>
    /// <param name="plugins">The enabled plugins in the player's order. Ids are unique.</param>
    public static PluginLinkResult Link(BytecodeModule gameModule, ImmutableArray<PluginPackage> plugins) =>
        Link(gameModule, plugins, PluginPolicy.Default);

    public static PluginLinkResult Link(BytecodeModule gameModule, ImmutableArray<PluginPackage> plugins, PluginPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(gameModule);
        ArgumentNullException.ThrowIfNull(policy);
        BytecodeModule game = gameModule.GameModule;
        if (plugins.IsDefault || !policy.AllowPlugins)
        {
            plugins = [];
        }

        if (plugins.Select(static p => p.Id).Distinct(StringComparer.Ordinal).Count() != plugins.Length)
        {
            throw new ArgumentException("Two of the plugins have the same id.", nameof(plugins));
        }

        if (plugins.IsEmpty && game.ExtensionImports.IsDefaultOrEmpty)
        {
            return new(game, BindingReport.Empty);
        }

        var shared = new SharedGame(game);
        var leftOut = new Dictionary<string, Diagnostic>(StringComparer.Ordinal);
        foreach (PluginPackage plugin in plugins.Where(_ => policy.ChecksTrust))
        {
            if (PluginTrust.Of(plugin, policy).Refusal(policy) is { } refusal)
            {
                leftOut.Add(plugin.Id, refusal);
            }
        }

        var relations = new PluginRelations(plugins, leftOut);
        var run = new LinkRun(
            shared, relations, policy, [.. relations.Plugins, .. plugins.Where(p => leftOut.ContainsKey(p.Id))], leftOut, new(StringComparer.Ordinal));
        while (true)
        {
            try
            {
                return LinkSet(run);
            }
            catch (PluginFault fault) when (run.Broken.Add(fault.Plugin.Id))
            {
                leftOut[fault.Plugin.Id] = Unexpected(fault.Plugin, fault.InnerException!);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !shared.Failed)
            {
                // The last line of defence: what no check foresaw leaves out one plugin, not the game.
                if (Blame(run) is not { } blamed || !run.Broken.Add(blamed.Plugin.Id))
                {
                    throw;
                }

                leftOut[blamed.Plugin.Id] = Unexpected(blamed.Plugin, blamed.Error);
            }
        }
    }

    private sealed record LinkRun(
        SharedGame Shared,
        PluginRelations Relations,
        PluginPolicy Policy,
        ImmutableArray<PluginPackage> Plugins,
        Dictionary<string, Diagnostic> LeftOut,
        HashSet<string> Broken);

    /// <summary>The first plugin with which linking fails, when those before it in the player's order link.</summary>
    private static (PluginPackage Plugin, Exception Error)? Blame(LinkRun run)
    {
        for (int count = 1; count <= run.Plugins.Length; count++)
        {
            try
            {
                LinkSet(run with { Plugins = run.Plugins[..count], LeftOut = new(run.LeftOut, StringComparer.Ordinal) });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !run.Shared.Failed)
            {
                return (run.Plugins[count - 1], ex);
            }
        }

        return null;
    }

    private static PluginLinkResult LinkSet(LinkRun run)
    {
        BytecodeModule game = run.Shared.Module;
        foreach (PluginPackage plugin in run.Plugins.Where(p => !run.LeftOut.ContainsKey(p.Id)))
        {
            if (Obstacle(run.Shared, plugin) is { } obstacle)
            {
                run.LeftOut.Add(plugin.Id, obstacle);
            }
        }

        while (true)
        {
            run.Relations.LeaveOutUnmet(run.Plugins, run.LeftOut);
            if (SharedStates.Obstacle([.. run.Plugins.Where(p => !run.LeftOut.ContainsKey(p.Id))], NameComparer(game)) is { } clash)
            {
                run.LeftOut.Add(clash.Id, clash.Reason);
                continue;
            }

            BindingReport report = PluginBinder.Bind(game.ExtensionImports, [.. run.Plugins.Select(p => Candidate(run, p))]);
            ImmutableHashSet<string> linked = [.. report.Plugins.Where(static p => p.State == PluginBindingState.Linked).Select(static p => p.Id)];
            if (linked.IsEmpty)
            {
                return new(game, report);
            }

            if (Refused(run, [.. run.Plugins.Where(p => linked.Contains(p.Id))], report) is not { } refused)
            {
                BytecodeModule module = Merge(run, [.. run.Plugins.Where(p => linked.Contains(p.Id))], report);
                report = module.Linked!.Report;
                if (run.Policy.Conflicts != PluginConflictPolicy.Refuse || report.Conflicts.FirstOrDefault(static c => !c.IsDeclared) is not { } conflict)
                {
                    return new(module, report);
                }

                refused = (conflict.Winner, PluginProblems.Error(
                    "HPX2113",
                    run.Plugins.First(p => p.Id == conflict.Winner).Location,
                    "'{0}' was left out, because it would take '{1}' away from '{2}'. To use '{0}', switch '{2}' off.",
                    conflict.Winner,
                    conflict.Target,
                    conflict.Loser));
            }

            run.LeftOut.Add(refused.Id, refused.Reason);
        }
    }

    private static BindingCandidate Candidate(LinkRun run, PluginPackage plugin)
    {
        bool isLeftOut = run.LeftOut.TryGetValue(plugin.Id, out Diagnostic reason);
        bool isBroken = run.Broken.Contains(plugin.Id);
        return new(
            plugin.Id,
            isBroken ? [] : plugin.Manifest.Instructions,
            isBroken ? [] : plugin.Module.ExtensionImports,
            isLeftOut ? reason with { Severity = DiagnosticSeverity.Error } : null)
        {
            IsAlwaysLinked = plugin.Manifest.Wraps.Any(w => WrapLinker.IsPresent(run.Shared.Module, w)),
            BuildsOn = [.. run.Plugins.Where(p => run.Relations.BuildsOn(plugin, p)).Select(static p => p.Id)],
            State = plugin.Manifest.State,
        };
    }

    private static (string Id, Diagnostic Reason)? Refused(LinkRun run, ImmutableArray<PluginPackage> linked, BindingReport report)
    {
        FunctionDescriptor? HandlerOf(string instruction) =>
            linked.FirstOrDefault(p => p.Id == ProviderOf(report, instruction)) is { } provider
                ? HandlerFunction(provider, instruction)
                : null;

        foreach (PluginPackage plugin in linked)
        {
            if (WrapLinker.InstructionObstacle(plugin, run.Plugins, HandlerOf) is { } obstacle)
            {
                return (plugin.Id, obstacle);
            }
        }

        return null;
    }

    private static string? ProviderOf(BindingReport report, string instruction) =>
        report.Plugins.FirstOrDefault(p => p.Serves.Contains(instruction, StringComparer.OrdinalIgnoreCase))?.Id;

    private static FunctionDescriptor HandlerFunction(PluginPackage plugin, string instruction)
    {
        string handler = plugin.Manifest.Instructions.First(
            i => string.Equals(i.Signature.Name, instruction, StringComparison.OrdinalIgnoreCase)).Handler;
        return plugin.Module.Functions[plugin.Module.GetEngineFunctionNameMap()[handler]];
    }

    /// <summary>Why a plugin cannot run together with a game.</summary>
    private static Diagnostic? Obstacle(SharedGame shared, PluginPackage plugin)
    {
        BytecodeModule game = shared.Module;
        BytecodeModule module = plugin.Module;
        if (PluginSelection.CheckEngine(plugin) is { } tooNew)
        {
            return tooNew with { Severity = DiagnosticSeverity.Error };
        }

        if (module.CompilerOptions.SkiaRealNumericProfile != game.CompilerOptions.SkiaRealNumericProfile)
        {
            return PluginProblems.Error("HPX2101", plugin.Location, "'{0}' cannot be used with this game, because they treat decimal numbers differently.", plugin.Id);
        }

        if (Defect(shared, plugin) is { } defect)
        {
            return defect;
        }

        foreach (FunctionDescriptor function in module.Functions)
        {
            string linkedName = plugin.Id + "!" + function.Name;
            if (game.FunctionExists(linkedName))
            {
                return PluginProblems.Error("HPX2102", plugin.Location, "'{0}' cannot be used with this game, because the game has a function named '@{1}'.", plugin.Id, linkedName);
            }
        }

        return WrapLinker.Obstacle(game, plugin);
    }

    /// <summary>Why a plugin could not be linked into any game.</summary>
    private static Diagnostic? Defect(SharedGame shared, PluginPackage plugin)
    {
        BytecodeModule module = plugin.Module;

        Diagnostic Damaged(string reason) =>
            PluginProblems.Error("HPX2104", plugin.Location, "'{0}' cannot be used, because its code is damaged: {1}", plugin.Id, reason);

        try
        {
            BytecodeVerifier.Verify(module);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Damaged(ex.Message);
        }

        foreach (PluginInstruction instruction in plugin.Manifest.Instructions)
        {
            if (!module.GetEngineFunctionNameMap().ContainsKey(instruction.Handler))
            {
                return PluginProblems.Error(
                    "HPX2106", plugin.Location, "'{0}' cannot be used, because it lacks the function '@{1}' of its instruction '{2}'.",
                    plugin.Id, instruction.Handler, instruction.Signature.Name);
            }
        }

        foreach (PluginWrap wrap in plugin.Manifest.Wraps)
        {
            if (!module.GetEngineFunctionNameMap().ContainsKey(wrap.Handler))
            {
                return PluginProblems.Error(
                    "HPX2106", plugin.Location, "'{0}' cannot be used, because it lacks the function '@{1}' of its instruction '{2}'.",
                    plugin.Id, wrap.Handler, wrap.Target);
            }
        }

        foreach (VariableSlotDescriptor variable in module.StaticVariables)
        {
            if (IsBuiltin(variable))
            {
                if (shared.Builtins.BuiltinSlot(variable.Name) is null)
                {
                    return PluginProblems.Error("HPX2105", plugin.Location, "'{0}' cannot be used, because it uses a built-in variable '{1}' that this engine does not have.", plugin.Id, variable.Name);
                }
            }
            else if (variable.IsCharaData || variable.Scope is VariableScopeKind.CharacterDim or VariableScopeKind.BuiltinStatic)
            {
                return PluginProblems.Error(
                    "HPX2107", plugin.Location, "'{0}' cannot be used, because it declares '{1}' as a variable of characters or of the engine, which only a game can do.",
                    plugin.Id, variable.Name);
            }
        }

        return null;
    }

    private sealed class PluginFault(PluginPackage plugin, Exception error) : Exception(error.Message, error)
    {
        public PluginPackage Plugin { get; } = plugin;
    }

    /// <summary>What all plugins of one link share with the game. A fault in here is the game's, not a plugin's.</summary>
    private sealed class SharedGame(BytecodeModule module)
    {
        private VariableStore? _builtins;

        public BytecodeModule Module { get; } = module;

        public bool Failed { get; private set; }

        // Built-ins are shared by name. The game's module need not list all of them, so a variable store of the game
        // alone says which number each one has.
        public VariableStore Builtins
        {
            get
            {
                if (_builtins is null)
                {
                    Failed = true;
                    _builtins = new VariableStore(Module, new CharacterStore(Module.CompilerOptions, Module.ReplaceConfig), 0L);
                    Failed = false;
                }

                return _builtins;
            }
        }
    }

    /// <summary>
    /// Links a plugin by itself, into a game with nothing in it, to find what would keep it out of every game.
    /// <see cref="PluginPackage"/> does this for each plugin that it opens.
    /// </summary>
    internal static Diagnostic? Rehearse(PluginPackage plugin)
    {
        try
        {
            var shared = new SharedGame(new BytecodeModule
            {
                Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
                CompilerOptions = CompilerOptions.Default with { SkiaRealNumericProfile = plugin.Module.CompilerOptions.SkiaRealNumericProfile },
            });
            if (Defect(shared, plugin) is { } defect)
            {
                return defect;
            }

            Relocate(
                0,
                0,
                plugin,
                shared.Builtins,
                ImmutableArray.CreateBuilder<FunctionDescriptor>(),
                ImmutableArray.CreateBuilder<VariableSlotDescriptor>(),
                new Dictionary<string, int>(NameComparer(shared.Module)),
                SharedStates.StoredNames([plugin], NameComparer(shared.Module)),
                new Dictionary<string, PluginUnit>(NameComparer(shared.Module)));
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Unexpected(plugin, ex);
        }
    }

    private static Diagnostic Unexpected(PluginPackage plugin, Exception error) => PluginProblems.Error(
        "HPX2199",
        plugin.Location,
        "'{0}' was left out, because linking it failed in a way that the engine did not expect. Please report this: {1}",
        plugin.Id,
        $"{error.GetType().Name}: {error.Message}");

    private static StringComparer NameComparer(BytecodeModule game) =>
        game.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static BytecodeModule Merge(LinkRun run, ImmutableArray<PluginPackage> plugins, BindingReport report)
    {
        SharedGame shared = run.Shared;
        BytecodeModule game = shared.Module;
        VariableStore builtins = shared.Builtins;

        var functions = game.Functions.ToBuilder();
        var variables = ImmutableArray.CreateBuilder<VariableSlotDescriptor>();
        var slotsByName = new Dictionary<string, int>(NameComparer(game));
        HashSet<string> sharedNames = SharedStates.StoredNames(plugins, NameComparer(game));
        var functionOwners = new Dictionary<string, PluginUnit>(NameComparer(game));
        var units = ImmutableArray.CreateBuilder<PluginUnit>(plugins.Length);

        foreach (PluginPackage plugin in plugins)
        {
            try
            {
                int state = plugins.IndexOf(plugins.First(p => p.Manifest.State == plugin.Manifest.State));
                units.Add(Relocate(units.Count, state, plugin, builtins, functions, variables, slotsByName, sharedNames, functionOwners));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !shared.Failed)
            {
                // Here the plugin at fault is known, even when a later one is why it takes part.
                throw new PluginFault(plugin, ex);
            }
        }

        ImmutableArray<PluginUnit> all = units.MoveToImmutable();

        int[] Bindings(string? importer, int count)
        {
            var bindings = new int[count];
            Array.Fill(bindings, -1);
            foreach (InstructionBinding binding in report.Instructions)
            {
                if (binding.ImporterId == importer && binding.ProviderId is { } provider && binding.Handler is { } handler)
                {
                    bindings[binding.ImportIndex] = all.First(u => u.Id == provider).Functions[handler];
                }
            }

            return bindings;
        }

        foreach (PluginUnit unit in all)
        {
            Bindings(unit.Id, unit.Package.Module.ExtensionImports.Length).CopyTo(unit.Bindings, 0);
        }

        (WrapTable wraps, ImmutableArray<Instruction> gameInstructions) = WrapLinker.Build(
            game,
            all,
            functions,
            builtins,
            instruction => ProviderOf(report, instruction) is { } provider && all.FirstOrDefault(u => u.Id == provider) is { } unit
                ? unit.FunctionBase + HandlerFunction(unit.Package, instruction).FunctionId
                : -1);
        ImmutableArray<PluginConflict> overridden =
        [
            .. WrapLinker.Overrides(wraps, functions).Select(o => new PluginConflict(o.Target, o.Upper.Id, o.Lower.Id)
            {
                IsDeclared = run.Relations.BuildsOn(o.Upper, o.Lower),
            }),
        ];
        ImmutableArray<(string Id, Diagnostic Note)> notes =
        [
            .. overridden.Select(static o => (o.Loser, BindingProblems.NeverReached(o))),
            .. SharedStates.Coincidences(plugins, NameComparer(game), run.Relations.BuildsOn),
        ];
        report = report with
        {
            Plugins = [.. report.Plugins.Select(p => p with { Notes = [.. p.Notes, .. notes.Where(n => n.Id == p.Id).Select(static n => n.Note)] })],
            CrossStateAccess = SharedStates.Accesses(plugins),
            Conflicts = [.. report.Conflicts, .. overridden],
            Wraps =
            [
                .. wraps.Chains.Select(static c => new WrapBinding(
                    c.Target, [.. c.Layers.Reverse().Where(static l => !l.IsBase).Select(static l => l.Owner!.Id)])),
            ],
        };

        return new BytecodeModule
        {
            Header = game.Header,
            ModuleFlags = game.ModuleFlags,
            CompilerOptions = game.CompilerOptions,
            ReplaceConfig = game.ReplaceConfig,
            Instructions = gameInstructions,
            DenseIntJumpTables = game.DenseIntJumpTables,
            SparseIntJumpTables = game.SparseIntJumpTables,
            StringJumpTables = game.StringJumpTables,
            IntConstants = game.IntConstants,
            StringConstants = game.StringConstants,
            Functions = functions.ToImmutable(),
            EventGroups = game.EventGroups,
            StaticVariables = [.. game.StaticVariables, .. variables],
            DefinedMacros = game.DefinedMacros,
            DefinedMacroBodies = game.DefinedMacroBodies,
            ExtensionImports = game.ExtensionImports,
            RequiredFeatures = game.RequiredFeatures,
            SourceMap = game.SourceMap,
            DefaultFunctionStaticSizes = game.DefaultFunctionStaticSizes,
            Linked = new LinkedPlugins
            {
                Game = game,
                Units = all,
                GameBindings = [.. Bindings(null, game.ExtensionImports.Length).Select(wraps.TopOf)],
                Report = report,
                Variables = variables.ToImmutable(),
                SlotsByName = slotsByName,
                FunctionOwners = functionOwners,
                Wraps = wraps,
            },
        };
    }

    private static PluginUnit Relocate(
        int order,
        int state,
        PluginPackage plugin,
        VariableStore builtins,
        ImmutableArray<FunctionDescriptor>.Builder functions,
        ImmutableArray<VariableSlotDescriptor>.Builder variables,
        Dictionary<string, int> slotsByName,
        HashSet<string> sharedNames,
        Dictionary<string, PluginUnit> functionOwners)
    {
        BytecodeModule module = plugin.Module;
        int functionBase = functions.Count;
        var byName = new Dictionary<string, int>(module.GetEngineFunctionNameMap().Count, ((Dictionary<string, int>)module.GetEngineFunctionNameMap()).Comparer);
        foreach ((string name, int index) in module.GetEngineFunctionNameMap())
        {
            byName.Add(name, functionBase + index);
        }

        IReadOnlyDictionary<string, EventFunctionGroup> eventMap = module.GetEventGroupMap();
        var events = new Dictionary<string, EventFunctionGroup>(eventMap.Count, ((Dictionary<string, EventFunctionGroup>)eventMap).Comparer);
        foreach ((string name, EventFunctionGroup group) in eventMap)
        {
            events.Add(name, group with
            {
                OrderedHandlers = [.. group.OrderedHandlers.Select(h => h with { FunctionId = functionBase + h.FunctionId })],
            });
        }

        var ownVariables = new Dictionary<string, string>(module.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var unit = new PluginUnit
        {
            Package = plugin,
            Index = order,
            StateIndex = state,
            FunctionBase = functionBase,
            Bindings = new int[module.ExtensionImports.Length],
            Functions = byName,
            Events = events,
            Variables = ownVariables,
        };

        var slots = new Dictionary<int, int>(module.StaticVariables.Length);
        var storedNames = new Dictionary<int, string>(module.StaticVariables.Length);
        var repeats = new Dictionary<string, int>(slotsByName.Comparer);
        foreach (VariableSlotDescriptor variable in module.StaticVariables)
        {
            if (IsBuiltin(variable))
            {
                slots[variable.SlotId] = builtins.BuiltinSlot(variable.Name)!.Value;
                continue;
            }

            // Two declarations may have one name: several functions of one name, or names that differ only in case.
            // The stored name of each has to be its own, under the game's rule for case as well.
            int slot = LinkedPlugins.FirstPluginSlot + variables.Count;
            bool isShared = !variable.IsConst && !variable.Name.Contains('@', StringComparison.Ordinal);
            string Stored(string name) => isShared || name.Contains('@', StringComparison.Ordinal) ? unit.StoredName(name) : unit.LinkedName(name);
            string name = !isShared && sharedNames.Contains(unit.LinkedName(variable.Name)) ? variable.Name + "~" : variable.Name;
            string stored = Stored(name);
            if (isShared
                && slotsByName.TryGetValue(stored, out int taken)
                && variables[taken - LinkedPlugins.FirstPluginSlot].Owner != unit)
            {
                slots[variable.SlotId] = taken;
                storedNames[variable.SlotId] = stored;
                ownVariables.TryAdd(variable.Name, stored);
                variables[taken - LinkedPlugins.FirstPluginSlot] = variable with { SlotId = taken, Name = stored, Owner = unit };
                continue;
            }

            if (slotsByName.ContainsKey(stored))
            {
                int repeat = repeats.GetValueOrDefault(stored, 1);
                string candidate;
                do
                {
                    candidate = Stored(PluginUnit.Numbered(name, ++repeat));
                }
                while (slotsByName.ContainsKey(candidate));

                repeats[stored] = repeat;
                stored = candidate;
            }

            slots[variable.SlotId] = slot;
            storedNames[variable.SlotId] = stored;
            ownVariables.TryAdd(variable.Name, stored);
            slotsByName.Add(stored, slot);
            variables.Add(variable with { SlotId = slot, Name = stored, Owner = unit });
        }

        int Slot(int slotId) => slotId < 0 ? slotId : slots[slotId];

        var code = new Instruction[module.Instructions.Length];
        for (int pc = 0; pc < code.Length; pc++)
        {
            // Only static slots and function ids change: jump targets, constants and jump tables belong to the segment.
            Instruction instruction = module.Instructions[pc];
            if (BytecodePostLinkOptimizer.TryGetDirectStaticSlot(in instruction, out int slot) && slot >= 0)
            {
                instruction = BytecodePostLinkOptimizer.WithStaticSlot(in instruction, slots[slot]);
            }
            else if (instruction.Op is OpCode.Call or OpCode.TryCall or OpCode.JumpFunc or OpCode.TryJumpFunc && instruction.Immediate >= 0)
            {
                instruction = instruction with { Immediate = instruction.Immediate + functionBase };
            }

            code[pc] = instruction;
        }

        unit.Code = new CodeSegment(
            unit,
            ImmutableCollectionsMarshal.AsImmutableArray(code),
            module.IntConstants,
            module.StringConstants,
            module.DenseIntJumpTables,
            module.SparseIntJumpTables,
            module.StringJumpTables,
            module.SourceMap);

        for (int i = 0; i < module.Functions.Length; i++)
        {
            FunctionDescriptor function = module.Functions[i];
            string linkedName = unit.LinkedName(function.Name);
            functionOwners.TryAdd(linkedName, unit);
            functions.Add(function with
            {
                FunctionId = functionBase + i,
                Name = linkedName,
                Parameters = [.. function.Parameters.Select(p => IsStaticParameter(function, p) ? p with { RegisterOrSlotIndex = Slot(p.RegisterOrSlotIndex) } : p)],
                LocalVariables =
                [
                    .. function.LocalVariables.Select(v => v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
                        ? v
                        : v with
                        {
                            SlotId = slots.GetValueOrDefault(v.SlotId, v.SlotId),
                            Name = v.Name.Contains('@', StringComparison.Ordinal)
                                ? storedNames.GetValueOrDefault(v.SlotId) ?? unit.StoredName(v.Name)
                                : v.Name,
                            Owner = unit,
                        }),
                ],
                ArgSlotId = Slot(function.ArgSlotId),
                ArgsSlotId = Slot(function.ArgsSlotId),
                ArgfSlotId = Slot(function.ArgfSlotId),
                Segment = unit.Code,
            });
        }

        return unit;
    }

    internal static bool IsBuiltin(VariableSlotDescriptor variable) =>
        !variable.IsGameDefined
        && (variable.Scope != VariableScopeKind.FunctionStatic || !variable.Name.Contains('@', StringComparison.Ordinal));

    /// <summary>Whether a parameter is a static variable, and its index therefore a slot number.</summary>
    private static bool IsStaticParameter(FunctionDescriptor function, FunctionParameterDescriptor parameter)
    {
        if (parameter.IsByRef || parameter.RegisterOrSlotIndex < 0)
        {
            return false;
        }

        int colon = parameter.Name.IndexOf(':');
        ReadOnlySpan<char> name = colon > 0 ? parameter.Name.AsSpan(0, colon) : parameter.Name;
        foreach (VariableSlotDescriptor local in function.LocalVariables)
        {
            if (local.Scope == VariableScopeKind.FunctionDynamic
                && local.SlotId == parameter.RegisterOrSlotIndex
                && local.ValueKind == parameter.ValueKind
                && name.Equals(local.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
