using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class SimdControlFlowGenerator
    {

        // E7 helpers: check C# expression type via SemanticModel.
        //   Used to detect int expressions being stored into float arrays.
        private bool IsInt32Type(ExpressionSyntax expr)
        {
            var type = SymbolHelper.GetBoundType(_semanticModel, expr);
            return type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32;
        }
        private bool IsInt32Expr(ExpressionSyntax expr) => IsInt32Type(expr);

        // 「无法向量化」的判据已抽到 SimdVectorizability.HasNonVectorizableCall（唯一一份实现：
        // 发射侧与校验侧共用；校验侧命中即报 NT031，让"以为开了向量化、实际跑 per-lane 标量"不再静默）。

        // Variable Declarations

        private void GenerateVariableDeclarations()
        {
            foreach (var kvp in _variables)
            {
                string name = kvp.Key;
                var info = kvp.Value;

                // Skip index parameter (it maps to v_i from outer loop)
                if (name == _indexParamName) continue;
                if (info.Symbol != null && _forLoopVars.Contains(info.Symbol)) continue;

                // Skip uniform variables (handled as scalar by outer scope)
                if (info.Kind == VarKind.Uniform) continue;

                // Varying or Reduction
                string varType = GetSIMDTypeString(info.CppType);
                if (varType == null)
                {
                    if (IsUnsupportedBuiltinScalarType(info.CppType))
                        AppendLine($"/*{UnsupportedMarkers.Expr}SIMD_UnsupportedVaryingType*/ 0;");
                    continue;
                }

                // Default construct: all variables are immediately overwritten
                // (v_q=gather, v_cell=convert, v_bestDistSq=max, etc.)
                // broadcast(0) was wasted instructions & register pressure.
                if (info.InitSIMDExpr != null)
                {
                    AppendLine($"{varType} {VectorVariableName(name)} = {info.InitSIMDExpr};");
                    _varDeclEmitted.Add(info);
                }
                else
                {
                    // Scope narrowing: defer declaration to first assignment site
                    // (reduces live-range overlap -> less register pressure -> better stability)
                }
            }
        }

        private static bool IsUnsupportedBuiltinScalarType(string cppType)
            => cppType is "long long" or "unsigned long long" or "long" or "unsigned long"
                or "intptr_t" or "uintptr_t";

        // Uniform Broadcast Hoisting (generic, no hardcoded field names)

        /// <summary>
        /// Pre-scan body for .x/.y access on uniform int2/float2 job struct fields.
        /// These should be pre-broadcast once and reused, instead of re-broadcast at each use.
        /// Fully generic: applies to ANY job with ANY uniform int2/float2 fields.
        /// </summary>
        private void PreScanUniformHoists(SyntaxNode body)
        {
            _uniformHoistMap.Clear();
            _uniformHoistPending.Clear();

            foreach (var ma in body.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                string memberName = ma.Name.Identifier.Text;
                if (memberName != "x" && memberName != "y") continue;
                if (!(ma.Expression is IdentifierNameSyntax id)) continue;

                string fieldName = id.Identifier.Text;
                if (_jobStruct == null) continue;

                try
                {
                    if (SymbolHelper.GetBoundSymbol(_semanticModel, id) is not IFieldSymbol field
                        || field.IsStatic
                        || !SymbolEqualityComparer.Default.Equals(field.ContainingType, _jobStruct))
                        continue;

                    string cppType = NativeTranspiler.MapCSharpTypeToCpp(field.Type);
                    string simdType;
                    var key2 = (field, memberName[0]);
                    if (SimdVectorTypes.IsInt2(cppType))
                    {
                        simdType = "simd_value<int>";
                    }
                    else if (SimdVectorTypes.IsFloat2(cppType))
                    {
                        simdType = "simd_value<float>";
                    }
                    else continue;

                    if (_uniformHoistMap.ContainsKey(key2)) continue;

                    string varName = $"__uni_{fieldName}_{memberName}";
                    _uniformHoistMap[key2] = varName;
                    _uniformHoistPending.Add($"{simdType} {varName} = {simdType}::broadcast({fieldName}.{memberName});");
                }
                catch { }
            }
        }

        /// <summary>Emit all hoisted uniform broadcasts in the prologue</summary>
        private void EmitUniformHoistPrologue()
        {
            if (_uniformHoistPending.Count == 0) return;
            AppendLine("// Uniform field broadcasts");
            foreach (var declaration in _uniformHoistPending)
                AppendLine(declaration);
        }

        private bool TryGetUniformHoist(IdentifierNameSyntax owner, string member, out string hoistedName)
        {
            if (member is "x" or "y"
                && SymbolHelper.GetBoundSymbol(_semanticModel, owner) is IFieldSymbol field
                && _uniformHoistMap.TryGetValue((field, member[0]), out hoistedName!))
                return true;
            hoistedName = null!;
            return false;
        }

        // Local Declaration

        /// <summary>初始化式是否是钳位表达式（clamp / min(max(…), …)）：这类索引已保证在界内，后续 gather 不再钳位。</summary>
        private void GenerateLocalDeclaration(LocalDeclarationStatementSyntax stmt)
        {
            var declaredType = SymbolHelper.GetBoundType(_semanticModel, stmt.Declaration.Type)?.SpecialType ?? SpecialType.None;
            if (declaredType is not (SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
            {
                foreach (var declaredVariable in stmt.Declaration.Variables)
                {
                    if (SourceSyntax.Original(_semanticModel, declaredVariable) is VariableDeclaratorSyntax sourceVariable
                        && _semanticModel.GetDeclaredSymbol(sourceVariable) is ILocalSymbol local
                        && local.Type.SpecialType is (SpecialType.System_Int64 or SpecialType.System_UInt64
                            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
                    {
                        declaredType = local.Type.SpecialType;
                        break;
                    }
                }
            }
            if (declaredType is (SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
            {
                AppendLine($"/*{UnsupportedMarkers.Expr}SIMD_Int64Local*/ 0;");
                return;
            }
            foreach (var variable in stmt.Declaration.Variables)
            {
                string name = variable.Identifier.Text;

                                // [Priority] Struct-typed local initialized from chunk array element access.
                //   e.g., MoveVelocity velocity = velocities[index];
                //   → defer to _structVaryingLocals for field-level decomposition.
                //   Check BEFORE the general Varying check because the variable analyzer
                //   may classify it as Varying (via PropagateAssignments from the index)
                //   but with wrong CppType ("int" for unknown struct types).
                if (variable.Initializer?.Value is ElementAccessExpressionSyntax structInitEA
                    && structInitEA.Expression is IdentifierNameSyntax structInitArrId
                    && TryGetNativeArrayParam(structInitArrId, out var structInitElemType)
                    && !IsBuiltinScalarElem(structInitElemType)
                    && !SimdVectorTypes.IsPair(structInitElemType))
                {
                    ExpressionSyntax? idxSyntax = structInitEA.ArgumentList?.Arguments.Count > 0
                        ? structInitEA.ArgumentList.Arguments[0].Expression
                        : null;
                    string idxExpr = idxSyntax != null ? TranslateExpression(idxSyntax) : "0";
                    bool varyingIndex = idxSyntax != null && _varAnalyzer.ClassifyExpression(idxSyntax) >= VarKind.Varying;
                    if (SourceSyntax.Original(_semanticModel, variable) is VariableDeclaratorSyntax sourceLocal
                        && _semanticModel.GetDeclaredSymbol(sourceLocal) is ILocalSymbol localSymbol)
                        _structVaryingLocals[localSymbol] = (structInitArrId.Identifier.Text, structInitElemType, idxExpr, varyingIndex);
                    continue;
                }

                if (_varAnalyzer.TryGetVariable(variable, out var info) && info.Kind >= VarKind.Varying)
                {
                    string varType = GetSIMDTypeString(info.CppType);
                    if (varType == null)
                    {
                        AppendLine($"/*{UnsupportedMarkers.Expr}SIMD_UnsupportedVaryingType*/ 0;");
                        continue;
                    }

                    if (variable.Initializer != null)
                    {
                        string initExpr = TranslateVaryingValue(variable.Initializer.Value, info.CppType);
                        // uint2 用 int2 寄存器承载：初始化式是裸元素/字段读取、且发射结果还是标量值时才要
                        // 显式转 int2（已是 gather/simd 值的不能再包）；否则 uint2 → int2 → simd_value<int2>
                        // 是两次用户转换，clang 拒绝。
                        if (SimdVectorTypes.IsUint2(info.CppType)
                            && variable.Initializer.Value is ElementAccessExpressionSyntax or MemberAccessExpressionSyntax
                            && _varAnalyzer.ClassifyExpression(variable.Initializer.Value) < VarKind.Varying)
                            initExpr = $"simd_value<EntJoy::Mathematics::int2>(EntJoy::Mathematics::int2({initExpr}))";
                        {
                            _varDeclEmitted.Add(info);
                            AppendLine($"{varType} {VectorVariableName(name)} = {initExpr};");
                        }
                    }
                }
                else
                {
                    var boundType = SymbolHelper.GetBoundType(_semanticModel, stmt.Declaration.Type);
                    string cppType = boundType != null ? NativeTranspiler.MapCSharpTypeToCpp(boundType)
                        : _varAnalyzer.TryGetVariable(variable, out var local) ? local.CppType : "float";

                    if (variable.Initializer != null)
                    {
                        string initExpr = TranslateExpression(variable.Initializer.Value);
                        // ISPC-style SIMD promotion: when a Uniform local is initialized from a
                        //   SIMD register expression (e.g. gather result), promote to Varying and
                        //   This keeps the data in SIMD registers throughout the computation chain.
                        bool isSimdExpr = _varAnalyzer.ClassifyExpression(variable.Initializer.Value) >= VarKind.Varying;
                        if (isSimdExpr)
                        {
                            string simdType = GetSIMDTypeString(cppType);
                            if (simdType != null)
                            {
                                var declaredLocal = SourceSyntax.Original(_semanticModel, variable) is VariableDeclaratorSyntax sourceVariable
                                    ? _semanticModel.GetDeclaredSymbol(sourceVariable) as ILocalSymbol : null;
                                if (!_variables.ContainsKey(name))
                                {
                                    _variables[name] = new SimdVariableInfo { Name = name, Kind = VarKind.Varying, CppType = cppType, Symbol = declaredLocal };
                                }
                                else
                                {
                                    _variables[name].Kind = VarKind.Varying;
                                    if (declaredLocal != null) _variables[name].Symbol = declaredLocal;
                                }
                                if (declaredLocal != null) _variableSymbols[declaredLocal] = _variables[name];
                                _varDeclEmitted.Add(_variables[name]);
                                AppendLine($"{simdType} {VectorVariableName(name)} = {initExpr};");
                                continue;
                            }
                        }
                        AppendLine($"{cppType} {name} = {initExpr};");
                        if (SourceSyntax.Original(_semanticModel, variable) is VariableDeclaratorSyntax scalarSource
                            && _semanticModel.GetDeclaredSymbol(scalarSource) is { } scalarSymbol)
                            _scalarUniformSymbols.Add(scalarSymbol);
                    }
                    else
                    {
                        AppendLine($"{cppType} {name};");
                        if (SourceSyntax.Original(_semanticModel, variable) is VariableDeclaratorSyntax scalarSource
                            && _semanticModel.GetDeclaredSymbol(scalarSource) is { } scalarSymbol)
                            _scalarUniformSymbols.Add(scalarSymbol);
                    }
                }
            }
        }
    }
}
