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

        /// <summary>uniform 模式下 ref/out 参数"物化槽"的命名计数器（每个调用点一个唯一名）。</summary>
        private int _uniformRefSlotCounter;

        /// <summary>当前语句正在桥接的 ref/out 参数 → 传给 helper 的槽表达式（形如 <c>&amp;__ej_uref0[0]</c>）。</summary>
        private Dictionary<int, string> _uniformRefSlots;

        /// <summary>语句级桥接期间抑制"返回值包 extract"（语句形式会丢弃返回值，包了反而非法/多余）。</summary>
        private bool _suppressUniformReturnExtract;

        protected override void TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            var symbolInfo = _semanticModel.GetSymbolInfo(invocation);
            if (symbolInfo.Symbol is IMethodSymbol methodSymbol)
            {
                string fullTypeName = methodSymbol.ContainingType?.ToDisplayString();

                if (fullTypeName == "EntJoy.Collections.UnsafeUtility" &&
                    methodSymbol.Name == Config.ArrayElementAsRef)
                {
                    // 这里是求值上下文（赋值目标是另一条路径，ref 实参在 TranslateInterlockedCall）
                    if (TranslateArrayElementAsRef(invocation, methodSymbol, asLvalue: true))
                        return;
                    base.TranslateInvocation(invocation);
                    return;
                }

                if (NativeTranspiler.IsEntJoyContainerNamed(methodSymbol.ContainingType, Config.NativeList) &&
                    methodSymbol.Name == Config.Resize)
                {
                    var memberAccess = invocation.Expression as MemberAccessExpressionSyntax;
                    if (memberAccess != null)
                    {
                        var listExpr = memberAccess.Expression;
                        TranslateNativeListPointerPrefix(listExpr);
                        _builder.Append("Resize(");
                        TranslateNativeListPointerPrefix(listExpr);
                        _builder.Append("Header, ");
                        TranslateExpression(invocation.ArgumentList.Arguments[0].Expression);
                        _builder.Append(", ");
                        string clearFlag = "true";
                        if (invocation.ArgumentList.Arguments.Count >= 2)
                        {
                            var optArg = invocation.ArgumentList.Arguments[1];
                            var constVal = _semanticModel.GetConstantValue(optArg.Expression);
                            if (constVal.HasValue && constVal.Value is int val && val == 1)
                                clearFlag = "false";
                        }
                        _builder.Append(clearFlag).Append(')');
                        return;
                    }
                }

                if (NativeTranspiler.IsNativeQueueFamily(methodSymbol.ContainingType)
                    && methodSymbol.Name == Config.TryPeek
                    && invocation.Expression is MemberAccessExpressionSyntax queueAccess
                    && queueAccess.Expression is IdentifierNameSyntax queueName
                    && invocation.ArgumentList.Arguments.Count == 1
                    && invocation.ArgumentList.Arguments[0].Expression is IdentifierNameSyntax outName)
                {
                    string prefix = $"__ej_ispc_{_ispcJobTag}_{queueName.Identifier.ValueText}";
                    string handle = $"{queueName.Identifier.ValueText}_handle";
                    _builder.Append($"(({outName.Identifier.ValueText} = ({prefix}_peek_success({handle}) != 0 ? {prefix}_peek_value({handle}) : {outName.Identifier.ValueText})), {prefix}_peek_success({handle}) != 0)");
                    return;
                }

                if ((NativeTranspiler.IsNativeHashMap(methodSymbol.ContainingType)
                     || NativeTranspiler.IsNativeHashSet(methodSymbol.ContainingType))
                    && invocation.Expression is MemberAccessExpressionSyntax hashAccess
                    && hashAccess.Expression is IdentifierNameSyntax hashName)
                {
                    string prefix = $"__ej_ispc_{_ispcJobTag}_{hashName.Identifier.ValueText}";
                    string handle = $"{hashName.Identifier.ValueText}_handle";
                    var hashArgs = invocation.ArgumentList.Arguments;
                    string keySuffix = hashArgs.Count > 0 && (_useUniformVars || IsUniformExpr(hashArgs[0].Expression))
                        ? "" : "_varying";
                    if (NativeTranspiler.IsNativeHashMap(methodSymbol.ContainingType)
                        && methodSymbol.Name == Config.ContainsKey && hashArgs.Count == 1)
                    {
                        _builder.Append($"{prefix}_contains_key{keySuffix}({handle}, ");
                        TranslateExpression(hashArgs[0].Expression);
                        _builder.Append(')');
                        return;
                    }
                    if (NativeTranspiler.IsNativeHashMap(methodSymbol.ContainingType)
                        && methodSymbol.Name == Config.TryGetValue && hashArgs.Count == 2
                        && hashArgs[1].Expression is IdentifierNameSyntax foundName)
                    {
                        string key = CaptureExpression(hashArgs[0].Expression);
                        _builder.Append($"(({foundName.Identifier.ValueText} = ({prefix}_tryget_success{keySuffix}({handle}, {key}) != 0 ? {prefix}_tryget_value{keySuffix}({handle}, {key}) : {foundName.Identifier.ValueText})), {prefix}_tryget_success{keySuffix}({handle}, {key}) != 0)");
                        return;
                    }
                    if (NativeTranspiler.IsNativeHashSet(methodSymbol.ContainingType)
                        && methodSymbol.Name == Config.Contains && hashArgs.Count == 1)
                    {
                        _builder.Append($"{prefix}_contains{keySuffix}({handle}, ");
                        TranslateExpression(hashArgs[0].Expression);
                        _builder.Append(')');
                        return;
                    }
                }

                // 处理 NativeArray.GetUnsafePtr() — 翻译为 fieldName_ptr
                if (NativeTranspiler.IsEntJoyContainerNamed(methodSymbol.ContainingType, Config.NativeArray) &&
                    methodSymbol.Name == Config.GetUnsafePtr)
                {
                    var targetExpr = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
                    if (targetExpr is IdentifierNameSyntax id)
                        _builder.Append(id.Identifier.Text + "_ptr");
                    else
                        base.TranslateInvocation(invocation);
                    return;
                }

                if (fullTypeName == "EntJoy.Mathematics.math")
                {
                    TranslateEntJoyMathCall(methodSymbol, invocation);
                    return;
                }
                if (fullTypeName == "System.Math" || fullTypeName == "System.MathF")
                {
                    TranslateMathFunctionCall(methodSymbol, invocation);
                    return;
                }
                // float.IsNaN / double.IsInfinity（ContainingType 是 Single/Double，不是 Math）
                if ((methodSymbol.Name == Config.IsNaN || methodSymbol.Name == Config.IsInfinity) &&
                    (methodSymbol.ContainingType?.SpecialType == SpecialType.System_Single ||
                     methodSymbol.ContainingType?.SpecialType == SpecialType.System_Double))
                {
                    TranslateMathFunctionCall(methodSymbol, invocation);
                    return;
                }
                if (fullTypeName == "System.Threading.Interlocked")
                {
                    TranslateInterlockedCall(methodSymbol, invocation);
                    return;
                }
                if (fullTypeName == "EntJoy.Hint")
                {
                    // ISPC does not support __builtin_expect or [[likely]].
                    // Silently strip the Hint wrapper and translate the inner condition.
                    if (invocation.ArgumentList.Arguments.Count > 0)
                        TranslateExpression(invocation.ArgumentList.Arguments[0].Expression);
                    return;
                }

                // uniform 模式下的「用户 helper 返回值」桥接
                // uniform 循环体内所有局部量都是 uniform，而用户 helper 的 ISPC 签名返回值一律是 varying
                // （见 IspcGenerator.Helper.cs：`static {ispcReturn} name(...)`，未加 uniform 限定）
                // ⇒ `uniform float x = Helper(...)` 报 "Can't convert from type varying to uniform for ="。
                // 语义：uniform 路径一次只处理一个 index，各 lane 的值完全相同 ⇒ extract(...,0) 取回即等价标量。
                // ⚠ ISPC 的 extract() 只支持标量（struct 返回值取不了，实测报 "Unable to find any matching overload"）
                //   ⇒ 本桥接只覆盖标量返回值；struct 返回值仍然编不过（见框架文档「已知边界」）。
                // ⚠ 只处理同程序集的静态方法：EntJoy.Collections.UnsafeUtility / EntJoy.Mathematics.math 等
                //   框架方法位于别的程序集，已在上面各自分支处理，不能被这里包 extract（否则 extract(常量,0) 非法）。
                if (_useUniformVars
                    && methodSymbol.IsStatic
                    && !methodSymbol.ReturnsVoid
                    && !_suppressUniformReturnExtract
                    && SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingAssembly, _semanticModel.Compilation.Assembly)
                    && IsIspcExtractableScalar(methodSymbol.ReturnType))
                {
                    _builder.Append("extract(");
                    base.TranslateInvocation(invocation);
                    _builder.Append(", 0)");
                    return;
                }
            }
            base.TranslateInvocation(invocation);
        }

        /// <summary>ISPC <c>extract()</c> 支持的类型（标量）；struct/向量/指针不支持。</summary>
        private static bool IsIspcExtractableScalar(ITypeSymbol type)
        {
            if (type == null) return false;
            if (type.TypeKind == TypeKind.Enum) return true;
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// uniform 模式下的实参转型（helper 的 ISPC 签名一律是 varying 形态，见 IspcGenerator.Helper.cs）。
        /// - 指针形参：helper 侧是 <c>uniform T * varying</c>（varying 指针），而 uniform 上下文里的实参是
        /// <c>uniform T * uniform</c> ⇒ ISPC 不做隐式转换（实测 "Unable to find any matching overload"）。
        /// 指针值广播合法（各 lane 指向同一地址）。只动指针级，绝不动 pointee 的 uniform/varying ——
        /// varying pointee 是 gang 宽连续（SOA）布局，改了会读越界（见框架文档）。
        /// - 标量值形参：显式广播为 varying。
        /// - ref/out 形参：由语句级"物化槽"路径接管（见 TryTranslateUniformHelperCallWithRefOut）。
        /// </summary>
        protected override void TranslateArgumentForCppCall(ExpressionSyntax argument, IParameterSymbol parameter)
        {
            if (parameter != null && _useUniformVars)
            {
                if ((parameter.RefKind == RefKind.Ref || parameter.RefKind == RefKind.Out)
                    && _uniformRefSlots != null
                    && _uniformRefSlots.TryGetValue(parameter.Ordinal, out var slotExpr))
                {
                    _builder.Append(slotExpr);
                    return;
                }
                if (parameter.Type is IPointerTypeSymbol ptrType)
                {
                    string elem = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(ptrType.PointedAtType));
                    if (elem != "void")
                        _builder.Append("(uniform ").Append(elem).Append(" * varying)");
                    TranslateExpression(argument);
                    return;
                }
                if (parameter.RefKind != RefKind.Ref && parameter.RefKind != RefKind.Out
                    && IsIspcExtractableScalar(parameter.Type))
                {
                    _builder.Append("(varying ").Append(IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(parameter.Type))).Append(')');
                    TranslateExpression(argument);
                    return;
                }
            }
            base.TranslateArgumentForCppCall(argument, parameter);
        }

        /// <summary>
        /// uniform 模式 + ref/out 形参的用户 helper 调用桥接（框架文档）：
        /// helper 的 ISPC 签名把 ref/out 编译成 <c>varying T * uniform</c>（gang 宽连续布局，
        /// 即 lane i 读写第 i 个元素），而 uniform 上下文里的 <c>&amp;局部量</c> 是 <c>uniform T * uniform</c>。
        /// 两者不能靠类型转换糊过去（那会让 helper 读写该局部量之后的栈内存），唯一正确做法是把值物化到
        /// gang 宽的槽数组：
        /// <code>
        /// varying T slot[1];
        /// slot[0].f = (varying F)x.f; // 广播进槽（结构体逐字段）
        /// Helper(&amp;slot[0], ...);
        /// x.f = extract(slot[0].f, 0); // 取回 uniform
        /// </code>
        /// 语义依据：uniform 路径一次只处理一个 index，各 lane 值完全相同 ⇒ 广播 + 取 lane0 等价标量。
        /// 返回 false 表示"不是可桥接的调用"，交回原路径（保持既有行为）。
        /// </summary>
        private bool TryTranslateUniformHelperCallWithRefOut(InvocationExpressionSyntax invocation)
        {
            if (!_useUniformVars) return false;
            if (_semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
            if (!method.IsStatic) return false;
            if (!SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _semanticModel.Compilation.Assembly)) return false;
            var containing = method.ContainingType?.ToDisplayString();
            if (containing == "EntJoy.Mathematics.math" || containing == "EntJoy.Collections.UnsafeUtility") return false;

            var args = invocation.ArgumentList.Arguments;
            if (args.Count != method.Parameters.Length) return false;

            bool hasRefOut = false;
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                var p = method.Parameters[i];
                if (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out)
                {
                    // ref/out 只支持"标量或仅含标量字段的结构体"（含指针/容器/嵌套结构体则不做）
                    if (p.Type is IPointerTypeSymbol || NativeTranspiler.IsEntJoyNativeContainerType(p.Type)) return false;
                    if (!IsIspcExtractableScalar(p.Type) && GetScalarFields(p.Type) == null) return false;
                    hasRefOut = true;
                }
                else if (p.Type is IPointerTypeSymbol)
                {
                    // 裸指针：由 TranslateArgumentForCppCall 转型处理
                }
                else if (NativeTranspiler.IsEntJoyNativeContainerType(p.Type) || !IsIspcExtractableScalar(p.Type))
                {
                    // NativeArray/NativeList（一个 C# 形参对应两个 ISPC 形参）与结构体按值传参都不在此桥接范围内
                    return false;
                }
            }
            if (!hasRefOut) return false;

            var slots = new Dictionary<int, string>();
            var slotNames = new Dictionary<int, string>();
            _uniformRefSlots = slots;

            // 桥接会展开成多条语句 ⇒ 必须自带一对大括号：
            // C# 里 `if (cond) Helper(ref x);` 是无大括号单语句，展开后若不加括号，
            // 只有槽声明属于 if 体，其余语句会掉到 if 外面（实测：Undeclared symbol "__ej_uref0"）。
            AppendIndent();
            _builder.AppendLine("{");
            _indentLevel++;

            // 1) 物化槽：varying T slot[1]; + 广播赋值
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                var p = method.Parameters[i];
                if (p.RefKind != RefKind.Ref && p.RefKind != RefKind.Out) continue;

                string slotName = $"__ej_uref{_uniformRefSlotCounter++}";
                slotNames[p.Ordinal] = slotName;
                string ispcType = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(p.Type));
                slots[p.Ordinal] = $"&{slotName}[0]";

                AppendIndent();
                _builder.Append("varying ").Append(ispcType).Append(' ').Append(slotName).AppendLine("[1];");

                var fields = GetScalarFields(p.Type);
                if (fields == null)
                {
                    AppendIndent();
                    _builder.Append(slotName).Append("[0] = (varying ").Append(ispcType).Append(')');
                    TranslateExpression(args[i].Expression);
                    _builder.AppendLine(";");
                }
                else
                {
                    foreach (var f in fields)
                    {
                        AppendIndent();
                        _builder.Append(slotName).Append("[0].").Append(f.Name).Append(" = (varying ")
                            .Append(IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(f.Type))).Append(')');
                        TranslateExpression(args[i].Expression);
                        _builder.Append('.').Append(f.Name).AppendLine(";");
                    }
                }
            }

            // 2) 调用本体（ref/out 实参由 TranslateArgumentForCppCall 换成 &slot[0]）
            AppendIndent();
            _suppressUniformReturnExtract = true;
            TranslateExpression(invocation);
            _suppressUniformReturnExtract = false;
            _builder.AppendLine(";");

            // 3) 取回 uniform 值
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                var p = method.Parameters[i];
                if (p.RefKind != RefKind.Ref && p.RefKind != RefKind.Out) continue;
                string slotName = slotNames[p.Ordinal];

                var fields = GetScalarFields(p.Type);
                if (fields == null)
                {
                    AppendIndent();
                    TranslateExpression(args[i].Expression);
                    _builder.Append(" = extract(").Append(slotName).AppendLine("[0], 0);");
                }
                else
                {
                    foreach (var f in fields)
                    {
                        AppendIndent();
                        TranslateExpression(args[i].Expression);
                        _builder.Append('.').Append(f.Name).Append(" = extract(")
                            .Append(slotName).Append("[0].").Append(f.Name).AppendLine(", 0);");
                    }
                }
            }

            _uniformRefSlots = null;
            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            return true;
        }

        /// <summary>结构体的非静态字段（全部是标量时返回列表）；否则返回 null（不做桥接）。</summary>
        private static List<IFieldSymbol> GetScalarFields(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named) return null;
            if (named.TypeKind != TypeKind.Struct) return null;
            var fields = new List<IFieldSymbol>();
            foreach (var f in named.GetMembers().OfType<IFieldSymbol>())
            {
                if (f.IsStatic) continue;
                if (!IsIspcExtractableScalar(f.Type)) return null;
                fields.Add(f);
            }
            return fields.Count > 0 ? fields : null;
        }

        protected override void TranslateEntJoyMathCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            string ispcFunc = method.Name switch
            {
                "min" or "max" => "entjoy_" + method.Name,
                "clamp" when method.Parameters[0].Type.SpecialType == SpecialType.System_Int32 => "entjoy_clamp",
                _ => method.Name,
            };
            TranslateIspcMathCall(ispcFunc, method, invocation);
        }

        protected override void TranslateEntJoyMathArgument(ExpressionSyntax expression)
        {
            var type = _semanticModel.GetTypeInfo(expression);
            if (type.ConvertedType == null || SymbolEqualityComparer.Default.Equals(type.Type, type.ConvertedType))
            {
                TranslateExpression(expression);
                return;
            }
            string target = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(type.ConvertedType));
            if (target == Config.Float2 && type.Type?.Name == Config.Int2)
                _builder.Append("float2_from_int2");
            else if (IsVectorType(type.ConvertedType))
                _builder.Append(_useUniformVars || IsUniformExpr(expression) ? "make_uniform_" : "make_").Append(target);
            else
                _builder.Append('(').Append(target).Append(')');
            _builder.Append('(');
            TranslateExpression(expression);
            _builder.Append(')');
        }

        protected override void TranslateMathFunctionCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            string ispcFunc = method.Name switch
            {
                "Sin" => "sin",
                "Cos" => "cos",
                "Sqrt" => "sqrt",
                "Exp" => "exp",
                "Log" when method.Parameters.Length == 2 => "entjoy_log_base",
                "Round" when method.Parameters.Length > 1 => "entjoy_round_" + SystemMathCall.RoundVariant(method),
                "Log10" or "Sinh" or "Cosh" or "Tanh" => "entjoy_" + method.Name.ToLowerInvariant(),
                "Abs" => "abs",
                "Min" or "Max" when method.ReturnType.SpecialType == SpecialType.System_Single => method.Name.ToLowerInvariant() + "_ieee_f",
                "Min" or "Max" when method.ReturnType.SpecialType == SpecialType.System_Double => method.Name.ToLowerInvariant() + "_ieee",
                "Clamp" => "entjoy_clamp_ordered",
                "Floor" => "floor",
                "Ceiling" => "ceil",
                "Truncate" => "trunc",
                "IsNaN" => "isnan",
                "IsInfinity" => "isinf",
                _ => method.Name.ToLowerInvariant()
            };
            TranslateIspcMathCall(ispcFunc, method, invocation);
        }

        private void TranslateIspcMathCall(string function, IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            var source = invocation.ArgumentList.Arguments;
            var args = SourceSyntax.ParameterOrder(method, invocation);
            var ordinalByArgument = new Dictionary<ArgumentSyntax, int>();
            for (int i = 0; i < args.Length; i++)
                ordinalByArgument[args[i]] = i;
            string?[]? slots = null;
            if (!source.SequenceEqual(args) && source.Any(arg => HasSideEffects(arg.Expression, _semanticModel)))
            {
                // Keep evaluation in source order while passing values in parameter order.
                slots = new string?[args.Length];
                _builder.Append('(');
                foreach (var arg in source)
                {
                    if (_semanticModel.GetConstantValue(arg.Expression).HasValue) continue;
                    int ordinal = ordinalByArgument[arg];
                    var parameter = method.Parameters[ordinal];
                    string rate = _useUniformVars || IsUniformExpr(arg.Expression) ? "uniform " : "varying ";
                    string type = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(parameter.Type));
                    string slot = "__ej_math_arg_" + _argumentSlot++;
                    _argumentDeclarations.Add(rate + type + " " + slot + ";");
                    slots[ordinal] = slot;
                    _builder.Append(slot).Append(" = (");
                    TranslateIspcMathArgument(arg, parameter.Type);
                    _builder.Append("), ");
                }
            }
            _builder.Append(function).Append('(');
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) _builder.Append(", ");
                if (slots?[i] is string slot) _builder.Append(slot);
                else TranslateIspcMathArgument(args[i], method.Parameters[i].Type);
            }
            _builder.Append(')');
            if (slots != null) _builder.Append(')');
        }

        private void TranslateIspcMathArgument(ArgumentSyntax arg, ITypeSymbol type)
        {
            if (type.TypeKind == TypeKind.Enum && _semanticModel.GetConstantValue(arg.Expression) is { HasValue: true } value)
                _builder.Append(Convert.ToInt32(value.Value));
            else
                TranslateEntJoyMathArgument(arg.Expression);
        }

        protected override void TranslateInterlockedCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            string? function = method.Name switch
            {
                "Increment" or "Decrement" or Config.Add => "entjoy_atomic_add",
                Config.Exchange => "atomic_swap_global",
                Config.CompareExchange => "atomic_compare_exchange_global",
                "Read" => "atomic_add_global",
                _ => null
            };
            if (function == null)
            {
                base.TranslateInterlockedCall(method, invocation);
                return;
            }

            var args = SourceSyntax.ParameterOrder(method, invocation);
            var ordinalByArgument = new Dictionary<ArgumentSyntax, int>();
            for (int i = 0; i < args.Length; i++)
                ordinalByArgument[args[i]] = i;
            string cppType = NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type);
            string valueType = IspcTypeMapper.FromCpp(cppType);
            if (args.Length == 1)
            {
                string step = method.Name == "Increment" ? "1" : method.Name == "Decrement" ? "-1" : "0";
                _builder.Append(function).Append("((").Append(IspcTypeMapper.PointerTo(cppType, _useUniformVars)).Append(')');
                TranslateAtomicAddress(args[0].Expression);
                _builder.Append(", (uniform ").Append(valueType).Append(')').Append(step).Append(')');
                return;
            }

            // Assign in source order, then pass the saved values in the native operation's order.
            var slots = new string[args.Length];
            _builder.Append('(');
            foreach (var arg in invocation.ArgumentList.Arguments)
            {
                int ordinal = ordinalByArgument[arg];
                string slot = "__ej_atomic_arg_" + _argumentSlot++;
                slots[ordinal] = slot;
                string type = ordinal == 0 ? IspcTypeMapper.PointerTo(cppType, _useUniformVars)
                    : (_useUniformVars ? "uniform " : "varying ") + valueType;
                _argumentDeclarations.Add(type + " " + slot + ";");
                _builder.Append(slot).Append(" = (");
                if (ordinal == 0) TranslateAtomicAddress(arg.Expression);
                else TranslateExpression(arg.Expression);
                _builder.Append("), ");
            }

            _builder.Append(function).Append('(').Append(slots[0]).Append(", ");
            if (method.Name == Config.CompareExchange)
                _builder.Append(slots[2]).Append(", ");
            _builder.Append(slots[1]).Append("))");
        }

        private void TranslateAtomicAddress(ExpressionSyntax target)
        {
            if (target is InvocationExpressionSyntax invocation &&
                _semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol method)
            {
                if (!TranslateArrayElementAsRef(invocation, method, asLvalue: false))
                    TranslateExpression(invocation);
                return;
            }
            if (target is PrefixUnaryExpressionSyntax prefix && prefix.OperatorToken.IsKind(SyntaxKind.AsteriskToken)
                && prefix.Operand is IdentifierNameSyntax id &&
                SymbolHelper.GetBoundSymbol(_semanticModel, id) is { } symbol
                && (_valueParameterSymbols.Contains(symbol) || _pointerParameterSymbols.Contains(symbol)))
            {
                _builder.Append(id.Identifier.Text).Append("_ptr");
                return;
            }
            _builder.Append("&(");
            TranslateExpression(target);
            _builder.Append(')');
        }

    }
}
