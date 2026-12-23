using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// 变量分类：uniform（所有 lane 相同）、varying（每 lane 不同）、reduction（需水平归约的 varying）
    /// </summary>
    public enum VarKind
    {
        Uniform,
        Varying,
        Reduction
    }

    /// <summary>
    /// SIMD 上下文中变量的类型信息
    /// </summary>
    public class SimdVariableInfo
    {
        /// <summary>C# 变量名</summary>
        public string Name { get; set; } = "";

        /// <summary>uniform/varying/reduction</summary>
        public VarKind Kind { get; set; } = VarKind.Uniform;

        /// <summary>
        /// C++ 类型字符串。
        /// Uniform → 标量类型（float, int, EntJoy::Mathematics::float2）
        /// Varying/Reduction → simd_value 类型（simd_value&lt;float&gt;）
        /// </summary>
        public string CppType { get; set; } = "";

        /// <summary>原始 C# 类型（uint/int/float 等）。SemanticModel 在源生成器上下文中
        /// 不能可靠区分 uint 和 int，需要此字段来判断 uint 右移应使用逻辑移位。</summary>
        public string? CSharpType { get; set; }

        /// <summary>SIMD 变量的初始值表达式（如 "simd_value&lt;float&gt;::broadcast(0.0f)"）</summary>
        public string? InitSIMDExpr { get; set; }

        /// <summary>对于 float2/int2：分解后的 x/y 子变量</summary>
        public List<SimdVariableInfo>? Components { get; set; }

        /// <summary>源声明绑定的符号；无对应源声明的生成变量为 null。</summary>
        public ISymbol? Symbol { get; set; }
    }

    /// <summary>
    /// 分析 Execute 方法体，自动推导每个变量是 uniform/varying/reduction。
    ///
    /// 推导规则：
    /// 1. Execute index 参数 → varying
    /// 5. 复合赋值 lhs op= varying: 如果 lhs 原是 uniform，提升为 reduction
    /// 6. min/max 规约模式 if(val &lt; best) best = val → best 是 reduction
    /// 7. 函数调用结果：operands 的分类取 max（uniform &lt; varying &lt; reduction）
    /// </summary>
    public class SimdVariableAnalyzer
    {
        private readonly SemanticModel _semanticModel;
        internal SemanticModel SemanticModel => _semanticModel;
        private readonly INamedTypeSymbol _jobStruct;
        private readonly string _indexParamName;
        private readonly Dictionary<string, SimdVariableInfo> _variables = new();
        private readonly Dictionary<ISymbol, SimdVariableInfo> _variablesBySymbol =
            new(SymbolEqualityComparer.Default);

        // 已检测到的规约模式：在 if(x < best) { best = x; ... } 中标记 best 为 reduction
        private readonly HashSet<SimdVariableInfo> _reductionTargets = new();

        // 指针局部变量 / 指针形参符号 → 元素 C++ 类型（声明符号绑定，见 CollectPointerSymbols）
        private readonly Dictionary<ISymbol, string> _pointerElemCpp =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<string> _pointerNames = new(System.StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pointerSourceNames = new(System.StringComparer.Ordinal);

        public SimdVariableAnalyzer(SemanticModel semanticModel, INamedTypeSymbol jobStruct, string indexParamName)
        {
            _semanticModel = semanticModel;
            _jobStruct = jobStruct;
            _indexParamName = indexParamName;
        }

        /// <summary>
        /// 分析 Execute 方法体，返回变量分类字典。
        /// 返回空字典表示分析失败（该方法体不适合通用 SIMD 生成）。
        /// </summary>
        public Dictionary<string, SimdVariableInfo> Analyze(MethodDeclarationSyntax method)
        {
            _variables.Clear();
            _variablesBySymbol.Clear();
            _reductionTargets.Clear();
            CollectPointerSymbols(method);

            if (method.Body == null)
                return _variables;


                // Step 1: 种子分类
                // 1a: Execute 参数（保守：直接用参数名判断，避免 GetDeclaredSymbol 在 source gen 上下文中抛异常）
                foreach (var param in method.ParameterList.Parameters)
                {
                    string name = param.Identifier.Text;
                    bool isIndex = name == _indexParamName;
                    // Type from the parameter's declared type — static-method scalar params
                    //   (e.g. float threshold) must not be classified as int, otherwise float
                    //   comparisons compile to n_cmp_*_epi32 and produce wrong results.
                    string paramCppType = "int";
                    if (param.Type is PredefinedTypeSyntax pts)
                        paramCppType = pts.Keyword.Text; // "float", "double", "bool", ...
                    else if (param.Type is ArrayTypeSyntax)
                        paramCppType = "int";
                    AddVariable(name, paramCppType, isIndex ? VarKind.Varying : VarKind.Uniform, null);
                }

                // 1b：Job struct 字段预分类（由 CppJobGenerator 层级处理）
                //      标量字段 → uniform；容器字段不参与变量分析
                // 1c：方法体内变量声明
                CollectDeclarations(method.Body);
                BindDeclaredSymbols(method);

                // Step 2: 表达式传播
                // 遍历所有赋值，传播 classification
                PropagateAssignments(method.Body);

                // Step 2.5: 控制流敏感传播（向 ISPC 靠拢：变量默认 varying 语义）
                // 标量若在 varying 条件的 if/while 分支体中被赋值 → 提升为 varying，
                // 否则所有 lane 共享一份标量，产生错误（C12 的 j/found 被判成 uniform）。
                PropagateControlFlowVarying(method.Body);

                // Step 3: Reduction 模式检测
                // 检测 if (val &lt; best) { best = val; } 规约模式
                DetectReductionPatterns(method.Body);

                // 应用 reduction 标记
                ApplyReductionMarkers();
            return _variables;
        }

        private void BindDeclaredSymbols(MethodDeclarationSyntax method)
        {
            foreach (var parameter in method.ParameterList.Parameters)
            {
                var source = SourceSyntax.Original(_semanticModel, parameter) as ParameterSyntax;
                if (source != null && _semanticModel.GetDeclaredSymbol(source) is IParameterSymbol symbol)
                {
                    if (_variables.TryGetValue(parameter.Identifier.Text, out var info))
                    {
                        info.Symbol = symbol;
                        _variablesBySymbol[symbol] = info;
                    }
                }
            }
            foreach (var variable in method.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            {
                var source = SourceSyntax.Original(_semanticModel, variable) as VariableDeclaratorSyntax;
                if (source != null && _semanticModel.GetDeclaredSymbol(source) is ILocalSymbol symbol)
                {
                    if (_variables.TryGetValue(variable.Identifier.Text, out var info))
                    {
                        info.Symbol = symbol;
                        _variablesBySymbol[symbol] = info;
                    }
                }
            }
        }

        public bool TryGetVariable(IdentifierNameSyntax identifier, out SimdVariableInfo info)
        {
            var source = SourceSyntax.Original(_semanticModel, identifier) as IdentifierNameSyntax;
            if (source != null && _semanticModel.GetSymbolInfo(source).Symbol is ISymbol symbol
                && _variablesBySymbol.TryGetValue(symbol, out info))
                return true;
            return _variables.TryGetValue(identifier.Identifier.Text, out info);
        }

        public bool TryGetVariable(VariableDeclaratorSyntax variable, out SimdVariableInfo info)
        {
            var source = SourceSyntax.Original(_semanticModel, variable) as VariableDeclaratorSyntax;
            if (source != null && _semanticModel.GetDeclaredSymbol(source) is ILocalSymbol symbol
                && _variablesBySymbol.TryGetValue(symbol, out info))
                return true;
            return _variables.TryGetValue(variable.Identifier.Text, out info);
        }

        public bool IsIndexIdentifier(IdentifierNameSyntax identifier)
        {
            var source = SourceSyntax.Original(_semanticModel, identifier) as IdentifierNameSyntax;
            return source != null
                && _semanticModel.GetSymbolInfo(source).Symbol is { } symbol
                && symbol.Name == _indexParamName;
        }

        public void RegisterPatternVariable(ILocalSymbol symbol, string cppType)
        {
            _variablesBySymbol[symbol] = new SimdVariableInfo
            {
                Name = symbol.Name,
                Kind = VarKind.Varying,
                CppType = cppType,
                Symbol = symbol
            };
        }

        public void UnregisterPatternVariable(ILocalSymbol symbol)
            => _variablesBySymbol.Remove(symbol);

        /// <summary>
        /// 获取变量分类结果（只读）
        /// </summary>
        public IReadOnlyDictionary<string, SimdVariableInfo> Variables => _variables;

        /// <summary>
        /// 判断一个表达式是否产生 varying 值。
        /// 供 SimdControlFlowGenerator 在表达式翻译时使用。
        /// </summary>
        public VarKind ClassifyExpression(ExpressionSyntax expr)
            => ClassifyExpressionInternal(expr);

        // 内部实现

        private void AddVariable(string name, string cppType, VarKind kind, string? initExpr, string? csharpType = null)
        {
            _variables[name] = new SimdVariableInfo
            {
                Name = name,
                Kind = kind,
                CppType = cppType,
                InitSIMDExpr = initExpr,
                CSharpType = csharpType
            };
        }

        /// <summary>
        /// 收集指针参数/局部声明符号及其元素 C++ 类型。
        /// SIMD 侧据此区分 NativeArray 字段与裸指针变量。
        /// </summary>
        private void CollectPointerSymbols(MethodDeclarationSyntax method)
        {
            _pointerElemCpp.Clear();
            _pointerNames.Clear();
            _pointerSourceNames.Clear();
            if (method.Body == null) return;

            foreach (var param in method.ParameterList.Parameters)
                if (PointerElemFromTypeSyntax(param.Type) is { } pt
                    && SourceSyntax.Original(_semanticModel, param) is ParameterSyntax sourceParam
                    && _semanticModel.GetDeclaredSymbol(sourceParam) is IParameterSymbol parameterSymbol)
                {
                    _pointerElemCpp[parameterSymbol] = pt;
                    _pointerNames.Add(parameterSymbol.Name);
                }

            foreach (var localDecl in method.Body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                if (localDecl.Declaration.Type is not PointerTypeSyntax) continue;
                if (PointerElemFromTypeSyntax(localDecl.Declaration.Type) is not { } et) continue;
                foreach (var v in localDecl.Declaration.Variables)
                    if (SourceSyntax.Original(_semanticModel, v) is VariableDeclaratorSyntax sourceVariable
                        && _semanticModel.GetDeclaredSymbol(sourceVariable) is ILocalSymbol localSymbol)
                    {
                        _pointerElemCpp[localSymbol] = et;
                        _pointerNames.Add(localSymbol.Name);
                        if (sourceVariable.Initializer?.Value is ExpressionSyntax value)
                        {
                            if (value is CastExpressionSyntax cast) value = cast.Expression;
                            while (value is ParenthesizedExpressionSyntax parenthesized) value = parenthesized.Expression;
                            if (value is InvocationExpressionSyntax invocation
                                && invocation.Expression is MemberAccessExpressionSyntax member
                                && member.Name.Identifier.Text == Config.GetUnsafePtr
                                && member.Expression is IdentifierNameSyntax receiver)
                            {
                                var sourceSymbol = _semanticModel.GetSymbolInfo(receiver).Symbol;
                                var sourceType = sourceSymbol is IFieldSymbol sourceField ? sourceField.Type
                                    : sourceSymbol is IParameterSymbol sourceParameter ? sourceParameter.Type : null;
                                if (NativeTranspiler.IsEntJoyContainerNamed(sourceType, Config.NativeArray))
                                    _pointerSourceNames[localSymbol.Name] = receiver.Identifier.Text;
                            }
                        }
                    }
            }
        }

        public bool IsPointerName(string name) => _pointerNames.Contains(name);

        public bool TryGetPointerSourceName(string name, out string sourceName)
            => _pointerSourceNames.TryGetValue(name, out sourceName!);

        public bool TryGetPointerElemCpp(IdentifierNameSyntax identifier, out string elemCpp)
        {
            if (SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is { } symbol
                && _pointerElemCpp.TryGetValue(symbol, out elemCpp!)) return true;
            elemCpp = null!;
            return false;
        }

        /// <summary>指针类型语法 → 元素 C++ 类型；非受支持的内置指针返回 null。</summary>
        private string? PointerElemFromTypeSyntax(TypeSyntax? type)
        {
            if (type is not PointerTypeSyntax pt)
                return null;
            if (pt.ElementType is PredefinedTypeSyntax pre)
            {
                switch (pre.Keyword.Text)
                {
                    case "int": return "int";
                    case "uint": return "unsigned int";
                    case "byte": return "unsigned char";
                    case "sbyte": return "signed char";
                    case "short": return "short";
                    case "ushort": return "unsigned short";
                    case "long": return "long long";
                    case "ulong": return "unsigned long long";
                    case "float": return "float";
                    case "double": return "double";
                }
            }
            var elementType = _semanticModel.GetTypeInfo(pt.ElementType).Type;
            return elementType == null || elementType.TypeKind == TypeKind.Error
                ? null
                : NativeTranspiler.MapCSharpTypeToCpp(elementType);
        }

        /// <summary>
        /// 从方法体重收集所有局部变量声明
        /// </summary>
        private void CollectDeclarations(SyntaxNode node)
        {
            foreach (var localDecl in node.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                foreach (var variable in localDecl.Declaration.Variables)
                {
                    string name = variable.Identifier.Text;
                    if (_variables.ContainsKey(name)) continue;

                    // 契约：语义模型给出类型时一律以 MapCSharpTypeToCpp 为准（唯一权威）。
                    // 只有在重写树丢失来源注解、GetBoundType 返回 null 时才按声明语法名推断：
                    // 指针取所指类型的叶子名，其余取类型名叶子，识别不出按 int 处理（与 C++ 侧默认一致）。
                    string typeText = localDecl.Declaration.Type.ToString();
                    string typeLeaf = SimdVectorTypes.LeafName(typeText.Replace('.', ':'));
                    string cppType = typeLeaf switch
                    {
                        "float2" => SimdVectorTypes.Float2,
                        "int2" => SimdVectorTypes.Int2,
                        "uint2" => SimdVectorTypes.Uint2,
                        "float" => "float",
                        "bool" => "bool",
                        _ => localDecl.Declaration.Type is PointerTypeSyntax pointer
                            ? SimdVectorTypes.LeafName(pointer.ElementType.ToString().Replace('.', ':')) switch
                            {
                                "float" => "float*",
                                "double" => "double*",
                                "bool" => "bool*",
                                "byte" => "unsigned char*",
                                _ => "int*"
                            }
                            : "int"
                    };
                    if (SymbolHelper.GetBoundType(_semanticModel, localDecl.Declaration.Type) is ITypeSymbol boundType)
                    {
                        cppType = NativeTranspiler.MapCSharpTypeToCpp(boundType);
                        var normalizedType = boundType.TypeKind == TypeKind.Enum
                            && boundType is INamedTypeSymbol enumType
                                ? enumType.EnumUnderlyingType ?? boundType : boundType;
                        if (normalizedType.SpecialType is SpecialType.System_UInt32 or SpecialType.System_Int16
                            or SpecialType.System_UInt16 or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Char)
                            cppType = "int";
                        typeText = boundType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    }
                    AddVariable(name, cppType, VarKind.Uniform, null, csharpType: typeText);
                }
            }

            // for 循环变量 → varying
            foreach (var forStmt in node.DescendantNodes().OfType<ForStatementSyntax>())
            {
                if (forStmt.Declaration != null)
                {
                    foreach (var v in forStmt.Declaration.Variables)
                    {
                        string name = v.Identifier.Text;
                        if (!_variables.ContainsKey(name))
                            AddVariable(name, "int", VarKind.Varying, null);
                        else { _variables[name].Kind = VarKind.Varying; _variables[name].CppType = "int"; }
                    }
                }
            }
        }

        /// <summary>
        /// 遍历所有赋值和局部初始化，按文档顺序传播 classification。
        /// 关键：必须按文档顺序处理，使 `float distSq = init; if(...) best = distSq;`
        /// 中 distSq 在赋给 best 之前已被正确分类为 Varying。
        /// </summary>
        private void PropagateAssignments(SyntaxNode node)
        {
            foreach (var child in node.DescendantNodes())
            {
                if (child is AssignmentExpressionSyntax assignment)
                {
                    ProcessAssignment(assignment);
                }
                else if (child is VariableDeclaratorSyntax varDecl && varDecl.Initializer != null)
                {
                    if (TryGetVariable(varDecl, out var declaredInfo))
                        ProcessLocalInitializer(declaredInfo, varDecl.Initializer.Value);
                }
            }
        }

        /// <summary>
        /// 控制流敏感传播（向 ISPC 靠拢：变量默认 varying 语义）。
        /// 标量若在 varying 条件的 if/while 分支体中被赋值 → 提升为 varying，
        /// 否则所有 lane 共享一份标量（uniform），产生错误（C12：j/found 在
        /// varying 条件里被改却判成 uniform，R 全 lane 写同一个值）。
        /// 迭代直到收敛：变量提升为 varying 后，引用它的条件/表达式也变 varying，
        /// 进而可能再提升其他变量。
        /// </summary>
        private void PropagateControlFlowVarying(SyntaxNode node)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var ifStmt in node.DescendantNodes().OfType<IfStatementSyntax>())
                {
                    if (ClassifyExpressionInternal(ifStmt.Condition) < VarKind.Varying)
                        continue;
                    if (PromoteWritesInVaryingCtx(ifStmt.Statement)) changed = true;
                    if (ifStmt.Else != null && PromoteWritesInVaryingCtx(ifStmt.Else.Statement)) changed = true;
                }
                foreach (var forStmt in node.DescendantNodes().OfType<ForStatementSyntax>())
                {
                    if (forStmt.Declaration?.Variables.Count is not > 0
                        || forStmt.Condition is not BinaryExpressionSyntax condition)
                        continue;
                    string counterName = forStmt.Declaration.Variables[0].Identifier.ValueText;
                    ExpressionSyntax bound = condition.Left is IdentifierNameSyntax left
                        && left.Identifier.ValueText == counterName ? condition.Right : condition.Left;
                    if (ClassifyExpressionInternal(bound) >= VarKind.Varying
                        && PromoteWritesInVaryingCtx(forStmt.Statement))
                        changed = true;
                }
                foreach (var whileStmt in node.DescendantNodes().OfType<WhileStatementSyntax>())
                {
                    if (whileStmt.Condition is BinaryExpressionSyntax condition
                        && !condition.IsKind(SyntaxKind.LogicalAndExpression)
                        && !condition.IsKind(SyntaxKind.LogicalOrExpression)
                        && ClassifyExpressionInternal(condition) >= VarKind.Varying
                        && PromoteWritesInVaryingCtx(whileStmt.Statement))
                        changed = true;
                }
                foreach (var doStmt in node.DescendantNodes().OfType<DoStatementSyntax>())
                {
                    if (doStmt.Condition is BinaryExpressionSyntax condition
                        && !condition.IsKind(SyntaxKind.LogicalAndExpression)
                        && !condition.IsKind(SyntaxKind.LogicalOrExpression)
                        && ClassifyExpressionInternal(condition) >= VarKind.Varying
                        && PromoteWritesInVaryingCtx(doStmt.Statement))
                        changed = true;
                }
                foreach (var switchStmt in node.DescendantNodes().OfType<SwitchStatementSyntax>())
                {
                    if (ClassifyExpressionInternal(switchStmt.Expression) < VarKind.Varying)
                        continue;
                    foreach (var section in switchStmt.Sections)
                        if (PromoteWritesInVaryingCtx(section)) changed = true;
                }
                // 不提升 while 循环体里的无条件赋值（如 C11 的 `frames++`）：这类计数器
                //   对所有 lane 同步 +1（事实 uniform），配合 while 条件标量化（uniform 子条件
                //   嵌套 if 里的赋值已由上面的 if 分支处理（C12 的 j/found 正确提升）。
            }
        }

        /// <summary>把语句树里被赋值的变量提升为 varying（在 varying 控制流上下文中）。</summary>
        private bool PromoteWritesInVaryingCtx(SyntaxNode stmt)
        {
            bool changed = false;
            var nodes = stmt.DescendantNodesAndSelf().ToArray();
            var targets = nodes.OfType<AssignmentExpressionSyntax>().Select(a => a.Left)
                .Concat(nodes.OfType<PrefixUnaryExpressionSyntax>()
                    .Where(p => p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression))
                    .Select(p => p.Operand))
                .Concat(nodes.OfType<PostfixUnaryExpressionSyntax>()
                    .Where(p => p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression))
                    .Select(p => p.Operand));
            foreach (var target in targets)
            {
                if (target is not IdentifierNameSyntax targetId
                    || !TryGetVariable(targetId, out var info)) continue;
                if (info.Kind < VarKind.Varying)
                {
                    info.Kind = VarKind.Varying;
                    changed = true;
                }
            }
            return changed;
        }

        private void ProcessLocalInitializer(SimdVariableInfo lhsInfo, ExpressionSyntax initValue)
        {
            VarKind rhsKind = ClassifyExpressionInternal(initValue);
            if (rhsKind > lhsInfo.Kind)
                lhsInfo.Kind = rhsKind;
        }

        private void ProcessAssignment(AssignmentExpressionSyntax assignment)
        {
            if (assignment.Left is not IdentifierNameSyntax lhsIdentifier
                || !TryGetVariable(lhsIdentifier, out var lhsInfo))
                return;

            VarKind rhsKind = ClassifyExpressionInternal(assignment.Right);

            bool isCompound = assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                || assignment.IsKind(SyntaxKind.SubtractAssignmentExpression)
                || assignment.IsKind(SyntaxKind.MultiplyAssignmentExpression);

            if (isCompound)
            {
                // 复合赋值：如果 lhs 是 uniform 但 rhs 是 varying → 提升为 reduction
                if (lhsInfo.Kind == VarKind.Uniform && rhsKind >= VarKind.Varying)
                    lhsInfo.Kind = VarKind.Reduction;
                else if (lhsInfo.Kind < rhsKind)
                    lhsInfo.Kind = rhsKind;
            }
            else
            {
                // 简单赋值：lhs 继承 rhs 的分类
                if (rhsKind > lhsInfo.Kind)
                    lhsInfo.Kind = rhsKind;
            }
        }

        /// <summary>
        /// 检测 if(val &lt; best) { best = val; } 规约模式
        /// </summary>
        private void DetectReductionPatterns(SyntaxNode node)
        {
            foreach (var ifStmt in node.DescendantNodes().OfType<IfStatementSyntax>())
            {
                if (ifStmt.Condition is BinaryExpressionSyntax condition
                    && (condition.IsKind(SyntaxKind.LessThanExpression)
                        || condition.IsKind(SyntaxKind.GreaterThanExpression)))
                {
                    // 检查 true 分支：格式 "best = val" 或 "best = val; idx = i;"
                    var trueBlock = ifStmt.Statement is BlockSyntax blk
                        ? blk.Statements.ToList()
                        : new List<StatementSyntax> { ifStmt.Statement };

                    // 检测 if(left &lt; right) { right = left; ... }
                    // 或 if(right &lt; left) { left = right; ... }
                    foreach (var stmt in trueBlock)
                    {
                        if (stmt is ExpressionStatementSyntax es
                            && es.Expression is AssignmentExpressionSyntax assign)
                        {
                            if (assign.Left is IdentifierNameSyntax targetId
                                && TryGetVariable(targetId, out var targetInfo))
                            {
                                // 模式: if(left &lt; right) { right = left; ... }
                                if (SameVariable(assign.Left, condition.Right)
                                    && SameVariable(assign.Right, condition.Left)
                                    && condition.IsKind(SyntaxKind.LessThanExpression))
                                {
                                    _reductionTargets.Add(targetInfo);
                                }
                                // 模式: if(left &gt; right) { left = right; ... }
                                else if (SameVariable(assign.Left, condition.Left)
                                    && SameVariable(assign.Right, condition.Right)
                                    && condition.IsKind(SyntaxKind.GreaterThanExpression))
                                {
                                    _reductionTargets.Add(targetInfo);
                                }
                            }
                        }
                    }
                }
            }
        }

        private void ApplyReductionMarkers()
        {
            foreach (var target in _reductionTargets)
                if (target.Kind == VarKind.Varying)
                    target.Kind = VarKind.Reduction;
        }

        // 表达式分类

        private VarKind ClassifyExpressionInternal(ExpressionSyntax expr)
        {
            switch (expr)
            {
                case LiteralExpressionSyntax _:
                    return VarKind.Uniform;

                case IdentifierNameSyntax identifier:
                    return ClassifyIdentifier(identifier);

                case MemberAccessExpressionSyntax memberAccess:
                    return ClassifyMemberAccess(memberAccess);

                case ElementAccessExpressionSyntax elementAccess:
                    return ClassifyElementAccess(elementAccess);

                case BinaryExpressionSyntax binary:
                    return ClassifyBinary(binary);

                case InvocationExpressionSyntax invocation:
                    return ClassifyInvocation(invocation);

                case PrefixUnaryExpressionSyntax prefix:
                    return ClassifyExpressionInternal(prefix.Operand);

                case PostfixUnaryExpressionSyntax postfix:
                    return ClassifyExpressionInternal(postfix.Operand);

                case ParenthesizedExpressionSyntax paren:
                    return ClassifyExpressionInternal(paren.Expression);

                case CastExpressionSyntax cast:
                    return ClassifyExpressionInternal(cast.Expression);

                case ConditionalExpressionSyntax ternary:
                    var cond = ClassifyExpressionInternal(ternary.Condition);
                    var whenTrue = ClassifyExpressionInternal(ternary.WhenTrue);
                    var whenFalse = ClassifyExpressionInternal(ternary.WhenFalse);
                    return Max(cond, Max(whenTrue, whenFalse));

                case SwitchExpressionSyntax:
                    return VarKind.Varying;

                case AssignmentExpressionSyntax assign:
                    // 处理链式赋值 a = b = c
                    return ClassifyExpressionInternal(assign.Right);

                case CheckedExpressionSyntax checkedExpr:
                    // `unchecked(x + y)` / `checked(x + y)` — classification flows
                    //   from the inner expression (both are CheckedExpressionSyntax in Roslyn).
                    return ClassifyExpressionInternal(checkedExpr.Expression);

                case ObjectCreationExpressionSyntax creation:
                    // new float2(x, y) —— 任一分量 varying 则整体 varying（否则分量会当成标量构造）。
                    if (creation.ArgumentList == null) return VarKind.Uniform;
                    var creationKind = VarKind.Uniform;
                    foreach (var argument in creation.ArgumentList.Arguments)
                        creationKind = Max(creationKind, ClassifyExpressionInternal(argument.Expression));
                    return creationKind;

                default:
                    return VarKind.Uniform; // 未知表达式保守返回 uniform
            }
        }

        
        private VarKind ClassifyIdentifier(IdentifierNameSyntax identifier)
        {
            if (SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is IFieldSymbol)
                return VarKind.Uniform;
            if (TryGetVariable(identifier, out var info)) return info.Kind;
            return VarKind.Uniform;
        }

private VarKind ClassifyMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            // 处理 float2.x / float2.y
            string memberName = memberAccess.Name.Identifier.Text;

            // 结构体元素的字段读取是标量，不是 varying。
            //   `CpuUnitConfigData cfg = cfgPtr[cfgIdPtr[index]]; cfg.FramesDeath`
            //   （以及同一表达式内的 `cfgPtr[<simd_index>].FramesDeath + 1`）走的是 SIMD 侧
            //   "标量包装 + 结构体字段"路径：翻译出来是 `cfgPtr[...].FramesDeath`，本身无 `.v`。
            //   若这里判成 Varying，EmitElementStore 会按"varying RHS"补 `.v`，
            //   生成 `(... .FramesDeath + 1).v` → clang 报
            //   「member reference base type 'int' is not a structure or union」（MarkDeadJob 实测）。
            if (IsStructElementFieldRead(memberAccess))
                return VarKind.Uniform;

            var exprKind = ClassifyExpressionInternal(memberAccess.Expression);

            // 如果是 .x / .y 成员访问且 source 是 varying，则分量也是 varying
            if ((memberName == "x" || memberName == "y") && exprKind >= VarKind.Varying)
                return VarKind.Varying;

            // 成员方法调用（如 .Length）— 表达式本身是 uniform 或看上下文
            return exprKind;
        }

        /// <summary>
        /// `X_ptr[下标].字段`（或裸指针 `p[下标].字段`）形式的结构体字段读取。
        /// 当 X 是 NativeArray/指针且元素类型不是 float/int 内置标量时，
        /// SIMD 侧把它翻成标量结构体字段读取（不产生 `.v`），故分类为 uniform。
        /// </summary>
        private bool IsStructElementFieldRead(MemberAccessExpressionSyntax memberAccess)
        {
            if (memberAccess.Expression is not ElementAccessExpressionSyntax ea) return false;
            if (ea.Expression is not IdentifierNameSyntax baseId) return false;
            string elem = null;
            if (!TryGetPointerElemCpp(baseId, out elem)) return false;
            return elem != "float" && elem != "int" && elem != "unsigned char" && elem != "signed char"
                && elem != "unsigned int" && elem != "short" && elem != "unsigned short" && elem != "bool";
        }

        private VarKind ClassifyElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            // arr[index] — 如果 arr 是 NativeArray 且 index 是 varying → varying
            var arrKind = ClassifyExpressionInternal(elementAccess.Expression);

            // 索引表达式分类
            VarKind indexKind = VarKind.Uniform;
            if (elementAccess.ArgumentList?.Arguments.Count > 0)
            {
                indexKind = ClassifyExpressionInternal(elementAccess.ArgumentList.Arguments[0].Expression);
            }

            // NativeArray[varying_index] → varying
            if (indexKind >= VarKind.Varying)
                return VarKind.Varying;

            // arr[varying_index] → varying (保守)
            if (arrKind >= VarKind.Varying)
                return VarKind.Varying;

            return VarKind.Uniform;
        }

        private VarKind ClassifyBinary(BinaryExpressionSyntax binary)
            => Max(ClassifyExpressionInternal(binary.Left), ClassifyExpressionInternal(binary.Right));

        private VarKind ClassifyInvocation(InvocationExpressionSyntax invocation)
        {
            var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, invocation) as IMethodSymbol;
            if (symbol == null || (!SimdMathCapabilities.IsEntJoyMath(symbol)
                && !SimdMathCapabilities.IsMapped(symbol)))
                return VarKind.Uniform;

            VarKind kind = VarKind.Uniform;
            foreach (var argument in invocation.ArgumentList.Arguments)
                kind = Max(kind, ClassifyExpressionInternal(argument.Expression));
            return kind;
        }

        private bool SameVariable(ExpressionSyntax left, ExpressionSyntax right)
        {
            if (left is not IdentifierNameSyntax leftId || right is not IdentifierNameSyntax rightId)
                return false;
            if (TryGetVariable(leftId, out var leftInfo) && TryGetVariable(rightId, out var rightInfo)
                && ReferenceEquals(leftInfo, rightInfo))
                return true;
            return false;
        }

        private static VarKind Max(VarKind a, VarKind b)
        {
            return a > b ? a : b;
        }
    }
}
