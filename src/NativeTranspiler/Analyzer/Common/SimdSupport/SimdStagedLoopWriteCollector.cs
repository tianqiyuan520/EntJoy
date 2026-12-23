using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    internal static class SimdStagedLoopWriteCollector
    {
        private sealed class WriteSite
        {
            public SyntaxNode Target = null!;
            public ElementAccessExpressionSyntax Access = null!;
            public ISymbol ArraySymbol = null!;
            public string ArrayName = "";
            public string FieldName = "";
            public string Type = "";
            public string SimdType = "";
            public int SpanStart;
            public bool IsPerLaneStruct;
        }

        public static bool TryCollect(ForStatementSyntax loop, SemanticModel model,
            out List<SimdStagedChunkWrite> stagedWrites)
        {
            stagedWrites = new List<SimdStagedChunkWrite>();
            if (loop.Declaration?.Variables.Count != 1) return false;
            var counter = model.GetDeclaredSymbol(loop.Declaration.Variables[0]);
            if (counter == null) return false;
            var returns = loop.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().ToList();
            if (returns.Count == 0 || returns.Any(returnStatement => returnStatement.Expression != null))
                return false;

            var sites = new List<WriteSite>();
            var targetAccesses = new HashSet<ElementAccessExpressionSyntax>();
            foreach (var node in loop.Statement.DescendantNodesAndSelf())
            {
                if (node is AssignmentExpressionSyntax assignment)
                {
                    if (!TryClassifyWrite(assignment.Left, assignment, model, counter, loop,
                            out var site, out var unsupported))
                        return false;
                    if (site != null)
                    {
                        sites.Add(site);
                        targetAccesses.Add(site.Access);
                    }
                }
                else if (node is PrefixUnaryExpressionSyntax prefix
                    && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                {
                    if (!TryClassifyWrite(prefix.Operand, prefix, model, counter, loop,
                            out var site, out var unsupported))
                        return false;
                    if (site != null)
                    {
                        sites.Add(site);
                        targetAccesses.Add(site.Access);
                    }
                }
                else if (node is PostfixUnaryExpressionSyntax postfix
                    && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                {
                    if (!TryClassifyWrite(postfix.Operand, postfix, model, counter, loop,
                            out var site, out var unsupported))
                        return false;
                    if (site != null)
                    {
                        sites.Add(site);
                        targetAccesses.Add(site.Access);
                    }
                }
            }
            sites.Sort((left, right) => left.SpanStart.CompareTo(right.SpanStart));

            var arraySymbols = new HashSet<ISymbol>(sites.Select(site => site.ArraySymbol), SymbolEqualityComparer.Default);
            foreach (var access in loop.Statement.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
            {
                if (access.Expression is not IdentifierNameSyntax arrayId
                    || model.GetSymbolInfo(arrayId).Symbol is not { } arraySymbol
                    || !arraySymbols.Contains(arraySymbol))
                    continue;
                bool isTarget = targetAccesses.Contains(access);
                if (!isTarget && IsWriteAccess(access))
                    return false;
                foreach (var site in sites)
                {
                    if (!SymbolEqualityComparer.Default.Equals(site.ArraySymbol, arraySymbol)) continue;
                    if (access.SpanStart <= site.SpanStart) continue;
                    if (site.IsPerLaneStruct)
                        return false;
                    if (isTarget) continue;
                    if (site.FieldName.Length != 0)
                    {
                        if (access.Parent is MemberAccessExpressionSyntax laterField
                            && ReferenceEquals(laterField.Expression, access))
                        {
                            if (laterField.Name.Identifier.Text != site.FieldName)
                                continue;
                            if (TryNativeArrayCounterAccess(access, model, counter, out _, out _))
                                continue;
                        }
                        return false;
                    }
                    if (access.Parent is MemberAccessExpressionSyntax)
                        return false;
                }
            }

            for (var index = 0; index < sites.Count; index++)
            {
                var site = sites[index];
                stagedWrites.Add(new SimdStagedChunkWrite(site.Target, site.ArrayName, site.FieldName, site.Type,
                    $"__autosimd_staged_chunk_write_{index}",
                    $"__autosimd_staged_chunk_write_mask_{index}", site.IsPerLaneStruct, site.SimdType));
            }
            return true;
        }

        private static bool TryClassifyWrite(ExpressionSyntax rawTarget, SyntaxNode siteNode, SemanticModel model,
            ISymbol counter, ForStatementSyntax loop, out WriteSite? site, out bool unsupported)
        {
            site = null;
            unsupported = false;
            if (IsInsideNestedLoopOrLambda(siteNode, loop))
            {
                unsupported = true;
                return false;
            }
            var target = rawTarget;
            while (target is ParenthesizedExpressionSyntax parenthesized) target = parenthesized.Expression;
            if (target is IdentifierNameSyntax id
                && model.GetSymbolInfo(id).Symbol is ILocalSymbol or IParameterSymbol)
                return true;
            if (target is MemberAccessExpressionSyntax localMember
                && localMember.Expression is IdentifierNameSyntax localReceiver
                && model.GetSymbolInfo(localReceiver).Symbol is ILocalSymbol)
                return true;

            ElementAccessExpressionSyntax? access = target as ElementAccessExpressionSyntax;
            string fieldName = "";
            if (target is MemberAccessExpressionSyntax member
                && member.Expression is ElementAccessExpressionSyntax memberAccess)
            {
                access = memberAccess;
                fieldName = member.Name.Identifier.Text;
            }
            if (access == null || !TryNativeArrayCounterAccess(access, model, counter, out var arraySymbol, out var arrayName))
            {
                unsupported = true;
                return false;
            }
            if (fieldName.Length != 0)
            {
                AssignmentExpressionSyntax? fieldAssignment = null;
                string fieldOp;
                if (siteNode is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, target))
                {
                    fieldAssignment = assignment;
                    fieldOp = assignment.OperatorToken.Text;
                }
                else if (siteNode is PrefixUnaryExpressionSyntax prefix
                    && ReferenceEquals(prefix.Operand, target)
                    && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                    fieldOp = prefix.Kind() == SyntaxKind.PreIncrementExpression ? "+=" : "-=";
                else if (siteNode is PostfixUnaryExpressionSyntax postfix
                    && ReferenceEquals(postfix.Operand, target)
                    && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    fieldOp = postfix.Kind() == SyntaxKind.PostIncrementExpression ? "+=" : "-=";
                else
                {
                    unsupported = true;
                    return false;
                }
                var fieldType = model.GetTypeInfo(target).Type;
                string cppFieldType = fieldType == null ? "" : NativeTranspiler.MapCSharpTypeToCpp(fieldType);
                if (!IsStagedScalarType(cppFieldType))
                {
                    if (fieldAssignment == null
                        || !TryClassifyPerLaneStructField(target, fieldAssignment, fieldType, model, counter,
                            arraySymbol, arrayName, fieldName, out site))
                    {
                        unsupported = true;
                        return false;
                    }
                    return true;
                }
                if (!IsAllowedStagedFieldCompound(cppFieldType, fieldOp))
                {
                    unsupported = true;
                    return false;
                }
                site = new WriteSite
                {
                    Target = target,
                    Access = access,
                    ArraySymbol = arraySymbol,
                    ArrayName = arrayName,
                    FieldName = fieldName,
                    Type = cppFieldType,
                    SimdType = SimdStorageType(cppFieldType),
                    SpanStart = target.SpanStart
                };
                return true;
            }
            string elementType = model.GetTypeInfo(access).Type?.SpecialType switch
            {
                SpecialType.System_Int32 => "int",
                SpecialType.System_UInt32 => "unsigned int",
                SpecialType.System_Single => "float",
                SpecialType.System_Double => "double",
                SpecialType.System_Byte => "unsigned char",
                SpecialType.System_SByte => "signed char",
                SpecialType.System_Int16 => "short",
                SpecialType.System_UInt16 or SpecialType.System_Char => "unsigned short",
                SpecialType.System_Boolean => "bool",
                _ => ""
            };
            if (elementType.Length == 0)
            {
                if (siteNode is not AssignmentExpressionSyntax structAssignment
                    || !TryClassifyPerLaneStructElement(access, structAssignment, model, counter,
                        arraySymbol, arrayName, out site))
                {
                    unsupported = true;
                    return false;
                }
                return true;
            }
            if (siteNode is AssignmentExpressionSyntax elementAssignment)
            {
                string op = elementAssignment.OperatorToken.Text;
                bool allowed = IsAllowedStagedCompound(elementType, op);
                if (!allowed)
                {
                    unsupported = true;
                    return false;
                }
            }
            site = new WriteSite
            {
                Target = access,
                Access = access,
                ArraySymbol = arraySymbol,
                ArrayName = arrayName,
                Type = elementType,
                SimdType = SimdStorageType(elementType),
                SpanStart = access.SpanStart
            };
            return true;
        }

        private static bool IsStagedScalarType(string cppType)
            => cppType is "int" or "unsigned int" or "unsigned char" or "signed char" or "short"
                or "unsigned short" or "bool" or "float" or "double";

        private static string SimdStorageType(string cppType)
            => cppType is "float" or "double" ? cppType : "int";

        internal static bool IsAllowedStagedFieldCompound(string fieldType, string op)
            => IsAllowedStagedCompound(fieldType, op);

        internal static bool IsAllowedStagedCompound(string elementType, string op)
        {
            if (op == "=") return true;
            if (elementType == "bool") return op is "|=" or "&=" or "^=";
            if (elementType is "int" or "unsigned char" or "signed char" or "short" or "unsigned short")
                return op is "+=" or "-=" or "*=" or "/=" or "&=" or "|=" or "^=" or "%=" or "<<=" or ">>=" or ">>>=";
            if (elementType == "unsigned int")
                return op is "+=" or "-=" or "*=" or "/=" or "&=" or "|=" or "^=" or "%=" or "<<=" or ">>=" or ">>>=";
            if (elementType == "float") return op is "+=" or "-=" or "*=" or "/=" or "%=";
            return elementType == "double" && op is ("+=" or "-=" or "*=" or "/=" or "%=");
        }

        private static bool TryClassifyPerLaneStructElement(ElementAccessExpressionSyntax access,
            AssignmentExpressionSyntax assignment, SemanticModel model, ISymbol counter,
            ISymbol arraySymbol, string arrayName, out WriteSite? site)
        {
            site = null;
            if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || !ReferenceEquals(assignment.Left, access))
                return false;
            if (model.GetTypeInfo(access).Type is not INamedTypeSymbol targetType
                || targetType.TypeKind != TypeKind.Struct
                || targetType.SpecialType != SpecialType.None)
                return false;
            if (assignment.Right is not ElementAccessExpressionSyntax sourceElement
                || !TryNativeArrayCounterAccess(sourceElement, model, counter, out _, out _))
                return false;
            if (model.GetTypeInfo(sourceElement).Type is not INamedTypeSymbol sourceType
                || !SymbolEqualityComparer.Default.Equals(targetType, sourceType))
                return false;
            string cppType = NativeTranspiler.MapCSharpTypeToCpp(targetType);
            if (cppType.Length == 0) return false;
            site = new WriteSite
            {
                Target = access,
                Access = access,
                ArraySymbol = arraySymbol,
                ArrayName = arrayName,
                Type = cppType,
                SimdType = cppType,
                SpanStart = access.SpanStart,
                IsPerLaneStruct = true
            };
            return true;
        }

        private static bool TryClassifyPerLaneStructField(ExpressionSyntax target,
            AssignmentExpressionSyntax assignment, ITypeSymbol? fieldType, SemanticModel model, ISymbol counter,
            ISymbol arraySymbol, string arrayName, string fieldName, out WriteSite? site)
        {
            site = null;
            if (!ReferenceEquals(assignment.Left, target)
                || fieldType is not INamedTypeSymbol targetType
                || targetType.TypeKind != TypeKind.Struct
                || targetType.SpecialType != SpecialType.None)
                return false;
            if (assignment.Right is not MemberAccessExpressionSyntax sourceMember
                || sourceMember.Expression is not ElementAccessExpressionSyntax sourceElement
                || !TryNativeArrayCounterAccess(sourceElement, model, counter, out _, out _))
                return false;
            if (model.GetTypeInfo(sourceMember).Type is not INamedTypeSymbol sourceFieldType
                || !SymbolEqualityComparer.Default.Equals(targetType, sourceFieldType))
                return false;
            string cppType = NativeTranspiler.MapCSharpTypeToCpp(targetType);
            if (cppType.Length == 0) return false;
            site = new WriteSite
            {
                Target = target,
                Access = target is MemberAccessExpressionSyntax member
                    ? (ElementAccessExpressionSyntax)member.Expression
                    : null!,
                ArraySymbol = arraySymbol,
                ArrayName = arrayName,
                FieldName = fieldName,
                Type = cppType,
                SimdType = cppType,
                SpanStart = target.SpanStart,
                IsPerLaneStruct = true
            };
            return true;
        }

        private static bool TryNativeArrayCounterAccess(ElementAccessExpressionSyntax access, SemanticModel model,
            ISymbol counter, out ISymbol arraySymbol, out string arrayName)
        {
            arraySymbol = null!;
            arrayName = "";
            if (access.Expression is not IdentifierNameSyntax arrayId
                || access.ArgumentList.Arguments.Count != 1
                || model.GetSymbolInfo(arrayId).Symbol is not { } symbol
                || symbol is not (IFieldSymbol or IParameterSymbol or ILocalSymbol))
                return false;
            if (symbol is ILocalSymbol local)
            {
                if (!IsNativeArrayPointerLocal(local, model)) return false;
            }
            else if (!NativeTranspiler.IsEntJoyContainerNamed(
                symbol is IFieldSymbol field ? field.Type : ((IParameterSymbol)symbol).Type, Config.NativeArray))
                return false;
            var index = access.ArgumentList.Arguments[0].Expression;
            while (index is ParenthesizedExpressionSyntax parenthesized) index = parenthesized.Expression;
            if (index is not IdentifierNameSyntax indexId
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(indexId).Symbol, counter))
                return false;
            arraySymbol = symbol;
            arrayName = arrayId.Identifier.Text;
            return true;
        }

        private static bool IsNativeArrayPointerLocal(ILocalSymbol local, SemanticModel model)
        {
            if (local.Type is not IPointerTypeSymbol
                || local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax variable
                || variable.Initializer?.Value is not ExpressionSyntax value)
                return false;
            if (value is CastExpressionSyntax cast) value = cast.Expression;
            while (value is ParenthesizedExpressionSyntax parenthesized) value = parenthesized.Expression;
            if (value is not InvocationExpressionSyntax invocation
                || invocation.Expression is not MemberAccessExpressionSyntax member
                || member.Name.Identifier.Text != Config.GetUnsafePtr
                || member.Expression is not IdentifierNameSyntax receiver
                || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                return false;
            var source = model.GetSymbolInfo(receiver).Symbol;
            if (source is not IFieldSymbol && source is not IParameterSymbol) return false;
            var sourceType = source is IFieldSymbol sourceField ? sourceField.Type : ((IParameterSymbol)source).Type;
            return NativeTranspiler.IsEntJoyContainerNamed(sourceType, Config.NativeArray)
                && method.ContainingType != null
                && NativeTranspiler.IsEntJoyContainerNamed(method.ContainingType, Config.NativeArray);
        }

        private static bool IsInsideNestedLoopOrLambda(SyntaxNode node, ForStatementSyntax outerLoop)
        {
            for (var ancestor = node.Parent; ancestor != null && !ReferenceEquals(ancestor, outerLoop); ancestor = ancestor.Parent)
                if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or CommonForEachStatementSyntax or AnonymousFunctionExpressionSyntax)
                    return true;
            return false;
        }

        private static bool IsWriteAccess(ElementAccessExpressionSyntax access)
        {
            SyntaxNode current = access;
            if (current.Parent is MemberAccessExpressionSyntax member && ReferenceEquals(member.Expression, access))
            {
                if (member.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, member))
                    return true;
                if (member.Parent is PrefixUnaryExpressionSyntax prefix
                    && ReferenceEquals(prefix.Operand, member)
                    && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                    return true;
                if (member.Parent is PostfixUnaryExpressionSyntax postfix
                    && ReferenceEquals(postfix.Operand, member)
                    && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    return true;
                return false;
            }
            if (access.Parent is AssignmentExpressionSyntax directAssignment
                && ReferenceEquals(directAssignment.Left, access))
                return true;
            if (access.Parent is PrefixUnaryExpressionSyntax directPrefix
                && ReferenceEquals(directPrefix.Operand, access)
                && directPrefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                return true;
            if (access.Parent is PostfixUnaryExpressionSyntax directPostfix
                && ReferenceEquals(directPostfix.Operand, access)
                && directPostfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                return true;
            return false;
        }
    }
}
