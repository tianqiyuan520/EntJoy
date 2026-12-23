using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;
using System;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {

        // 局部变量声明：仅保留 NativeList 引用，移除 NativeArray 包装。
        // 标量字段的绑定形式见下方 typeOk 判据；字段用途按绑定字段符号解析。
        private static void AppendLocalVariableDeclarations(INamedTypeSymbol jobStruct, StringBuilder sb,
            SemanticModel? semanticModel = null, Compilation? compilation = null, bool contextAbi = false,
            HashSet<IFieldSymbol>? stableArrays = null, bool snapshotScalars = true,
            bool scalarFieldsFromContext = false)
        {
            if (contextAbi) AppendContextFieldDeclarations(jobStruct, sb, stableArrays, emitStruct: false);
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeList))
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(field.Type);
                        var cppElementType = NativeTranspiler.MapCSharpTypeToCpp(elementType);
                        sb.AppendLine($"    EntJoy::Collections::UnsafeList<{cppElementType}>& {field.Name} = *{field.Name}_listData;");
                    }
                    // NativeArray: nothing
                }
            }

            var loopUse = GetFieldLoopUse(jobStruct, semanticModel ?? TryGetSemanticModel(jobStruct, compilation));

            // 用已引用且未写入的合格字段数限制入口快照；这是保守启发式，
            // 不等同于活跃区间分析或实际寄存器数。最终分配由 C++ 编译器决定。
            const int RegisterBudget = 8;
            int liveScalars = 0;
            foreach (var f in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(x => !x.IsStatic))
                if (ValueBindTypeOk(f.Type) && loopUse.Used.Contains(f) && !loopUse.Written.Contains(f))
                    liveScalars++;
            bool bindByValue = snapshotScalars && liveScalars <= RegisterBudget;
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type)) continue;
                if (field.Type is IPointerTypeSymbol) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(field.Type);
                // 绑定形式：`bindByValue`（整个 job 的判定，见上）∧ 类型合格 ∧ 被引用 ∧ 未被写 ⇒ 按值。
                // 其余一律按引用。形参仍是 `T*` ⇒ 不动 ABI，只是函数体内的局部绑定形式。
                string scalarSource = contextAbi || scalarFieldsFromContext
                    ? $"{NativeArrayViewAccess.ContextName}.{field.Name}"
                    : $"*{field.Name}_ptr";
                bool typeOk = ValueBindTypeOk(field.Type);
                if (bindByValue && typeOk && loopUse.Used.Contains(field) && !loopUse.Written.Contains(field))
                    sb.AppendLine($"    const {cppType} {field.Name} = {scalarSource};");
                else
                {
                    string qualifier = loopUse.Written.Contains(field) ? "" : "const ";
                    sb.AppendLine($"    {qualifier}{cppType}& {field.Name} = {scalarSource};");
                }
            }
        }

        /// <summary>
        /// 批入口的字段取址：从 job 结构体地址按常量偏移取指针/长度，取代逐字段形参。
        /// 句柄稳定的数组按值缓存指针，其余指针槽按引用绑定。
        /// </summary>
        internal static void AppendContextFieldDeclarations(INamedTypeSymbol jobStruct, StringBuilder sb,
            HashSet<IFieldSymbol>? stableArrays = null, string context = "__job", bool emitStruct = true,
            bool nativeArrayViews = true)
        {
            var slots = BuildFieldLayout(jobStruct);
            if (slots.Count == 0) return;
            string ctxType = GetCppJobContextName(jobStruct);
            if (emitStruct) AppendContextStruct(ctxType, slots, sb, nativeArrayViews: nativeArrayViews);
            string ctxName = NativeArrayViewAccess.ContextName;
            sb.AppendLine($"    auto& {ctxName} = *reinterpret_cast<{ctxType}*>({context});");
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                switch (slot.Kind)
                {
                    case FieldKind.NativeList:
                        sb.AppendLine($"    EntJoy::Collections::UnsafeList<{slot.ElementType}>*& {name}_listData = {ctxName}.{name};");
                        break;
                    case FieldKind.Container:
                        if (nativeArrayViews)
                            sb.AppendLine($"    auto& {NativeArrayViewAccess.View(name)} = {ctxName}.{name};");
                        else
                        {
                            string binding = stableArrays?.Contains(slot.Field) == true ? "* const " : "*& ";
                            sb.AppendLine($"    {slot.ElementType}{binding}{name}_ptr = {ctxName}.{name};");
                            sb.AppendLine($"    int& {name}_length = {ctxName}.{name}_length;");
                        }
                        break;
                    case FieldKind.Pointer:
                        sb.AppendLine($"    {slot.CppType}& {name}_ptr = {ctxName}.{name};");
                        break;
                    default:
                        if (nativeArrayViews)
                        {
                            // 标量字段由 AppendLocalVariableDeclarations 直接绑定到 __ctx 引用。
                        }
                        else
                        {
                            sb.AppendLine($"    {slot.CppType}* {name}_ptr = &{ctxName}.{name};");
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// 发射上下文镜像结构体：成员类型由字段类别决定，槽宽由 C# 侧的字段大小决定
        /// （NativeArray/NativeList 的槽里除了指针与长度还有运行时字段），多出来的部分补成显式字节数组。
        /// 偏移由编译器排布，再用 static_assert 与 C# 写入侧的数字对账 ⇒ 任何一侧布局漂移都在编译期失败。
        /// </summary>
        internal static void AppendContextStruct(string ctxType, List<FieldSlot> slots, StringBuilder sb,
            bool atFileScope = false, bool nativeArrayViews = false)
        {
            if (atFileScope)
            {
                sb.AppendLine("namespace");
                sb.AppendLine("{");
            }
            string outer = "    ";
            string inner = "        ";
            sb.AppendLine(outer + "// Context mirror: member offsets come from the compiler, then are asserted against the C# writer.");
            sb.AppendLine($"{outer}struct {ctxType}");
            sb.AppendLine(outer + "{");
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                int csharpSize = GetCSharpFieldSize(slot.Field.Type);
                int consumed;
                if (slot.Kind == FieldKind.Container && nativeArrayViews)
                {
                    sb.AppendLine($"{inner}EntJoy::Collections::NativeArrayView<{slot.ElementType}> {name};");
                    consumed = NativePointerSize * 2;
                }
                else if (slot.Kind == FieldKind.Container)
                {
                    sb.AppendLine($"{inner}{slot.ElementType}* {name};");
                    sb.AppendLine($"{inner}int {name}_length;");
                    consumed = NativePointerSize + sizeof(int);
                }
                else if (slot.Kind == FieldKind.NativeList)
                {
                    sb.AppendLine($"{inner}EntJoy::Collections::UnsafeList<{slot.ElementType}>* {name};");
                    consumed = NativePointerSize;
                }
                else
                {
                    sb.AppendLine($"{inner}{slot.CppType} {name};");
                    consumed = csharpSize;
                }
                int pad = csharpSize - consumed;
                if (pad > 0)
                    sb.AppendLine($"{inner}char __pad_{name}[{pad}];");
            }
            sb.AppendLine(outer + "};");
            // 每个成员的偏移与结构体总大小一次断言：与 C# 写入方的数字逐项对账。
            if (slots.Count > 0)
            {
                int alignment = slots.Max(slot => GetCSharpFieldAlignment(slot.Field.Type));
                int end = slots.Max(slot => slot.Offset + GetCSharpFieldSize(slot.Field.Type));
                int size = (end + alignment - 1) / alignment * alignment;
                var checks = new List<string> { $"sizeof({ctxType}) == {size}", $"alignof({ctxType}) == {alignment}" };
                foreach (var slot in slots)
                {
                    checks.Add($"offsetof({ctxType}, {slot.Field.Name}) == {slot.Offset}");
                    if (slot.Kind == FieldKind.Container && nativeArrayViews)
                    {
                        checks.Add($"offsetof({ctxType}, {slot.Field.Name}) + offsetof(decltype({ctxType}::{slot.Field.Name}), Length) == {slot.LengthOffset}");
                    }
                    else if (slot.Kind == FieldKind.Container)
                        checks.Add($"offsetof({ctxType}, {slot.Field.Name}_length) == {slot.LengthOffset}");
                    else if (slot.Kind != FieldKind.NativeList)
                        checks.Add($"sizeof({ctxType}::{slot.Field.Name}) == {GetCSharpFieldSize(slot.Field.Type)}");
                }
                sb.AppendLine($"{outer}static_assert({string.Join(" &&\n" + inner, checks)}, \"context layout drifted: {ctxType}\");");
            }
            if (atFileScope)
                sb.AppendLine("}");
        }

        /// <summary>取 job 的 `Execute` 所在语法树的语义模型（拿不到就返回 null，退回名字兜底）。</summary>
        private static SemanticModel? TryGetSemanticModel(INamedTypeSymbol jobStruct, Compilation? compilation)
        {
            if (compilation == null) return null;
            try
            {
                var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
                var syntax = executeMethod == null ? null : SymbolHelper.GetMethodSyntax(executeMethod);
                return syntax == null ? null : compilation.GetSemanticModel(syntax.SyntaxTree);
            }
            catch { return null; }
        }

        // 标量绑定：`const T& X = *X_ptr;` 的对象可经同函数其它指针被写（`X_ptr` 是非 const 的 `T*`）
        // ⇒ 依赖它的循环行程数在编译期不可知（每轮重载 + 无法 unroll/向量化）。按值绑定后 `X` 是入口
        // 取一次的局部常量 ⇒ 行程数成为编译期常量。是否按值由 `bindByValue` 决定（见 AppendLocalVariableDeclarations）。

        // 实例方法、属性或传出 this 可能间接修改 job 字段。
        private static bool HasIndirectJobFieldWrites(INamedTypeSymbol jobStruct, SemanticModel model, SyntaxNode[] nodes)
            => nodes.Any(n => n is RefExpressionSyntax)
                || nodes.OfType<ThisExpressionSyntax>().Any(t => t.Parent is not MemberAccessExpressionSyntax)
                || nodes.OfType<InvocationExpressionSyntax>().Any(i =>
                    model.GetSymbolInfo(i).Symbol is IMethodSymbol m && !m.IsStatic
                    && SymbolEqualityComparer.Default.Equals(m.ContainingType, jobStruct))
                || nodes.OfType<IdentifierNameSyntax>().Any(i =>
                    model.GetSymbolInfo(i).Symbol is IPropertySymbol p && !p.IsStatic
                    && SymbolEqualityComparer.Default.Equals(p.ContainingType, jobStruct));
        /// <summary>某个 job 的字段在循环里的用处分组（按符号解析，不再按名字猜）。</summary>
        private sealed class FieldLoopUse
        {
            /// <summary>参与循环行程数的字段名：出现在 `for` 初值/条件/步进、或 `while`/`do` 条件里。</summary>
            public readonly HashSet<IFieldSymbol> TripCount = new(SymbolEqualityComparer.Default);
            /// <summary>出现在任意循环内（头部或体内）的字段名（判据：这类形参加 `__restrict`）。</summary>
            public readonly HashSet<IFieldSymbol> InLoop = new(SymbolEqualityComparer.Default);
            /// <summary>在 body 里被**直接写**的字段名（赋值 / `++` `--` / `ref`|`out` 实参）。
            /// 被写的字段一律不得按值绑定 —— 按值后写会落到入口副本上，语义直接错。
            /// 写成 `Arr[i] = …` 不算写字段本身。</summary>
            public readonly HashSet<IFieldSymbol> Written = new(SymbolEqualityComparer.Default);
            /// <summary>在 body 里被**引用到**的字段名（含环外引用，按符号解析、屏蔽名不误判）。
            /// 按值绑定要求"确实用到"：被同名局部屏蔽而实际未被引用的字段保持按引用。</summary>
            public readonly HashSet<IFieldSymbol> Used = new(SymbolEqualityComparer.Default);
        }

        /// <summary>
        /// 收集字段的循环用途与读写集合：按符号解析，标识符必须解析到本 job 的实例字段 ⇒ 同名局部/形参不误判；
        /// `TripCount`/`InLoop` 决定形参 `__restrict`
        /// （`ScalarRestrictEnabled`/`ListLengthRestrictEnabled`），`Used`/`Written` 参与按值绑定判据。
        /// </summary>
        private static FieldLoopUse GetFieldLoopUse(INamedTypeSymbol jobStruct, SemanticModel? semanticModel)
        {
            var use = new FieldLoopUse();
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var body = executeMethod == null ? null : SymbolHelper.GetMethodBody(executeMethod);
            if (body == null) return use;

            if (semanticModel == null
                || !jobStruct.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic)) return use;

            void Take(SyntaxNode? node, HashSet<IFieldSymbol> sink)
            {
                if (node == null) return;
                foreach (var id in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    var sym = SymbolHelper.GetBoundSymbol(semanticModel, id);
                    if (sym is IFieldSymbol f && !f.IsStatic
                        && SymbolEqualityComparer.Default.Equals(f.ContainingType, jobStruct))
                        sink.Add(f);
                }
            }

            // 记录"字段本身被写"（不是写它的元素）：赋值左值 / `++` `--` 的操作数 / `ref`|`out` 实参。
            void TakeWrite(SyntaxNode? node)
            {
                while (true)
                {
                    if (node is ParenthesizedExpressionSyntax parentheses) node = parentheses.Expression;
                    else if (node is MemberAccessExpressionSyntax member && member.Expression is not ThisExpressionSyntax)
                    {
                        if (member.IsKind(SyntaxKind.PointerMemberAccessExpression)) return;
                        node = member.Expression;
                    }
                    else break;
                }
                var id = node as IdentifierNameSyntax;
                if (id == null && node is MemberAccessExpressionSyntax access && access.Expression is ThisExpressionSyntax)
                    id = access.Name as IdentifierNameSyntax;
                if (id == null) return;
                if (semanticModel != null)
                {
                    var sym = SymbolHelper.GetBoundSymbol(semanticModel, id);
                    if (sym is IFieldSymbol f && !f.IsStatic
                        && SymbolEqualityComparer.Default.Equals(f.ContainingType, jobStruct))
                        use.Written.Add(f);
                }
            }

            // 循环体内的条件（if / 三元）里出现的字段不再单列一桶：唯一消费者（按值绑定的
            // `=4` 臂）已删除。

            bool sawLoop = false;
            foreach (var node in body.DescendantNodes())
            {
                switch (node)
                {
                    case ForStatementSyntax f:
                        sawLoop = true;
                        if (f.Declaration != null)
                            foreach (var v in f.Declaration.Variables) Take(v.Initializer?.Value, use.TripCount);
                        foreach (var e in f.Initializers) Take(e, use.TripCount);
                        Take(f.Condition, use.TripCount);
                        foreach (var e in f.Incrementors) Take(e, use.TripCount);
                        Take(f.Statement, use.InLoop);
                        break;
                    case WhileStatementSyntax w:
                        sawLoop = true;
                        Take(w.Condition, use.TripCount);
                        Take(w.Statement, use.InLoop);
                        break;
                    case DoStatementSyntax d:
                        sawLoop = true;
                        Take(d.Condition, use.TripCount);
                        Take(d.Statement, use.InLoop);
                        break;
                    case AssignmentExpressionSyntax a:
                        TakeWrite(a.Left);
                        break;
                    case PrefixUnaryExpressionSyntax pu:
                        if (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression)
                            || pu.IsKind(SyntaxKind.AddressOfExpression)) TakeWrite(pu.Operand);
                        break;
                    case PostfixUnaryExpressionSyntax po:
                        TakeWrite(po.Operand);
                        break;
                    case ArgumentSyntax arg when arg.RefOrOutKeyword.RawKind != 0:
                        TakeWrite(arg.Expression);
                        break;
                    case ForEachStatementSyntax fe:
                        sawLoop = true;
                        // foreach 的行程数由集合给（容器长度）；集合与元素都算"循环内"。
                        // ⚠ C++ 路径目前不支持 foreach 转译（会走 NT0xx 拒绝），此分支只为向前兼容。
                        Take(fe.Expression, use.InLoop);
                        Take(fe.Statement, use.InLoop);
                        break;
                }
            }
            // 判据必须考虑"transpiler 自己会合成循环"这件事。
            //   `IJobParallelFor`/`IJob` 的 C# 是逐元素形态（`Execute(int index)`），源码里没有循环；
    //   合成循环的是 transpiler（`_Execute` 里包一层 `for (index = __startIndex; ...)`）。
            //   于是"在源码里找循环"的判据（TripCount / InLoop）对这类 job 永远为空 ⇒ 形参 `__restrict`
            //   （`ScalarRestrictEnabled`）对宿主最重要的 job 类型完全失效（Count / Integrate /
            //   Place / Melee 全是 IJobParallelFor）。实测证据：生成的 `CountCellsJob_Execute.cpp` 里
            //   六个标量全部是 `const T& X = *X_ptr;`，尽管 `Length/CellsW/StateDeath` 每元素都要读。
            //   修法：源码里没有循环时，整个 body 就是循环体 ⇒ 全部字段算"循环内"。
            if (!sawLoop)
            {
                Take(body, use.InLoop);
            }
            use.InLoop.UnionWith(use.TripCount);
            Take(body, use.Used);   // 全 body 的字段引用（含环外）：按值绑定要求"确实用到"
            return use;
        }



        /// <summary>该字段类型是否属于"已证 ≤ 16 B 的托管值类型"（可按值绑定）。</summary>
        private static bool ValueBindTypeOk(ITypeSymbol t)
        {
            switch (t.SpecialType)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Char:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                    return true;
            }
            if (t is INamedTypeSymbol nt
                && nt.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyMathematics
                && (nt.Name == Config.Float2 || nt.Name == Config.Int2 || nt.Name == Config.UInt2))
                return true;
            return false;
        }

        /// <summary>纯值字段形参是否加 `__restrict`：窄档 —— 只给出现在循环内的字段加。
        /// 机理：只给指向 job 结构体成员 的形参加，别名判定成立（与任何数组数据不可能同址），
        /// 且不像按值绑定那样引入入口拷贝/栈溢出代价。数组/分量指针一律不加。
        ///
        /// clang-cl /O2 微实验确认机制本身有效：`int* __restrict len_ptr` + `for (i &lt; len)`
        /// 会 hoist 行程数并完全向量化，而 `const int& len = *len_ptr` 每轮 `movslq`；
        /// 加在局部引用上无效（与不加逐字节相同）⇒ 必须加在形参上。
        /// 语义中立：restrict 只排除"经其它指针访问"，不排除"经同一指针写"——
        /// 内联或不可见调用只要通过同一指针写长度，行程数仍逐轮重载。
        ///
        /// 为什么是"窄"：把所有纯值字段都加（历史全字段臂）实测退化 ⇒ 只动真正挡住向量化的那批。</summary>
        private static bool ScalarRestrictEnabled(IFieldSymbol field, FieldLoopUse loopUse)
        {
            return loopUse.InLoop.Contains(field);
        }

        /// <summary>NativeList 形参是否加 `__restrict`。
        /// 只作用于长度决定循环行程数的表，且该 job 只有一个 NativeList 字段 ——
        /// 两个 NativeList 字段可能指向同一份 `UnsafeList`，此时对两者都加 restrict 就是说谎（UB）。</summary>
        private static bool ListLengthRestrictEnabled(INamedTypeSymbol jobStruct, FieldLoopUse loopUse)
        {
            int lists = 0;
            foreach (var f in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                if (NativeTranspiler.IsEntJoyContainerNamed(f.Type, Config.NativeList)) lists++;
            return lists == 1 && loopUse.TripCount.Count > 0;
        }

        /// <summary>
        /// 仅生成字段参数部分（不含 __chunkData 和 __requiredComponentTypeIds）
        /// </summary>
        private static string BuildFieldArguments(List<FieldSlot> slots)
        {
            var args = new List<string>();
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                switch (slot.Kind)
                {
                    case FieldKind.NativeList:
                        args.Add($"{name}_listData");
                        break;
                    case FieldKind.Container:
                        args.Add($"{name}_ptr");
                        args.Add($"{name}_length");
                        break;
                    default:
                        args.Add($"{name}_ptr");
                        break;
                }
            }
            return string.Join(", ", args);
        }
        // 只读句柄的指针可在批入口取值；元素访问不改变句柄，长度仍独立绑定。
        private static HashSet<IFieldSymbol>? FindStableArrayFields(
            INamedTypeSymbol jobStruct, SemanticModel model, MethodDeclarationSyntax method)
        {
            if (method.Body == null) return null;
            var nodes = method.Body.DescendantNodes().ToArray();
            if (HasIndirectJobFieldWrites(jobStruct, model, nodes)) return null;
            var stable = new HashSet<IFieldSymbol>(jobStruct.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && !f.IsVolatile
                    && NativeTranspiler.IsEntJoyContainerNamed(f.Type, Config.NativeArray)),
                SymbolEqualityComparer.Default);
            var used = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
            foreach (var id in nodes.OfType<IdentifierNameSyntax>())
            {
                if (model.GetSymbolInfo(id).Symbol is not IFieldSymbol field || !stable.Contains(field)) continue;
                used.Add(field);
                ExpressionSyntax reference = id;
                if (id.Parent is MemberAccessExpressionSyntax qualified && qualified.Name == id)
                {
                    if (qualified.Expression is not ThisExpressionSyntax) { stable.Remove(field); continue; }
                    reference = qualified;
                }
                if (reference.Parent is ElementAccessExpressionSyntax element && element.Expression == reference) continue;
                if (reference.Parent is MemberAccessExpressionSyntax member && member.Expression == reference)
                {
                    if (NativeApiSurface.IsNativeArrayLength(model.GetSymbolInfo(member).Symbol)) continue;
                    if (member.Parent is InvocationExpressionSyntax call
                        && NativeApiSurface.IsNativeArrayGetUnsafePtr(model.GetSymbolInfo(call).Symbol)) continue;
                }
                stable.Remove(field);
            }
            stable.IntersectWith(used);
            return stable;
        }

        /// <summary>字段在生成 C++ 里的形态：容器需拆指针+长度，其余按指针/标量绑定。</summary>
        internal enum FieldKind
        {
            NativeList,
            Container,
            Pointer,
            Scalar
        }

        /// <summary>一个 job 字段的 ABI 槽位：偏移、类别与对应的 C++ 类型名。</summary>
        internal readonly struct FieldSlot
        {
            public FieldSlot(IFieldSymbol field, int offset, int lengthOffset, FieldKind kind, string cppType, string elementType)
            {
                Field = field;
                Offset = offset;
                LengthOffset = lengthOffset;
                Kind = kind;
                CppType = cppType;
                ElementType = elementType;
            }

            public IFieldSymbol Field { get; }
            public int Offset { get; }
            /// <summary>容器字段的长度槽偏移（指针之后 8 字节）；非容器为 -1。</summary>
            public int LengthOffset { get; }
            public FieldKind Kind { get; }
            public string CppType { get; }
            public string ElementType { get; }
        }

        /// <summary>
        /// 按 C# 声明顺序展开 job 字段的 ABI 槽位。
        /// 字段分类与类型映射只在这里做一次，各发射点只负责按自己的风格格式化。
        /// </summary>
        internal static List<FieldSlot> BuildFieldLayout(INamedTypeSymbol jobStruct)
        {
            var slots = new List<FieldSlot>();
            foreach (var (field, offset, _) in JobFacts.FieldOffsets(jobStruct))
            {
                string cppType = NativeTranspiler.MapCSharpTypeToCpp(field.Type);
                string elementType = cppType;
                FieldKind kind;
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type))
                {
                    kind = NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeList)
                        ? FieldKind.NativeList
                        : FieldKind.Container;
                    elementType = GetCppElementType(field.Type);
                }
                else if (field.Type is IPointerTypeSymbol)
                {
                    kind = FieldKind.Pointer;
                }
                else
                {
                    kind = FieldKind.Scalar;
                }
                slots.Add(new FieldSlot(field, offset, kind == FieldKind.Container ? offset + 8 : -1, kind, cppType, elementType));
            }
            return slots;
        }

    }
}
