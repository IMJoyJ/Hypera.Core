using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

internal sealed record WrapShape(string Target, VariableValueKind? Returns, ImmutableArray<ImmutableArray<string>> Parameters)
{
    private bool TakesAnything { get; init; }

    private bool IsCall { get; init; }

    private WrapTarget? Builtin { get; init; }

    public static WrapShape OfEvent(string target) => new(target, null, []);

    public static WrapShape Of(string target, FunctionDescriptor function) =>
        new(target, ReturnOf(function), [.. function.Parameters.Select(p => ImmutableArray.Create(Written(function, p)))])
        {
            TakesAnything = function.Parameters.IsEmpty,
        };

    public static WrapShape Of(WrapTarget target)
    {
        var parameters = ImmutableArray.CreateBuilder<ImmutableArray<string>>(target.MaxArguments);
        for (int i = 0; i < target.MaxArguments; i++)
        {
            parameters.Add(target.Overloads.IsEmpty
                ? [target.Parameters[i] == ExtensionValueKind.Str ? "STR" : "INT"]
                : [.. target.Overloads.Where(o => i < o.ParameterKinds.Length).Select(o => Written(o.ParameterKinds[i])).Distinct()]);
        }

        return new(target.Name, target.Returns, parameters.MoveToImmutable()) { Builtin = target, IsCall = target.Kind == WrapKind.Call };
    }

    public IEnumerable<Diagnostic> Check(BytecodeModule module, FunctionDescriptor handler, string location, SourceSpan at)
    {
        if (ReturnOf(handler) != Returns)
        {
            yield return Returns switch
            {
                null => Problem("Plain", "'{0}' returns nothing, so its wrapper '@{1}' cannot be a #FUNCTION or #FUNCTIONS function.", handler, location, at),
                VariableValueKind.Str => Problem("Return", "'{0}' returns a value, so its wrapper '@{1}' needs {2}.", handler, location, at, "#FUNCTIONS"),
                VariableValueKind.Real => Problem("Return", "'{0}' returns a value, so its wrapper '@{1}' needs {2}.", handler, location, at, "#FUNCTIONF"),
                _ => Problem("Return", "'{0}' returns a value, so its wrapper '@{1}' needs {2}.", handler, location, at, "#FUNCTION"),
            };
        }

        for (int i = 0; i < handler.Parameters.Length && !TakesAnything; i++)
        {
            string wanted = Written(handler, handler.Parameters[i]);
            if (i >= Parameters.Length)
            {
                yield return Problem(
                    "NoParameter", "'{0}' gives {2} values, but its wrapper '@{1}' has {3} parameters.", handler, location, at,
                    Number(Parameters.Length), Number(handler.Parameters.Length));
                break;
            }

            if (!Parameters[i].Contains(wanted))
            {
                yield return Problem(
                    "Parameter", "Parameter {2} of the wrapper '@{1}' is {3}, but '{0}' gives {4} there.", handler, location, at,
                    Number(i + 1), wanted, string.Join(" / ", Parameters[i]));
            }
        }

        for (int pc = handler.EntryPc; pc < handler.EntryPc + handler.InstructionCount; pc++)
        {
            Instruction insn = module.Instructions[pc];
            if (insn.Op == OpCode.CallBase && BaseProblem(module, handler, insn, pc) is { } problem)
            {
                bool mapped = module.SourceMap.TryLookup(pc, out SourceLocation source);
                yield return Problem(
                    problem.Reason, problem.Format, handler,
                    mapped ? source.VirtualPath : location,
                    mapped ? SourceSpan.SingleLine(0, source.LineNo, 1, 1) : default,
                    problem.Args);
            }
        }
    }

    private (string Reason, string Format, string[] Args)? BaseProblem(BytecodeModule module, FunctionDescriptor handler, Instruction insn, int pc)
    {
        if ((insn.Immediate & BytecodeAbi.DynamicCallTryBit) != 0)
        {
            return IsCall ? null
                : ("NotACall", "HPR_CALL_BASE_AS calls another function in place of the one that was named, so it does not work for '{0}'. Use HPR_CALL_BASE in '@{1}'.", []);
        }

        if (insn.D == 0)
        {
            return null;
        }

        if (IsCall)
        {
            return ("CallArguments", "'{0}' passes the arguments of the caller on by itself. Write HPR_CALL_BASE without arguments in '@{1}', or HPR_CALL_BASE_AS to call another function.", []);
        }

        bool fits = TakesAnything || (Builtin?.TakesCount(insn.D) ?? insn.D <= Parameters.Length);
        for (int i = 0; fits && Builtin is not null && i < insn.D; i++)
        {
            fits = TagOf(module, handler, insn, pc, i) switch
            {
                CallArgTag.Omitted => i >= Builtin.RequiredArguments,
                CallArgTag.Str => Parameters[i].Contains("STR"),
                CallArgTag.Int => Parameters[i].Contains("INT"),
                CallArgTag.ByRef => Parameters[i].Any(static p => p.StartsWith("REF", StringComparison.Ordinal)),
                _ => true,
            };
        }

        return fits ? null
            : ("BaseArguments", "'{0}' takes ({2}); what HPR_CALL_BASE passes in '@{1}' does not fit.", [string.Join(", ", Parameters.Select(static p => string.Join(" / ", p)))]);
    }

    private static CallArgTag? TagOf(BytecodeModule module, FunctionDescriptor handler, Instruction insn, int pc, int index)
    {
        if (insn.D <= BytecodeAbi.MaxInlineUserCallArgs)
        {
            return BytecodeAbi.UnpackUserCallArgTag(insn.Aux, index);
        }

        int register = insn.B + insn.D + index;
        for (int at = pc - 1; at >= handler.EntryPc; at--)
        {
            Instruction load = module.Instructions[at];
            if (load.Op == OpCode.LoadIntImm && load.A == register)
            {
                return (CallArgTag)load.WideImmediate;
            }
        }

        return null;
    }

    private Diagnostic Problem(string reason, string format, FunctionDescriptor handler, string location, SourceSpan at, params string[] args) =>
        PluginProblems.Error("HPX1142", location, format, [Target, handler.Name, .. args]) with { Span = at, MessageKey = "diag.HPX1142." + reason };

    private static VariableValueKind? ReturnOf(FunctionDescriptor function) =>
        function.IsMethodFunction ? function.MethodReturnKind : null;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Written(MethodParamKind kind) => kind switch
    {
        MethodParamKind.Str => "STR",
        MethodParamKind.RefInt2D => "REF INT 2D",
        MethodParamKind.RefInt3D => "REF INT 3D",
        _ => "INT",
    };

    private static string Written(FunctionDescriptor function, FunctionParameterDescriptor parameter)
    {
        string kind = parameter.ValueKind switch { VariableValueKind.Str => "STR", VariableValueKind.Real => "REAL", _ => "INT" };
        if (!parameter.IsByRef)
        {
            return kind;
        }

        VariableSlotDescriptor? local = function.LocalVariables.FirstOrDefault(
            v => v.Scope == VariableScopeKind.Reference && v.SlotId == parameter.RegisterOrSlotIndex);
        return string.Create(CultureInfo.InvariantCulture, $"REF {kind} {Math.Max(1, local?.Dimensions.Length ?? 1)}D");
    }
}
