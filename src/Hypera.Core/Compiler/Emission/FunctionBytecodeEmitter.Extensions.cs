using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    public void EmitExtensionCall(
        ExtensionDeclaration declaration,
        ImmutableArray<ExprNode?> args,
        ushort dstReturnReg,
        bool isMethodCall)
    {
        ImmutableArray<ExtensionParameter> parameters = declaration.Signature.Parameters;
        var mark = MarkTempRegs();
        PrepareCallArgumentWindow(
            args,
            i => parameters[Math.Min(i, parameters.Length - 1)].Kind is ExtensionValueKind.IntRef or ExtensionValueKind.StrRef,
            BytecodeAbi.MaxInlineUserCallArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags);

        bool expectsStr = declaration.Signature.ReturnKind == ExtensionValueKind.Str;
        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall);
        _module.UseExtension(declaration.Index);
        _module.Emit(Instruction.Reg4(OpCode.CallExtension, dstReturnReg, intBase, strBase, (ushort)args.Length, declaration.Index, aux));
        ReleaseTempRegs(mark);
    }

    /// <summary>Asking for an instruction by a constant name counts as using it.</summary>
    private void UseExtensionNamedBy(ExprNode? name)
    {
        string? text = name switch
        {
            StrLiteralExpr literal => literal.Value,
            VariableAccessExpr { Variable: { IsConst: true, IsCalc: false, DefaultStrValues: { IsDefaultOrEmpty: false } values }, Subscripts.Length: 0 } => values[0],
            _ => null,
        };

        if (text is not null && _module.Symbols.TryGetExtension(text, out ExtensionDeclaration declaration))
        {
            _module.UseExtension(declaration.Index);
        }
    }
}
