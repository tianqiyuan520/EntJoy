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
        private static string LaneAt(string simdValue, string lane)
            => $"{CppIntegerSemantics.MemberOperand(simdValue)}.lane({lane})";


        private string? TryEmitElementWrite(AssignmentExpressionSyntax assign, ElementAccessExpressionSyntax access)
        {
            if (access.ArgumentList.Arguments.Count != 1 || NativeArrayBaseInfo(access.Expression) is not { } storage)
                return null;
            return EmitElementStore(assign, storage.ElemType, storage.Base, access.ArgumentList.Arguments[0].Expression);
        }

        private SimdStagedChunkWrite? FindStagedChunkWrite(SyntaxNode target)
        {
            if (_stagedChunkWrites == null) return null;
            foreach (var staged in _stagedChunkWrites)
                if (ReferenceEquals(staged.Target, target)
                    || ReferenceEquals(SourceSyntax.Original(_semanticModel, target), staged.Target))
                    return staged;
            return null;
        }

        /// <summary>
        /// <c>UnsafeUtility.ArrayElementAsRef&lt;T&gt;(ptr, i) = v</c> 的写入。
        /// 与 <c>arr[i] = v</c> 同义 → 解析出基址/元素类型后复用 EmitElementStore，掩码语义一致。
        /// </summary>
        private string TranslateArrayElementAsRefStore(
            string declaredElemType, ExpressionSyntax ptrExpr, ExpressionSyntax idxExpr, AssignmentExpressionSyntax assign)
        {
            string basePtr = null;
            string elemType = declaredElemType;
            if (ptrExpr is IdentifierNameSyntax bid)
            {
                if (IsNativeArrayField(bid)) basePtr = ArrayData(bid.Identifier.Text);
                else if (PointerElemType(bid) != null) basePtr = bid.Identifier.Text;
            }
            else if (ptrExpr is InvocationExpressionSyntax inv
                && inv.Expression is MemberAccessExpressionSyntax pma
                && pma.Expression is IdentifierNameSyntax pid)
            {
                basePtr = IsNativeArrayField(pid) ? ArrayData(pid.Identifier.Text) : pid.Identifier.Text;
                elemType = PointerElemType(pid) ?? declaredElemType;
            }

            if (basePtr != null)
                return EmitElementStore(assign, elemType, basePtr, idxExpr);

            // 非可解析基址（自定义指针表达式）→ 标量写法，保正确性
            string op = assign.OperatorToken.Text;
            string lv = BuildArrayElementAsRefLValue(declaredElemType, ptrExpr, idxExpr);
            string rv = TranslateExpression(assign.Right);
            return op == "=" ? $"{lv} = {rv}" : $"{lv} {op} {rv}";
        }

        /// <summary>
        /// 按元素类型和活动掩码选择连续写入或 scatter。
        /// </summary>
        private string EmitElementStore(
            AssignmentExpressionSyntax assign, string elemType, string basePtr,
            ExpressionSyntax? indexSyntax)
        {
            string idxExpr = TranslateExpression(indexSyntax ?? assign.Left);
            string rhsExpr = TranslateExpression(assign.Right);
            if (FindStagedChunkWrite(assign.Left) is { } stagedWrite)
            {
                if (stagedWrite.IsPerLaneStruct)
                {
                    if (assign.OperatorToken.Text != "="
                        || assign.Right is not ElementAccessExpressionSyntax sourceElement
                        || sourceElement.Expression is not IdentifierNameSyntax sourceId
                        || sourceElement.ArgumentList.Arguments.Count != 1)
                        return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                    string sourceIndex = TranslateExpression(sourceElement.ArgumentList.Arguments[0].Expression).Trim();
                    if (sourceIndex != _simdIndexVar)
                        return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                    string sourceData = ArrayData(sourceId.Identifier.Text);
                    AppendLine("for (int __autosimd_stage_lane = 0; __autosimd_stage_lane < g_simdWidthInt; ++__autosimd_stage_lane)");
                    AppendLine("{");
                    AppendLine($"    if ({_currentMask}.test(__autosimd_stage_lane))");
                    AppendLine($"        {stagedWrite.VariableName}[__autosimd_stage_lane] = {sourceData}[{LaneAt(_simdIndexVar, "__autosimd_stage_lane")}];");
                    AppendLine("}");
                    AppendLine($"{stagedWrite.MaskName} = {stagedWrite.MaskName} | {_currentMask};");
                    return "";
                }
                if (elemType != stagedWrite.Type)
                    return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                string simdType = stagedWrite.SimdType;
                string stagedRhs = elemType == "bool"
                    ? TranslateVaryingValue(assign.Right, "bool")
                    : simdType == "double"
                    ? ToDoubleVector(rhsExpr, assign.Right)
                    : _varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying
                        ? (elemType == "float" && IsInt32Expr(assign.Right)
                            ? $"static_cast<simd_value<float>>({rhsExpr})"
                            : rhsExpr)
                        : $"simd_value<{simdType}>({rhsExpr})";
                if (assign.OperatorToken.Text is "<<=" or ">>=" or ">>>=")
                    stagedRhs = rhsExpr;
                if (assign.OperatorToken.Text != "=")
                {
                    if (assign.Left is not ElementAccessExpressionSyntax leftElement)
                        return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                    string currentValue = WrapStagedChunkRead(leftElement,
                        TranslateElementAccess(leftElement, asScalarIndex: false), asScalarIndex: false);
                    if (assign.OperatorToken.Text == ">>>="
                        || elemType == "unsigned int" && assign.OperatorToken.Text == ">>=")
                    {
                        string shiftRhs = _varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying
                            ? stagedRhs
                            : $"static_cast<unsigned int>({stagedRhs})";
                        stagedRhs = $"logical_right_shift({currentValue}, {shiftRhs})";
                    }
                    else if (elemType == "unsigned int"
                        && assign.OperatorToken.Text is "/=" or "%=")
                    {
                        string helper = assign.OperatorToken.Text == "/=" ? "simd_div_u32" : "simd_mod_u32";
                        stagedRhs = $"{helper}({currentValue}, {stagedRhs})";
                    }
                    else if (assign.OperatorToken.Text == "%=" && elemType == "float")
                    {
                        stagedRhs = $"entjoy_simd_fmod({currentValue}, {stagedRhs})";
                    }
                    else
                    {
                        string opText = assign.OperatorToken.Text.Substring(0, assign.OperatorToken.Text.Length - 1);
                        stagedRhs = $"({currentValue} {opText} {stagedRhs})";
                    }
                }
                if (SimdVectorTypes.NarrowTruncFn(elemType) is { } narrowTrunc)
                    stagedRhs = $"{narrowTrunc}({stagedRhs})";
                AppendLine($"{stagedWrite.VariableName} = blend({stagedWrite.VariableName}, {stagedRhs}, {_currentMask});");
                AppendLine($"{stagedWrite.MaskName} = {stagedWrite.MaskName} | {_currentMask};");
                return "";
            }
            // 带对象初始化器的结构体整体赋值（`items[i] = new T { ... }`）没有字段级展开，
            // 落下去只会得到一条 `static_cast<T>(int())` 之类静默错值；明确标记为不支持。
            if (assign.Right is ObjectCreationExpressionSyntax { Initializer: not null })
                return $"/*{UnsupportedMarkers.Expr}SIMD_ObjectInitializerStore*/ 0";
            VarKind idxKind = _varAnalyzer.ClassifyExpression(indexSyntax ?? assign.Left);
            VarKind rhsKind = _varAnalyzer.ClassifyExpression(assign.Right);
            if (idxKind < VarKind.Varying)
                return $"/*{UnsupportedMarkers.Expr}SIMD_NonInjectiveStore*/ 0";
            if (elemType == "double")
            {
                string value = ToDoubleVector(rhsExpr, assign.Right);
                string op = assign.OperatorToken.Text;
                if (op == "=" && idxKind < VarKind.Varying && rhsKind < VarKind.Varying && _currentMask.IsAllTrue)
                    return $"{basePtr}[{idxExpr}] = {rhsExpr}";
                if (op == "=" && _currentMask.IsAllTrue && _returnedMaskVar.IsEmpty
                    && indexSyntax != null && TryResolveContiguousOffset(indexSyntax, out string offset))
                    return $"({value}).store({basePtr} + {offset})";
                if (idxKind < VarKind.Varying) idxExpr = $"simd_value<int>({idxExpr})";
                string update = op == "%=" ? "slot = std::fmod(slot, lane)" : $"slot {op} lane";
                return $"({value}).scatter({basePtr}, {idxExpr}, {_currentMask}, [](double& slot, double lane) {{ {update}; }})";
            }
            string storeFnScalar = elemType == "float" ? "n_store_ps" : "n_store_epi32";
            string setFnScalar = elemType == "float" ? "n_set1_ps" : "n_set1_epi32";

            // 元素类别统一决定写回路径：32 位标量走向量 store（连续或 scatter），
            //   窄整数走"连续 pack store / 逐 lane"，pair 与结构体仍逐 lane。
            SimdElemClass elemClass = SimdVectorTypes.ClassifyElem(elemType);
            bool isNarrowElem = elemClass != SimdElemClass.Lane32;
            // 2 分量向量元素：写回要按两个分量各自取 lane 再构造（float2/int2/uint2 同形）。
            bool pairElem = SimdVectorTypes.IsPair(elemType);
            // NT-12（Critical）：复合赋值必须"读-改-写"。
            //   若完全忽略 `assign.OperatorToken`，按普通 store 发 `addr = rhs`
            //   ⇒ `m[i] |= x` 变成覆盖写（`+=` / `&=` / `<<=` 等同样中招），静默错值。
            //   分支各写一份复合版本，正确性优先、代价是复合赋值不走向量 intrinsic。
            string compoundOp = assign.OperatorToken.Text;
            if (compoundOp != "=")
            {
                if (IsStructNativeArrayType(elemType))
                    return $"/*{UnsupportedMarkers.Expr}SIMD_StructCompoundAssign*/ 0";
                string elemPtr = $"(({elemType}*)({basePtr}))";
                bool narrowedCmp = !_currentMask.IsAllTrue;
                // 窄整数 + 连续下标 + 无掩码 + 均匀标量 RHS：直接在元素宽度上运算（不扩宽/打包）。
                //   只放行保持回绕语义的 += -= &= |= ^=；*= 在字节上没有原生指令，仍走扩宽路径。
                string packedOp = compoundOp switch
                {
                    "+=" => "add", "-=" => "sub", "&=" => "and", "|=" => "or", "^=" => "xor", _ => null
                };
                if (elemClass == SimdElemClass.NarrowInt && packedOp != null
                    && !narrowedCmp && _returnedMaskVar.IsEmpty
                    && rhsKind < VarKind.Varying && indexSyntax != null
                    && TryResolveContiguousOffset(indexSyntax, out string packedOffset))
                {
                    int bits = elemType is "unsigned char" or "signed char" ? 8 : 16;
                    string ptr = $"(({elemType}*)({basePtr}) + {packedOffset})";
                    return $"n_store_p{bits}({ptr}, n_{packedOp}_p{bits}(n_load_p{bits}({ptr}), n_set1_p{bits}((int)({rhsExpr}))));";
                }
                // 窄整数 + 连续下标 + 无掩码：扩宽 load → 运算 → pack store。
                //   移位复合（<<=/>>=）不走这里：右移在 uint 上用的是专用 helper，不保证有运算符重载。
                if (elemClass == SimdElemClass.NarrowInt && !narrowedCmp && _returnedMaskVar.IsEmpty
                    && compoundOp is "+=" or "-=" or "*=" or "&=" or "|=" or "^="
                    && indexSyntax != null
                    && SimdVectorTypes.NarrowLoadFn(elemType) is { } widenFn
                    && SimdVectorTypes.NarrowStoreFn(elemType) is { } packFn
                    && TryResolveContiguousOffset(indexSyntax, out string compoundOffset))
                {
                    string opText = compoundOp.Substring(0, compoundOp.Length - 1);
                    string loaded = $"simd_value<int>{{ {widenFn}((const {elemType}*)({basePtr}) + {compoundOffset}) }}";
                    return $"{{ simd_value<int> __narrow = {loaded}; {packFn}(({elemType}*)({basePtr}) + {compoundOffset}, (__narrow {opText} ({rhsExpr})).v); }}";
                }
                if (idxKind >= VarKind.Varying)
                {
                    string laneRhs = rhsKind >= VarKind.Varying
                        ? ((elemType == "float" && IsInt32Expr(assign.Right))
                            ? $"static_cast<float>({LaneAt(rhsExpr, "__l")})"
                            : LaneAt(rhsExpr, "__l"))
                        : rhsExpr;
                    string guardCmp = narrowedCmp
                        ? $"if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;"
                        : "";
                    AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guardCmp}{elemPtr}[{LaneAt(idxExpr, "__l")}] {compoundOp} {laneRhs};}}}}");
                    return "";
                }
                return $"{elemPtr}[{idxExpr}] {compoundOp} {rhsExpr};";
            }

            if (isNarrowElem)
            {
                // 窄整数 + 连续下标 + 无掩码：整宽 pack store（截断取低位，等价于 C# 的 (byte)/(short)）。
                if (elemClass == SimdElemClass.NarrowInt
                    && _currentMask.IsAllTrue && _returnedMaskVar.IsEmpty
                    && indexSyntax != null
                    && SimdVectorTypes.NarrowStoreFn(elemType) is { } packFn
                    && TryResolveContiguousOffset(indexSyntax, out string packOffset))
                {
                    string packValue = rhsKind >= VarKind.Varying
                        ? $"{CppIntegerSemantics.MemberOperand(rhsExpr)}.v"
                        : $"n_set1_epi32((int)({rhsExpr}))";
                    return $"{packFn}(({elemType}*)({basePtr}) + {packOffset}, {packValue})";
                }
                bool narrowed = !_currentMask.IsAllTrue;
                string guard = narrowed ? $"if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;" : "";
                string ep = $"(({elemType}*)({basePtr}))";
                // 结构体元素（float2/int2/自定义）用构造语法；内置标量用 static_cast。
                // ⚠ `(T){v}` 是 C 复合字面量语法，在 C++ 里会被读成"转型到指针类型"而报错。
                // ⚠ 多词类型名（`unsigned char`）不能用 `unsigned char(v)` —— C++ 把它读成
                //    `unsigned` 后跟 `char(v)`，报 "expected '(' for function-style cast"。
                bool structElem = IsStructNativeArrayType(elemType);
                if (pairElem && rhsKind >= VarKind.Varying)
                {
                    string pairOperand =
                        $"{elemType}({CppIntegerSemantics.MemberOperand(rhsExpr)}.x.lane(__l), {CppIntegerSemantics.MemberOperand(rhsExpr)}.y.lane(__l))";
                    if (idxKind >= VarKind.Varying)
                    AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guard}{ep}[{LaneAt(idxExpr, "__l")}] = {pairOperand};}}}}");
                    return "";
                }
                if (idxKind >= VarKind.Varying)
                {
                    string rhsOperand = rhsKind >= VarKind.Varying
                        ? (structElem ? $"{elemType}({LaneAt(rhsExpr, "__l")})" : $"static_cast<{elemType}>({LaneAt(rhsExpr, "__l")})")
                        : (structElem ? $"{elemType}({rhsExpr})" : $"static_cast<{elemType}>({rhsExpr})");
                    AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guard}{ep}[{LaneAt(idxExpr, "__l")}] = {rhsOperand};}}}}");
                    return "";
                }
                string uniformRhs = rhsKind >= VarKind.Varying
                    ? (structElem ? $"{elemType}({LaneAt(rhsExpr, "0")})" : $"static_cast<{elemType}>({LaneAt(rhsExpr, "0")})")
                    : (structElem ? $"{elemType}({rhsExpr})" : $"static_cast<{elemType}>({rhsExpr})");
                return $"{ep}[{idxExpr}] = {uniformRhs}";
            }

            if (idxKind >= VarKind.Varying)
                {
                    // Conditional (if/else) store: when the current mask is narrowed,
                    //   ANY store (contiguous or not, uniform or varying rhs) must be
                    //   and later branches overwrite earlier ones.
                    bool inNarrowedContext = !_currentMask.IsAllTrue;
                    if (inNarrowedContext)
                    {
                        // rhs may be uniform (scalar literal) or varying (SIMD expr).
                        // Normalize to a SIMD expression so per-lane extract works.
                        string rhsSimdExpr;
                        if (rhsKind < VarKind.Varying)
                            rhsSimdExpr = $"simd_value<{(elemType == "unsigned int" ? "int" : elemType)}>{{ {setFnScalar}({rhsExpr}) }}";
                        else
                            rhsSimdExpr = rhsExpr;
                        string extractExpr = elemType == "float" && IsInt32Expr(assign.Right)
                            ? (IsUnsignedInteger(assign.Right)
                                ? $"static_cast<float>(static_cast<unsigned int>({LaneAt(rhsSimdExpr, "__l")}))"
                                : $"static_cast<float>({LaneAt(rhsSimdExpr, "__l")})")
                            : LaneAt(rhsSimdExpr, "__l");
                        AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;{basePtr}[{LaneAt(idxExpr, "__l")}]={extractExpr};}}}}");
                        return "";
                    }
                    // NT-01(a)：无掩码连续 store 的前提是"索引可证明等于 SIMD 索引变量本身"
                    //   （`v_i`，或 `<uniform> + v_i` 且批内循环变量已知）。在任意 varying
                    //   下标 + 均匀 RHS 时都发 `n_store_ps(basePtr + offset, set1(rhs))`（假定连续），
                    //   例如 `Out[index * 2] = 1.0f;` 会把 [offset, offset+W) 整段写成一个值（静默错值）。
                    //   先做连续性判定，再决定 store 形态；否则回退逐 lane 掩码 scatter。
                    string contBase = null;
                    string contOffset = null;
                    if (!string.IsNullOrEmpty(_batchLoopVar))
                    {
                        // 连续下标：`v_i` / `常量 + v_i` / `v_i ± 标量`（与 load 侧共用同一判定）。
                        if (indexSyntax != null && TryResolveContiguousOffset(indexSyntax, out string resolvedOffset))
                        {
                            contBase = _batchLoopVar;
                            contOffset = resolvedOffset;
                        }
                    }
                    else if (idxExpr == _simdIndexVar && _batchOffsetVar != SimdControlFlowGenerator.UnknownBatchOffset)
                    {
                        // NT-01(b)：批内循环变量未登记（IJobChunk/IJobEntity 的 AutoSIMD 批路径，
                        //   见 CppJobGenerator 的两处 `batchLoopVar: ""`）时索引就是 `v_i` ⇒ 连续，
                        //   但偏移必须是外层批循环的当前位置（调用点传 `si`）。
                        //   传 `"0"` 会让每个 simd 组都重写 [0,W)，元素 ≥W 永远写不到。
                        //
                        // 收尾加固：`UnknownBatchOffset` 是单 IJob 路径（用户循环的起点不属于
                        //   生成器可知的批循环，见 CppJobGenerator.GenerateSingleFunctionStandard）的哨兵 ——
                        //   此时"v_i 相对基址从 0 开始"无法证明 ⇒ 不发无掩码连续 store，退回逐 lane
                        //   scatter（`basePtr[extract(idxExpr,lane)]`，永远按真实下标写）。
                        //   否则任何将来在该路径被向量化的形状都会重演 NT-01(b) 的静默错值。
                        contBase = _batchOffsetVar;
                        contOffset = _batchOffsetVar;
                    }

                    if (contOffset != null)
                    {
                        // when _returnedMaskVar is set (batch body has `return`), use per-lane
                        //   masked store to avoid overwriting lanes that already returned with their result.
                        //   Only write to non-returned lanes (complement of _returnedMaskVar).
                        if (!_returnedMaskVar.IsEmpty && contBase == _batchLoopVar)
                        {
                            string rhsSimdExpr;
                            if (rhsKind < VarKind.Varying)
                                rhsSimdExpr = $"simd_value<{(elemType == "unsigned int" ? "int" : elemType)}>{{ {setFnScalar}({rhsExpr}) }}";
                            else
                                rhsSimdExpr = rhsExpr;
                            string storeValue = elemType == "float" && IsInt32Expr(assign.Right)
                                ? (IsUnsignedInteger(assign.Right)
                                    ? $"static_cast<float>(static_cast<unsigned int>({LaneAt(rhsSimdExpr, "__l")}))"
                                    : $"static_cast<float>({LaneAt(rhsSimdExpr, "__l")})")
                                : LaneAt(rhsSimdExpr, "__l");
                            AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{if((~{_returnedMaskVar}).test(__l)){{{basePtr}[{LaneAt(idxExpr, "__l")}]={storeValue};}}}}}}");
                            return "";
                        }
                        string storeFn = elemType == "float" ? "n_store_ps" : "n_store_epi32";
                        // uint 与 int 同宽同布局：store intrinsic 只收 int*，按位重解释即可。
                        string storeBase = elemType == "unsigned int" ? $"(int*)({basePtr})" : basePtr;
                        // 均匀 RHS + 连续索引：整宽 set1 + 无掩码 store（真正的向量化路径）
                        if (rhsKind < VarKind.Varying)
                            return $"{storeFnScalar}({storeBase} + {contOffset}, {setFnScalar}({rhsExpr}))";
                        // int→float 跨类型写回：向量转换 + 向量 store（避免 scatter）
                        if (elemType == "float" && IsInt32Expr(assign.Right))
                            return IsUnsignedInteger(assign.Right)
                                ? $"{storeFn}({storeBase} + {contOffset}, simd_convert_u32_to_float(simd_value<int>{{ {CppIntegerSemantics.MemberOperand(rhsExpr)}.v }}).v)"
                                : $"{storeFn}({storeBase} + {contOffset}, n_cvtepi32_ps({rhsExpr}.v))";
                        return $"{storeFn}({storeBase} + {contOffset}, {rhsExpr}.v)";
                    }

                    // 非连续 varying 下标：逐 lane scatter。
                    if (rhsKind >= VarKind.Varying)
                    {
                        AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{basePtr}[{LaneAt(idxExpr, "__l")}]={(elemType == "float" && IsInt32Expr(assign.Right) ? $"static_cast<float>({LaneAt(rhsExpr, "__l")})" : LaneAt(rhsExpr, "__l"))};}}}}");
                        return "";
                    }
                    // 均匀标量 RHS + 非连续 varying 下标：把标量写到每个 lane 各自的地址。
                    AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{basePtr}[{LaneAt(idxExpr, "__l")}]={rhsExpr};}}}}");
                    return "";
                }

                // uniform idx + varying rhs -> extract lane 0
                if (rhsKind >= VarKind.Varying)
                {
                    return $"{basePtr}[{idxExpr}] = {LaneAt(rhsExpr, "0")}";
                }

                return $"{basePtr}[{idxExpr}] = {rhsExpr}";
        }

        private string EmitStructFieldStore(AssignmentExpressionSyntax assign, MemberAccessExpressionSyntax member,
            ElementAccessExpressionSyntax element, string array, string structure)
        {
            string field = member.Name.Identifier.Text;
            string index = TranslateExpression(element.ArgumentList.Arguments[0].Expression);
            string rhs = TranslateExpression(assign.Right);
            string op = assign.OperatorToken.Text;
            string fieldType = StructFieldType(member, structure, field);
            if (FindStagedChunkWrite(member) is { } stagedWrite)
            {
                if (stagedWrite.IsPerLaneStruct)
                {
                    if (op != "="
                        || fieldType != stagedWrite.Type
                        || assign.Right is not MemberAccessExpressionSyntax sourceMember
                        || sourceMember.Expression is not ElementAccessExpressionSyntax sourceElement
                        || sourceElement.Expression is not IdentifierNameSyntax sourceArrayId
                        || sourceElement.ArgumentList.Arguments.Count != 1)
                        return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                    string sourceIndex = TranslateExpression(sourceElement.ArgumentList.Arguments[0].Expression).Trim();
                    if (sourceIndex != _simdIndexVar)
                        return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                    string sourceData = ArrayData(sourceArrayId.Identifier.Text);
                    string sourceField = sourceMember.Name.Identifier.Text;
                    AppendLine("for (int __autosimd_stage_lane = 0; __autosimd_stage_lane < g_simdWidthInt; ++__autosimd_stage_lane)");
                    AppendLine("{");
                    AppendLine($"    if ({_currentMask}.test(__autosimd_stage_lane))");
                    AppendLine($"        {stagedWrite.VariableName}[__autosimd_stage_lane] = {sourceData}[{LaneAt(_simdIndexVar, "__autosimd_stage_lane")}].{sourceField};");
                    AppendLine("}");
                    AppendLine($"{stagedWrite.MaskName} = {stagedWrite.MaskName} | {_currentMask};");
                    return "";
                }
                if (fieldType != stagedWrite.Type
                    || !SimdStagedLoopWriteCollector.IsAllowedStagedFieldCompound(fieldType, op))
                    return $"/*{UnsupportedMarkers.Expr}SIMD_StagedChunkWrite*/ 0";
                string simdType = stagedWrite.SimdType;
                string rhsText = fieldType == "bool" ? TranslateVaryingValue(assign.Right, "bool") : rhs;
                string rhsOperand = simdType == "double"
                    ? ToDoubleVector(rhsText, assign.Right)
                    : _varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying
                        ? (simdType == "float" && IsInt32Expr(assign.Right)
                            ? $"static_cast<simd_value<float>>({rhsText})"
                            : rhsText)
                        : $"simd_value<{simdType}>({rhsText})";
                string stagedRhs = rhsOperand;
                if (op != "=")
                {
                    string currentValue = TranslateMemberAccess(member);
                    if (op is "<<=" or ">>=" or ">>>=")
                    {
                        string shiftRhs = _varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying
                            ? rhsText
                            : fieldType == "unsigned int" ? $"static_cast<unsigned int>({rhsText})" : rhsText;
                        if (op == ">>>=" || fieldType == "unsigned int" && op == ">>=")
                            stagedRhs = $"logical_right_shift({currentValue}, {shiftRhs})";
                        else
                        {
                            string opText = op.Substring(0, op.Length - 1);
                            stagedRhs = $"({currentValue} {opText} {rhsOperand})";
                        }
                    }
                    else if (fieldType == "unsigned int" && (op == "/=" || op == "%="))
                    {
                        string helper = op == "/=" ? "simd_div_u32" : "simd_mod_u32";
                        stagedRhs = $"{helper}({currentValue}, {rhsOperand})";
                    }
                    else if (op == "%=" && fieldType == "float")
                        stagedRhs = $"entjoy_simd_fmod({currentValue}, {rhsOperand})";
                    else
                    {
                        string opText = op.Substring(0, op.Length - 1);
                        stagedRhs = $"({currentValue} {opText} {rhsOperand})";
                    }
                }
                if (SimdVectorTypes.NarrowTruncFn(fieldType) is { } narrowFieldTrunc)
                    stagedRhs = $"{narrowFieldTrunc}({stagedRhs})";
                AppendLine($"{stagedWrite.VariableName} = blend({stagedWrite.VariableName}, {stagedRhs}, {_currentMask});");
                AppendLine($"{stagedWrite.MaskName} = {stagedWrite.MaskName} | {_currentMask};");
                return "";
            }
            if (fieldType == "double")
            {
                if (_varAnalyzer.ClassifyExpression(element.ArgumentList.Arguments[0].Expression) < VarKind.Varying)
                    index = $"simd_value<int>({index})";
                string value = ToDoubleVector(rhs, assign.Right);
                string update = op == "%=" ? $"row.{field} = std::fmod(row.{field}, lane)" : $"row.{field} {op} lane";
                return $"({value}).scatter({ArrayData(array)}, {index}, {_currentMask}, [](auto& row, double lane) {{ {update}; }})";
            }
            if (_varAnalyzer.ClassifyExpression(element.ArgumentList.Arguments[0].Expression) < VarKind.Varying)
                return $"{ArrayData(array)}[{index}].{field} {op} {rhs}";

            bool integer = fieldType == "int" || fieldType == "unsigned int" || fieldType == "EntJoy::Mathematics::int2";
            bool pair = fieldType == "EntJoy::Mathematics::float2" || fieldType == "EntJoy::Mathematics::int2";
            if (!integer && !pair && fieldType != "float")
                return $"/*{UnsupportedMarkers.Expr}SIMD_StructFieldStore*/ 0";
            string laneValue = rhs;
            if (_varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying)
                laneValue = pair
                    ? $"{fieldType}{{{CppIntegerSemantics.MemberOperand(rhs)}.x.lane(__l),{CppIntegerSemantics.MemberOperand(rhs)}.y.lane(__l)}}"
                    : fieldType == "float" && IsInt32Expr(assign.Right)
                        ? $"static_cast<float>({LaneAt(rhs, "__l")})" : LaneAt(rhs, "__l");
            string target = $"{ArrayData(array)}[{LaneAt(index, "__l")}].{field}";
            string write = $"{target} {op} {laneValue};";
            string guard = _currentMask.IsAllTrue ? ""
                : $"if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;";
            AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guard}{{{write}}}}}}}");
            return "";
        }

        private string? TryTranslateStructLocalFieldUpdate(MemberAccessExpressionSyntax member, string op,
            string rhs, bool rhsVarying)
        {
            if (member.Expression is not IdentifierNameSyntax localId
                || SymbolHelper.GetBoundSymbol(_semanticModel, localId) is not ILocalSymbol local
                || !_structVaryingLocals.TryGetValue(local, out var info))
                return null;
            string fieldName = member.Name.Identifier.Text;
            if (info.varyingIndex || !_currentMask.IsAllTrue)
            {
                string laneIndex = info.varyingIndex ? LaneAt(info.indexExpr, "__l") : info.indexExpr;
                string laneRhs = rhsVarying ? LaneAt(rhs, "__l") : rhs;
                string guard = !_currentMask.IsAllTrue
                    ? $"if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;" : "";
                AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{guard}{ArrayData(info.arrName)}[{laneIndex}].{fieldName} {op} {laneRhs};}}}}");
                return "";
            }
            return $"{ArrayData(info.arrName)}[{info.indexExpr}].{fieldName} {op} {rhs}";
        }

        private SpecialType UnderlyingCompoundResultType(AssignmentExpressionSyntax assign)
        {
            SyntaxKind binaryKind = assign.Kind() switch
            {
                SyntaxKind.AddAssignmentExpression => SyntaxKind.AddExpression,
                SyntaxKind.SubtractAssignmentExpression => SyntaxKind.SubtractExpression,
                SyntaxKind.MultiplyAssignmentExpression => SyntaxKind.MultiplyExpression,
                SyntaxKind.DivideAssignmentExpression => SyntaxKind.DivideExpression,
                SyntaxKind.ModuloAssignmentExpression => SyntaxKind.ModuloExpression,
                SyntaxKind.AndAssignmentExpression => SyntaxKind.BitwiseAndExpression,
                SyntaxKind.OrAssignmentExpression => SyntaxKind.BitwiseOrExpression,
                SyntaxKind.ExclusiveOrAssignmentExpression => SyntaxKind.ExclusiveOrExpression,
                SyntaxKind.LeftShiftAssignmentExpression => SyntaxKind.LeftShiftExpression,
                SyntaxKind.RightShiftAssignmentExpression => SyntaxKind.RightShiftExpression,
                _ => SyntaxKind.None
            };
            if (binaryKind == SyntaxKind.None) return SpecialType.None;
            var source = SourceSyntax.Original(_semanticModel, assign) as AssignmentExpressionSyntax ?? assign;
            var binary = SyntaxFactory.BinaryExpression(binaryKind,
                source.Left.WithoutTrivia(), source.Right.WithoutTrivia());
            return _semanticModel.GetSpeculativeTypeInfo(source.SpanStart, binary, SpeculativeBindingOption.BindAsExpression)
                .Type?.SpecialType ?? SpecialType.None;
        }

        private string TranslateAssignment(AssignmentExpressionSyntax assign)
        {
            if (SymbolHelper.GetBoundType(_semanticModel, assign.Left)?.SpecialType is (SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
                return $"/*{UnsupportedMarkers.Expr}SIMD_Int64Assignment*/ 0";
            if (!assign.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && assign.OperatorToken.Text is ("/=" or "%=")
                && UnderlyingCompoundResultType(assign) is (SpecialType.System_Int64 or SpecialType.System_UInt64
                    or SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
                return $"/*{UnsupportedMarkers.Expr}SIMD_Int64CompoundArithmetic*/ 0";
            // UnsafeUtility.ArrayElementAsRef<T>(ptr, i) = value
            //   之前完全无处理 → 原样吐 C#（A4）。
            if (TryGetArrayElementAsRef(assign.Left) is { } asRefTarget)
                return TranslateArrayElementAsRefStore(asRefTarget.ElemType, asRefTarget.PtrExpr, asRefTarget.IdxExpr, assign);
            if (assign.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && assign.Left is ElementAccessExpressionSyntax writebackAccess
                && writebackAccess.Expression is IdentifierNameSyntax writebackArray
                && writebackAccess.ArgumentList.Arguments.Count == 1
                && assign.Right is IdentifierNameSyntax writebackLocal
                && SymbolHelper.GetBoundSymbol(_semanticModel, writebackLocal) is ILocalSymbol writebackLocalSymbol
                && _structVaryingLocals.TryGetValue(writebackLocalSymbol, out var writebackInfo)
                && writebackInfo.arrName == writebackArray.Identifier.Text
                && writebackInfo.indexExpr == TranslateExpression(writebackAccess.ArgumentList.Arguments[0].Expression))
                return "";
            if (assign.Left is ElementAccessExpressionSyntax access
                && TryEmitElementWrite(assign, access) is { } elementWrite)
                return elementWrite;

            // Struct NativeArray field assignment: structArray[idx].field = rhs
            //   Handle positions[i].Value = expr; pattern with per-lane field scatter.
            if (assign.Left is MemberAccessExpressionSyntax ma
                && ma.Expression is ElementAccessExpressionSyntax ea2
                && ea2.Expression is IdentifierNameSyntax id2)
            {
                string arrName2 = id2.Identifier.Text;
                if (TryGetNativeArrayParam(id2, out var saElemType)
                    && saElemType != "float" && saElemType != "int"
                    && !SimdVectorTypes.IsFloat2(saElemType) && !SimdVectorTypes.IsInt2(saElemType))
                {
                    return EmitStructFieldStore(assign, ma, ea2, arrName2, saElemType);
                }
            }

            // Deferred struct local field assignment: structLocal.field = rhs
            //   Where structLocal = structArray[idx]; decompose into per-lane field scatter
            //   Example: position.Value = expr  →  positions_ptr[v_i].Value = expr (per-lane scatter)
            if (assign.Left is MemberAccessExpressionSyntax ma3
                && TryTranslateStructLocalFieldUpdate(ma3, assign.OperatorToken.Text,
                    TranslateExpression(assign.Right), _varAnalyzer.ClassifyExpression(assign.Right) >= VarKind.Varying)
                    is { } structLocalUpdate)
                return structLocalUpdate;

            // Struct field sub-field assignment: array[idx].field1.field2 = rhs
            //   Handle positions[i].Value.x = expr; pattern per-lane field scatter.
            if (assign.Left is MemberAccessExpressionSyntax ma5
                && ma5.Expression is MemberAccessExpressionSyntax ma6
                && ma6.Expression is ElementAccessExpressionSyntax ea5
                && ea5.Expression is IdentifierNameSyntax id5)
            {
                string arrName5 = id5.Identifier.Text;
                if (TryGetNativeArrayParam(id5, out var saElemType5)
                    && saElemType5 != "float" && saElemType5 != "int"
                    && !SimdVectorTypes.IsFloat2(saElemType5) && !SimdVectorTypes.IsInt2(saElemType5))
                {
                    string fieldPath = ma6.Name.Identifier.Text + "." + ma5.Name.Identifier.Text + "()";
                    string idxExpr5 = ea5.ArgumentList?.Arguments.Count > 0 ? TranslateExpression(ea5.ArgumentList?.Arguments[0]?.Expression) : "0";
                    string rhsExpr5 = TranslateExpression(assign.Right);
                    VarKind idxKind5 = VarKind.Uniform;
                    if (ea5.ArgumentList?.Arguments.Count > 0)
                        idxKind5 = _varAnalyzer.ClassifyExpression(ea5.ArgumentList?.Arguments[0]?.Expression);

                    if (idxKind5 >= VarKind.Varying)
                    {
                        // Per-lane scatter for struct sub-field write
                        if (!_currentMask.IsAllTrue)
                        {
                            AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{if(!{CppIntegerSemantics.MemberOperand(_currentMask)}.test(__l)) continue;{ArrayData(id5.Identifier.Text)}[{LaneAt(idxExpr5, "__l")}].{fieldPath}={LaneAt(rhsExpr5, "__l")};}}}}");
                            return "";
                        }
                        AppendInlineLaneLoopLine($"{{for(int __l=0;__l<g_simdWidthInt;__l++){{{ArrayData(id5.Identifier.Text)}[{LaneAt(idxExpr5, "__l")}].{fieldPath}={LaneAt(rhsExpr5, "__l")};}}}}");
                        return "";
                    }
                    return $"{ArrayData(id5.Identifier.Text)}[{idxExpr5}].{fieldPath} = {rhsExpr5}";
                }
            }

            string lhs = TranslateExpression(assign.Left);
            string op = assign.OperatorToken.Text;
            string rhs = assign.Left is IdentifierNameSyntax localTarget
                && _varAnalyzer.TryGetVariable(localTarget, out var localInfo)
                && localInfo.Kind >= VarKind.Varying && localInfo.CppType is "bool" or "double"
                ? TranslateVaryingValue(assign.Right, localInfo.CppType)
                : TranslateExpression(assign.Right);

            // structLocal = array[other_idx] 后必须刷新 _structVaryingLocals 的 indexExpr，
            //   否则后续 structLocal.field 的 gather/scatter 地址错误；上方 scatter 分支已处理。
            if (op == "=" && assign.Left is IdentifierNameSyntax svlId
                && SymbolHelper.GetBoundSymbol(_semanticModel, svlId) is ILocalSymbol svlSymbol
                && _structVaryingLocals.ContainsKey(svlSymbol))
            {
                if (assign.Right is ElementAccessExpressionSyntax svlEA
                    && svlEA.Expression is IdentifierNameSyntax svlArrId
                    && TryGetNativeArrayParam(svlArrId, out var svlElemType)
                    && !IsBuiltinScalarElem(svlElemType)
                    && !SimdVectorTypes.IsFloat2(svlElemType) && !SimdVectorTypes.IsInt2(svlElemType))
                {
                    ExpressionSyntax? svlIdxSyntax = svlEA.ArgumentList?.Arguments.Count > 0
                        ? svlEA.ArgumentList.Arguments[0].Expression
                        : null;
                    string svlIdxExpr = svlIdxSyntax != null ? TranslateExpression(svlIdxSyntax) : "0";
                    bool svlVaryingIndex = svlIdxSyntax != null && _varAnalyzer.ClassifyExpression(svlIdxSyntax) >= VarKind.Varying;
                    _structVaryingLocals[svlSymbol] = (svlArrId.Identifier.Text, svlElemType, svlIdxExpr, svlVaryingIndex);
                }
                else
                {
                    // 重赋值为非数组元素（普通值/其他表达式）→ 该 local 不再指向数组元素，
                    // 移除映射；后续 field 访问回落通用路径（可能按标量/其他方式处理）。
                    _structVaryingLocals.Remove(svlSymbol);
                }
            }

            // Scope narrowing: declare at first assignment
            var declId = assign.Left as IdentifierNameSyntax;
            string? declLhs = declId?.Identifier.Text;
            if (op == "=" && declId != null && _varAnalyzer.TryGetVariable(declId, out var lhsInfo)
                && lhsInfo.Kind >= VarKind.Varying && !_varDeclEmitted.Contains(lhsInfo))
            {
                string declType = GetSIMDTypeString(lhsInfo.CppType);
                if (declType != null)
                {
                    _varDeclEmitted.Add(lhsInfo);
                    return $"{declType} {lhs} = {rhs}";
                }
            }

            // 向量复合赋值复用普通运算；局部值在收窄掩码下保留未激活 lane。
            if (assign.Left is IdentifierNameSyntax lhsId
                && _varAnalyzer.TryGetVariable(lhsId, out var vector) && vector.Kind >= VarKind.Varying)
            {
                if (GetSIMDTypeString(vector.CppType) == null)
                    return $"/*{UnsupportedMarkers.Expr}SIMD_UnsupportedVaryingType*/ 0";
                string value = op == "=" ? rhs : $"{lhs} {op.Substring(0, op.Length - 1)} ({rhs})";
                return _currentMask.IsAllTrue
                    ? $"{lhs} = {value}" : $"{lhs} = blend({lhs}, {value}, {_currentMask})";
            }

            return $"{lhs} {op} {rhs}";
        }
    }
}
