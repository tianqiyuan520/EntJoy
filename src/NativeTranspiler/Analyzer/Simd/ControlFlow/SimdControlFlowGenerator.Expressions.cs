using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// 表达式分派、字面量、符号绑定与标量/向量布尔值转换。
    /// </summary>
    public partial class SimdControlFlowGenerator
    {
        // Expression Translation (core)

        /// <summary>
        /// 将 C# 表达式翻译为 C++ 表达式字符串。
        /// 返回的字符串可能是标量（uniform）或 simd_value（varying）。
        /// </summary>
        private string TranslateExpression(ExpressionSyntax expr)
        {
            switch (expr)
            {
                case LiteralExpressionSyntax literal:
                    return TranslateLiteral(literal);

                case IdentifierNameSyntax identifier:
                    return TranslateIdentifier(identifier);

                case MemberAccessExpressionSyntax memberAccess:
                    return TranslateMemberAccess(memberAccess);

                case ElementAccessExpressionSyntax elementAccess:
                    // 按父节点决定返回形态（不能用位置标志位，见文档）：
                    //   出现在另一个元素访问的下标位置（`A[B[i]]`）→ 必须是标量；
                    //   其它位置（条件/赋值 RHS）→ 调用方会取 `.v`，所以必须是 `.v`-able 的 SIMD 包装。
                    bool asScalarIndex = IsSubscriptOfAnotherElementAccess(elementAccess);
                    return WrapStagedChunkRead(elementAccess,
                        TranslateElementAccess(elementAccess, asScalarIndex: asScalarIndex), asScalarIndex);

                case InvocationExpressionSyntax invocation:
                    return TranslateInvocation(invocation);

                case BinaryExpressionSyntax binary:
                    return TranslateBinary(binary);

                case PrefixUnaryExpressionSyntax prefix:
                    // For !, -, ~
                    if (prefix.IsKind(SyntaxKind.LogicalNotExpression))
                    {
                        if (_varAnalyzer.ClassifyExpression(prefix) < VarKind.Varying)
                            return $"(!({TranslateExpression(prefix.Operand)}))";
                        return $"~({TranslateCondition(prefix.Operand)})";
                    }
                    if (prefix.IsKind(SyntaxKind.BitwiseNotExpression))
                    {
                        // ~x → x ^ -1 (bitwise NOT). The old code emitted "-x" for "~x",
                        //   producing ~3 = -3 instead of -4 (ST6: s & ~3 → s & -3, off-by-one).
                        string inner = TranslateExpression(prefix.Operand);
                        return $"({inner} ^ -1)";
                    }
                    if (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                        return TranslateIncrementExpression(prefix.Operand, prefix.IsKind(SyntaxKind.PreIncrementExpression) ? "+=" : "-=",
                            prefix.Parent is not ExpressionStatementSyntax, postfix: false);
                    if (prefix.IsKind(SyntaxKind.UnaryPlusExpression)) return TranslateExpression(prefix.Operand);
                    // Synthetic nodes from loop lowering are not part of the semantic model's
                    // syntax tree; semantic queries on them throw ArgumentException. Only query
                    // constants/types for source nodes, and leave synthetic literals to the
                    // ordinary scalar translation below.
                    bool sourceNode = prefix.SyntaxTree == _semanticModel.SyntaxTree
                        && prefix.Operand.SyntaxTree == _semanticModel.SyntaxTree;
                    var foldedOperand = sourceNode ? _semanticModel.GetConstantValue(prefix.Operand) : default;
                    bool uintOperand = sourceNode && prefix.IsKind(SyntaxKind.UnaryMinusExpression)
                        && (SymbolHelper.GetBoundType(_semanticModel, prefix.Operand)?.SpecialType == SpecialType.System_UInt32
                            || foldedOperand.HasValue && foldedOperand.Value is uint);
                    if (uintOperand)
                    {
                        var folded = _semanticModel.GetConstantValue(prefix);
                        if (folded.HasValue && folded.Value != null)
                            return CppNumericLiteral.FormatConstant(folded.Value);
                        return $"(-(long long)({TranslateExpression(prefix.Operand)}))";
                    }
                    if (SymbolHelper.GetBoundType(_semanticModel, prefix)?.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
                        return $"({prefix.OperatorToken.Text}({TranslateExpression(prefix.Operand)}))";
                    return $"(0 - ({TranslateExpression(prefix.Operand)}))";

                case ParenthesizedExpressionSyntax paren:
                    return $"({TranslateExpression(paren.Expression)})";

                case CastExpressionSyntax cast:
                    return TranslateCast(cast);

                case AssignmentExpressionSyntax assign:
                    return TranslateAssignment(assign);

                case CheckedExpressionSyntax checkedExpr:
                    // `unchecked(x + y)` 可以只翻译内层；`checked(x + y)` 的"溢出即抛"C++ 表达不了，
                    // 两者按 Keyword 区分：checked 发标记让构建失败，不做静默环绕。
                    if (checkedExpr.Keyword.IsKind(SyntaxKind.CheckedKeyword))
                        return "/*" + UnsupportedMarkers.Expr + "CheckedExpression*/";
                    return TranslateExpression(checkedExpr.Expression);

                case ConditionalExpressionSyntax ternary:
                    return TranslateTernary(ternary);

                case SwitchExpressionSyntax switchExpression:
                    return TranslateSwitchExpression(switchExpression);

                case ObjectCreationExpressionSyntax objCreation:
                    return TranslateObjectCreation(objCreation);

                // 自增/自减：`histPtr[key]++` 之前落到兜底 → 写入被静默丢弃（Y 排序直方图算错）。
                case PostfixUnaryExpressionSyntax postfix
                    when postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression):
                    return TranslateIncrementExpression(postfix.Operand, postfix.IsKind(SyntaxKind.PostIncrementExpression) ? "+=" : "-=",
                        postfix.Parent is not ExpressionStatementSyntax, postfix: true);

                // 兜底必须是可检测标记，不能是静默的 `0`。
                //   返回 `0` 会让整条语句变成 `0;` —— 写入被丢弃且编译通过（N-10 / YSortRangeJob 两次事故）。
                default:
                    return $"/*{UnsupportedMarkers.Expr}{expr.Kind()}*/ 0";
            }
        }

        /// <summary>
        /// 将条件表达式翻译为 simd_mask。
        /// </summary>
        private string TranslateCondition(ExpressionSyntax expr)
        {
            if (expr is IdentifierNameSyntax id)
            {
                string name = id.Identifier.Text;
                // Uniform bool: broadcast to all lanes then compare !=0 to produce proper n_mask
                bool isLocalValue = SymbolHelper.GetBoundSymbol(_semanticModel, id) is not IFieldSymbol;
                if (isLocalValue && _varAnalyzer.TryGetVariable(id, out var info) && info.Kind == VarKind.Uniform)
                    return $"(simd_value<int>::broadcast({name} ? -1 : 0) != 0)";
                // Varying int/bool: compare register against zero
                if (isLocalValue && _varAnalyzer.TryGetVariable(id, out var info2) && info2.Kind >= VarKind.Varying)
                    return $"({VectorVariableName(name)} != 0)";
            }

            string result = TranslateExpression(expr);
            if (_varAnalyzer.ClassifyExpression(expr) < VarKind.Varying)
                return $"(simd_value<int>::broadcast({result} ? -1 : 0) != 0)";
            return ProducesMask(expr) ? result : $"({result} != 0)";
        }

        private bool ProducesMask(ExpressionSyntax expression)
            => expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => ProducesMask(parenthesized.Expression),
                CheckedExpressionSyntax checkedExpression => ProducesMask(checkedExpression.Expression),
                PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.LogicalNotExpression),
                BinaryExpressionSyntax binary => binary.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                    or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
                    or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
                    or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression,
                InvocationExpressionSyntax invocation =>
                    SymbolHelper.GetBoundSymbol(_semanticModel, invocation) is IMethodSymbol method
                    && method.ReturnType.SpecialType == SpecialType.System_Boolean && SystemMathCall.IsMapped(method),
                _ => false
            };

        private bool IsBooleanExpression(ExpressionSyntax expression)
            => SymbolHelper.GetBoundType(_semanticModel, expression)?.SpecialType == SpecialType.System_Boolean
                || expression is IdentifierNameSyntax id && _varAnalyzer.TryGetVariable(id, out var info) && info.CppType == "bool";

        private bool IsVaryingPair(ExpressionSyntax expression)
        {
            if (SymbolHelper.GetBoundType(_semanticModel, expression) is not { } type) return false;
            string cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
            return SimdVectorTypes.IsPair(cppType)
                && _varAnalyzer.ClassifyExpression(expression) >= VarKind.Varying;
        }

        private bool IsHoistedBroadcast(ExpressionSyntax expression)
        {
            expression = StripParens(expression);
            return expression is MemberAccessExpressionSyntax member
                && member.Expression is IdentifierNameSyntax owner
                && TryGetUniformHoist(owner, member.Name.Identifier.Text, out _);
        }

        // Expression Sub-Translators

        // bool 值存为 0/1 的整数向量；条件掩码只用于控制流。
        private string TranslateVaryingValue(ExpressionSyntax expression, string cppType)
        {
            if (cppType == "double") return ToDoubleVector(TranslateExpression(expression), expression);
            if (cppType != "bool") return TranslateExpression(expression);
            if (_varAnalyzer.ClassifyExpression(expression) < VarKind.Varying)
                return $"simd_value<int>::broadcast(({TranslateExpression(expression)}) ? 1 : 0)";
            return ProducesMask(expression)
                ? $"blend(simd_value<int>(0), simd_value<int>(1), {TranslateCondition(expression)})"
                : TranslateExpression(expression);
        }

        private string WrapStagedChunkRead(ElementAccessExpressionSyntax elementAccess, string value, bool asScalarIndex)
        {
            if (_stagedChunkWrites == null || asScalarIndex) return value;
            var original = SourceSyntax.Original(_semanticModel, elementAccess) as ElementAccessExpressionSyntax
                ?? elementAccess;
            string result = value;
            foreach (var staged in _stagedChunkWrites)
            {
                if (staged.IsPerLaneStruct
                    || staged.FieldName.Length != 0
                    || original.Expression is not IdentifierNameSyntax id
                    || id.Identifier.Text != staged.ArrayName
                    || original.SpanStart <= staged.Target.SpanStart)
                    continue;
                result = $"blend({result}, {staged.VariableName}, {staged.MaskName})";
            }
            return result;
        }

        private string WrapStagedStructFieldRead(MemberAccessExpressionSyntax memberAccess, string value)
        {
            if (_stagedChunkWrites == null || value.Length == 0) return value;
            var original = SourceSyntax.Original(_semanticModel, memberAccess) as MemberAccessExpressionSyntax
                ?? memberAccess;
            if (original.Expression is not ElementAccessExpressionSyntax readElement
                || readElement.Expression is not IdentifierNameSyntax readArray
                || readElement.ArgumentList?.Arguments.Count != 1)
                return value;
            string result = value;
            foreach (var staged in _stagedChunkWrites)
            {
                if (staged.IsPerLaneStruct || staged.FieldName.Length == 0
                    || staged.ArrayName != readArray.Identifier.Text
                    || staged.FieldName != original.Name.Identifier.Text
                    || staged.Target is not MemberAccessExpressionSyntax stagedMember
                    || stagedMember.Expression is not ElementAccessExpressionSyntax stagedElement
                    || stagedElement.ArgumentList?.Arguments.Count != 1)
                    continue;
                var stagedOriginal = SourceSyntax.Original(_semanticModel, stagedMember) as MemberAccessExpressionSyntax
                    ?? stagedMember;
                if (stagedOriginal.SpanStart >= original.SpanStart) continue;
                if (stagedElement.ArgumentList.Arguments[0].Expression.ToString()
                    != readElement.ArgumentList.Arguments[0].Expression.ToString())
                    continue;
                result = $"blend({result}, {staged.VariableName}, {staged.MaskName})";
            }
            return result;
        }

        private string TranslateLiteral(LiteralExpressionSyntax literal)
        {
            if (literal.IsKind(SyntaxKind.TrueLiteralExpression))
                return "true";
            if (literal.IsKind(SyntaxKind.FalseLiteralExpression))
                return "false";
            if (literal.IsKind(SyntaxKind.NullKeyword))
                return $"/*{UnsupportedMarkers.Expr}NullLiteral*/ nullptr";
            if (literal.IsKind(SyntaxKind.DefaultLiteralExpression))
            {
                if (literal.SyntaxTree != _semanticModel.SyntaxTree)
                    return $"/*{UnsupportedMarkers.Expr}DefaultLiteralExpression*/ 0";
                var defaultType = _semanticModel.GetTypeInfo(literal).Type;
                if (defaultType != null && defaultType.TypeKind != TypeKind.Error
                    && (defaultType.SpecialType is SpecialType.System_Boolean or SpecialType.System_SByte
                        or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                        or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64
                        or SpecialType.System_UInt64 or SpecialType.System_Char or SpecialType.System_Single
                        or SpecialType.System_Double
                        || defaultType.TypeKind == TypeKind.Enum))
                    return NativeTranspiler.MapCSharpTypeToCpp(defaultType) + "{}";
                return $"/*{UnsupportedMarkers.Expr}DefaultLiteralExpression*/ 0";
            }
            if (literal.IsKind(SyntaxKind.NumericLiteralExpression))
                return CppNumericLiteral.FormatToken(literal.Token.Value, literal.Token.Text);
            return literal.Token.Text;
        }

        private string TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            string name = identifier.Identifier.Text;
            var boundSymbol = SymbolHelper.GetBoundSymbol(_semanticModel, identifier);
            if (boundSymbol != null
                && _patternVariableExpressions.TryGetValue(boundSymbol, out var patternExpression))
                return patternExpression;
            if (SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is IFieldSymbol boundField && !boundField.IsStatic
                && SymbolEqualityComparer.Default.Equals(boundField.ContainingType, _jobStruct))
            {
                return boundField.Type is IPointerTypeSymbol ? name + "_ptr" : name;
            }

            // The Execute index parameter → SIMD index var
            if (_varAnalyzer.IsIndexIdentifier(identifier))
                return _simdIndexVar;

            // For-loop induction variables → use simd_ prefix (no conflict risk)
            if (boundSymbol != null && _forLoopVars.Contains(boundSymbol))
                return $"simd_{name}";

            // Deferred struct local (initialized from struct array element access)
            if (boundSymbol is ILocalSymbol structLocalSymbol
                && _structVaryingLocals.ContainsKey(structLocalSymbol))
                return name;

            // Known variable (from SimdVariableAnalyzer)
            if (_varAnalyzer.TryGetVariable(identifier, out var info))
            {
                if (info.Kind == VarKind.Uniform)
                    return name; // scalar

                // Varying or Reduction
                if (IsFloat2Type(info.CppType))
                {
                    return VectorVariableName(name); // float2 — use member access for components
                }
                return VectorVariableName(name);
            }

            // Job struct field (resolve via _jobStruct symbol, not semantic model)
            if (_jobStruct != null)
            {
                var members = _jobStruct.GetMembers(name);
                if (members.Length > 0 && members[0] is IFieldSymbol field && !field.IsStatic)
                {
                    if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type))
                        return name;
                    return name;
                }
            }

            // Fallback: use name as-is
            return name;
        }

        private string TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            if (memberAccess.Expression is ThisExpressionSyntax && memberAccess.Name is IdentifierNameSyntax field)
                return TranslateIdentifier(field);
            string memberName = memberAccess.Name.Identifier.Text;
            if (SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess) is IFieldSymbol { HasConstantValue: true } constant)
                return CppNumericLiteral.FormatConstant(constant.ConstantValue);
            if (TryTranslateNestedStructFieldAccess(memberAccess, out var nestedStructField))
                return nestedStructField;

                        // Struct NativeArray field access: structArray[idx].fieldName
            //   Generate field-level gather with struct stride (ISPC-style AoS pattern).
            if (memberAccess.Expression is ElementAccessExpressionSyntax ea
                && ea.Expression is IdentifierNameSyntax arrId)
            {
                string arrName = arrId.Identifier.Text;
                string structElemType = "";
                if ((TryGetNativeArrayParam(arrId, out structElemType)
                    || _varAnalyzer.TryGetPointerElemCpp(arrId, out structElemType))
                    && structElemType != "float" && structElemType != "int"
                    && !SimdVectorTypes.IsFloat2(structElemType) && !SimdVectorTypes.IsInt2(structElemType))
                {
                    return WrapStagedStructFieldRead(memberAccess,
                        TranslateStructArrayFieldAccess(arrName, structElemType, memberName,
                        ea.ArgumentList?.Arguments.Count > 0 ? ea.ArgumentList.Arguments[0].Expression : null,
                        StructFieldType(memberAccess, structElemType, memberName), StructFieldStride(memberAccess)));
                }
            }

            // Deferred struct local field access: structLocal.fieldName
            //   Where structLocal was initialized from structArray[idx].
            //   → field-level gather with struct stride
            if (memberAccess.Expression is IdentifierNameSyntax structLocalId
                && SymbolHelper.GetBoundSymbol(_semanticModel, structLocalId) is ILocalSymbol structLocalSymbol
                && _structVaryingLocals.TryGetValue(structLocalSymbol, out var structLocalInfo))
            {
                return TranslateStructFieldAccess(structLocalInfo.arrName, structLocalInfo.elemCppType,
                    memberName, structLocalInfo.indexExpr, StructFieldType(memberAccess, structLocalInfo.elemCppType, memberName),
                    StructFieldStride(memberAccess), structLocalInfo.varyingIndex);
            }

            string objExpr = TranslateExpression(memberAccess.Expression);

            // 标量位置的字段读取：接收者不是向量 → 绝不做 `.v` 包装。
            //   2 分量向量（变量名或 `simd_value<int2>::gather(...)` 这类表达式）的分量是字段不是方法，
            //   所以它既不能走标量回退，也不能被判成标量。
            bool varyingPairReceiver = IsVaryingPair(memberAccess.Expression);
            bool scalarReceiver = !varyingPairReceiver;

            // .zero on int2/uint2/float2 → 构造函数。接收者是类型名、翻译结果不含 `.v`，
            // 必须早于 scalarReceiver 回退，否则会被原样输出成 `int2.zero`。
            if (memberName == "zero")
            {
                // 接收者是类型名；按绑定符号判定，符号不可得时退到归一化后的叶子名（裸名 / 点号限定名 / 包装）。
                var zeroSymbol = SymbolHelper.GetBoundType(_semanticModel, memberAccess.Expression);
                string zeroCppType = zeroSymbol != null ? NativeTranspiler.MapCSharpTypeToCpp(zeroSymbol) : "";
                string zeroLeaf = SimdVectorTypes.LeafName(zeroCppType.Length > 0 ? zeroCppType : objExpr.Replace('.', ':'));
                if (zeroLeaf == "uint2") return "EntJoy::Mathematics::uint2(0u, 0u)";
                if (zeroLeaf == "int2") return "EntJoy::Mathematics::int2(0, 0)";
                if (zeroLeaf == "float2") return "EntJoy::Mathematics::float2(0.0f, 0.0f)";
            }

            // .x / .y 是 float2/int2/uint2 的公有字段；标量接收者同样直接访问字段。
            if ((memberName == "x" || memberName == "y") && scalarReceiver)
            {
                if (memberAccess.Expression is IdentifierNameSyntax hoistId2)
                {
                    if (TryGetUniformHoist(hoistId2, memberName, out var hoistVar2))
                        return hoistVar2;
                }
                return $"{objExpr}.{memberName}";
            }

            // NativeArray 的长度由独立的标量形参传入。
            if (memberName == "Length" && memberAccess.Expression is IdentifierNameSyntax arrayId
                && IsNativeArrayField(arrayId))
                return ArrayLength(arrayId.Identifier.Text);

            // 标量 SIMD 包装上取字段：退回标量 C++ 表达式。
            //   结构体 → `expr.field`；数学向量 → `expr.x`（上面已处理）。
            //   若在这里无条件补 `.v`，生成 `simd_value<int>{...}.FramesDeath` → clang 报
            //   「member reference base type 'int' is not a structure or union」（MarkDeadJob 实测）。
            if (scalarReceiver) return $"{objExpr}.{memberName}";


            // .Length on NativeArray → _length suffix
            // ⚠ NativeArray 字段的 C++ 名是 `X_ptr`（NativeArrayBase），但长度形参是 `X_length`。
            //   直接用 objExpr 会生成 `X_ptr_length`（未声明）。
            if (memberName == "Length")
            {
                return _useNativeArrayViews ? NativeArrayViewAccess.Length(objExpr) : $"{objExpr}_length";
            }

            // Struct field gather result: n_gather_ps already returns the component value.
            //   For .x on a float2 field gather, just return the gather (it's already x).
            //   For .y, we need the gather at offset+1 (y is at +4 bytes).
            if (memberName is "x" or "y"
                && TryGatherStructFieldComponent(memberAccess.Expression, memberName == "x" ? 0 : 1, out var gatheredComponent))
            {
                return gatheredComponent;
            }

            // Check for hoisted uniform broadcast (pre-broadcast once, reuse in SIMD)
            if (memberName == "x" || memberName == "y")
            {
                if (memberAccess.Expression is IdentifierNameSyntax hoistId)
                {
                    if (TryGetUniformHoist(hoistId, memberName, out var hoistVar))
                        return hoistVar;
                }
                // 只有向量 pair 才能直接取 `.x/.y`；标量 SIMD 包装的成员访问必须保留字段路径，
                //   不能用 `simd_value<int>{...}.Field` 访问标量寄存器不存在的成员。
                return $"{objExpr}.{memberName}";
            }
            return $"{objExpr}.{memberName}";
        }

        private string TranslateObjectCreation(ObjectCreationExpressionSyntax objCreation)
        {
                        INamedTypeSymbol? type = null;
            type = SymbolHelper.GetBoundType(_semanticModel, objCreation) as INamedTypeSymbol;
            string cppType = type != null ? NativeTranspiler.MapCSharpTypeToCpp(type) : "int";

            if (objCreation.ArgumentList != null && objCreation.ArgumentList.Arguments.Count > 0)
            {
                string args = string.Join(", ",
                    objCreation.ArgumentList.Arguments.Select(a => TranslateExpression(a.Expression)));
                // 2 分量向量在 varying 上下文里构造的是 simd_value<pair>（两个分量各是 SIMD 值），
                // 用包装初始化而不是 C++ 标量 pair 构造。
                if (SimdVectorTypes.IsPair(cppType)
                    && objCreation.ArgumentList.Arguments.Any(a => _varAnalyzer.ClassifyExpression(a.Expression) >= VarKind.Varying))
                    return $"{GetSIMDTypeString(cppType)}{{ {args} }}";
                return $"{cppType}({args})";
            }

            return $"{cppType}()";
        }

        // Utilities

        /// <summary>
        /// 提取 SIMD 值中的 x/y 分量。
        /// 用于 float2 SIMD gather → 组件赋值
        /// </summary>
        /// <summary>
        /// 获取 C# 类型对应的 SIMD C++ 类型字符串
        /// </summary>
        private static string? GetSIMDTypeString(string cppType)
        {
            if (SimdVectorTypes.IsFloat2(cppType))
                return "simd_value<EntJoy::Mathematics::float2>";
            // uint2 与 int2 位布局相同，沿用 int2 的寄存器类型。
            if (SimdVectorTypes.IsInt2(cppType) || SimdVectorTypes.IsUint2(cppType))
                return "simd_value<EntJoy::Mathematics::int2>";
            return SimdVectorTypes.LeafName(cppType) switch
            {
                "float" => "simd_value<float>",
                "double" => "simd_value<double>",
                "int" => "simd_value<int>",
                "bool" => "simd_value<int>",
                _ => null
            };
        }

        private static bool IsFloat2Type(string cppType)
        {
            return SimdVectorTypes.IsFloat2(cppType) || SimdVectorTypes.IsInt2(cppType);
        }
    }
}
