using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>Affine index form against one injective lane counter, or a compile-time constant.</summary>
    internal readonly struct SimdIndexAffine
    {
        public SimdIndexAffine(string? basis, long slope, long offset)
        {
            Basis = basis;
            Slope = slope;
            Offset = offset;
        }

        public string? Basis { get; }
        public long Slope { get; }
        public long Offset { get; }
        public bool IsConstant => Basis == null;
        public bool IsInjective => Basis != null && Slope != 0;

        public static SimdIndexAffine Constant(long offset) => new(null, 0, offset);
        public static SimdIndexAffine Counter(string basis) => new(basis, 1, 0);
    }

    internal static class SimdIndexAffineRules
    {
        public static bool TryAdd(SimdIndexAffine left, SimdIndexAffine right, out SimdIndexAffine result)
        {
            if (left.Basis != null && right.Basis != null && left.Basis != right.Basis)
            {
                result = default;
                return false;
            }
            result = new SimdIndexAffine(left.Basis ?? right.Basis, left.Slope + right.Slope,
                left.Offset + right.Offset);
            return true;
        }

        public static SimdIndexAffine Negate(SimdIndexAffine value)
            => new(value.Basis, -value.Slope, -value.Offset);

        public static bool TryMultiplyConstant(SimdIndexAffine value, SimdIndexAffine factor,
            out SimdIndexAffine result)
        {
            if (!factor.IsConstant)
            {
                result = default;
                return false;
            }
            result = new SimdIndexAffine(value.Basis, value.Slope * factor.Offset, value.Offset * factor.Offset);
            return true;
        }

        public static bool AreSame(SimdIndexAffine left, SimdIndexAffine right)
            => left.Basis == right.Basis && left.Slope == right.Slope && left.Offset == right.Offset;

        /// <summary>
        /// A read and write on one collection are safe when the write index is provably injective and
        /// either they are the same affine index or the affine residue classes never meet.
        /// </summary>
        public static bool IsSafeReadWrite(SimdIndexAffine read, SimdIndexAffine write)
        {
            if (!write.IsInjective) return false;
            if (read.IsConstant && write.IsConstant) return read.Offset != write.Offset;
            if (read.IsConstant || write.IsConstant) return false;
            if (read.Basis != write.Basis) return false;
            if (read.Slope == 0 || read.Slope != write.Slope) return false;
            return DisjointResidues(read.Offset, write.Offset, Math.Abs(write.Slope));
        }

        /// <summary>Two writes are safe when both are injective and never target the same lane address.</summary>
        public static bool AreDisjointWrites(SimdIndexAffine left, SimdIndexAffine right)
        {
            if (!left.IsInjective || !right.IsInjective) return false;
            if (left.Basis != right.Basis) return false;
            if (left.Slope != right.Slope) return false;
            return DisjointResidues(left.Offset, right.Offset, Math.Abs(left.Slope));
        }

        private static bool DisjointResidues(long leftOffset, long rightOffset, long stride)
        {
            if (leftOffset == rightOffset) return true;
            if (stride == 0) return false;
            long left = ((leftOffset % stride) + stride) % stride;
            long right = ((rightOffset % stride) + stride) % stride;
            return left != right;
        }
    }

    /// <summary>
    /// Shared storage identity and index facts: job fields, parameters, NativeArray/NativeList locals and
    /// GetUnsafePtr pointer locals all resolve to the backing container symbol before dependency, alias
    /// or read-only checks run.
    /// </summary>
    internal static class SimdStorageFacts
    {
        private static readonly HashSet<string> PointerAcquireNames = new(StringComparer.Ordinal)
        {
            Config.GetUnsafePtr, "GetUnsafeReadOnlyPtr"
        };

        public static bool TryResolveElementStorage(ElementAccessExpressionSyntax element, SemanticModel model,
            INamedTypeSymbol? jobStruct, SyntaxNode body, out ISymbol storage, out ITypeSymbol? elementType)
            => TryResolveContainer(element.Expression, model, jobStruct, body,
                new HashSet<ISymbol>(SymbolEqualityComparer.Default), out storage, out elementType);

        public static bool TryResolveContainer(ExpressionSyntax expression, SemanticModel model,
            INamedTypeSymbol? jobStruct, SyntaxNode body, out ISymbol storage, out ITypeSymbol? elementType)
            => TryResolveContainer(expression, model, jobStruct, body,
                new HashSet<ISymbol>(SymbolEqualityComparer.Default), out storage, out elementType);

        private static bool TryResolveContainer(ExpressionSyntax expression, SemanticModel model,
            INamedTypeSymbol? jobStruct, SyntaxNode body, HashSet<ISymbol> visiting,
            out ISymbol storage, out ITypeSymbol? elementType)
        {
            storage = null!;
            elementType = null;
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            if (expression is CastExpressionSyntax cast)
            {
                var castType = model.GetTypeInfo(cast.Type).Type;
                if (castType is IPointerTypeSymbol || IsSupportedContainer(castType))
                    return TryResolveContainer(cast.Expression, model, jobStruct, body, visiting,
                        out storage, out elementType);
                return false;
            }
            var symbol = SymbolHelper.GetBoundSymbol(model, expression);
            if (symbol == null) return false;
            if (symbol is IFieldSymbol field)
            {
                if (field.IsStatic) return false;
                if (jobStruct == null || !SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct))
                    return false;
                var type = field.Type;
                if (!IsSupportedContainer(type)) return false;
                storage = field;
                elementType = NativeTranspiler.GetContainerElementType(type);
                return elementType != null;
            }
            if (symbol is IParameterSymbol parameter)
            {
                if (parameter.RefKind != RefKind.None && parameter.RefKind != RefKind.In)
                {
                    if (parameter.Type is not IPointerTypeSymbol) return false;
                }
                if (!IsSupportedContainer(parameter.Type)) return false;
                storage = parameter;
                elementType = NativeTranspiler.GetContainerElementType(parameter.Type);
                return elementType != null;
            }
            if (symbol is ILocalSymbol local)
                return TryResolveLocal(local, model, jobStruct, body, visiting, out storage, out elementType, 0);
            return false;
        }

        private static bool TryResolveLocal(ILocalSymbol local, SemanticModel model, INamedTypeSymbol? jobStruct,
            SyntaxNode body, HashSet<ISymbol> visiting, out ISymbol storage, out ITypeSymbol? elementType, int depth)
        {
            storage = null!;
            elementType = null;
            if (depth > 16 || !visiting.Add(local)) return false;
            try
            {
                if (IsLocalWritten(body, model, local)) return false;
                var initializer = LocalInitializer(local);
                if (local.Type is IPointerTypeSymbol)
                {
                    if (initializer == null) return false;
                    return TryResolvePointerSource(initializer, model, jobStruct, body, visiting,
                        out storage, out elementType, depth);
                }
                if (!IsSupportedContainer(local.Type)) return false;
                if (initializer != null && TryResolveContainer(initializer, model, jobStruct, body, visiting,
                        out storage, out elementType))
                    return true;
                // Chunk columns and aliases whose initializer is opaque still expose a container identity.
                storage = local;
                elementType = NativeTranspiler.GetContainerElementType(local.Type);
                return elementType != null;
            }
            finally
            {
                visiting.Remove(local);
            }
        }

        private static bool TryResolvePointerSource(ExpressionSyntax initializer, SemanticModel model,
            INamedTypeSymbol? jobStruct, SyntaxNode body, HashSet<ISymbol> visiting,
            out ISymbol storage, out ITypeSymbol? elementType, int depth)
        {
            storage = null!;
            elementType = null;
            ExpressionSyntax current = initializer;
            while (true)
            {
                if (current is ParenthesizedExpressionSyntax parenthesized)
                {
                    current = parenthesized.Expression;
                    continue;
                }
                if (current is CastExpressionSyntax cast)
                {
                    current = cast.Expression;
                    continue;
                }
                break;
            }
            if (current is InvocationExpressionSyntax invocation
                && invocation.Expression is MemberAccessExpressionSyntax member
                && PointerAcquireNames.Contains(member.Name.Identifier.ValueText)
                && invocation.ArgumentList.Arguments.Count == 0)
            {
                return TryResolveContainer(member.Expression, model, jobStruct, body, visiting,
                    out storage, out elementType);
            }
            return TryResolveContainer(current, model, jobStruct, body, visiting, out storage, out elementType);
        }

        private static ExpressionSyntax? LocalInitializer(ILocalSymbol local)
        {
            if (local.DeclaringSyntaxReferences.Length != 1) return null;
            if (local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax declarator)
                return null;
            return declarator.Initializer?.Value;
        }

        internal static bool IsLocalWritten(SyntaxNode body, SemanticModel model, ILocalSymbol local)
        {
            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment:
                        if (TargetWritesLocal(assignment.Left, model, local)) return true;
                        break;
                    case PrefixUnaryExpressionSyntax prefix
                        when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
                        if (TargetWritesLocal(prefix.Operand, model, local)) return true;
                        break;
                    case PostfixUnaryExpressionSyntax postfix
                        when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                        if (TargetWritesLocal(postfix.Operand, model, local)) return true;
                        break;
                    case ArgumentSyntax argument
                        when !argument.RefOrOutKeyword.IsKind(SyntaxKind.None):
                        if (ExpressionIsLocal(argument.Expression, model, local)) return true;
                        break;
                }
            }
            return false;
        }

        private static bool TargetWritesLocal(ExpressionSyntax target, SemanticModel model, ILocalSymbol local)
        {
            while (target is ParenthesizedExpressionSyntax parenthesized) target = parenthesized.Expression;
            if (ExpressionIsLocal(target, model, local)) return true;
            if (target is MemberAccessExpressionSyntax member)
                return ExpressionIsLocal(member.Expression, model, local);
            return false;
        }

        private static bool ExpressionIsLocal(ExpressionSyntax expression, SemanticModel model, ILocalSymbol local)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            return SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(expression).Symbol, local);
        }

        /// <summary>All backing containers written by a statement target, including pointer/alias forms.</summary>
        public static void AddWrittenStorages(ExpressionSyntax target, SemanticModel model,
            INamedTypeSymbol? jobStruct, SyntaxNode body, ISet<ISymbol> storages)
        {
            while (target is ParenthesizedExpressionSyntax parenthesized) target = parenthesized.Expression;
            if (target is ElementAccessExpressionSyntax element)
            {
                if (TryResolveElementStorage(element, model, jobStruct, body, out var storage, out _))
                    storages.Add(storage);
                return;
            }
            if (TryResolveContainer(target, model, jobStruct, body, out var whole, out _))
                storages.Add(whole);
            foreach (var nested in target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
            {
                if (TryResolveElementStorage(nested, model, jobStruct, body, out var nestedStorage, out _))
                    storages.Add(nestedStorage);
            }
        }

        public static HashSet<ISymbol> CollectWrittenStorages(SyntaxNode body, SemanticModel model,
            INamedTypeSymbol? jobStruct)
        {
            var storages = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment:
                        AddWrittenStorages(assignment.Left, model, jobStruct, body, storages);
                        break;
                    case PrefixUnaryExpressionSyntax prefix
                        when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
                        AddWrittenStorages(prefix.Operand, model, jobStruct, body, storages);
                        break;
                    case PostfixUnaryExpressionSyntax postfix
                        when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                        AddWrittenStorages(postfix.Operand, model, jobStruct, body, storages);
                        break;
                    case ArgumentSyntax argument
                        when !argument.RefOrOutKeyword.IsKind(SyntaxKind.None):
                        AddWrittenStorages(argument.Expression, model, jobStruct, body, storages);
                        break;
                }
            }
            return storages;
        }

        public static bool IsSupportedContainer(ITypeSymbol? type)
            => NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeArray)
                || NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList);

        public static Dictionary<ISymbol, ExpressionSyntax> BuildIndexAliases(SyntaxNode body, SemanticModel model)
        {
            var aliases = new Dictionary<ISymbol, ExpressionSyntax>(SymbolEqualityComparer.Default);
            foreach (var declarator in body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
            {
                if (declarator.Initializer?.Value == null) continue;
                if (model.GetDeclaredSymbol(declarator) is not ILocalSymbol local) continue;
                if (local.Type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_UInt32))
                    continue;
                if (IsLocalWritten(body, model, local)) continue;
                aliases[local] = declarator.Initializer.Value;
            }
            return aliases;
        }

        public static bool TryGetAffineIndex(ExpressionSyntax expression, SemanticModel model,
            IParameterSymbol indexParameter, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases,
            out SimdIndexAffine affine)
        {
            return TryGetAffineIndex(expression, model, indexParameter, aliases,
                new HashSet<ISymbol>(SymbolEqualityComparer.Default), out affine);
        }

        private static bool TryGetAffineIndex(ExpressionSyntax expression, SemanticModel model,
            IParameterSymbol indexParameter, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases,
            HashSet<ISymbol> visiting, out SimdIndexAffine affine)
        {
            affine = default;
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is CastExpressionSyntax cast)
            {
                var targetType = model.GetTypeInfo(cast.Type).Type?.SpecialType;
                var operandType = model.GetTypeInfo(cast.Expression).Type?.SpecialType;
                if (targetType is not (SpecialType.System_Int32 or SpecialType.System_UInt32)) return false;
                if (operandType is SpecialType.System_Single or SpecialType.System_Double) return false;
                return TryGetAffineIndex(cast.Expression, model, indexParameter, aliases, visiting, out affine);
            }
            var constant = model.GetConstantValue(expression);
            if (constant.HasValue)
            {
                switch (constant.Value)
                {
                    case int i: affine = SimdIndexAffine.Constant(i); return true;
                    case uint u: affine = SimdIndexAffine.Constant(u); return true;
                    case short s: affine = SimdIndexAffine.Constant(s); return true;
                    case ushort us: affine = SimdIndexAffine.Constant(us); return true;
                    case byte b: affine = SimdIndexAffine.Constant(b); return true;
                    case sbyte sb: affine = SimdIndexAffine.Constant(sb); return true;
                    case long l: affine = SimdIndexAffine.Constant(l); return true;
                }
            }
            if (expression is IdentifierNameSyntax identifier)
            {
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                if (SymbolEqualityComparer.Default.Equals(symbol, indexParameter))
                {
                    affine = SimdIndexAffine.Counter("index");
                    return true;
                }
                if (symbol is ILocalSymbol local && aliases.TryGetValue(local, out var initializer)
                    && visiting.Add(local))
                {
                    bool ok = TryGetAffineIndex(initializer, model, indexParameter, aliases, visiting, out affine);
                    visiting.Remove(local);
                    return ok;
                }
                return false;
            }
            if (expression is PrefixUnaryExpressionSyntax prefix)
            {
                if (prefix.IsKind(SyntaxKind.UnaryPlusExpression))
                    return TryGetAffineIndex(prefix.Operand, model, indexParameter, aliases, visiting, out affine);
                if (prefix.IsKind(SyntaxKind.UnaryMinusExpression)
                    && TryGetAffineIndex(prefix.Operand, model, indexParameter, aliases, visiting, out var operand))
                {
                    affine = SimdIndexAffineRules.Negate(operand);
                    return true;
                }
                return false;
            }
            if (expression is BinaryExpressionSyntax binary)
            {
                var resultType = model.GetTypeInfo(binary).Type?.SpecialType;
                if (resultType is not (SpecialType.System_Int32 or SpecialType.System_UInt32)) return false;
                bool leftOk = TryGetAffineIndex(binary.Left, model, indexParameter, aliases, visiting, out var left);
                bool rightOk = TryGetAffineIndex(binary.Right, model, indexParameter, aliases, visiting, out var right);
                if (binary.IsKind(SyntaxKind.MultiplyExpression))
                {
                    if (!leftOk || !rightOk) return false;
                    if (left.IsConstant && SimdIndexAffineRules.TryMultiplyConstant(right, left, out affine))
                        return true;
                    if (right.IsConstant && SimdIndexAffineRules.TryMultiplyConstant(left, right, out affine))
                        return true;
                    return false;
                }
                if (binary.IsKind(SyntaxKind.AddExpression) || binary.IsKind(SyntaxKind.SubtractExpression))
                {
                    if (!leftOk || !rightOk) return false;
                    if (binary.IsKind(SyntaxKind.SubtractExpression)) right = SimdIndexAffineRules.Negate(right);
                    return SimdIndexAffineRules.TryAdd(left, right, out affine);
                }
            }
            return false;
        }
    }
}
