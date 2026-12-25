using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>Checks a plugin's code against its manifest, for folders and <c>.hpx</c> files alike.</summary>
internal static class PluginValidator
{
    private const string ReservedPrefix = "HPR_";
    private const long MaxElements = 20_000_000;
    private const long MaxNameText = 8_000_000;

    public static ImmutableArray<Diagnostic> Validate(PluginManifest manifest, BytecodeModule module, string location)
    {
        if (CheckSize(manifest.Id, module, location) is { } tooLarge)
        {
            return [tooLarge];
        }

        var problems = ImmutableArray.CreateBuilder<Diagnostic>();
        CheckNames(module, location, problems);
        CheckHostCalls(manifest.Id, module, location, problems);

        var provided = manifest.Instructions.Select(static i => i.Signature.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (ExtensionImport import in module.ExtensionImports)
        {
            if (provided.Contains(import.Signature.Name))
            {
                problems.Add(PluginProblems.Error("HPX1130", location, "The plugin provides '{0}' and also declares it; call the handler function directly. An ERH that declares it for game authors does not belong in ERB/; keep it outside, for example in include/.", import.Signature.Name));
            }
        }

        for (int index = 0; index < manifest.Instructions.Length; index++)
        {
            PluginInstruction instruction = manifest.Instructions[index];
            string name = instruction.Signature.Name;
            if (BuiltinInstructionCatalog.TryGet(name, ignoreCase: true, allowScopedVarInstructions: true, out _)
                || BuiltinMethodCatalog.TryGet(name, ignoreCase: true, skiaRealProfile: true, out _))
            {
                problems.Add(PluginProblems.Warning("HPX1133", PluginPackage.ManifestPath(location), "'{0}' is built into this engine; only older game packages can still use this plugin for it.", name)
                    with { Span = manifest.Positions.Find(Field(index, "name")) });
            }

            CheckHandler(module, instruction, manifest.Positions, index, PluginPackage.ManifestPath(location), problems);
        }

        return problems.ToImmutable();
    }

    private static Diagnostic? CheckSize(string id, BytecodeModule module, string location)
    {
        long elements = 0;
        long nameText = 0;
        Diagnostic? Count(VariableSlotDescriptor variable)
        {
            long own = 1;
            foreach (int dimension in variable.Dimensions)
            {
                own = Math.Min(own * Math.Max(dimension, 1), MaxElements + 1);
            }

            elements += own;
            return elements <= MaxElements ? null : PluginProblems.Error(
                "HPX1136", location, "The variables of plugin '{0}' hold more than {1} elements together; '{2}' goes past that.",
                id, MaxElements.ToString(CultureInfo.InvariantCulture), PluginProblems.Shorten(variable.Name));
        }

        Diagnostic? Name(string name)
        {
            nameText += name.Length;
            return nameText <= MaxNameText ? null : PluginProblems.Error(
                "HPX1137", location, "The names of the functions and variables of plugin '{0}' take more than {1} characters together; '{2}' goes past that.",
                id, MaxNameText.ToString(CultureInfo.InvariantCulture), PluginProblems.Shorten(name));
        }

        foreach (VariableSlotDescriptor variable in module.StaticVariables)
        {
            if (!PluginLinker.IsBuiltin(variable) && (Name(variable.Name) ?? Count(variable)) is { } problem)
            {
                return problem;
            }
        }

        foreach (FunctionDescriptor function in module.Functions)
        {
            if (Name(function.Name) is { } problem)
            {
                return problem;
            }

            foreach (VariableSlotDescriptor local in function.LocalVariables)
            {
                if (local.Scope == VariableScopeKind.FunctionDynamic && Count(local) is { } tooMany)
                {
                    return tooMany;
                }
            }
        }

        return null;
    }

    private static void CheckHostCalls(string id, BytecodeModule module, string location, ImmutableArray<Diagnostic>.Builder problems)
    {
        for (int pc = 0; pc < module.Instructions.Length && problems.Count <= PluginProblems.MaxListed; pc++)
        {
            Instruction instruction = module.Instructions[pc];
            if (instruction.Op != OpCode.CallSharpPlugin)
            {
                continue;
            }

            string method = (uint)instruction.Immediate < (uint)module.StringConstants.Length
                ? module.StringConstants[instruction.Immediate]
                : string.Empty;
            bool mapped = module.SourceMap.TryLookup(pc, out SourceLocation source);
            problems.Add(PluginProblems.Warning(
                "HPX1135", mapped ? source.VirtualPath : location, "Plugin '{0}' cannot call the host's CALLSHARP method '{1}'; only a game can.",
                id, PluginProblems.Shorten(method))
                with { Span = mapped ? SourceSpan.SingleLine(0, source.LineNo, 1, 1) : default });
        }
    }

    private static void CheckNames(BytecodeModule module, string location, ImmutableArray<Diagnostic>.Builder problems)
    {
        void CheckReserved(string name)
        {
            if (name.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(PluginProblems.Error("HPX1132", location, "'{0}' uses the prefix HPR_, which is reserved for the engine.", PluginProblems.Shorten(name)));
            }
        }

        foreach (FunctionDescriptor function in module.Functions)
        {
            CheckReserved(function.Name);
            foreach (VariableSlotDescriptor local in function.LocalVariables)
            {
                CheckReserved(local.Name);
            }

            if (SymbolTable.IsSystemFunctionName(function.Name, ignoreCase: true))
            {
                problems.Add(PluginProblems.Warning("HPX1134", location, "'@{0}' is an event or system function; in a plugin it is never called.", PluginProblems.Shorten(function.Name)));
            }
        }

        foreach (VariableSlotDescriptor variable in module.StaticVariables)
        {
            if (variable.Scope == VariableScopeKind.BuiltinStatic)
            {
                continue;
            }

            CheckReserved(variable.Name);
            if (variable.IsCharaData)
            {
                problems.Add(PluginProblems.Error("HPX1131", location, "'{0}' is a CHARADATA variable; plugins cannot declare those.", PluginProblems.Shorten(variable.Name)));
            }
        }

        foreach (string macro in module.DefinedMacros)
        {
            CheckReserved(macro);
        }

        foreach (ExtensionImport import in module.ExtensionImports)
        {
            CheckReserved(import.Signature.Name);
        }
    }

    /// <summary>Holds the handler to what a <c>CALL</c> written with the declared arguments would be held to.</summary>
    private static void CheckHandler(
        BytecodeModule module,
        PluginInstruction instruction,
        ManifestPositions positions,
        int index,
        string manifestPath,
        ImmutableArray<Diagnostic>.Builder problems)
    {
        ExtensionSignature signature = instruction.Signature;
        string name = signature.Name;
        string handler = instruction.Handler;
        SourceSpan handlerAt = positions.Find(Field(index, "handler"));

        void Error(string code, string format, params string[] args) =>
            problems.Add(PluginProblems.Error(code, manifestPath, format, args) with { Span = handlerAt });

        if (module.GetEventGroupMap().ContainsKey(handler))
        {
            Error("HPX1122", "'{0}': handler '@{1}' is an event function.", name, handler);
            return;
        }

        if (!module.TryGetFunctionByName(handler, out FunctionDescriptor? function) || function is null)
        {
            Error("HPX1120", "'{0}': handler '@{1}' does not exist.", name, handler);
            return;
        }

        if (function.Attributes.HasFlag(FunctionAttributes.BodyOmitted))
        {
            Error("HPX1121", "'{0}': handler '@{1}' was compiled without its body.", name, handler);
            return;
        }

        if (signature.ReturnKind == ExtensionValueKind.None)
        {
            if (function.IsMethodFunction)
            {
                Error("HPX1124", "'{0}' is a statement, so handler '@{1}' cannot be a #FUNCTION or #FUNCTIONS function.", name, handler);
                return;
            }
        }
        else
        {
            VariableValueKind expected = signature.ReturnKind == ExtensionValueKind.Str ? VariableValueKind.Str : VariableValueKind.Int;
            if (!function.IsMethodFunction || function.MethodReturnKind != expected)
            {
                Error("HPX1123", "'{0}': handler '@{1}' needs {2}.", name, handler, expected == VariableValueKind.Str ? "#FUNCTIONS" : "#FUNCTION");
                return;
            }
        }

        ImmutableArray<ExtensionParameter> declared = signature.Parameters.IsDefault ? [] : signature.Parameters;
        ImmutableArray<FunctionParameterDescriptor> formals = function.Parameters;
        // A handler without parameters receives argument i in ARG:i or ARGS:i, however many there are.
        if (formals.IsEmpty)
        {
            for (int i = 0; i < declared.Length; i++)
            {
                if (declared[i].Kind is ExtensionValueKind.IntRef or ExtensionValueKind.StrRef)
                {
                    Error("HPX1126", "'{0}': parameter {1} of handler '@{2}' cannot receive {3}.", name, Number(i + 1), handler, KindName(declared[i].Kind));
                }
            }

            return;
        }

        if (formals.Length < declared.Length)
        {
            Error("HPX1125", "'{0}': handler '@{1}' takes {2} argument(s), fewer than the {3} declared.", name, handler, Number(formals.Length), Number(declared.Length));
            return;
        }

        for (int i = 0; i < formals.Length; i++)
        {
            FunctionParameterDescriptor formal = formals[i];
            ExtensionValueKind kind = i < declared.Length ? declared[i].Kind
                : signature.IsVariadic ? declared[^1].Kind
                : ExtensionValueKind.None;
            if (kind != ExtensionValueKind.None && !Accepts(module, function, formal, kind))
            {
                Error("HPX1126", "'{0}': parameter {1} of handler '@{2}' cannot receive {3}.", name, Number(i + 1), handler, KindName(kind));
            }

            if (i >= signature.MinArguments
                && (formal.IsByRef || (!formal.HasDefaultValue && !module.CompilerOptions.CompatiFuncArgOptional)))
            {
                Error("HPX1127", "'{0}': parameter {1} of handler '@{2}' can be left out by a caller, so it needs a default and cannot be REF.", name, Number(i + 1), handler);
            }
        }

        if (signature.IsVariadic)
        {
            problems.Add(PluginProblems.Warning("HPX1128", manifestPath, "'{0}': handler '@{1}' receives at most {2} argument(s); further ones are dropped.", name, handler, Number(formals.Length))
                with { Span = handlerAt });
        }
    }

    private static bool Accepts(BytecodeModule module, FunctionDescriptor function, FunctionParameterDescriptor formal, ExtensionValueKind kind)
    {
        if (formal.RegisterOrSlotIndex < 0)
        {
            return false;
        }

        if (kind is ExtensionValueKind.IntRef or ExtensionValueKind.StrRef)
        {
            VariableValueKind wanted = kind == ExtensionValueKind.IntRef ? VariableValueKind.Int : VariableValueKind.Str;
            return formal.IsByRef
                && formal.ValueKind == wanted
                && function.LocalVariables.All(v => v.SlotId != formal.RegisterOrSlotIndex || v.Scope != VariableScopeKind.Reference || v.Dimensions.Length <= 1);
        }

        if (formal.IsByRef)
        {
            return false;
        }

        return kind == ExtensionValueKind.Int
            ? formal.ValueKind == VariableValueKind.Int
            : formal.ValueKind == VariableValueKind.Str;
    }

    private static string KindName(ExtensionValueKind kind) => kind switch
    {
        ExtensionValueKind.Int => "INT",
        ExtensionValueKind.Str => "STR",
        ExtensionValueKind.IntRef => "REF",
        _ => "REFS",
    };

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Field(int index, string name) =>
        string.Create(CultureInfo.InvariantCulture, $"instructions[{index}].{name}");
}
