using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class IspcStatementTranslator
    {

        private static bool IsVectorType(ITypeSymbol? type)
        {
            if (type == null) return false;
            string name = type.ToDisplayString();
            return name == "EntJoy.Mathematics.float2" ||
                   name == "EntJoy.Mathematics.int2" ||
                   name == "EntJoy.Mathematics.uint2";
        }

        private string? GetNativeListElementCppType(ExpressionSyntax expr)
        {
            var typeInfo = _semanticModel.GetTypeInfo(expr);
            if (typeInfo.Type is INamedTypeSymbol named && NativeTranspiler.IsEntJoyContainerNamed(named, Config.NativeList) && named.TypeArguments.Length > 0)
                return NativeTranspiler.MapCSharpTypeToCpp(named.TypeArguments[0]);
            return null;
        }

        private void TranslateNativeListPointerPrefix(ExpressionSyntax expr)
        {
            if (expr is IdentifierNameSyntax id)
                _builder.Append(id.Identifier.Text).Append("->");
            else
            {
                TranslateExpression(expr);
                _builder.Append("->");
            }
        }

        /// <summary>
        /// 翻译 <c>UnsafeUtility.ArrayElementAsRef&lt;T&gt;(ptr, idx)</c>。
        /// asLvalue=true：求值/赋值目标 → 直接 <c>((T*)ptr)[idx]</c>；
        /// asLvalue=false：作为 <c>ref/out</c> 实参 → 取址 <c>&amp;((T*)ptr)[idx]</c>
        /// </summary>
        private bool TranslateArrayElementAsRef(InvocationExpressionSyntax invocation,
            IMethodSymbol methodSymbol, bool asLvalue)
        {
            if (methodSymbol.ContainingType?.ToDisplayString() != "EntJoy.Collections.UnsafeUtility" ||
                methodSymbol.Name != Config.ArrayElementAsRef)
                return false;

            var args = invocation.ArgumentList.Arguments;
            if (args.Count < 2) return false;

            ITypeSymbol? elementType = null;
            if (methodSymbol.TypeArguments.Length > 0)
                elementType = methodSymbol.TypeArguments[0];
            else if (methodSymbol.ReturnType is INamedTypeSymbol namedReturn && namedReturn.TypeArguments.Length > 0)
                elementType = namedReturn.TypeArguments[0];
            else
                elementType = _semanticModel.Compilation.GetSpecialType(SpecialType.System_Int32);

            string ispcElemType = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(elementType));
            _builder.Append(asLvalue ? "((" : "&((");
            _builder.Append(ispcElemType).Append("*)");
            TranslateExpression(args[0].Expression);
            _builder.Append(")[");
            TranslateExpression(args[1].Expression);
            _builder.Append(']');
            return true;
        }

        protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            string name = identifier.Identifier.Text;
            var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, identifier);
            if (symbol != null && _nativeListSymbols.Contains(symbol))
            {
                _builder.Append(name);
                return;
            }
            if (_useUniformVars && symbol != null && _valueParameterSymbols.Contains(symbol)
                && symbol is IFieldSymbol { IsStatic: false })
            {
                _builder.Append("(*").Append(name).Append("_ptr)");
                return;
            }
            // IJobEntity ref/in struct params: 直接通过指针+索引访问，消除 struct copy
            if (symbol != null && _entityRefParamSymbols.Contains(symbol))
            {
                _builder.Append(name).Append("_ptr[__entity_index]");
                return;
            }
            base.TranslateIdentifier(identifier);
        }

        /// <summary>
        /// 添加需要在 ISPC body 中通过 <c>name_ptr[__entity_index]</c> 直接访问的参数名。
        /// 用于 IJobEntity 的 execute 参数类型，消除 struct copy-in/copy-out 开销。
        /// </summary>
        public void AddEntityRefParam(ISymbol parameter) => _entityRefParamSymbols.Add(parameter);

        protected override void TranslateObjectCreation(ObjectCreationExpressionSyntax objectCreation)
        {
            // GetTypeInfo(objCreation) 优先（同 C++ 侧：VS/MSBuild Roslyn 对嵌套类型 .Type 返回 null）
            var typeInfo = _semanticModel.GetTypeInfo(objectCreation);
            var type = typeInfo.Type ?? _semanticModel.GetTypeInfo(objectCreation.Type).Type;
            string cppType = type != null ? NativeTranspiler.MapCSharpTypeToCpp(type) : objectCreation.Type.ToString();
            string ispcType = IspcTypeMapper.FromCpp(cppType);

            // uniform 上下文（原子返回值/自修改的串行路径）用 make_uniform_*（make_* 返回 varying struct）
            string prefix = _useUniformVars ? "make_uniform_" : "make_";
            string maker = ispcType switch
            {
                "float2" => prefix + "float2",
                "int2" => prefix + "int2",
                "uint2" => prefix + "uint2",
                _ => null
            };

            if (maker != null)
            {
                // 使用 make_* 辅助函数（返回 varying struct）
                // 在 uniform 上下文中，赋值给 uniform LHS 时会出类型错误。
                // 但调用方（GenerateIspcFunction）已知此问题，会在生成后对赋值语句做后处理替换。
                _builder.Append(maker).Append('(');
                var args = objectCreation.ArgumentList?.Arguments ?? new SeparatedSyntaxList<ArgumentSyntax>();
                for (int i = 0; i < args.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateExpression(args[i].Expression);
                }
                _builder.Append(')');
            }
            else
            {
                base.TranslateObjectCreation(objectCreation);
            }
        }

        protected override void TranslateCastExpression(CastExpressionSyntax cast)
        {
            var targetType = _semanticModel.GetTypeInfo(cast.Type).Type;
            var sourceType = _semanticModel.GetTypeInfo(cast.Expression).Type;
            string targetCpp = NativeTranspiler.MapCSharpTypeToCpp(targetType!);
            string targetIspc = IspcTypeMapper.FromCpp(targetCpp);
            if (targetType is IPointerTypeSymbol pointer)
                targetIspc = IspcTypeMapper.PointerTo(NativeTranspiler.MapCSharpTypeToCpp(pointer.PointedAtType), _useUniformVars);

            if (targetIspc == "unsigned int" && sourceType?.SpecialType == SpecialType.System_Int32)
            {
                _builder.Append("(unsigned int)");
                TranslateExpression(cast.Expression);
                return;
            }

            if (targetIspc == Config.Int2 && IsVectorType(sourceType) && sourceType?.Name == Config.Float2)
            {
                _builder.Append("int2_from_float2(");
                TranslateExpression(cast.Expression);
                _builder.Append(')');
                return;
            }
            if (targetIspc == Config.Float2 && IsVectorType(sourceType) && sourceType?.Name == Config.Int2)
            {
                _builder.Append("float2_from_int2(");
                TranslateExpression(cast.Expression);
                _builder.Append(')');
                return;
            }

            _builder.Append('(').Append(targetIspc).Append(')');
            TranslateExpression(cast.Expression);
        }

        protected override void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            var exprType = _semanticModel.GetTypeInfo(memberAccess.Expression).Type;
            string memberName = memberAccess.Name.Identifier.Text;
            bool isNativeList = exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeList);

            if (exprType != null && NativeTranspiler.IsNativeQueueFamily(exprType)
                && memberAccess.Expression is IdentifierNameSyntax queueName)
            {
                string query = memberName switch
                {
                    "Count" => "count", "Capacity" => "capacity",
                    "IsCreated" => "is_created", "IsEmpty" => "is_empty", "IsFull" => "is_full",
                    _ => null
                };
                if (query != null)
                {
                    _builder.Append($"__ej_ispc_{_ispcJobTag}_{queueName.Identifier.ValueText}_{query}({queueName.Identifier.ValueText}_handle)");
                    return;
                }
            }

            if (exprType != null && (NativeTranspiler.IsNativeHashMap(exprType) || NativeTranspiler.IsNativeHashSet(exprType))
                && memberAccess.Expression is IdentifierNameSyntax hashName
                && memberName is "Count" or "Capacity")
            {
                string query = memberName == "Count" ? "count" : "capacity";
                _builder.Append($"__ej_ispc_{_ispcJobTag}_{hashName.Identifier.ValueText}_{query}({hashName.Identifier.ValueText}_handle)");
                return;
            }

            // NativeReference 的 32 字节字段由 wrapper 提取为单元素指针；Value 只读首元素。
            if (exprType != null && NativeTranspiler.IsNativeReference(exprType) && memberName == "Value"
                && memberAccess.Expression is IdentifierNameSyntax referenceName)
            {
                _builder.Append(referenceName.Identifier.ValueText).Append("_ptr[0]");
                return;
            }

            if (isNativeList)
            {
                if (memberName is "Length" or "Capacity")
                {
                    TranslateNativeListPointerPrefix(memberAccess.Expression);
                    _builder.Append("Header->").Append(memberName);
                    return;
                }
            }

            if (_semanticModel.GetSymbolInfo(memberAccess).Symbol is IFieldSymbol { HasConstantValue: true } constant)
            {
                AppendConstant(constant.ConstantValue);
                return;
            }
            if (memberName == "zero" && IsVectorType(exprType))
            {
                string ispcType = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(exprType!));
                string maker = ispcType switch
                {
                    "float2" => "make_float2",
                    "int2" => "make_int2",
                    "uint2" => "make_uint2",
                    _ => ispcType
                };
                _builder.Append(maker).Append("(0, 0)");
                return;
            }
            // ISPC float2/int2/uint2 使用成员字段（非方法），直接发射成员名
            if (IsVectorType(exprType) && (memberName == "x" || memberName == "y"))
            {
                TranslateExpression(memberAccess.Expression);
                _builder.Append('.').Append(memberName);
                return;
            }
            base.TranslateMemberAccess(memberAccess);
        }

        protected override void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            if (TryTranslateBatchRelativeAccess(elementAccess))
                return;

            var exprType = _semanticModel.GetTypeInfo(elementAccess.Expression).Type;
            if (exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeList))
            {
                var elemCppType = GetNativeListElementCppType(elementAccess.Expression);
                string ispcElem = elemCppType != null ? IspcTypeMapper.FromCpp(elemCppType) : null;
                string cast = !string.IsNullOrEmpty(ispcElem) ? $"({ispcElem}*)" : "";

                _builder.Append("((").Append(cast);
                TranslateNativeListPointerPrefix(elementAccess.Expression);
                _builder.Append("Header->Data)");
                _builder.Append('[');
                var args = elementAccess.ArgumentList.Arguments;
                if (args.Count > 0)
                    TranslateExpression(args[0].Expression);
                _builder.Append("])");
                return;
            }
            base.TranslateElementAccess(elementAccess);
        }

        /// <summary>
        /// 批内相对寻址：`A[index + k]`（index 是批索引，k 为 uniform）发射成
        /// `(A_ptr + 批起点)[__batchRel + k]`。ISPC 只在索引相对批起点时才把常量偏移
        /// 折进指令位移；绝对下标会让它为每个 k 现算一次字节偏移（每元素多两条标量指令）。
        /// 非仿射下标（`index * 2`、`index % n`）保持原样，语义不变。
        /// </summary>
        private bool TryTranslateBatchRelativeAccess(ElementAccessExpressionSyntax elementAccess)
        {
            if (_batchIndexParam == null || string.IsNullOrEmpty(_batchStartExpr)) return false;
            var args = elementAccess.ArgumentList.Arguments;
            if (args.Count != 1) return false;

            var exprType = _semanticModel.GetTypeInfo(elementAccess.Expression).Type;
            if (exprType == null || !NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeArray)) return false;
            string fieldName = SimpleMemberName(elementAccess.Expression);
            if (fieldName == null) return false;

            if (!TrySplitBatchIndex(args[0].Expression, out string indexSuffix)) return false;

            _builder.Append('(').Append(fieldName).Append("_ptr + ").Append(_batchStartExpr).Append(")[")
                    .Append(BatchRelativeVar).Append(indexSuffix).Append(']');
            return true;
        }

        /// <summary>
        /// 下标拆成 "批索引 + 带符号的 uniform 项"：返回拼在 <see cref="BatchRelativeVar"/> 后面的后缀
        /// （`+ (1)` / `- (k)` / 空串）。批索引出现次数不为 1 时返回 false，调用方保持绝对寻址。
        /// </summary>
        private bool TrySplitBatchIndex(ExpressionSyntax expr, out string indexSuffix)
        {
            indexSuffix = null;
            int coeff = 0;
            var terms = new List<(char Sign, string Text)>();
            if (!AccumulateBatchIndex(expr, ref coeff, terms)) return false;
            if (coeff != 1) return false;
            var suffix = new System.Text.StringBuilder();
            foreach (var (sign, text) in terms)
                suffix.Append(' ').Append(sign).Append(" (").Append(text).Append(')');
            indexSuffix = suffix.ToString();
            return true;
        }

        /// <summary>
        /// 沿加减链累加批索引的出现次数，其余部分按带符号的 uniform 项收集。
        /// 减法右侧含批索引（`index - index`）无法用常量位移表达，直接拒绝。
        /// </summary>
        private bool AccumulateBatchIndex(ExpressionSyntax expr, ref int coeff, List<(char Sign, string Text)> terms)
        {
            switch (expr)
            {
                case ParenthesizedExpressionSyntax paren:
                    return AccumulateBatchIndex(paren.Expression, ref coeff, terms);

                case IdentifierNameSyntax id when IsBatchIndex(id):
                    coeff++;
                    return true;

                case BinaryExpressionSyntax add when add.IsKind(SyntaxKind.AddExpression):
                    return AccumulateBatchIndex(add.Left, ref coeff, terms)
                        && AccumulateBatchIndex(add.Right, ref coeff, terms);

                case BinaryExpressionSyntax sub when sub.IsKind(SyntaxKind.SubtractExpression):
                {
                    if (!AccumulateBatchIndex(sub.Left, ref coeff, terms)) return false;
                    if (ContainsBatchIndexReference(sub.Right)) return false;
                    terms.Add(('-', CaptureExpression(sub.Right)));
                    return true;
                }

                default:
                {
                    // 子树里还含批索引（`index * 2`、`index % n`、`f(index)`）⇒ 不是仿射，保持绝对寻址。
                    if (ContainsBatchIndexReference(expr)) return false;
                    terms.Add(('+', CaptureExpression(expr)));
                    return true;
                }
            }
        }

        private bool ContainsBatchIndexReference(SyntaxNode node)
        {
            foreach (var identifier in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (IsBatchIndex(identifier))
                    return true;
            return false;
        }

        protected override void TranslateExpression(ExpressionSyntax expr)
        {

            // `default` / `default(T)`：C++ 生成 T{} 值初始化，ISPC 无该语法（会原样输出
            // EntJoy::Mathematics::float2{} → 语法错）。向量走 make_*，标量走 0/0.0f，
            // 用户 struct 走生成头文件里的 make_zero_X()；其余类型不改写（显式报错而非静默错译）。
            ITypeSymbol? defaultType = null;
            if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.DefaultLiteralExpression))
                defaultType = _semanticModel.GetTypeInfo(lit).Type;
            else if (expr is DefaultExpressionSyntax def)
                defaultType = _semanticModel.GetTypeInfo(def.Type).Type;

            if (defaultType != null && defaultType.TypeKind != TypeKind.Error)
            {
                switch (IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(defaultType)))
                {
                    case "float2": _builder.Append("make_float2(0.0f, 0.0f)"); return;
                    case "int2": _builder.Append("make_int2(0, 0)"); return;
                    case "uint2": _builder.Append("make_uint2(0u, 0u)"); return;
                    case "float": _builder.Append("0.0f"); return;
                    case "double": _builder.Append("0.0"); return;
                    case "bool": _builder.Append("false"); return;
                    case "int":
                    case "unsigned int":
                    case "int8":
                    case "uint8":
                    case "int16":
                    case "uint16":
                    case "int64":
                    case "uint64":
                        _builder.Append('0'); return;
                }
                // 用户 struct：ISPC 无 T{} 字面量 → 用生成的头文件里的零值构造
                if (defaultType.TypeKind == TypeKind.Struct &&
                    !NativeTranspiler.IsBuiltinUnmanaged(defaultType) &&
                    !NativeTranspiler.IsEntJoyPredefinedType(defaultType))
                {
                    _builder.Append($"make_zero_{defaultType.Name}()");
                    return;
                }
            }

            base.TranslateExpression(expr);
        }

        protected override void TranslateAssignment(AssignmentExpressionSyntax assignment)
        {
            // ArrayElementAsRef<T>() 作为赋值目标：不能再套取址前缀。
            if (assignment.Left is InvocationExpressionSyntax lvalueInv &&
                _semanticModel.GetSymbolInfo(lvalueInv).Symbol is IMethodSymbol lvalueSym &&
                TranslateArrayElementAsRef(lvalueInv, lvalueSym, asLvalue: true))
            {
                _builder.Append(' ').Append(assignment.OperatorToken.Text).Append(' ');
                TranslateExpression(assignment.Right);
                return;
            }

            // ISPC structs don't support compound assignment operators (+=, -=, *=, /=)
            // on struct types. Convert to "left = left op right" so that ISPC emits a
            // single struct-level gather + scatter (optimal for AoS data layout):
            //   position_ptr[idx].Value += vel_ptr[idx].Value * Dt
            //     → position_ptr[idx].Value = position_ptr[idx].Value + vel_ptr[idx].Value * Dt
            // Per-field decomposition (vec.x += val.x; vec.y += val.y) would double
            // gather/scatter count and regress memory-bound (Light) workloads.
            string op = assignment.OperatorToken.Text;
            if (op == "+=" || op == "-=" || op == "*=" || op == "/=")
            {
                var leftType = _semanticModel.GetTypeInfo(assignment.Left).Type;
                if (IsVectorType(leftType))
                {
                    TranslateExpression(assignment.Left);
                    _builder.Append(" = ");
                    TranslateExpression(assignment.Left);
                    _builder.Append(' ').Append(op[0]).Append(' ');
                    TranslateExpression(assignment.Right);
                    return;
                }
            }
            if (CanAssignElementDirectly(assignment))
            {
                TranslateExpression(assignment.Left);
                _builder.Append(" = ");
                TranslateExpression(assignment.Right);
                return;
            }
            base.TranslateAssignment(assignment);
        }

        private bool CanAssignElementDirectly(AssignmentExpressionSyntax assignment)
        {
            if (assignment.OperatorToken.Text != "=" || assignment.Left is not ElementAccessExpressionSyntax element)
                return false;
            if (HasSideEffects(element.Expression, _semanticModel)) return false;
            foreach (var argument in element.ArgumentList.Arguments)
            {
                ExpressionSyntax index = argument.Expression;
                if (HasSideEffects(index, _semanticModel)) return false;
                if (index is LiteralExpressionSyntax) continue;
                foreach (var identifier in index.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    var symbol = _semanticModel.GetSymbolInfo(identifier).Symbol;
                    if (symbol != null && RightMayWriteSymbol(assignment.Right, symbol)) return false;
                }
            }
            return true;
        }

        private bool RightMayWriteSymbol(ExpressionSyntax right, ISymbol target)
        {
            bool Mentions(SyntaxNode node)
                => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id =>
                    SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(id).Symbol, target));
            foreach (var node in right.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment when Mentions(assignment.Left):
                    case PrefixUnaryExpressionSyntax prefix when (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)) && Mentions(prefix.Operand):
                    case PostfixUnaryExpressionSyntax postfix when (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)) && Mentions(postfix.Operand):
                    case ArgumentSyntax argument when argument.RefKindKeyword.RawKind != 0 && Mentions(argument.Expression):
                        return true;
                }
            }
            return false;
        }

        protected override void TranslateBinaryExpression(BinaryExpressionSyntax binary)
        {
            if (binary.IsKind(SyntaxKind.SubtractExpression) &&
                binary.Right is LiteralExpressionSyntax lit && lit.Token.ValueText == "1")
            {
                var left = binary.Left;
                if (left is InvocationExpressionSyntax inv)
                {
                    var sym = _semanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                    if (sym != null && sym.Name == Config.Add &&
                        sym.ContainingType?.ToDisplayString() == "System.Threading.Interlocked")
                    {
                        TranslateInterlockedCall(sym, inv);
                        return;
                    }
                }
            }
            base.TranslateBinaryExpression(binary);
        }

        protected override void AppendConstant(object? value)
        {
            if (value is float f && (float.IsNaN(f) || float.IsInfinity(f)))
            {
                int bits = BitConverter.ToInt32(BitConverter.GetBytes(f), 0);
                _builder.Append("floatbits(0x").Append(bits.ToString("X8")).Append("u)");
                return;
            }
            if (value is double d && (double.IsNaN(d) || double.IsInfinity(d)))
            {
                long bits = BitConverter.DoubleToInt64Bits(d);
                _builder.Append("doublebits(0x").Append(bits.ToString("X16")).Append("ull)");
                return;
            }
            if (value is double)
                _builder.Append(CppNumericLiteral.FormatConstant(value)).Append('d');
            else
                base.AppendConstant(value);
        }

    }
}
