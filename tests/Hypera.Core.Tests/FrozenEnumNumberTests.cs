using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence.Replay;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Xunit;

namespace Hypera.Tests;

public sealed class FrozenEnumNumberTests
{
    private const string Why =
        "These numbers are written into published .heb, .hss and .hrep files. Published packages do not contain " +
        "source code, so players cannot recompile them: a changed, removed or reused number silently breaks " +
        "their games and saves. Keep every existing number. Give a new member a number that was never used " +
        "and add one line for it to Fixtures/frozen-enum-numbers.txt.";

    private static readonly Type[] FrozenEnums =
    [
        // Bytecode (.heb)
        typeof(OpCode), typeof(BuiltinInstructionKind), typeof(BuiltinMethodKind), typeof(CallArgTag),
        typeof(PrintModifierFlags), typeof(CmpPredicate), typeof(ImplicitCharaKind), typeof(FormatStr1ValueKind),
        typeof(FormatStr1PrintKind), typeof(StrFormFormatFlags), typeof(VariableSlotOrigin), typeof(SystemPhaseKind),
        typeof(AudioSubOp), typeof(BytecodeModuleFlags), typeof(VariableValueKind), typeof(VariableScopeKind),
        typeof(EventDirectiveFlags), typeof(SifBlankLineBehavior), typeof(DisplayWarningFlag),
        typeof(TextDrawingMode), typeof(ReduceArgumentOnLoadFlag), typeof(TextEditorType), typeof(UseLanguage),
        typeof(ExtensionValueKind), typeof(FunctionAttributes),
        // Save states (.hss); InputRequestKind and WaitInputFlags are also used by bytecode
        typeof(VariableSlotStorageEncoding), typeof(BoundRefTargetKind), typeof(SystemFlowState),
        typeof(EngineStepStatus), typeof(InputRequestKind), typeof(WaitInputFlags), typeof(FontStyleFlags),
        typeof(TextAlignment), typeof(PixelSamplingMode), typeof(ConsolePartKind), typeof(DivDisplayMode),
        typeof(GraphicsDashStyle), typeof(GraphicsDashCap),
        // Replays (.hrep)
        typeof(ReplayFormatFlags), typeof(ReplayEventKind), typeof(BoundarySkipKind),
    ];

    [Fact]
    public void FileFacingEnumNumbers_MatchTheFrozenFixture()
    {
        Dictionary<(string Enum, string Member), long> frozen = ReadFixture();
        var actual = new Dictionary<(string Enum, string Member), long>();
        foreach (Type type in FrozenEnums)
        {
            // KnownMask is a validation mask that grows with each new flag; it is never written to a file.
            foreach (string member in Enum.GetNames(type).Where(n => n != "KnownMask"))
            {
                actual.Add((type.Name, member), Convert.ToInt64(Enum.Parse(type, member), CultureInfo.InvariantCulture));
            }
        }

        var problems = new List<string>();
        foreach ((var key, long number) in frozen)
        {
            if (!actual.TryGetValue(key, out long now))
            {
                problems.Add($"{key.Enum}.{key.Member} ({number}) no longer exists.");
            }
            else if (now != number)
            {
                problems.Add($"{key.Enum}.{key.Member} changed from {number} to {now}.");
            }
        }

        foreach ((var key, long number) in actual.Where(a => !frozen.ContainsKey(a.Key)))
        {
            problems.Add($"{key.Enum}.{key.Member} = {number} is not in the fixture.");
        }

        foreach (var shared in actual.GroupBy(a => (a.Key.Enum, a.Value)).Where(g => g.Count() > 1))
        {
            problems.Add($"{shared.Key.Enum} uses number {shared.Key.Value} for {string.Join(" and ", shared.Select(a => a.Key.Member))}.");
        }

        Assert.True(problems.Count == 0, Why + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    private static Dictionary<(string Enum, string Member), long> ReadFixture()
    {
        using Stream stream = typeof(FrozenEnumNumberTests).Assembly.GetManifestResourceStream("frozen-enum-numbers.txt")!;
        using var reader = new StreamReader(stream);
        var entries = new Dictionary<(string Enum, string Member), long>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] columns = line.Split(',', StringSplitOptions.TrimEntries);
            entries.Add((columns[0], columns[1]), long.Parse(columns[2], CultureInfo.InvariantCulture));
        }

        return entries;
    }
}
