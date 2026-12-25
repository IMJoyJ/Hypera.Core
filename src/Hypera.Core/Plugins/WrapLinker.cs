using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Plugins;

internal static class WrapLinker
{
    private sealed record Claim(PluginUnit Unit, int HandlerId);

    private sealed record Target(string Name, WrapKind Kind)
    {
        public FunctionDescriptor? Function { get; init; }

        public WrapTarget? Builtin { get; init; }
    }

    public static bool IsPresent(BytecodeModule game, PluginWrap wrap) =>
        !wrap.IsFunction || IsEvent(game, wrap.Target[1..]) || FunctionOf(game, wrap.Target[1..]) is not null;

    public static Diagnostic? Obstacle(BytecodeModule game, PluginPackage plugin)
    {
        foreach (PluginWrap wrap in plugin.Manifest.Wraps.Where(static w => w.IsFunction))
        {
            string name = wrap.Target[1..];
            WrapShape shape;
            if (FunctionOf(game, name) is { } target)
            {
                shape = WrapShape.Of(wrap.Target, target);
            }
            else if (IsEvent(game, name))
            {
                shape = WrapShape.OfEvent(wrap.Target);
            }
            else if (wrap.IsOptional)
            {
                continue;
            }
            else
            {
                return game.GetEngineFunctionNameMap().ContainsKey(name)
                    ? PluginProblems.Error(
                        "HPX2111", plugin.Location, "'{0}' cannot be used with this game, because it wraps '{1}', which the game keeps to itself.", plugin.Id, wrap.Target)
                    : PluginProblems.Error(
                        "HPX2110", plugin.Location, "'{0}' cannot be used with this game, because it wraps '{1}', which the game does not have.", plugin.Id, wrap.Target);
            }

            if (Misfit(plugin, wrap, shape) is { } misfit)
            {
                return misfit;
            }
        }

        return null;
    }

    public static Diagnostic? InstructionObstacle(
        PluginPackage plugin, ImmutableArray<PluginPackage> plugins, Func<string, FunctionDescriptor?> handlerOf)
    {
        foreach (PluginWrap wrap in plugin.Manifest.Wraps.Where(static w => !w.IsFunction && WrapTargets.Find(w.Target) is null))
        {
            if (handlerOf(wrap.Target) is { } handler)
            {
                if (Misfit(plugin, wrap, WrapShape.Of(wrap.Target, handler)) is { } misfit)
                {
                    return misfit;
                }
            }
            else if (!wrap.IsOptional && !plugins.Any(p => p != plugin && p.Manifest.Provides(wrap.Target)))
            {
                return PluginProblems.Error(
                    "HPX2112", plugin.Location, "'{0}' was left out, because it wraps the instruction '{1}', which no enabled plugin provides.", plugin.Id, wrap.Target);
            }
        }

        return null;
    }

    private static Diagnostic? Misfit(PluginPackage plugin, PluginWrap wrap, WrapShape shape)
    {
        BytecodeModule module = plugin.Module;
        FunctionDescriptor handler = module.Functions[module.GetEngineFunctionNameMap()[wrap.Handler]];
        foreach (Diagnostic problem in shape.Check(module, handler, plugin.Location, default))
        {
            return problem;
        }

        return null;
    }

    private static FunctionDescriptor? FunctionOf(BytecodeModule game, string name) =>
        game.GetEngineFunctionNameMap().TryGetValue(name, out int id) && (game.Functions[id].Attributes & FunctionAttributes.BodyOmitted) == 0
            ? game.Functions[id]
            : null;

    private static bool IsEvent(BytecodeModule game, string name) =>
        game.GetEventGroupMap().ContainsKey(name) || SymbolTable.IsEventFunctionName(name, game.CompilerOptions.IgnoreCase);

    public static (WrapTable Table, ImmutableArray<Instruction> GameInstructions) Build(
        BytecodeModule game,
        ImmutableArray<PluginUnit> units,
        ImmutableArray<FunctionDescriptor>.Builder functions,
        VariableStore builtins,
        Func<string, int> providerOf)
    {
        var claims = new Dictionary<string, (Target Target, List<Claim> Claims)>(
            game.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (PluginUnit unit in units)
        {
            foreach (PluginWrap wrap in unit.Package.Manifest.Wraps)
            {
                if (Resolve(game, wrap, functions, providerOf) is not { } target)
                {
                    continue;
                }

                if (!claims.TryGetValue(target.Name, out (Target, List<Claim> Claims) claimed))
                {
                    claims.Add(target.Name, claimed = (target, []));
                }

                claimed.Claims.Add(new(unit, unit.Functions[wrap.Handler]));
            }
        }

        if (claims.Count == 0)
        {
            return (WrapTable.None, game.Instructions);
        }

        int firstFrame = functions.Count;
        int resultCount = Math.Min(builtins.GetSlotDimension0(builtins.ResultSlotId), ushort.MaxValue - WrapFrame.Result);
        int resultsCount = Math.Min(builtins.GetSlotDimension0(builtins.ResultsSlotId), ushort.MaxValue - WrapFrame.Results);
        var chains = ImmutableArray.CreateBuilder<WrapChain>(claims.Count);
        var layers = ImmutableArray.CreateBuilder<WrapLayer>();
        foreach ((Target target, List<Claim> claimed) in claims.Values)
        {
            var chain = new WrapChain
            {
                Target = target.Name,
                Kind = target.Kind,
                FunctionId = target.Function?.FunctionId ?? -1,
                Returns = target.Builtin?.Returns ?? (target.Function is { IsMethodFunction: true } method ? method.MethodReturnKind : null),
                CapturesArguments = target.Builtin is { HasWindow: false },
                CapturedTags = [.. (target.Builtin?.Parameters ?? []).Select(static p => p == ExtensionValueKind.Str ? CallArgTag.Str : CallArgTag.Int)],
            };
            var own = ImmutableArray.CreateBuilder<WrapLayer>(claimed.Count + 1);
            foreach (Claim? claim in claimed.Append(null).Reverse())
            {
                var layer = new WrapLayer
                {
                    Chain = chain,
                    Index = own.Count,
                    Owner = claim?.Unit,
                    HandlerId = claim?.HandlerId ?? -1,
                    FrameFunctionId = functions.Count,
                };
                functions.Add(FrameFunction(layer, layers.Count, resultCount, resultsCount));
                own.Add(layer);
                layers.Add(layer);
            }

            chain.Layers = own.MoveToImmutable();
            chains.Add(chain);
        }

        var table = Index(game, chains.MoveToImmutable(), layers.ToImmutable(), firstFrame);
        foreach (PluginUnit unit in units)
        {
            for (int i = 0; i < unit.Bindings.Length; i++)
            {
                unit.Bindings[i] = table.TopOf(unit.Bindings[i]);
            }

            ImmutableArray<Instruction> rewritten = table.Weave(unit.Code, unit.Package.Module.Functions);
            if (rewritten == unit.Code.Instructions)
            {
                continue;
            }

            unit.Code = unit.Code with { Instructions = rewritten };
            for (int f = unit.FunctionBase; f < unit.FunctionBase + unit.Package.Module.Functions.Length; f++)
            {
                functions[f] = functions[f] with { Segment = unit.Code };
            }
        }

        return (table, table.Weave(game.OwnCode, game.Functions));
    }

    public static IEnumerable<(string Target, PluginPackage Upper, PluginPackage Lower)> Overrides(
        WrapTable table, ImmutableArray<FunctionDescriptor>.Builder functions)
    {
        bool ReachesNext(WrapLayer layer, int chainIndex)
        {
            FunctionDescriptor handler = functions[layer.HandlerId];
            foreach (Instruction insn in handler.Segment!.Instructions.AsSpan().Slice(handler.EntryPc, handler.InstructionCount))
            {
                if (insn.Op switch
                {
                    OpCode.CallBase => true,
                    LinkOpCode.WrapSite => insn.Immediate == chainIndex,
                    OpCode.Call or OpCode.TryCall => insn.Immediate == layer.Chain.Top.FrameFunctionId,
                    OpCode.CallExtension => layer.Owner!.Bindings[insn.Immediate] == layer.Chain.Top.FrameFunctionId,
                    _ => false,
                })
                {
                    return true;
                }
            }

            return false;
        }

        foreach ((int index, WrapChain chain) in table.Chains.Index())
        {
            int at = chain.Layers.Length - 1;
            while (at > 0 && ReachesNext(chain.Layers[at], index))
            {
                at--;
            }

            if (at == 0)
            {
                continue;
            }

            PluginPackage upper = chain.Layers[at].Owner!.Package;
            for (int lower = at - 1; lower > 0; lower--)
            {
                yield return (chain.Target, upper, chain.Layers[lower].Owner!.Package);
            }

            if (chain.FunctionId >= 0 && functions[chain.FunctionId].Segment?.Owner is { } provider && provider.Package != upper)
            {
                yield return (chain.Target, upper, provider.Package);
            }
        }
    }

    private static Target? Resolve(
        BytecodeModule game, PluginWrap wrap, ImmutableArray<FunctionDescriptor>.Builder functions, Func<string, int> providerOf)
    {
        if (!wrap.IsFunction)
        {
            if (WrapTargets.Find(wrap.Target) is { } builtin)
            {
                return new(builtin.Name, builtin.Kind) { Builtin = builtin };
            }

            int provider = providerOf(wrap.Target);
            return provider < 0 ? null : new(wrap.Target.ToUpperInvariant(), WrapKind.Function) { Function = functions[provider] };
        }

        string name = wrap.Target[1..];
        if (FunctionOf(game, name) is { } function)
        {
            return new("@" + function.Name, WrapKind.Function) { Function = function };
        }

        return IsEvent(game, name) ? new("@" + name.ToUpperInvariant(), WrapKind.Event) : null;
    }

    private static FunctionDescriptor FrameFunction(WrapLayer layer, int index, int resultCount, int resultsCount) => new(
        layer.FrameFunctionId,
        layer.Owner?.LinkedName(layer.Chain.Target) ?? layer.Chain.Target,
        0,
        WrapFrame.InstructionCount,
        (ushort)(WrapFrame.Result + (layer.IsBase ? 0 : resultCount)),
        (ushort)(WrapFrame.Results + (layer.IsBase ? 0 : resultsCount)),
        layer.Chain.Returns is not null,
        layer.Chain.Returns,
        EventDirectiveFlags.None,
        [new FunctionParameterDescriptor(string.Empty, VariableValueKind.Int, false, -1)],
        [])
    {
        Segment = new CodeSegment(
            layer.Owner,
            [Instruction.Simple(LinkOpCode.WrapEnter, index), Instruction.Simple(LinkOpCode.WrapLeave, index)],
            [], [], [], [], [], SourceMap.Empty),
    };

    private static WrapTable Index(
        BytecodeModule game, ImmutableArray<WrapChain> chains, ImmutableArray<WrapLayer> layers, int firstFrame)
    {
        var gameNames = (Dictionary<string, int>)game.GetEngineFunctionNameMap();
        Dictionary<string, int>? names = null;
        var tops = new Dictionary<int, int>();
        var events = new Dictionary<string, WrapChain>(gameNames.Comparer);
        foreach (WrapChain chain in chains)
        {
            if (chain.Kind == WrapKind.Event)
            {
                events.Add(chain.Target[1..], chain);
            }
            else if (chain.Kind == WrapKind.Function)
            {
                tops.Add(chain.FunctionId, chain.Top.FrameFunctionId);
                if (chain.Target.StartsWith('@'))
                {
                    names ??= new(gameNames, gameNames.Comparer);
                    names[chain.Target[1..]] = chain.Top.FrameFunctionId;
                }
            }
        }

        return new()
        {
            Chains = chains,
            Layers = layers,
            FirstFrameFunction = firstFrame,
            FunctionsByName = names,
            TopByFunction = tops,
            Events = events,
            Sites = chains.Index()
                .Where(static c => c.Item.Kind is WrapKind.Call or WrapKind.Action)
                .ToDictionary(static c => c.Item.Target, static c => c.Index, StringComparer.Ordinal),
        };
    }
}
