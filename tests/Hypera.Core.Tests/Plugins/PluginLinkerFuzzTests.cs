using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>Whatever is in a plugin, the game starts.</summary>
public sealed class PluginLinkerFuzzTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Header = "#HPR_INSTR GO()\n#HPR_INSTR FINE()\n";

    private const string GameScript = "@MAIN\nIF 0\n\tGO\nENDIF\nFINE\n@HELP\nPRINTL of the game\n@EVENTTURNEND\n#DIM I\nI = 1\n";

    /// <summary>Unusual but valid sources, each with the functions and variables that damage can then confuse.</summary>
    private static readonly string[] Sources =
    [
        "@A\nCALL HELP\n@HELP\n#DIM I\nI = 1\n@HELP\n#DIM I\nI = 2\n",
        "@A\nCALL EVENTTURNEND\n@EVENTTURNEND\n#DIM I\n#PRI\nI = 1\n@EVENTTURNEND\n#DIM I\n#LATER\nLOCAL = 1\n@EVENTTURNEND\n#ONLY\nRETURN 1\n",
        "@A\nFLAG:1 = 2\nLOCAL = 1\nLOCALS = x\nCALL Abc(1, \"s\")\nCALL aBC\n@Abc(ARG, ARGS)\n#DIMS S, 3\nS = %ARGS%\n@aBC\n#DIM ARG_X\n",
        "@A\n#DIM DYNAMIC D, 3\nALPHA = 1\nBETA:1 = 2\nGAMMA:1:1 = TWICE(3)\nCALL REFS(BETA)\n@REFS(R)\n#DIM REF R\nR:0 = 1\n@TWICE(ARG)\n#FUNCTION\nRETURNF ARG * 2\n",
        "@A\nRESULT = MACRO + GETNUM(TALENT, \"x\")\nCALLFORM H_{1}\nTRYCCALL NOWHERE\nCATCH\nENDCATCH\n@H_1(ARG = 3, ARGS = \"d\")\n#LOCALSIZE 5\nLOCAL:ARG = 1\n",
    ];

    private const string Declarations = "#DIM ALPHA\n#DIM BETA, 5\n#DIM GAMMA, 3, 3\n#DEFINE MACRO 3\n";

    private static readonly string[] Names =
    [
        "", " ", "@", "!", "~", "A", "a", "HELP", "help", "ALPHA", "alpha", "EVENTTURNEND", "LOCAL", "LOCAL@A",
        "local@a", "ARG@HELP", "FLAG", "NOSUCH", "alice.a!A", "alice.a!ALPHA", "HPR_X", "ß", "ſ", "İ", "漢字", "I@EVENTTURNEND",
    ];

    [Fact]
    public void ThousandsOfStrangePlugins_NeverKeepTheGameFromStarting()
    {
        PluginPackage fine = _kit.Plugin("zed.fine", "@A\nPRINTL fine\n", ["FINE()=A"]);
        PluginPackage[] bases = [_kit.Plugin("alice.a", "@A\n", ["GO()=A"])];
        BytecodeModule[] modules =
        [
            .. from source in Sources
               from ignoreCase in new[] { true, false }
               from profile in new[] { BytecodeOptimizationProfile.DebugUnoptimized, BytecodeOptimizationProfile.Release }
               select Module(
                   CompilerOptions.Default with { IgnoreCase = ignoreCase, CompatiCallEvent = true, OptimizationProfile = profile },
                   source,
                   Declarations),
        ];
        var random = new Random(20261223);
        var states = new Dictionary<string, int>();
        using HyperaGameHost insensitive = Game(GameScript, Header);
        using HyperaGameHost sensitive = Game(GameScript, Header, options: CompilerOptions.Default with { IgnoreCase = false, IgnoreUncalledFunction = false });
        BytecodeModule game = insensitive.Module;
        BytecodeModule cased = sensitive.Module;

        for (int round = 0; round < 4_000; round++)
        {
            BytecodeModule module = modules[round % modules.Length];
            for (int changes = round < modules.Length ? 0 : random.Next(1, 4); changes > 0; changes--)
            {
                module = Damage(module, random);
            }

            try
            {
                // Two of three skip the checks of opening, so that the linker itself meets what they would refuse.
                PluginPackage? plugin = round % 3 == 0
                    ? Opened(module, bases[0], round % 6 == 0 ? random : null)
                    : new PluginPackage(bases[0].Location, bases[0].Manifest, module, [], [], []);
                if (plugin is null)
                {
                    Count("refused");
                    continue;
                }

                PluginLinkResult result = PluginLinker.Link(round % 5 == 0 ? cased : game, [plugin, fine]);
                _ = new VariableStore(result.Module, new CharacterStore(result.Module.CompilerOptions, result.Module.ReplaceConfig), 0L);
                PluginBinding binding = result.Binding.Plugins[0];
                Count(binding.State == PluginBindingState.Linked ? "linked" : binding.Notes[0].Code);
                Assert.Equal(PluginBindingState.Linked, result.Binding.Plugins[1].State);

                // A whole host takes a while, so only some of them are started and run.
                if (round % 16 == 0)
                {
                    using HyperaGameHost host = Game(GameScript, Header, [plugin, fine]);
                    Assert.Equal("fine\n", Run(host));
                }
            }
            catch (Exception ex)
            {
                Assert.Fail($"Round {round}: {ex}");
            }
        }

        // The damage has to reach the linker, not only the checks before it.
        Assert.True(states.GetValueOrDefault("linked") > 500, Describe());
        Assert.True(states.GetValueOrDefault("HPX2199") > 0, Describe());

        void Count(string state) => states[state] = states.GetValueOrDefault(state) + 1;
        string Describe() => string.Join(", ", states.Select(static p => $"{p.Key} {p.Value}"));
    }

    private static PluginPackage? Opened(BytecodeModule module, PluginPackage manifest, Random? flip)
    {
        byte[] bytecode;
        try
        {
            bytecode = BytecodeSerializer.Serialize(module);
        }
        catch (Exception)
        {
            return null;
        }

        for (int i = flip?.Next(1, 4) ?? 0; i > 0; i--)
        {
            bytecode[flip!.Next(bytecode.Length)] ^= (byte)(1 << flip.Next(8));
        }

        using var hpx = new MemoryStream(Hpx(manifest.ManifestBytes, bytecode));
        return PluginPackage.Open(hpx, "alice.hpx").Package;
    }

    private static BytecodeModule Damage(BytecodeModule module, Random random)
    {
        ImmutableArray<FunctionDescriptor> functions = module.Functions;
        ImmutableArray<VariableSlotDescriptor> variables = module.StaticVariables;
        ImmutableArray<EventFunctionGroup> events = module.EventGroups;
        ImmutableArray<Instruction> code = module.Instructions;
        int Number() => random.Next(6) switch { 0 => -1, 1 => 0, 2 => 1, 3 => 987_654, 4 => int.MaxValue, _ => random.Next(64) };
        string Name() => random.Next(3) == 0 && functions.Length > 0
            ? functions[random.Next(functions.Length)].Name.ToLowerInvariant()
            : Names[random.Next(Names.Length)];

        switch (random.Next(8))
        {
            case 0 when variables.Length > 0:
            {
                int i = random.Next(variables.Length);
                VariableSlotDescriptor v = variables[i];
                variables = variables.SetItem(i, random.Next(7) switch
                {
                    0 => v with { Name = Name() },
                    1 => v with { Name = variables[random.Next(variables.Length)].Name },
                    2 => v with { SlotId = variables[random.Next(variables.Length)].SlotId },
                    3 => v with { Scope = (VariableScopeKind)random.Next(6), IsCharaData = random.Next(2) == 0 },
                    4 => v with { Dimensions = [.. Enumerable.Range(0, random.Next(4)).Select(_ => Number())] },
                    5 => v with { IsGameDefined = !v.IsGameDefined },
                    _ => v with { ValueKind = (VariableValueKind)random.Next(4), SlotId = Number() },
                });
                break;
            }

            case 1:
                variables = random.Next(2) == 0 && variables.Length > 0
                    ? variables.RemoveAt(random.Next(variables.Length))
                    : variables.Add(new VariableSlotDescriptor(random.Next(3000), Name(), VariableValueKind.Int, (VariableScopeKind)random.Next(6), [4]));
                break;

            case 2 when functions.Length > 0:
            {
                int i = random.Next(functions.Length);
                FunctionDescriptor f = functions[i];
                functions = functions.SetItem(i, random.Next(6) switch
                {
                    0 => f with { Name = Name() },
                    1 => f with { FunctionId = Number() },
                    2 => f with { ArgSlotId = Number(), ArgsSlotId = Number() },
                    3 => f with { EventFlags = (EventDirectiveFlags)random.Next(16), IsMethodFunction = !f.IsMethodFunction },
                    4 when f.Parameters.Length > 0 => f with { Parameters = f.Parameters.SetItem(0, f.Parameters[0] with { RegisterOrSlotIndex = Number() }) },
                    _ when f.LocalVariables.Length > 0 => f with
                    {
                        LocalVariables = f.LocalVariables.SetItem(0, f.LocalVariables[0] with { Name = Name(), SlotId = Number() }),
                    },
                    _ => f with { Name = functions[random.Next(functions.Length)].Name },
                });
                break;
            }

            case 3 when events.Length > 0:
            {
                int i = random.Next(events.Length);
                EventFunctionGroup group = events[i];
                events = random.Next(3) switch
                {
                    0 => events.SetItem(i, group with { EventName = Name() }),
                    1 => events.Add(group),
                    _ => events.SetItem(i, group with
                    {
                        OrderedHandlers = group.OrderedHandlers.Add(new EventHandlerEntry(Number(), (EventDirectiveFlags)random.Next(16), Number())),
                    }),
                };
                break;
            }

            default:
            {
                int i = random.Next(code.Length);
                Instruction instruction = code[i];
                code = code.SetItem(i, random.Next(3) switch
                {
                    0 => instruction with { Immediate = Number() },
                    1 => code[random.Next(code.Length)],
                    _ => instruction with { Op = code[random.Next(code.Length)].Op },
                });
                break;
            }
        }

        return new BytecodeModule
        {
            Header = module.Header,
            ModuleFlags = module.ModuleFlags,
            CompilerOptions = module.CompilerOptions,
            ReplaceConfig = module.ReplaceConfig,
            Instructions = code,
            DenseIntJumpTables = module.DenseIntJumpTables,
            SparseIntJumpTables = module.SparseIntJumpTables,
            StringJumpTables = module.StringJumpTables,
            IntConstants = module.IntConstants,
            StringConstants = module.StringConstants,
            Functions = functions,
            EventGroups = events,
            StaticVariables = variables,
            DefinedMacros = module.DefinedMacros,
            DefinedMacroBodies = module.DefinedMacroBodies,
            ExtensionImports = module.ExtensionImports,
            RequiredFeatures = module.RequiredFeatures,
            SourceMap = module.SourceMap,
            DefaultFunctionStaticSizes = module.DefaultFunctionStaticSizes,
        };
    }
}
