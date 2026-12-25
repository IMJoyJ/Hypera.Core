using System.Collections.Frozen;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;
using System.Text;

namespace Hypera.Persistence;

// What a .heb file may not contain, whether or not the caller asks for bytecode verification. Loading such a file
// would end the process, allocate without bound or silently do nothing.
public static partial class BytecodeSerializer
{
    private static readonly FrozenSet<long> KnownBuiltinInstructions =
        Enum.GetValues<BuiltinInstructionKind>().Where(static k => k != 0).Select(static k => (long)k).ToFrozenSet();

    private static readonly FrozenSet<long> KnownBuiltinMethods =
        Enum.GetValues<BuiltinMethodKind>().Where(static k => k != 0).Select(static k => (long)k).ToFrozenSet();

    private static readonly FrozenSet<long> KnownAudioOperations =
        Enum.GetValues<AudioSubOp>().Select(static k => (long)k).ToFrozenSet();

    // The engine's own variables that it writes by itself, with the kind it writes. A game's variable of the same
    // name is not one of them.
    internal static readonly FrozenDictionary<string, VariableValueKind> EngineWrittenVariables = new[]
    {
        (VariableValueKind.Int, "RESULT COUNT TARGET MASTER ASSI PLAYER ASSIPLAY SELECTCOM NEXTCOM PREVCOM BOUGHT MONEY DAY TIME "
            + "FLAG TFLAG ITEM ITEMSALES ITEMPRICE NOITEM UP DOWN LOSEBASE PALAMLV EXPLV PBAND EJAC RANDDATA GLOBAL"),
        (VariableValueKind.Str, "RESULTS GLOBALS STR SAVESTR TSTR SAVEDATA_TEXT TRAINNAME ITEMNAME ABLNAME TALENTNAME MARKNAME "
            + "EXPNAME PALAMNAME"),
    }.SelectMany(static g => g.Item2.Split(' ').Select(name => KeyValuePair.Create(name, g.Item1)))
        .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Those that are written as soon as a game is loaded, so that they must not be constants either.
    internal static readonly FrozenSet<string> WrittenOnLoad = new[]
    {
        "ASSI", "TARGET", "MASTER", "PLAYER", "NEXTCOM", "PREVCOM", "PBAND", "EJAC", "PALAMLV", "EXPLV", "RESULT", "COUNT",
        "NOITEM",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why the writer refuses a module, in the words of its author: the variable or macro to change. Returns
    /// <see langword="null"/> for the faults that no script can cause.
    /// </summary>
    private static string? RefusalForAuthor(BytecodeModule module, BytecodeReadOptions opts)
    {
        static string Say(string key, params object[] args) => HyperaLocalizer.Default.Format(
            key,
            null,
            null,
            Array.ConvertAll(args, static a => Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture)!));

        long characterElements = 0;
        IEnumerable<VariableSlotDescriptor> variables = AuthorVariables(module);
        foreach (VariableSlotDescriptor v in variables)
        {
            double elements = 1;
            foreach (int dimension in v.Dimensions.IsDefault ? [] : v.Dimensions)
            {
                elements *= Math.Max(1, dimension);
            }

            bool isCharacter = v.IsCharaData || v.Scope == VariableScopeKind.CharacterDim;
            if (elements > opts.MaxVariableTotalElements)
            {
                return Say("diag.heb.variable_too_large", v.Name, elements, opts.MaxVariableTotalElements);
            }

            if (isCharacter)
            {
                if (elements > opts.MaxCharacterVariableElements)
                {
                    return Say("diag.heb.variable_too_large", v.Name, elements, opts.MaxCharacterVariableElements);
                }

                characterElements += (long)elements;
                if (characterElements > opts.MaxElementsPerCharacter)
                {
                    return Say("diag.heb.character_data_too_large", v.Name, opts.MaxElementsPerCharacter);
                }
            }

            if (!v.IsGameDefined
                && WrittenOnLoad.Contains(v.Name)
                && (v.IsConst || v.Scope == VariableScopeKind.Constant))
            {
                return Say("diag.heb.builtin_declaration", v.Name);
            }
        }

        foreach (string text in AuthorTexts(module))
        {
            if (text.Length > opts.MaxStringByteLength / 3 && Encoding.UTF8.GetByteCount(text) > opts.MaxStringByteLength)
            {
                return Say("diag.heb.text_too_long", string.Concat(text.AsSpan(0, Math.Min(60, text.Length)), "..."), opts.MaxStringByteLength);
            }
        }

        foreach ((string key, int count, int limit) in ((string, int, int)[])
        [
            ("diag.heb.too_many_instructions", module.Instructions.IsDefault ? 0 : module.Instructions.Length, opts.MaxInstructionCount),
            ("diag.heb.too_many_functions", module.Functions.IsDefault ? 0 : module.Functions.Length, opts.MaxFunctionCount),
            ("diag.heb.too_many_variables", module.StaticVariables.IsDefault ? 0 : module.StaticVariables.Length, opts.MaxStaticVariableCount),
            ("diag.heb.too_many_constants", module.StringConstants.IsDefault ? 0 : module.StringConstants.Length, opts.MaxConstantCount),
            ("diag.heb.too_many_constants", module.IntConstants.IsDefault ? 0 : module.IntConstants.Length, opts.MaxConstantCount),
            ("diag.heb.too_many_macros", module.DefinedMacros.IsDefault ? 0 : module.DefinedMacros.Length, opts.MaxDefinedMacroCount),
        ])
        {
            if (count > limit)
            {
                return Say(key, count, limit);
            }
        }

        long macroText = 0;
        int macros = Math.Min(
            module.DefinedMacros.IsDefault ? 0 : module.DefinedMacros.Length,
            module.DefinedMacroBodies.IsDefault ? 0 : module.DefinedMacroBodies.Length);
        for (int i = 0; i < macros; i++)
        {
            int length = module.DefinedMacroBodies[i].Length;
            macroText += length;
            if (length > opts.MaxMacroBodyLength)
            {
                return Say("diag.heb.macro_too_long", module.DefinedMacros[i], length, opts.MaxMacroBodyLength);
            }

            if (macroText > opts.MaxMacroTextLength)
            {
                return Say("diag.heb.macros_too_long", module.DefinedMacros[i], opts.MaxMacroTextLength);
            }
        }

        return null;
    }

    private static IEnumerable<VariableSlotDescriptor> AuthorVariables(BytecodeModule module) =>
        (module.StaticVariables.IsDefault ? [] : module.StaticVariables)
            .Concat((module.Functions.IsDefault ? [] : module.Functions)
                .SelectMany(static f => f.LocalVariables.IsDefault ? [] : f.LocalVariables));

    private static IEnumerable<string> AuthorTexts(BytecodeModule module) =>
        (module.StringConstants.IsDefault ? [] : module.StringConstants)
            .Concat((module.Functions.IsDefault ? [] : module.Functions).Select(static f => f.Name))
            .Concat(AuthorVariables(module).Select(static v => v.Name));

    private static void CheckContents(BytecodeModule module, BytecodeReadOptions opts)
    {
        CheckStaticVariables(module, opts);
        CheckBuiltinNumbers(module.Instructions.IsDefault ? [] : module.Instructions);
        CheckFunctionBodies(module.Functions.IsDefault ? [] : module.Functions);
        CheckEventFlags(module);
        CheckMacros(module, opts);
    }

    private static InvalidDataException Invalid(string message) => new("Invalid .heb module: " + message);

    private static void CheckStaticVariables(BytecodeModule module, BytecodeReadOptions opts)
    {
        long characterElements = 0;
        foreach (VariableSlotDescriptor v in module.StaticVariables.IsDefault ? [] : module.StaticVariables)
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
                throw Invalid($"unknown built-in number {instructions[i].Immediate} for {op} at instruction {i}. The file is damaged or needs a newer Hypera.");
            }

            if (ReservedOperand(instructions[i]) is { } reserved)
            {
                throw Invalid($"unknown {reserved} for {op} at instruction {i}. A newer Hypera may have written this file.");
            }

            if (op == OpCode.AudioOp)
            {
                long operation = instructions[i].Immediate != 0 ? instructions[i].Immediate : instructions[i].Aux;
                if (!KnownAudioOperations.Contains(operation))
                {
                    throw Invalid($"unknown audio operation {operation} at instruction {i}. A newer Hypera may have written this file.");
                }
            }

            if (op is OpCode.YieldFrame or (>= OpCode.GraphicsCreate and <= OpCode.CbgClear))
            {
                throw Invalid($"the operation {op} at instruction {i} is not part of this file format.");
            }
        }
    }

    private static string? ReservedOperand(Instruction instruction) => instruction.Op switch
    {
        OpCode.CmpIntImm or OpCode.JumpIfCmpInt or OpCode.JumpIfCmpImm when instruction.Aux > (ushort)CmpPredicate.Ge
            => "compare predicate",
        OpCode.Print or OpCode.PrintLine or OpCode.PrintWait or OpCode.PrintSingle or OpCode.PrintColumn
            or OpCode.ReuseLastLine or OpCode.HtmlPrint when (instruction.Aux & ~BytecodeVerifier.KnownPrintModifierMask) != 0
            => "print modifier",
        OpCode.FormatStr1 when (instruction.D & ~BytecodeVerifier.KnownPrintModifierMask) != 0 => "print modifier",
        OpCode.BeginSystemPhase when (uint)instruction.Immediate > (uint)SystemPhaseKind.ForceQuitAndRestart
            || (instruction.Aux & ~0x8000) != 0 => "system phase",
        _ => null,
    };

    private static void CheckBuiltinVariables(BytecodeModule module)
    {
        foreach (VariableSlotDescriptor v in module.StaticVariables.IsDefault ? [] : module.StaticVariables)
        {
            bool declaredAsBuiltin = v.Scope == VariableScopeKind.BuiltinStatic
                || (v.Scope == VariableScopeKind.Constant
                    && v.DefaultIntValues.IsDefaultOrEmpty
                    && v.DefaultStrValues.IsDefaultOrEmpty);
            if (!v.IsGameDefined
                && declaredAsBuiltin
                && !BuiltinVariableCatalog.TryGet(v.Name, ignoreCase: true, skiaRealProfile: true, out _))
            {
                throw Invalid($"unknown built-in variable '{v.Name}'. A newer Hypera may have written this file.");
            }
        }
    }

    private static void CheckFrameLocals(FunctionDescriptor function)
    {
        int next = 0;
        foreach (VariableSlotDescriptor v in function.LocalVariables.IsDefault ? [] : function.LocalVariables)
        {
            if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference && v.SlotId != next++)
            {
                throw Invalid($"local variable '{v.Name}' of '{function.Name}' has slot {v.SlotId}, not {next - 1}. A newer Hypera may have written this file.");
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
            CheckFrameLocals(f);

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
        if ((module.Functions.IsDefault ? [] : module.Functions).Any(static f => (f.EventFlags & ~known) != 0)
            || (module.EventGroups.IsDefault ? [] : module.EventGroups).Any(static g => !g.OrderedHandlers.IsDefault && g.OrderedHandlers.Any(static h => (h.Flags & ~known) != 0)))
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
