using System.Collections.Frozen;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;

namespace Hypera.Persistence;

// What a .heb file may not contain, whether or not the caller asks for bytecode verification. Loading such a file
// would end the process, allocate without bound or silently do nothing.
public static partial class BytecodeSerializer
{
    private static readonly FrozenSet<long> KnownBuiltinInstructions =
        Enum.GetValues<BuiltinInstructionKind>().Where(static k => k != 0).Select(static k => (long)k).ToFrozenSet();

    private static readonly FrozenSet<long> KnownBuiltinMethods =
        Enum.GetValues<BuiltinMethodKind>().Where(static k => k != 0).Select(static k => (long)k).ToFrozenSet();

    // The engine's own variables that it writes by itself, with the kind it writes. A game's variable of the same
    // name is not one of them.
    private static readonly FrozenDictionary<string, VariableValueKind> EngineWrittenVariables = new[]
    {
        (VariableValueKind.Int, "RESULT COUNT TARGET MASTER ASSI PLAYER ASSIPLAY SELECTCOM NEXTCOM PREVCOM BOUGHT MONEY DAY TIME "
            + "FLAG TFLAG ITEM ITEMSALES ITEMPRICE NOITEM UP DOWN LOSEBASE PALAMLV EXPLV PBAND EJAC RANDDATA GLOBAL"),
        (VariableValueKind.Str, "RESULTS GLOBALS STR SAVESTR TSTR SAVEDATA_TEXT TRAINNAME ITEMNAME ABLNAME TALENTNAME MARKNAME "
            + "EXPNAME PALAMNAME"),
    }.SelectMany(static g => g.Item2.Split(' ').Select(name => KeyValuePair.Create(name, g.Item1)))
        .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Those that are written as soon as a game is loaded, so that they must not be constants either.
    private static readonly FrozenSet<string> WrittenOnLoad = new[]
    {
        "ASSI", "TARGET", "MASTER", "PLAYER", "NEXTCOM", "PREVCOM", "PBAND", "EJAC", "PALAMLV", "EXPLV", "RESULT", "COUNT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static void CheckContents(BytecodeModule module, BytecodeReadOptions opts)
    {
        CheckStaticVariables(module, opts);
        CheckBuiltinNumbers(module.Instructions);
        CheckFunctionBodies(module.Functions);
        CheckEventFlags(module);
        CheckMacros(module, opts);
    }

    private static InvalidDataException Invalid(string message) => new("Invalid .heb module: " + message);

    private static void CheckStaticVariables(BytecodeModule module, BytecodeReadOptions opts)
    {
        long characterElements = 0;
        foreach (VariableSlotDescriptor v in module.StaticVariables)
        {
            if ((uint)v.SlotId >= (uint)opts.MaxStaticVariableCount)
            {
                throw Invalid($"variable '{v.Name}' has slot {v.SlotId}, outside 0..{opts.MaxStaticVariableCount - 1}.");
            }

            long elements = 1;
            foreach (int dimension in v.Dimensions.IsDefault ? [] : v.Dimensions)
            {
                long size = Math.Max(1, dimension);
                if (size > opts.MaxVariableTotalElements / elements)
                {
                    throw Invalid($"variable '{v.Name}' has more than {opts.MaxVariableTotalElements} elements.");
                }

                elements *= size;
            }

            bool isCharacter = v.IsCharaData || v.Scope == VariableScopeKind.CharacterDim;
            if (isCharacter)
            {
                // Every character gets its own copy, so these sizes are multiplied while the game runs.
                characterElements += elements;
                if (elements > opts.MaxCharacterVariableElements || characterElements > opts.MaxElementsPerCharacter)
                {
                    throw Invalid(
                        $"character variable '{v.Name}' is too large ({elements} elements; {opts.MaxCharacterVariableElements} "
                        + $"for one variable and {opts.MaxElementsPerCharacter} for one character are allowed).");
                }
            }

            if (v.IsGameDefined)
            {
                if (v.Scope == VariableScopeKind.BuiltinStatic)
                {
                    throw Invalid($"variable '{v.Name}' is both the game's and built in.");
                }
            }
            else if (EngineWrittenVariables.TryGetValue(v.Name, out VariableValueKind kind)
                && (isCharacter
                    || v.ValueKind != kind
                    || (WrittenOnLoad.Contains(v.Name) && (v.IsConst || v.Scope == VariableScopeKind.Constant))))
            {
                throw Invalid($"the built-in variable '{v.Name}' is declared in a way the engine cannot write to.");
            }
        }
    }

    private static void CheckBuiltinNumbers(ImmutableArray<Instruction> instructions)
    {
        for (int i = 0; i < instructions.Length; i++)
        {
            OpCode op = instructions[i].Op;
            if (op == OpCode.BuiltinInstruction
                    ? !KnownBuiltinInstructions.Contains(instructions[i].Immediate)
                    : op is OpCode.BuiltinCallInt or OpCode.BuiltinCallStr && !KnownBuiltinMethods.Contains(instructions[i].Immediate))
            {
                throw Invalid($"unknown built-in number {instructions[i].Immediate} for {op} at instruction {i}.");
            }
        }
    }

    // Bodies are the same range (event handlers and identical functions share one) or do not touch. The compiler
    // writes nothing else, and verifying overlapping bodies takes quadratic time.
    private static void CheckFunctionBodies(ImmutableArray<FunctionDescriptor> functions)
    {
        var bodies = new List<(int Start, int Count)>(functions.Length);
        foreach (FunctionDescriptor f in functions)
        {
            if (f.InstructionCount > 0)
            {
                bodies.Add((f.EntryPc, f.InstructionCount));
            }
        }

        bodies.Sort();
        for (int i = 1; i < bodies.Count; i++)
        {
            (int start, int count) = bodies[i - 1];
            if (bodies[i] != bodies[i - 1] && bodies[i].Start < (long)start + count)
            {
                throw Invalid($"function bodies overlap at instruction {bodies[i].Start}.");
            }
        }
    }

    private static void CheckEventFlags(BytecodeModule module)
    {
        const EventDirectiveFlags known =
            EventDirectiveFlags.Pri | EventDirectiveFlags.Later | EventDirectiveFlags.Only | EventDirectiveFlags.Single;
        if (module.Functions.Any(static f => (f.EventFlags & ~known) != 0)
            || module.EventGroups.Any(static g => !g.OrderedHandlers.IsDefault && g.OrderedHandlers.Any(static h => (h.Flags & ~known) != 0)))
        {
            throw Invalid("unknown event handler flags.");
        }
    }

    private static void CheckMacros(BytecodeModule module, BytecodeReadOptions opts)
    {
        ImmutableArray<string> bodies = module.DefinedMacroBodies.IsDefault ? [] : module.DefinedMacroBodies;
        if (bodies.Length != (module.DefinedMacros.IsDefault ? 0 : module.DefinedMacros.Length))
        {
            throw Invalid("every #DEFINE macro needs its replacement text.");
        }

        long total = 0;
        foreach (string body in bodies)
        {
            total += body.Length;
            if (body.Length > opts.MaxMacroBodyLength || total > opts.MaxMacroTextLength)
            {
                throw Invalid(
                    $"#DEFINE replacement text is too long ({opts.MaxMacroBodyLength} characters for one macro and "
                    + $"{opts.MaxMacroTextLength} for all are allowed).");
            }
        }
    }
}
