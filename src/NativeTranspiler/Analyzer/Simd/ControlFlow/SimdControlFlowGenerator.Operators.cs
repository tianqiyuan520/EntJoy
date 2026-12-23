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

        private string TranslateBinary(BinaryExpressionSyntax binary)
        {
            VarKind leftKind = _varAnalyzer.ClassifyExpression(binary.Left);
            VarKind rightKind = _varAnalyzer.ClassifyExpression(binary.Right);
            bool anyVarying = leftKind >= VarKind.Varying || rightKind >= VarKind.Varying;
            if (anyVarying && binary.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
                return TranslateLogical(binary);

            string left = TranslateExpression(binary.Left);
            string right = TranslateExpression(binary.Right);
            string op = binary.OperatorToken.Text;
            if (IsDouble(binary.Left) || IsDouble(binary.Right))
            {
                if (anyVarying)
                    return $"({ToDoubleVector(left, binary.Left)} {op} {ToDoubleVector(right, binary.Right)})";
                if (op == "%") return $"std::fmod({left}, {right})";
            }

            bool booleanOperands = IsBooleanExpression(binary.Left) && IsBooleanExpression(binary.Right);
            if (booleanOperands && anyVarying
                && !binary.IsKind(SyntaxKind.LogicalAndExpression) && !binary.IsKind(SyntaxKind.LogicalOrExpression))
            {
                if (leftKind >= VarKind.Varying) left = TranslateVaryingValue(binary.Left, "bool");
                if (rightKind >= VarKind.Varying) right = TranslateVaryingValue(binary.Right, "bool");
            }

            // Comparison operators → simd_mask
            if (binary.IsKind(SyntaxKind.LessThanExpression)
                || binary.IsKind(SyntaxKind.GreaterThanExpression)
                || binary.IsKind(SyntaxKind.LessThanOrEqualExpression)
                || binary.IsKind(SyntaxKind.GreaterThanOrEqualExpression)
                || binary.IsKind(SyntaxKind.EqualsExpression)
                || binary.IsKind(SyntaxKind.NotEqualsExpression))
            {
                if (!anyVarying)
                {
                    // Uniform comparison
                    string cppOp = op switch
                    {
                        "<" => "<", ">" => ">", "<=" => "<=",
                        ">=" => ">=", "==" => "==", "!=" => "!=",
                        _ => op
                    };
                    return $"({left} {cppOp} {right})";
                }

                // Varying comparison → SIMD compare (detect int vs float)
                // Wrap complex expressions in parens so .v binds to the whole expression, not just the last term
                string leftV = leftKind >= VarKind.Varying ? $"{CppIntegerSemantics.MemberOperand(left)}.v" : $"{left}";
                string rightV = rightKind >= VarKind.Varying ? $"{CppIntegerSemantics.MemberOperand(right)}.v" : $"{right}";

                bool cmpIsInt = booleanOperands;
                bool cmpIsUint = false;   // (uint)x-style comparisons need unsigned semantics
                foreach (var side0 in new ExpressionSyntax[] { binary.Left, binary.Right })
                {
                    // Unwrap parentheses so (j & 1) is seen as a bitwise op, (uint)x as a cast.
                    var side = (side0 as ParenthesizedExpressionSyntax)?.Expression ?? side0;
                    // (uint)x / (int)x casts
                    if (side is CastExpressionSyntax castExpr)
                    {
                        if (SymbolHelper.GetBoundType(_semanticModel, castExpr.Type) is { } castType
                            && (castType.SpecialType is SpecialType.System_UInt32
                                    or SpecialType.System_UInt16 or SpecialType.System_Byte
                                || SimdVectorTypes.IsUint2(NativeTranspiler.MapCSharpTypeToCpp(castType))))
                            cmpIsUint = true;
                        var castInner = (castExpr.Expression as ParenthesizedExpressionSyntax)?.Expression ?? castExpr.Expression;
                        if (castInner is IdentifierNameSyntax ccid && _varAnalyzer.TryGetVariable(ccid, out var cciv) && cciv.CppType == "int") cmpIsInt = true;
                    }
                    if (side is IdentifierNameSyntax cid && _varAnalyzer.TryGetVariable(cid, out var civ) && civ.CppType == "int") cmpIsInt = true;
                    // Detect integer bitwise operations: x & 7u, x | mask, x ^ val
                    if (side is BinaryExpressionSyntax bitwise &&
                        (bitwise.IsKind(SyntaxKind.BitwiseAndExpression) ||
                         bitwise.IsKind(SyntaxKind.BitwiseOrExpression) ||
                         bitwise.IsKind(SyntaxKind.ExclusiveOrExpression)))
                        cmpIsInt = true;
                }
                // fallback to SemanticModel for int type detection.
                //   The above pattern matching only catches direct variable refs and bitwise ops,
                //   Use Roslyn GetTypeInfo to get the actual result type of each comparison operand.
                if (!cmpIsInt && !cmpIsUint)
                {
                    var leftType = SymbolHelper.GetBoundType(_semanticModel, binary.Left);
                    var rightType = SymbolHelper.GetBoundType(_semanticModel, binary.Right);
                    cmpIsInt = leftType?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32
                        || rightType?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32;
                    cmpIsUint = leftType?.SpecialType == SpecialType.System_UInt32 || rightType?.SpecialType == SpecialType.System_UInt32;
                }
                // Any explicit uint operand (u-literal or (uint) cast) makes the compare unsigned —
                // the variable may be recorded as int but its value is uint semantics.
                bool useUnsignedCmp = cmpIsUint;
                if (!useUnsignedCmp)
                    return $"({left} {op} {right})";

                string bc = useUnsignedCmp || cmpIsInt ? "n_set1_epi32" : "n_set1_ps";
                bool rightIsHoisted = IsHoistedBroadcast(binary.Right);
                bool leftIsHoisted = IsHoistedBroadcast(binary.Left);
                if (leftKind < VarKind.Varying && rightKind >= VarKind.Varying)
                {
                    if (leftIsHoisted)
                        rightV = $"{CppIntegerSemantics.MemberOperand(right)}.v";
                    else
                        leftV = $"{bc}({left})";
                }
                else if (leftKind >= VarKind.Varying && rightKind < VarKind.Varying)
                {
                    if (rightIsHoisted)
                        rightV = $"{CppIntegerSemantics.MemberOperand(right)}.v";
                    else
                        rightV = $"{bc}({right})";
                }
                if (rightIsHoisted) rightV = $"{CppIntegerSemantics.MemberOperand(right)}.v";
                if (leftIsHoisted) leftV = $"{CppIntegerSemantics.MemberOperand(left)}.v";

                if (useUnsignedCmp) {
                    string ic2 = op switch {
                        "<" => "n_cmp_ult_epi32", ">" => "n_cmp_ugt_epi32", "<=" => "n_cmp_ule_epi32",
                        ">=" => "n_cmp_uge_epi32", "==" => "n_cmp_eq_epi32", "!=" => "n_cmp_ne_epi32",
                        _ => "n_cmp_eq_epi32"
                    };
                    return $"simd_mask{{ {ic2}({leftV}, {rightV}) }}";
                }
                if (cmpIsInt) {
                    string ic = op switch {
                        "<" => "n_cmp_lt_epi32", ">" => "n_cmp_gt_epi32", "<=" => "n_cmp_le_epi32",
                        ">=" => "n_cmp_ge_epi32", "==" => "n_cmp_eq_epi32", "!=" => "n_cmp_ne_epi32",
                        _ => "n_cmp_eq_epi32"
                    };
                    return $"simd_mask{{ {ic}({leftV}, {rightV}) }}";
                }
                string fc = op switch {
                    "<" => "n_cmp_lt_ps", ">" => "n_cmp_gt_ps", "<=" => "n_cmp_le_ps",
                    ">=" => "n_cmp_ge_ps", "==" => "n_cmp_eq_ps", "!=" => "n_cmp_ne_ps",
                    _ => "n_cmp_eq_ps"
                };
                return $"simd_mask{{ {fc}({leftV}, {rightV}) }}";
            }

            // Arithmetic operators
            if (!anyVarying)
            {
                return $"({left} {op} {right})";
            }

            // FMA detection: float a*b + c → n_fmadd_ps(a, b, c)
            //   显式生成 FMA 融合，回收 clang 因 int→float 转换（n_cvtepi32_ps）而
            //   未收缩 mul+add 的那条指令（C12 acc*(j+1)+B[i] 等模式）。
            if (anyVarying && op == "+" && binary.Left is BinaryExpressionSyntax lmul
                && lmul.OperatorToken.Text == "*" && !IsInt32Type(lmul))
            {
                string fa = ToFloatVec(TranslateExpression(lmul.Left), lmul.Left);
                string fb = ToFloatVec(TranslateExpression(lmul.Right), lmul.Right);
                string fc = ToFloatVec(TranslateExpression(binary.Right), binary.Right);
                return $"simd_value<float>{{ n_fmadd_ps({fa}, {fb}, {fc}) }}";
            }

            // At least one varying — SIMD arithmetic
            // Type-specific optimization: constant modulo
            if (anyVarying && op == "%" && binary.Right is LiteralExpressionSyntax lit
                && lit.Token.Value is uint modVal && modVal > 0)
            {
                // Power of 2: x % (2^n) = x & (2^n - 1)
                if ((modVal & (modVal - 1)) == 0)
                    return $"({left} & {modVal - 1}u)";
                // General case: optimized magic number multiplication
                if (modVal <= 10000)
                    return $"simd_mod_u32({left}, {modVal}u)";
            }

            // 无符号整数运算通解：C# 的 uint / uint2 的 / % >> 是无符号语义，C++ 的 int 运算是有符号的。
            // 只要任一侧是无符号整数（含 uint2 分量/pair），就改走 simd_*_u32 helper（标量与 pair 都有重载）。
            if (op is "/" or "%" or ">>" && AnyUnsignedOperand(binary))
            {
                string helper = op switch { "/" => "simd_div_u32", "%" => "simd_mod_u32", _ => "simd_shr_u32" };
                if (op == ">>")
                    return $"{helper}({left}, {right})";
                // 常量模数已有更优的 simd_mod_u32(x, const) 分支，这里处理运行时除数/模数。
                return $"{helper}({left}, {right})";
            }
            string simdOp = op switch
            {
                "+" => "+",
                "-" => "-",
                "*" => "*",
                "/" => "/",
                ">>" => ">>",
                "<<" => "<<",
                "&" => "&",
                "|" => "|",
                "^" => "^",
                "%" => "%",
                _ => "+"
            };

            // uint right shift: C# `uint >> n` is logical (zero-extended), but C++
            //   `int >> n` is arithmetic (sign-extended). Detect uint left operand and
            //   so we use the variable analyzer's CSharpType field instead.
            if (op == ">>" && anyVarying)
            {
                bool leftIsUint = false;
                // Check variable analyzer's CSharpType for the left operand
                if (binary.Left is IdentifierNameSyntax id && _varAnalyzer.TryGetVariable(id, out var varInfo))
                {
                    if (varInfo.CSharpType == "uint")
                        leftIsUint = true;
                }
                // Fallback: check SemanticModel
                if (!leftIsUint)
                    leftIsUint = SymbolHelper.GetBoundType(_semanticModel, binary.Left)?.SpecialType == SpecialType.System_UInt32;

                if (leftIsUint)
                {
                    string leftV = leftKind >= VarKind.Varying ? $"{CppIntegerSemantics.MemberOperand(left)}.v" : left;
                    return $"simd_value<int>{{ n_srli_epi32({leftV}, {right}) }}";
                }
            }

            return $"({left} {simdOp} {right})";
        }

        /// <summary>
        /// 将算术操作数转成 n_float 向量表达式（供 n_fmadd_ps 使用）。
        /// 处理 varying/uniform 广播、int→float 转换（n_cvtepi32_ps）、
        /// 以及已 hoist 的广播（__uni_ 前缀）。
        /// </summary>
        private string ToFloatVec(string translated, ExpressionSyntax expr)
        {
            bool isInt = IsInt32Type(expr);
            if (IsHoistedBroadcast(expr))
                return isInt ? $"n_cvtepi32_ps({CppIntegerSemantics.MemberOperand(translated)}.v)" : $"{CppIntegerSemantics.MemberOperand(translated)}.v";
            VarKind kind = _varAnalyzer.ClassifyExpression(expr);
            if (kind >= VarKind.Varying)
                return isInt ? $"n_cvtepi32_ps({CppIntegerSemantics.MemberOperand(translated)}.v)" : $"{CppIntegerSemantics.MemberOperand(translated)}.v";
            return isInt ? $"n_cvtepi32_ps(n_set1_epi32({translated}))" : $"n_set1_ps({translated})";
        }

        /// <summary>
        /// 操作数是否无符号整数：uint/ushort/byte 标量、uint2 pair、以及 u 后缀字面量。
        /// 这是 / % >> 选择无符号 helper 的唯一判据（类型符号优先，语法兜底）。
        /// </summary>
        private bool AnyUnsignedOperand(BinaryExpressionSyntax binary)
            => IsUnsignedInteger(binary.Left) || IsUnsignedInteger(binary.Right);

        private bool IsUnsignedInteger(ExpressionSyntax expr)
        {
            if (expr is LiteralExpressionSyntax literal
                && SymbolHelper.GetBoundType(_semanticModel, literal)?.SpecialType == SpecialType.System_UInt32)
                return true;
            // (uint)x / (uint2)x 之类：类型符号或语法名都认。
            var target = expr is CastExpressionSyntax cast ? cast.Type : expr;
            var type = SymbolHelper.GetBoundType(_semanticModel, target);
            if (type != null)
            {
                if (type.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt16 or SpecialType.System_Byte)
                    return true;
                if (SimdVectorTypes.IsUint2(NativeTranspiler.MapCSharpTypeToCpp(type)))
                    return true;
            }
            string leaf = SimdVectorTypes.LeafName(target.ToString().Replace('.', ':'));
            return leaf is "uint" or "uint2" or "ushort" or "byte";
        }
        private string TranslateCast(CastExpressionSyntax cast)
        {
            string inner = TranslateExpression(cast.Expression);
            VarKind innerKind = _varAnalyzer.ClassifyExpression(cast.Expression);
            // 目标类型优先用类型符号；重写树里的 cast 节点可能没有来源注解，此时用语法名兜底
            // （语法名只认关键字与限定名，`int2` / `EntJoy.Mathematics.int2` 两种拼写都覆盖）。
            var targetSymbol = SymbolHelper.GetBoundType(_semanticModel, cast.Type);
            string targetCppType = targetSymbol != null ? NativeTranspiler.MapCSharpTypeToCpp(targetSymbol) : "";
            string targetText = cast.Type.ToString();
            string targetLeaf = SimdVectorTypes.LeafName(targetCppType.Length > 0 ? targetCppType : targetText.Replace('.', ':'));

            var targetUnderlying = targetSymbol is INamedTypeSymbol { EnumUnderlyingType: { } enumUnderlying }
                ? enumUnderlying : targetSymbol;
            bool targetIsInt = targetUnderlying?.SpecialType == SpecialType.System_Int32 || targetLeaf == "int" || targetLeaf == "Int32";
            bool targetIsUint = targetUnderlying?.SpecialType == SpecialType.System_UInt32
                || targetLeaf == "uint" || targetLeaf == "UInt32" || targetLeaf == "unsigned int";

            if (innerKind >= VarKind.Varying)
            {
                if (targetLeaf is "double" or "Double")
                    return ToDoubleVector(inner, cast.Expression);
                if (IsDouble(cast.Expression))
                {
                    if (targetLeaf is "float" or "Single") return $"({inner}).to_float()";
                    if (targetIsInt || targetIsUint)
                        return $"({inner}).to_int<{targetCppType}>()";
                    if (SimdVectorTypes.NarrowTruncFn(targetCppType) is { } truncate)
                        return $"{truncate}(({inner}).to_int<int>())";
                    return $"/*{UnsupportedMarkers.Expr}SIMD_DoubleCast*/ 0";
                }
                if (targetLeaf is "float" or "Single")
                    return $"static_cast<simd_value<float>>({inner})";
            }

            // Hoisted broadcasts are already the correct SIMD type — skip cast entirely
            if (IsHoistedBroadcast(cast.Expression))
                return inner;

            // For varying int -> unsigned int: keep {inner} as-is (n_cmp_*_epi32 works on raw n_int)
            if (innerKind >= VarKind.Varying && targetIsUint)
                return $"{inner}";

            // 窄整数 cast：在向量域内截断（(byte)/(sbyte)/(ushort)/(short)），
            // 值仍留在 int32 lane，避免生成 `(unsigned char)(simd_value<int>)`。
            if (innerKind >= VarKind.Varying && SimdVectorTypes.NarrowTruncFn(targetCppType) is { } truncFn)
                return $"{truncFn}({inner})";

            // SIMD type conversions: (int2)simd_value<float2> → simd_value<int2>::convert(...)
            if (innerKind >= VarKind.Varying)
            {
                // uint2 的算术与 int2 位相同，用 int2 的寄存器类型承载。
                if (targetLeaf == "int2" || targetLeaf == "uint2")
                    return $"simd_value<EntJoy::Mathematics::int2>::convert({inner})";
                if (targetIsInt)
                    return $"simd_value<int>::convert({inner})";
                // (float2)simd_value<float2> → just the inner value (identity conversion)
                if (targetLeaf == "float2")
                    return inner;
            }

            // (int)floatExpr → scalar convert (uniform path)
            if (targetCppType.Length > 0)
                return $"({targetCppType}){inner}";

            return $"({targetText.Replace(".", "::")}){inner}";
        }

        private string TranslateIncrementExpression(ExpressionSyntax operand, string op, bool useValue, bool postfix)
        {
            if (operand is MemberAccessExpressionSyntax member)
            {
                if (FindStagedChunkWrite(member) is { } stagedField)
                    return TranslateStagedFieldIncrement(member, stagedField, op, useValue, postfix);
                if (TryTranslateStructLocalFieldUpdate(member, op, "1", false) is { } structLocalUpdate)
                    return structLocalUpdate;
                return TranslateAssignment(Microsoft.CodeAnalysis.CSharp.SyntaxFactory.AssignmentExpression(
                    op == "+=" ? SyntaxKind.AddAssignmentExpression : SyntaxKind.SubtractAssignmentExpression,
                    operand, Microsoft.CodeAnalysis.CSharp.SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,
                        Microsoft.CodeAnalysis.CSharp.SyntaxFactory.Literal(1))));
            }
            string marker = $"/*{UnsupportedMarkers.Expr}IncrementOnNonLvalue({operand.Kind()})*/ 0";
            if (operand is ElementAccessExpressionSyntax ea
                && ea.Expression is IdentifierNameSyntax aid
                && ea.ArgumentList?.Arguments.Count > 0
                && NativeArrayBaseInfo(aid) is { } info)
            {
                if (FindStagedChunkWrite(ea) is { } stagedWrite)
                {
                    if (info.ElemType != stagedWrite.Type)
                        return marker;
                    string currentValue = WrapStagedChunkRead(ea,
                        TranslateElementAccess(ea, asScalarIndex: false), asScalarIndex: false);
                    string delta = stagedWrite.SimdType == "double" ? "simd_value<double>(1.0)"
                        : stagedWrite.SimdType == "float" ? "simd_value<float>(1.0f)" : "1";
                    string updatedValue = op == "+="
                        ? $"({currentValue} + {delta})"
                        : $"({currentValue} - {delta})";
                    if (SimdVectorTypes.NarrowTruncFn(stagedWrite.Type) is { } narrowTrunc)
                        updatedValue = $"{narrowTrunc}({updatedValue})";
                    string newValue = $"__autosimd_staged_new_{_labelCounter++}";
                    string? oldValue = null;
                    if (useValue && postfix)
                    {
                        oldValue = $"__autosimd_staged_old_{_labelCounter++}";
                        AppendLine($"simd_value<{stagedWrite.SimdType}> {oldValue} = {currentValue};");
                    }
                    AppendLine($"simd_value<{stagedWrite.SimdType}> {newValue} = {updatedValue};");
                    AppendLine($"{stagedWrite.VariableName} = blend({stagedWrite.VariableName}, {newValue}, {_currentMask});");
                    AppendLine($"{stagedWrite.MaskName} = {stagedWrite.MaskName} | {_currentMask};");
                    if (!useValue) return "";
                    return postfix ? oldValue! : newValue;
                }
                string idxExpr = TranslateExpression(ea.ArgumentList.Arguments[0].Expression);
                VarKind idxKind = _varAnalyzer.ClassifyExpression(ea.ArgumentList.Arguments[0].Expression);
                // 数组字段 `X_ptr` 已是目标元素类型的指针，直接用；
                // 裸指针变量本身是指针，同样直接用（不要转型 —— `(T*)p[i]` 是非法 lvalue 转型）。
                string elemPtr = info.Base;
                bool narrowed = !_currentMask.IsAllTrue;
                string guard = narrowed ? $"if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;" : "";
                if (idxKind >= VarKind.Varying)
                {
                    string lv = $"{elemPtr}[{LaneAt(idxExpr, "__l")}]";
                    AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guard}{lv} {op} 1;}}}}");
                    return "";
                }
                return $"{elemPtr}[{idxExpr}] {op} 1;";
            }
            if (operand is IdentifierNameSyntax identifier)
            {
                string target = TranslateExpression(operand);
                if (target.Contains(UnsupportedMarkers.Prefix)) return marker;
                string update = $"{target} {op} 1;";
                var loopSymbol = SymbolHelper.GetBoundSymbol(_semanticModel, identifier);
                if (!_currentMask.IsAllTrue
                    && ((loopSymbol != null && _forLoopVars.Contains(loopSymbol))
                        || (_varAnalyzer.TryGetVariable(identifier, out var variable)
                            && variable.Kind >= VarKind.Varying)))
                {
                    string operation = op == "+=" ? "+" : "-";
                    update = $"{target} = blend({target}, {target} {operation} 1, {_currentMask});";
                }
                if (!useValue) return update;
                return postfix
                    ? $"([&] {{ const auto __previous = {target}; {update} return __previous; }}())"
                    : $"([&] {{ {update} return {target}; }}())";
            }
            return marker;
        }

        private string TranslateStagedFieldIncrement(MemberAccessExpressionSyntax member,
            SimdStagedChunkWrite staged, string op, bool useValue, bool postfix)
        {
            string currentValue = TranslateMemberAccess(member).Trim();
            string delta = staged.SimdType == "double" ? "simd_value<double>(1.0)"
                : staged.SimdType == "float" ? "simd_value<float>(1.0f)" : "1";
            string updatedValue = op == "+="
                ? $"({currentValue} + {delta})"
                : $"({currentValue} - {delta})";
            if (SimdVectorTypes.NarrowTruncFn(staged.Type) is { } narrowTrunc)
                updatedValue = $"{narrowTrunc}({updatedValue})";
            string newValue = $"__autosimd_staged_new_{_labelCounter++}";
            string? oldValue = null;
            if (useValue && postfix)
            {
                oldValue = $"__autosimd_staged_old_{_labelCounter++}";
                AppendLine($"simd_value<{staged.SimdType}> {oldValue} = {currentValue};");
            }
            AppendLine($"simd_value<{staged.SimdType}> {newValue} = {updatedValue};");
            AppendLine($"{staged.VariableName} = blend({staged.VariableName}, {newValue}, {_currentMask});");
            AppendLine($"{staged.MaskName} = {staged.MaskName} | {_currentMask};");
            if (!useValue) return "";
            return postfix ? oldValue! : newValue;
        }
        private string TranslateTernary(ConditionalExpressionSyntax ternary)
        {
            if (_varAnalyzer.ClassifyExpression(ternary) < VarKind.Varying)
                return $"({TranslateExpression(ternary.Condition)} ? {TranslateExpression(ternary.WhenTrue)} : {TranslateExpression(ternary.WhenFalse)})";

            var type = SymbolHelper.GetBoundType(_semanticModel, ternary);
            string cppType = type != null ? NativeTranspiler.MapCSharpTypeToCpp(type) : "";
            string mask = $"__choice_{_labelCounter++}";
            AppendLine($"const simd_mask {mask} = {TranslateCondition(ternary.Condition)};");
            var active = _currentMask;
            _currentMask = $"({active} & {mask})";
            string yes = TranslateVaryingValue(ternary.WhenTrue, cppType);
            _currentMask = $"({active} & ~{mask})";
            string no = TranslateVaryingValue(ternary.WhenFalse, cppType);
            _currentMask = active;

            if (cppType is not ("bool" or "double")
                && _varAnalyzer.ClassifyExpression(ternary.WhenTrue) < VarKind.Varying
                && _varAnalyzer.ClassifyExpression(ternary.WhenFalse) < VarKind.Varying)
            {
                var vector = GetSIMDTypeString(cppType);
                if (vector == null) return $"/*{UnsupportedMarkers.Expr}SIMD_ConditionalValueType*/ 0";
                yes = $"{vector}({yes})";
                no = $"{vector}({no})";
            }
            return $"blend({no}, {yes}, {mask})";
        }

        private bool IsDouble(ExpressionSyntax expression) =>
            SimdScalarType(expression) == SpecialType.System_Double;

        private SpecialType SimdScalarType(ExpressionSyntax expression)
        {
            if (SymbolHelper.GetBoundType(_semanticModel, expression) is { } type) return type.SpecialType;
            if (expression is ParenthesizedExpressionSyntax parentheses) return SimdScalarType(parentheses.Expression);
            if (expression is IdentifierNameSyntax name && _varAnalyzer.TryGetVariable(name, out var local))
                return local.CppType switch
                {
                    "double" => SpecialType.System_Double,
                    "float" => SpecialType.System_Single,
                    "int" => SpecialType.System_Int32,
                    "unsigned int" => SpecialType.System_UInt32,
                    _ => SpecialType.None
                };
            return SpecialType.None;
        }

        private string TranslateLogical(BinaryExpressionSyntax binary)
        {
            bool and = binary.IsKind(SyntaxKind.LogicalAndExpression);
            string left = $"__logical_{_labelCounter++}";
            AppendLine($"const simd_mask {left} = {TranslateCondition(binary.Left)};");
            var active = _currentMask;
            _currentMask = $"({active} & {(and ? "" : "~")}{left})";
            string right = TranslateCondition(binary.Right);
            _currentMask = active;
            return $"({left} {(and ? "&" : "|")} ({right}))";
        }

        private string ToDoubleVector(string value, ExpressionSyntax expression)
        {
            if (_varAnalyzer.ClassifyExpression(expression) < VarKind.Varying)
                return $"simd_value<double>({value})";
            var source = SimdScalarType(expression);
            return source switch
            {
                SpecialType.System_Double => value,
                SpecialType.System_Single => $"simd_value<double>::from_float({value})",
                SpecialType.System_UInt32 => $"simd_value<double>::from_int<unsigned int>({value})",
                SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_UInt16
                    or SpecialType.System_SByte or SpecialType.System_Byte => $"simd_value<double>::from_int<int>({value})",
                _ => $"/*{UnsupportedMarkers.Expr}SIMD_ToDouble*/ 0"
            };
        }

    }
}
