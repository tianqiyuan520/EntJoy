using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    internal enum DirectMathGuardKind
    {
        FloatSignNaN,
        SByteAbsMin,
        Int16AbsMin,
        Int32AbsMin
    }

    internal sealed class JobMathGuardPlan
    {
        internal Dictionary<DirectMathGuardKind, HashSet<(string length, string value)>> DirectScans { get; } =
            new Dictionary<DirectMathGuardKind, HashSet<(string length, string value)>>();
        internal List<string> RuntimeChecks { get; } = new List<string>();
        internal HashSet<ISymbol> ScannedArrays { get; } = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        internal List<(ILocalSymbol Local, string Suffix)> ScannedChunkFields { get; } =
            new List<(ILocalSymbol, string)>();
        internal bool HasGuards => DirectScans.Count > 0 || RuntimeChecks.Count > 0;
    }

    public static partial class CppJobGenerator
    {
        private static bool MatchesDirectMathGuard(IMethodSymbol target, DirectMathGuardKind kind)
            => kind switch
            {
                DirectMathGuardKind.FloatSignNaN => target.Name == "Sign"
                    && target.Parameters.Length == 1
                    && target.Parameters[0].Type.SpecialType is SpecialType.System_Single or SpecialType.System_Double,
                DirectMathGuardKind.SByteAbsMin => target.Name == "Abs"
                    && target.Parameters.Length == 1
                    && target.Parameters[0].Type.SpecialType == SpecialType.System_SByte,
                DirectMathGuardKind.Int16AbsMin => target.Name == "Abs"
                    && target.Parameters.Length == 1
                    && target.Parameters[0].Type.SpecialType == SpecialType.System_Int16,
                DirectMathGuardKind.Int32AbsMin => target.Name == "Abs"
                    && target.Parameters.Length == 1
                    && target.Parameters[0].Type.SpecialType == SpecialType.System_Int32,
                _ => false
            };

        private static bool MatchesDirectMathGuardElement(ITypeSymbol? elementType, DirectMathGuardKind kind)
            => kind switch
            {
                DirectMathGuardKind.FloatSignNaN => elementType?.SpecialType is SpecialType.System_Single or SpecialType.System_Double,
                DirectMathGuardKind.SByteAbsMin => elementType?.SpecialType == SpecialType.System_SByte,
                DirectMathGuardKind.Int16AbsMin => elementType?.SpecialType == SpecialType.System_Int16,
                DirectMathGuardKind.Int32AbsMin => elementType?.SpecialType == SpecialType.System_Int32,
                _ => false
            };

        internal static readonly DirectMathGuardKind[] MathGuardOrder =
        {
            DirectMathGuardKind.FloatSignNaN,
            DirectMathGuardKind.SByteAbsMin,
            DirectMathGuardKind.Int16AbsMin,
            DirectMathGuardKind.Int32AbsMin
        };

        internal static string DirectMathGuardFlag(DirectMathGuardKind kind)
            => kind switch
            {
                DirectMathGuardKind.FloatSignNaN => "__autosimd_no_nan",
                DirectMathGuardKind.SByteAbsMin => "__autosimd_no_abs_overflow_sbyte",
                DirectMathGuardKind.Int16AbsMin => "__autosimd_no_abs_overflow_short",
                DirectMathGuardKind.Int32AbsMin => "__autosimd_no_abs_overflow",
                _ => throw new System.ArgumentException("unknown direct math guard", nameof(kind))
            };

        internal static string DirectMathGuardMinimumLiteral(DirectMathGuardKind kind)
            => kind switch
            {
                DirectMathGuardKind.SByteAbsMin => "(-127 - 1)",
                DirectMathGuardKind.Int16AbsMin => "(-32767 - 1)",
                DirectMathGuardKind.Int32AbsMin => "(-2147483647 - 1)",
                _ => throw new System.ArgumentException("not a signed integer Abs guard", nameof(kind))
            };

        private static bool TryFindDirectMathGuardKind(IMethodSymbol target, out DirectMathGuardKind kind)
        {
            foreach (var candidate in MathGuardOrder)
            {
                if (!MatchesDirectMathGuard(target, candidate)) continue;
                kind = candidate;
                return true;
            }
            kind = default;
            return false;
        }

        private static void AddDirectScan(JobMathGuardPlan plan, DirectMathGuardKind kind,
            (string length, string value) scan)
        {
            if (!plan.DirectScans.TryGetValue(kind, out var scans))
            {
                scans = new HashSet<(string length, string value)>();
                plan.DirectScans.Add(kind, scans);
            }
            scans.Add(scan);
        }

        private static bool TryAddDirectFieldGuard(IMethodSymbol target, InvocationExpressionSyntax invocation,
            SemanticModel model, INamedTypeSymbol jobStruct, DirectMathGuardKind kind, JobMathGuardPlan plan)
        {
            if (invocation.ArgumentList.Arguments.Count != 1
                || invocation.ArgumentList.Arguments[0].Expression is not ElementAccessExpressionSyntax element
                || element.ArgumentList.Arguments.Count != 1
                || model.GetSymbolInfo(element.Expression).Symbol is not IFieldSymbol field
                || field.IsStatic
                || !SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct)
                || !NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeArray)
                || !MatchesDirectMathGuardElement(NativeTranspiler.GetContainerElementType(field.Type), kind))
                return false;
            AddDirectScan(plan, kind, ViewScan(kind, field.Name));
            plan.ScannedArrays.Add(field);
            return true;
        }

        private static (string length, string value) ViewScan(DirectMathGuardKind kind, string viewName)
        {
            string view = NativeArrayViewAccess.View(viewName);
            string scan = kind == DirectMathGuardKind.FloatSignNaN ? "__autosimd_nan_scan" : "__autosimd_abs_scan";
            return (view + ".Length", view + ".Data[" + scan + "]");
        }

        private static void AppendDirectMathGuardScan(StringBuilder sb, DirectMathGuardKind kind,
            IEnumerable<(string length, string value)> scans)
        {
            string flag = DirectMathGuardFlag(kind);
            if (kind == DirectMathGuardKind.FloatSignNaN)
            {
                AppendAt(sb, 1, $"bool {flag} = true;");
                foreach (var (length, value) in scans)
                {
                    AppendAt(sb, 1, $"for (int __autosimd_nan_scan = 0; __autosimd_nan_scan < {length}; ++__autosimd_nan_scan)");
                    AppendAt(sb, 2, $"if (std::isnan({value})) {{ {flag} = false; break; }}");
                }
                return;
            }
            AppendAt(sb, 1, $"bool {flag} = true;");
            string minimum = DirectMathGuardMinimumLiteral(kind);
            foreach (var (length, value) in scans)
            {
                AppendAt(sb, 1, $"for (int __autosimd_abs_scan = 0; __autosimd_abs_scan < {length}; ++__autosimd_abs_scan)");
                AppendAt(sb, 2, $"if ({value} == {minimum}) {{ {flag} = false; break; }}");
            }
        }

        private static void AppendJobMathGuard(StringBuilder sb, JobMathGuardPlan plan)
        {
            foreach (var kind in MathGuardOrder)
            {
                if (plan.DirectScans.TryGetValue(kind, out var scans))
                    AppendDirectMathGuardScan(sb, kind, scans);
            }
            if (plan.RuntimeChecks.Count > 0)
                AppendRuntimeMathGuard(sb, plan.RuntimeChecks);
        }

        private static string JobMathGuardCondition(JobMathGuardPlan plan)
        {
            var conditions = new List<string>();
            foreach (var kind in MathGuardOrder)
                if (plan.DirectScans.ContainsKey(kind)) conditions.Add(DirectMathGuardFlag(kind));
            if (plan.RuntimeChecks.Count > 0) conditions.Add("__autosimd_runtime_math_ok");
            return string.Join(" && ", conditions);
        }

        internal static void AppendRuntimeMathGuard(StringBuilder sb, IEnumerable<string> checks)
        {
            AppendAt(sb, 1, "bool __autosimd_runtime_math_ok = true;");
            foreach (var check in checks)
                AppendAt(sb, 1, check);
        }

        internal static bool TryCollectUniformRuntimeMathChecks(SyntaxNode body, SemanticModel model,
            INamedTypeSymbol? jobStruct, out List<string> checks)
        {
            checks = new List<string>();
            var acceptedValues = new Dictionary<ISymbol, List<ExpressionSyntax>>(SymbolEqualityComparer.Default);
            var seenChecks = new HashSet<string>(System.StringComparer.Ordinal);

            foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target
                    || !SimdMathCapabilities.IsMapped(target))
                    continue;
                if (model.GetOperation(invocation) is not IInvocationOperation operation
                    || !SimdMathCapabilities.CanThrow(operation))
                    continue;
                if (!TryCollectRuntimeMathCall(operation, target, model, jobStruct, acceptedValues, checks, seenChecks))
                    return false;
            }

            return checks.Count > 0 && RuntimeMathFieldsAreReadOnly(body, model, acceptedValues);
        }

        internal static bool TryCollectJobMathGuardPlan(SyntaxNode body, SemanticModel model,
            INamedTypeSymbol jobStruct, out JobMathGuardPlan plan)
        {
            plan = new JobMathGuardPlan();
            var acceptedValues = new Dictionary<ISymbol, List<ExpressionSyntax>>(SymbolEqualityComparer.Default);
            var seenChecks = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target
                    || !SimdMathCapabilities.IsMapped(target))
                    continue;
                if (model.GetOperation(invocation) is not IInvocationOperation operation
                    || !SimdMathCapabilities.CanThrow(operation))
                    continue;
                if (TryFindDirectMathGuardKind(target, out var directKind))
                {
                    if (!TryAddDirectFieldGuard(target, invocation, model, jobStruct, directKind, plan))
                        return false;
                    continue;
                }
                if (!TryCollectRuntimeMathCall(operation, target, model, jobStruct, acceptedValues,
                        plan.RuntimeChecks, seenChecks))
                    return false;
            }
            if (!plan.HasGuards
                || !RuntimeMathFieldsAreReadOnly(body, model, acceptedValues)
                || !DirectMathScansAreReadOnly(body, model, jobStruct, plan))
            {
                plan = new JobMathGuardPlan();
                return false;
            }
            return true;
        }

        internal static bool TryCollectChunkMathGuardPlan(SyntaxNode body, SemanticModel model,
            INamedTypeSymbol jobStruct, HashSet<string> chunkArrayNames, out JobMathGuardPlan plan)
        {
            plan = new JobMathGuardPlan();
            var acceptedValues = new Dictionary<ISymbol, List<ExpressionSyntax>>(SymbolEqualityComparer.Default);
            var seenChecks = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target
                    || !SimdMathCapabilities.IsMapped(target))
                    continue;
                if (model.GetOperation(invocation) is not IInvocationOperation operation
                    || !SimdMathCapabilities.CanThrow(operation))
                    continue;
                if (TryFindDirectMathGuardKind(target, out var directKind))
                {
                    if (!TryAddDirectChunkGuard(target, invocation, model, chunkArrayNames, directKind, plan))
                        return false;
                    continue;
                }
                if (!TryCollectRuntimeMathCall(operation, target, model, jobStruct, acceptedValues,
                        plan.RuntimeChecks, seenChecks))
                    return false;
            }
            if (!plan.HasGuards
                || !RuntimeMathFieldsAreReadOnly(body, model, acceptedValues)
                || !DirectMathScansAreReadOnly(body, model, null, plan))
            {
                plan = new JobMathGuardPlan();
                return false;
            }
            return true;
        }

        private static bool TryAddDirectChunkGuard(IMethodSymbol target, InvocationExpressionSyntax invocation,
            SemanticModel model, HashSet<string> chunkArrayNames, DirectMathGuardKind kind, JobMathGuardPlan plan)
        {
            if (invocation.ArgumentList.Arguments.Count != 1) return false;
            var argument = invocation.ArgumentList.Arguments[0].Expression;
            if (!MatchesDirectMathGuardElement(model.GetTypeInfo(argument).Type, kind)) return false;
            var suffix = new StringBuilder();
            ExpressionSyntax current = argument;
            while (current is MemberAccessExpressionSyntax member)
            {
                suffix.Insert(0, "." + member.Name.Identifier.ValueText);
                current = member.Expression;
            }
            if (current is not ElementAccessExpressionSyntax element
                || element.ArgumentList.Arguments.Count != 1
                || element.Expression is not IdentifierNameSyntax array
                || model.GetSymbolInfo(array).Symbol is not ILocalSymbol local
                || !chunkArrayNames.Contains(local.Name))
                return false;
            string view = NativeArrayViewAccess.View(local.Name);
            var scan = ViewScan(kind, local.Name);
            AddDirectScan(plan, kind, (view + ".Length", scan.value + suffix));
            plan.ScannedChunkFields.Add((local, suffix.ToString()));
            return true;
        }

        /// <summary>
        /// An entry scan is loop-invariant only when the scanned array is not written by the
        /// candidate body. Reject the guard plan instead of hoisting a stale range check.
        /// </summary>
        private static bool DirectMathScansAreReadOnly(SyntaxNode body, SemanticModel model,
            INamedTypeSymbol? jobStruct, JobMathGuardPlan plan)
        {
            if (plan.ScannedArrays.Count == 0 && plan.ScannedChunkFields.Count == 0) return true;
            if (plan.ScannedArrays.Count > 0)
            {
                var writtenStorages = SimdStorageFacts.CollectWrittenStorages(body, model, jobStruct);
                foreach (var scanned in plan.ScannedArrays)
                    if (writtenStorages.Contains(scanned)) return false;
            }
            if (plan.ScannedChunkFields.Count == 0) return true;
            // A direct math call may legally write its own scanned element (RMW) or write the
            // element back after computing from it. Only writes that can change the scanned
            // field before the direct call invalidate the entry scan.
            var chunkMathReads = new Dictionary<ILocalSymbol, List<(string suffix, string element, InvocationExpressionSyntax invocation)>>(
                SymbolEqualityComparer.Default);
            foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.ArgumentList.Arguments.Count != 1
                    || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol mathMethod
                    || !SimdMathCapabilities.IsMapped(mathMethod)
                    || model.GetOperation(invocation) is not IInvocationOperation mathOperation
                    || !SimdMathCapabilities.CanThrow(mathOperation)
                    || !TryFindDirectMathGuardKind(mathMethod, out _))
                    continue;
                var argument = invocation.ArgumentList.Arguments[0].Expression;
                var suffixBuilder = new StringBuilder();
                ExpressionSyntax current = argument;
                while (current is MemberAccessExpressionSyntax member)
                {
                    suffixBuilder.Insert(0, "." + member.Name.Identifier.ValueText);
                    current = member.Expression;
                }
                if (current is not ElementAccessExpressionSyntax elementAccess
                    || elementAccess.ArgumentList.Arguments.Count != 1
                    || elementAccess.Expression is not IdentifierNameSyntax arrayIdentifier
                    || model.GetSymbolInfo(arrayIdentifier).Symbol is not ILocalSymbol readLocal)
                    continue;
                if (!chunkMathReads.TryGetValue(readLocal, out var reads))
                    chunkMathReads[readLocal] = reads = new List<(string, string, InvocationExpressionSyntax)>();
                reads.Add((suffixBuilder.ToString(), elementAccess.ToString(), invocation));
            }
            foreach (var node in body.DescendantNodesAndSelf())
            {
                ExpressionSyntax? target = node switch
                {
                    AssignmentExpressionSyntax assignment => assignment.Left,
                    PrefixUnaryExpressionSyntax prefix
                        when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        => prefix.Operand,
                    PostfixUnaryExpressionSyntax postfix
                        when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                        => postfix.Operand,
                    ArgumentSyntax argument when !argument.RefOrOutKeyword.IsKind(SyntaxKind.None)
                        => argument.Expression,
                    _ => null
                };
                if (target == null) continue;
                foreach (var (local, scannedSuffix) in plan.ScannedChunkFields)
                {
                    bool directIdentifier = target.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                        .Any(id => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local));
                    if (directIdentifier)
                    {
                        var access = target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>()
                            .FirstOrDefault(element => element.Expression is IdentifierNameSyntax id
                                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local));
                        if (access == null) return false;
                        string writeSuffix = SuffixAbove(access, target);
                        if (writeSuffix.Length == 0 || scannedSuffix.Length == 0
                            || writeSuffix == scannedSuffix
                            || writeSuffix.StartsWith(scannedSuffix + ".", System.StringComparison.Ordinal)
                            || scannedSuffix.StartsWith(writeSuffix + ".", System.StringComparison.Ordinal))
                        {
                            bool sameElementMathWrite = chunkMathReads.TryGetValue(local, out var reads)
                                && reads.Where(read => read.suffix == scannedSuffix && read.element == access.ToString())
                                    .Select(read => read.invocation)
                                    .ToList() is { Count: > 0 } matchingReads
                                && (matchingReads.All(invocation => node.Span.Contains(invocation.Span))
                                    || matchingReads.All(invocation => node.SpanStart > invocation.Span.End));
                            if (!sameElementMathWrite) return false;
                        }
                        continue;
                    }
                    var targetStorages = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                    SimdStorageFacts.AddWrittenStorages(target, model, jobStruct, body, targetStorages);
                    if (targetStorages.Contains(local)) return false;
                }
            }
            return true;
        }

        private static string SuffixAbove(SyntaxNode node, SyntaxNode target)
        {
            var parts = new List<string>();
            SyntaxNode current = node;
            while (current.Parent is MemberAccessExpressionSyntax member
                && member.Expression == current
                && target.Span.Contains(member.Span))
            {
                parts.Add(member.Name.Identifier.ValueText);
                current = member;
            }
            parts.Reverse();
            return parts.Count == 0 ? "" : "." + string.Join(".", parts);
        }

        private static bool RuntimeMathFieldsAreReadOnly(SyntaxNode body, SemanticModel model,
            Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues)
        {
            foreach (var entry in acceptedValues)
            {
                var valueSymbol = entry.Key;
                var expressions = entry.Value;
                if (valueSymbol is ILocalSymbol local)
                {
                    foreach (var identifier in body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    {
                        if (identifier.Identifier.ValueText != local.Name) continue;
                        if (!expressions.Any(argument => argument.Span.Contains(identifier.Span)))
                            return false;
                    }
                    continue;
                }
                foreach (var node in body.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
                {
                    if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(node).Symbol, valueSymbol))
                        continue;
                    if (!expressions.Any(argument => argument.Span.Contains(node.Span)))
                        return false;
                }
            }
            return true;
        }

        private static bool TryCollectRuntimeMathCall(IInvocationOperation operation, IMethodSymbol target,
            SemanticModel model, INamedTypeSymbol? jobStruct,
            Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues, List<string> checks,
            HashSet<string> seenChecks)
        {
            if (target.Name == "Clamp" && target.Parameters.Length == 3)
            {
                if (!TryGetRuntimeMathOperand(operation, 1, model, jobStruct, acceptedValues, out string minimum)
                    || !TryGetRuntimeMathOperand(operation, 2, model, jobStruct, acceptedValues, out string maximum))
                    return false;
                string check = $"if ({minimum} > {maximum}) __autosimd_runtime_math_ok = false;";
                if (seenChecks.Add(check)) checks.Add(check);
                return true;
            }

            if (target.Name != "Round" || target.Parameters.Length is < 2 or > 3
                || target.Parameters[0].Type.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double))
                return false;
            int maxDigits = target.Parameters[0].Type.SpecialType == SpecialType.System_Single ? 6 : 15;
            for (int ordinal = 1; ordinal < target.Parameters.Length; ordinal++)
            {
                var parameter = target.Parameters[ordinal];
                var argument = operation.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == ordinal);
                if (argument == null) return false;
                bool modeParameter = IsMidpointRoundingType(parameter.Type);
                int maximum = modeParameter ? 4
                    : parameter.Type.SpecialType == SpecialType.System_Int32 ? maxDigits : -1;
                if (maximum < 0) return false;
                if (argument.Value.ConstantValue.HasValue && argument.Value.ConstantValue.Value != null)
                {
                    int constant;
                    try
                    {
                        constant = System.Convert.ToInt32(argument.Value.ConstantValue.Value, CultureInfo.InvariantCulture);
                    }
                    catch (System.Exception)
                    {
                        return false;
                    }
                    if (constant < 0 || constant > maximum) return false;
                    continue;
                }
                if (!TryResolveRuntimeMathValue(argument, model, jobStruct, acceptedValues, out string value))
                    return false;
                string check = $"if ({value} < 0 || {value} > {maximum}) __autosimd_runtime_math_ok = false;";
                if (seenChecks.Add(check)) checks.Add(check);
            }
            return true;
        }

        private static bool IsMidpointRoundingType(ITypeSymbol? type)
            => type is INamedTypeSymbol { TypeKind: TypeKind.Enum, Name: "MidpointRounding" } named
                && named.ContainingNamespace?.ToDisplayString() == "System";

        private static bool IsIntegerScalarType(ITypeSymbol? type)
            => type?.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64;

        private static bool TryGetRuntimeMathOperand(IInvocationOperation operation, int ordinal,
            SemanticModel model, INamedTypeSymbol? jobStruct,
            Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues, out string expression)
        {
            expression = "";
            var argument = operation.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == ordinal);
            if (argument == null) return false;
            if (argument.Value.ConstantValue.HasValue && argument.Value.ConstantValue.Value != null)
            {
                var type = argument.Parameter!.Type;
                string cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                if (cppType.Length == 0) return false;
                string literal = argument.Value.ConstantValue.Value switch
                {
                    float value => value.ToString("R", CultureInfo.InvariantCulture),
                    double value => value.ToString("R", CultureInfo.InvariantCulture),
                    System.IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
                    _ => ""
                };
                if (literal.Length == 0) return false;
                expression = $"static_cast<{cppType}>({literal})";
                return true;
            }
            return TryResolveRuntimeMathValue(argument, model, jobStruct, acceptedValues, out expression);
        }

        private static bool TryResolveRuntimeMathValue(IArgumentOperation argument,
            SemanticModel model, INamedTypeSymbol? jobStruct,
            Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues, out string expression)
        {
            expression = "";
            if (argument.Syntax is not ArgumentSyntax argumentSyntax) return false;
            ExpressionSyntax current = argumentSyntax.Expression;
            while (true)
            {
                if (current is ParenthesizedExpressionSyntax parenthesized)
                {
                    current = parenthesized.Expression;
                    continue;
                }
                if (current is CastExpressionSyntax cast
                    && IsMidpointRoundingType(model.GetTypeInfo(cast.Type).Type))
                {
                    current = cast.Expression;
                    continue;
                }
                break;
            }
            if (current is MemberAccessExpressionSyntax member)
            {
                if (member.Expression is not ThisExpressionSyntax) return false;
                current = member.Name;
            }
            if (current is not IdentifierNameSyntax identifier) return false;
            ISymbol? symbol = model.GetSymbolInfo(current).Symbol;
            ISymbol canonical;
            string guardExpression;
            ITypeSymbol? sourceType;
            if (symbol is IFieldSymbol field)
            {
                if (field.IsStatic || jobStruct == null
                    || !SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct))
                    return false;
                canonical = field;
                guardExpression = identifier.Identifier.Text;
                sourceType = field.Type;
            }
            else if (symbol is IParameterSymbol { RefKind: RefKind.None } parameter)
            {
                canonical = parameter;
                guardExpression = identifier.Identifier.Text;
                sourceType = parameter.Type;
            }
            else if (symbol is ILocalSymbol local
                && TryResolveReadOnlyLocalAlias(local, model, jobStruct, acceptedValues,
                    new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default), out canonical, out guardExpression, out sourceType))
            {
                AddAcceptedValue(acceptedValues, local, argumentSyntax.Expression);
            }
            else return false;
            if (IsMidpointRoundingType(argument.Value.Type))
            {
                if (!IsMidpointRoundingType(sourceType) && !IsIntegerScalarType(sourceType)) return false;
            }
            else if (argument.Value.Type?.SpecialType is not (SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Single or SpecialType.System_Double))
                return false;
            if (symbol is not ILocalSymbol)
                AddAcceptedValue(acceptedValues, symbol!, argumentSyntax.Expression);
            expression = guardExpression;
            return true;
        }

        private static void AddAcceptedValue(Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues,
            ISymbol symbol, ExpressionSyntax expression)
        {
            if (!acceptedValues.TryGetValue(symbol, out var expressions))
            {
                expressions = new List<ExpressionSyntax>();
                acceptedValues.Add(symbol, expressions);
            }
            expressions.Add(expression);
        }

        private static bool TryResolveReadOnlyLocalAlias(ILocalSymbol local, SemanticModel model,
            INamedTypeSymbol? jobStruct, Dictionary<ISymbol, List<ExpressionSyntax>> acceptedValues,
            HashSet<ILocalSymbol> visiting, out ISymbol canonical, out string guardExpression, out ITypeSymbol? sourceType)
        {
            canonical = null!;
            guardExpression = "";
            sourceType = null;
            if (local.IsRef || local.DeclaringSyntaxReferences.Length != 1 || !visiting.Add(local))
                return false;
            if (local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax declarator
                || declarator.Initializer == null
                || declarator.Parent is not VariableDeclarationSyntax declaration
                || declaration.Variables.Count != 1)
                return false;
            var methodBody = declarator.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Body;
            if (methodBody == null) return false;
            foreach (var assignment in methodBody.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Any(identifier => identifier.Identifier.ValueText == local.Name))
                    return false;
            }
            foreach (var increment in methodBody.DescendantNodesAndSelf().OfType<PrefixUnaryExpressionSyntax>())
            {
                if (increment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                    || increment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression))
                {
                    if (increment.Operand.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                        .Any(identifier => identifier.Identifier.ValueText == local.Name))
                        return false;
                }
            }
            foreach (var decrement in methodBody.DescendantNodesAndSelf().OfType<PostfixUnaryExpressionSyntax>())
            {
                if (decrement.Operand.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Any(identifier => identifier.Identifier.ValueText == local.Name))
                    return false;
            }
            ExpressionSyntax source = declarator.Initializer.Value;
            while (true)
            {
                if (source is ParenthesizedExpressionSyntax parenthesized)
                {
                    source = parenthesized.Expression;
                    continue;
                }
                if (source is CastExpressionSyntax cast
                    && IsMidpointRoundingType(model.GetTypeInfo(cast.Type).Type))
                {
                    source = cast.Expression;
                    continue;
                }
                break;
            }
            if (source is MemberAccessExpressionSyntax member)
            {
                if (member.Expression is not ThisExpressionSyntax) return false;
                source = member.Name;
            }
            if (source is not IdentifierNameSyntax identifier) return false;
            var resolved = model.GetSymbolInfo(source).Symbol;
            if (resolved is IFieldSymbol field)
            {
                if (field.IsStatic || jobStruct == null
                    || !SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct))
                    return false;
                canonical = field;
                guardExpression = identifier.Identifier.Text;
                sourceType = field.Type;
            }
            else if (resolved is IParameterSymbol { RefKind: RefKind.None } parameter)
            {
                canonical = parameter;
                guardExpression = identifier.Identifier.Text;
                sourceType = parameter.Type;
            }
            else if (resolved is ILocalSymbol inner
                && TryResolveReadOnlyLocalAlias(inner, model, jobStruct, acceptedValues, visiting,
                    out canonical, out guardExpression, out sourceType))
                AddAcceptedValue(acceptedValues, inner, declarator.Initializer.Value);
            else return false;
            if (resolved is not ILocalSymbol)
                AddAcceptedValue(acceptedValues, canonical, declarator.Initializer.Value);
            return true;
        }
    }
}
