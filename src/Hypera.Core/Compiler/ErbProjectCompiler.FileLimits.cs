using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    /// <summary>
    /// A game that compiles has to be publishable: what a script can reach of the limits of a <c>.heb</c> file is an
    /// error here, where the line that reaches it is known.
    /// </summary>
    private static void ReportWhatNoFileHolds(
        IReadOnlyList<ParsedFunctionUnit> parsedUnits,
        IReadOnlyList<FunctionDescriptor> functions,
        SymbolTable symbols,
        DiagnosticBag diagnostics)
    {
        BytecodeReadOptions limits = BytecodeReadOptions.Default;

        void Report(string code, string english, SourceSpan span, string? file, params object[] args)
        {
            string[] texts = [.. args.Select(static a => Convert.ToString(a, CultureInfo.InvariantCulture)!)];
            diagnostics.ReportError(
                code, string.Format(CultureInfo.InvariantCulture, english, texts), span, file, null, [.. texts], "diag." + code);
        }

        long perCharacter = 0;
        foreach (ResolvedVariable variable in symbols.StaticVariables)
        {
            double elements = 1;
            foreach (int dimension in variable.Dimensions.IsDefault ? [] : variable.Dimensions)
            {
                elements *= Math.Max(1, dimension);
            }

            bool isCharacter = variable.IsCharaData || variable.Scope == VariableScopeKind.CharacterDim;
            long limit = isCharacter ? limits.MaxCharacterVariableElements : limits.MaxVariableTotalElements;
            // Sizes of built-in variables come from this file, those of a game's own from their declaration.
            string file = variable.DeclaredIn ?? "CSV/VariableSize.csv";
            if (elements > limit)
            {
                Report("ERA1132", "Variable '{0}' has {1} elements; at most {2} can be used.", variable.DeclaredAt, file,
                    variable.Name, elements, limit);
                continue;
            }

            if (isCharacter && perCharacter <= limits.MaxElementsPerCharacter)
            {
                perCharacter += (long)elements;
                if (perCharacter > limits.MaxElementsPerCharacter)
                {
                    Report("ERA1133", "With '{0}', one character has more than {1} elements.", variable.DeclaredAt, file,
                        variable.Name, limits.MaxElementsPerCharacter);
                }
            }
        }

        var declared = parsedUnits.ToDictionary(static u => u.Symbol.FunctionId, static u => u.Symbol);
        foreach (FunctionDescriptor function in functions)
        {
            UserFunctionSymbol? symbol = declared.GetValueOrDefault(function.FunctionId);
            if (function.Parameters.Length > limits.MaxParametersPerFunction)
            {
                Report("ERA1134", "'@{0}' has {1} parameters; at most {2} can be used.", symbol?.HeaderSpan ?? default,
                    symbol?.FilePath, function.Name, function.Parameters.Length, limits.MaxParametersPerFunction);
            }

            if (function.LocalVariables.Length > limits.MaxLocalVariablesPerFunction)
            {
                Report("ERA1135", "'@{0}' has {1} local variables; at most {2} can be used.", symbol?.HeaderSpan ?? default,
                    symbol?.FilePath, function.Name, function.LocalVariables.Length, limits.MaxLocalVariablesPerFunction);
            }
        }

        foreach (EventFunctionGroup group in symbols.BuildEventGroups())
        {
            if (group.OrderedHandlers.Length > limits.MaxEventHandlersPerGroup)
            {
                UserFunctionSymbol? symbol = declared.GetValueOrDefault(
                    group.OrderedHandlers[limits.MaxEventHandlersPerGroup].FunctionId);
                Report("ERA1136", "'@{0}' is defined more than {1} times.", symbol?.HeaderSpan ?? default, symbol?.FilePath,
                    group.EventName, limits.MaxEventHandlersPerGroup);
            }
        }
    }
}
