using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public sealed class SimdStagedChunkWrite
    {
        public SimdStagedChunkWrite(SyntaxNode target, string arrayName, string fieldName, string type,
            string variableName, string maskName, bool isPerLaneStruct = false, string? simdType = null)
        {
            Target = target;
            ArrayName = arrayName;
            FieldName = fieldName;
            Type = type;
            SimdType = simdType ?? type;
            VariableName = variableName;
            MaskName = maskName;
            IsPerLaneStruct = isPerLaneStruct;
        }

        public SyntaxNode Target { get; }
        public string ArrayName { get; }
        public string FieldName { get; }
        public string Type { get; }
        public string SimdType { get; }
        public string VariableName { get; }
        public string MaskName { get; }
        public bool IsPerLaneStruct { get; }
    }

    /// <summary>
    /// 从 C# 语法树生成 SIMD 值与活动掩码，按 uniform/varying 分类选择标量或向量操作。
    /// 本文件负责生成状态、语句分派及 lane 退出；分支、局部变量、循环与表达式各自位于对应 partial 文件。
    /// </summary>
    public partial class SimdControlFlowGenerator
    {
        private static string VectorVariableName(string name)
            => "v_" + name;

        private string ArrayData(string name) => _varAnalyzer.IsPointerName(name)
            ? name
            : _useNativeArrayViews ? NativeArrayViewAccess.Data(name) : name + "_ptr";
        private string ArrayLength(string name)
        {
            if (_varAnalyzer.TryGetPointerSourceName(name, out var sourceName)) name = sourceName;
            return _useNativeArrayViews ? NativeArrayViewAccess.Length(name) : name + "_length";
        }

        private readonly StringBuilder _builder = new();
        private int _indent;

        private readonly SemanticModel _semanticModel;
        private readonly INamedTypeSymbol _jobStruct;
        private readonly Dictionary<string, SimdVariableInfo> _variables;
        private readonly Dictionary<ISymbol, SimdVariableInfo> _variableSymbols =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, string> _patternVariableExpressions =
            new(SymbolEqualityComparer.Default);
        private readonly SimdVariableAnalyzer _varAnalyzer;
        private readonly string _indexParamName;
        private readonly string _simdIndexVar; // "v_i" — the SIMD index variable from outer loop
        private readonly bool _useFastMath;
        private readonly NativeTranspiler.SimdMathPrecision _simdMathPrecision;
        private readonly bool _useNativeArrayViews;
        private readonly bool _rejectUnsupportedCalls;

        // Mask management
        private SimdMask _currentMask = SimdMask.AllTrue;
        private int _maskCounter;
        private int _labelCounter;
        private bool _isUniformScalarLoop;
        // For-loop induction variables (skip in GenerateVariableDeclarations)
        private readonly HashSet<ISymbol> _forLoopVars = new(SymbolEqualityComparer.Default);
        // Induction variables from uniform-bound reduction loops (for broadcast optimization)
        private readonly HashSet<ISymbol> _uniformLoopVars = new(SymbolEqualityComparer.Default);
        // 展开期常量：循环声明符号 → 本次迭代的字面值（连续下标判定用）
        private readonly Dictionary<ISymbol, int> _uniformIterationConstants =
            new(SymbolEqualityComparer.Default);
        // 生成物里已是标量的名字（标量局部 / uniform 形参），连续下标判定用
        private readonly HashSet<ISymbol> _scalarUniformSymbols = new(SymbolEqualityComparer.Default);

        // Loop tracking (for break/continue)
        private struct LoopFrame
        {
            public SimdMask TrackerVar;     // simd_tracker variable name
            public SimdMask IterActiveVar;  // iter_active variable name
            public string ExitLabel;      // goto label for break
            public string ContinueLabel;  // goto label for continue
            public SimdMask BodyMaskVar;    // 循环体当前 mask 变量（break 需窄化它，见 GenerateBreakStatement）
        }
        private readonly Stack<LoopFrame> _loopStack = new();
        private struct SwitchFrame
        {
            public string ExitLabel;
            public string BreakMaskVar;
            public int LoopDepthAtPush;
        }
        private readonly Stack<SwitchFrame> _switchStack = new();

        private void EnsureNamedCurrentMask()
        {
            if (_currentMask.IsNamedVar || _currentMask.IsAllTrue || _currentMask.IsEmpty) return;
            string name = $"__current_mask_{_maskCounter++}";
            AppendLine($"simd_mask {name} = {_currentMask};");
            _currentMask = name;
        }

        // Varying reduction loop context for inner-loop gather optimization
        private bool _inVaryingReductionLoop;
        private string? _hoistedSafeMaxVar;
        private string? _hoistedSafeMaxExpr;
        // Variable tracking for per-lane region transitions (save/merge)
        // Track which varying locals have had their type declaration emitted (for scope narrowing)
        private readonly HashSet<SimdVariableInfo> _varDeclEmitted = new();
        // Hoisted uniform broadcasts: (field symbol, component) → hoisted variable name
        private readonly Dictionary<(IFieldSymbol Field, char Component), string> _uniformHoistMap = new();
        // Pending broadcast declaration lines emitted in deterministic order.
        private readonly List<string> _uniformHoistPending = new();
        // Batch offset variable ("si" for batch entry, "0" for standalone IJob/static)
        private readonly string _batchOffsetVar;
        // NativeArray parameter names → elemCppType (for static methods without job struct)
        private readonly IReadOnlyDictionary<ISymbol, string> _nativeArrayParams;
        // Batch loop variable name (e.g. "si") for contiguous access optimization
        private readonly string _batchLoopVar;
        // Track goto targets for dead label elimination (suppress labels in hot paths)
        private readonly HashSet<string> _gotoTargets = new();
        // Per-batch return mask: when a lane executes `return` (exit-Execute for that lane),
        //   we record it here and kill it from active. After the body, only lanes NOT in
        //   this mask get the "default" store (e.g. R[i] = 777 after a search loop).
        //   Avoids the old bug: one lane hits return → goto __simd_exit → all lanes skip
        //   the default store → non-returning lanes output 0 instead of 777 (EC5/FZ4 E7).
        private SimdMask _returnedMaskVar = SimdMask.Empty;
        private string _bodyContinueMaskVar = "";
        private readonly bool _chunkPrefixTermination;
        private readonly IReadOnlyList<SimdStagedChunkWrite>? _stagedChunkWrites;
        internal string ReturnedMaskVariable => _returnedMaskVar.Text ?? "";
        // Struct varying locals: localName → (arrayName, elemCppType, indexExpr, varyingIndex)
        // These are struct-typed locals initialized from array[idx] where array is a struct-typed NativeArray.
        // decomposed into field-level gather/scatter at code-gen time (ISPC-style).
        private readonly Dictionary<ILocalSymbol, (string arrName, string elemCppType, string indexExpr, bool varyingIndex)> _structVaryingLocals =
            new(SymbolEqualityComparer.Default);

        // 指针符号 → 元素 C++ 类型：不再在本类拷贝一份，直接用 SimdVariableAnalyzer 的
        // LocalPointerElemCpp / ParamPointerElemCpp（同一份数据，避免"两个真相"）。
        //   源生成器里 SemanticModel 对局部符号不可靠（框架既有代码同样只用名字/`_jobStruct.GetMembers`），
        //   因此判据仍然只依赖分析器按语法收集的这份表，否则
        //   `int* hpPtr = (int*)HP.GetUnsafePtr();` 会被当成 NativeArray 字段而生成 `hpPtr_ptr`。

        /// <summary>
        /// <c>batchOffsetVar</c> 的哨兵值："没有可知的批循环偏移"（单 `IJob` 路径：用户的循环
        /// 起点不属于生成器可知的批循环）。此时不允许发"假定索引相对基址连续"的无掩码向量 store
        /// （见 <c>SimdExpressionTranslator.EmitElementStore</c> 的 NT-01 判定）。
        /// </summary>
        public const string UnknownBatchOffset = "0";

        public SimdControlFlowGenerator(
            SemanticModel semanticModel,
            INamedTypeSymbol jobStruct,
            Dictionary<string, SimdVariableInfo> variables,
            SimdVariableAnalyzer varAnalyzer,
            string indexParamName,
            string simdIndexVar = "v_i",
            bool useFastMath = false,
            string batchOffsetVar = "si",
            NativeTranspiler.SimdMathPrecision simdMathPrecision = NativeTranspiler.SimdMathPrecision.IEEE,
            IReadOnlyDictionary<ISymbol, string>? nativeArrayParams = null,
            string batchLoopVar = "",
            bool useNativeArrayViews = false,
            bool rejectUnsupportedCalls = false,
            bool chunkPrefixTermination = false,
            IReadOnlyList<SimdStagedChunkWrite>? stagedChunkWrites = null)
        {
            _semanticModel = semanticModel;
            _jobStruct = jobStruct;
            _variables = variables;
            foreach (var info in variables.Values)
                if (info.Symbol is { } symbol) _variableSymbols[symbol] = info;
            _varAnalyzer = varAnalyzer;
            _indexParamName = indexParamName;
            _simdIndexVar = simdIndexVar;
            _useFastMath = useFastMath;
            _simdMathPrecision = simdMathPrecision;
            _batchOffsetVar = batchOffsetVar;
            _nativeArrayParams = nativeArrayParams ?? new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            _batchLoopVar = batchLoopVar;
            _useNativeArrayViews = useNativeArrayViews;
            _rejectUnsupportedCalls = rejectUnsupportedCalls;
            _chunkPrefixTermination = chunkPrefixTermination;
            _stagedChunkWrites = stagedChunkWrites;

        }

        // Entry Point

        /// <summary>
        /// 从 Execute 方法体生成 SIMD C++ 代码。
        /// uniform 循环共享计数器；varying 循环使用逐 lane 活动掩码。
        /// </summary>
        public string Generate(BlockSyntax body)
        {
            _builder.Clear();
            PrescanTree(body);

            // IJob 的 Execute() 没有索引形参：整个实体体就是"整批标量循环"，per-lane 分组没有意义
            //   （si 无处可去，还会把体里自己的循环变量改名）。整段走标量翻译。
            // P0 兜底：体内出现「无法向量化」的调用（原子操作/取引用/用户静态辅助函数被喂 varying 实参）
            if (string.IsNullOrEmpty(_indexParamName)
                || SimdVectorizability.HasNonVectorizableCall(body, _varAnalyzer, out _, _stagedChunkWrites))
            {
                GeneratePerLaneFullBody(SourceSyntax.Original(_semanticModel, body) as BlockSyntax ?? body);
            }
            else {
                _returnedMaskVar = SimdMask.Empty;
                _bodyContinueMaskVar = "";
                if (body.DescendantNodes().OfType<ReturnStatementSyntax>().Any())
                {
                    _returnedMaskVar = $"__finished_lanes_{_labelCounter++}";
                    AppendLine($"simd_mask {_returnedMaskVar} = simd_mask::from_bool(false);");
                }
                if (HasContinueTargetingEnclosingLoop(body))
                {
                    _bodyContinueMaskVar = $"__iteration_continue_lanes_{_labelCounter++}";
                    AppendLine($"simd_mask {_bodyContinueMaskVar} = simd_mask::from_bool(false);");
                }
                GenerateVariableDeclarations();
                // Pre-scan and emit hoisted uniform broadcasts (GridDimensions.x/y etc.)
                PreScanUniformHoists(body);
                EmitUniformHoistPrologue();
                if (_stagedChunkWrites is { Count: > 0 } stagedWrites)
                {
                    foreach (var staged in stagedWrites)
                    {
                        if (staged.IsPerLaneStruct)
                        {
                            AppendLine($"{staged.Type} {staged.VariableName}[NSIMD_WIDTH];");
                            AppendLine($"simd_mask {staged.MaskName} = simd_mask::from_bool(false);");
                            continue;
                        }
                        string init = staged.SimdType == "float"
                            ? "simd_value<float>(0.0f)"
                            : staged.SimdType == "double"
                                ? "simd_value<double>(0.0)"
                            : $"simd_value<{staged.SimdType}>(0)";
                        AppendLine($"simd_value<{staged.SimdType}> {staged.VariableName} = {init};");
                        AppendLine($"simd_mask {staged.MaskName} = simd_mask::from_bool(false);");
                    }
                }
                GenerateBlock(body, skipBraces: true);
                if (_stagedChunkWrites is { Count: > 0 } stagedWritesCommit)
                {
                    string returned = _returnedMaskVar.IsEmpty ? "simd_mask::from_bool(false)" : _returnedMaskVar.Text;
                    AppendLine($"simd_mask __autosimd_staged_commit_mask = (~{returned}) | EntJoy::Simd::prefix_through_first_return({returned});");
                    foreach (var staged in stagedWritesCommit)
                    {
                        AppendLine("for (int __autosimd_stage_lane = 0; __autosimd_stage_lane < g_simdWidthInt; ++__autosimd_stage_lane)");
                        AppendLine("{");
                        AppendLine($"    if (__autosimd_staged_commit_mask.test(__autosimd_stage_lane) && {staged.MaskName}.test(__autosimd_stage_lane))");
                        string target = $"{ArrayData(staged.ArrayName)}[{LaneAt(_simdIndexVar, "__autosimd_stage_lane")}]";
                        if (!string.IsNullOrEmpty(staged.FieldName))
                            target += $".{staged.FieldName}";
                        string value = staged.IsPerLaneStruct
                            ? $"{staged.VariableName}[__autosimd_stage_lane]"
                            : $"{staged.VariableName}.lane(__autosimd_stage_lane)";
                        AppendLine($"        {target} = {value};");
                        AppendLine("}");
                    }
                }
            }

            return _builder.ToString();
        }

        /// <summary>
        /// 单语句版本：用于把"整个方法体就是一个数据循环"的循环体摊到 SIMD 链路上。
        /// 预扫描用该语句（及其父节点）做范围，发射只针对这一条语句。
        /// 含 return 或不可向量化调用时返回 null，调用方退回标量翻译。
        /// </summary>
        public string Generate(StatementSyntax statement,
            IReadOnlyList<SimdStagedChunkWrite>? stagedChunkWrites = null)
        {
            bool hasReturns = statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any();
            if (hasReturns && !_chunkPrefixTermination)
                return null;
            if (SimdVectorizability.HasNonVectorizableCall(statement, _varAnalyzer, out _, stagedChunkWrites))
                return null;

            _builder.Clear();
            PrescanTree(statement);
            _returnedMaskVar = SimdMask.Empty;
            _bodyContinueMaskVar = "";
            if (hasReturns)
            {
                _returnedMaskVar = $"__finished_lanes_{_labelCounter++}";
                AppendLine($"simd_mask {_returnedMaskVar} = simd_mask::from_bool(false);");
            }
            if (HasContinueTargetingEnclosingLoop(statement))
            {
                _bodyContinueMaskVar = $"__iteration_continue_lanes_{_labelCounter++}";
                AppendLine($"simd_mask {_bodyContinueMaskVar} = simd_mask::from_bool(false);");
            }
            GenerateVariableDeclarations();
            PreScanUniformHoists(statement);
            EmitUniformHoistPrologue();
            if (stagedChunkWrites is { Count: > 0 } stagedWrites)
            {
                foreach (var staged in stagedWrites)
                {
                    if (staged.IsPerLaneStruct)
                    {
                        AppendLine($"{staged.Type} {staged.VariableName}[NSIMD_WIDTH];");
                        AppendLine($"simd_mask {staged.MaskName} = simd_mask::from_bool(false);");
                        continue;
                    }
                    string init = staged.SimdType == "float"
                        ? "simd_value<float>(0.0f)"
                        : staged.SimdType == "double"
                            ? "simd_value<double>(0.0)"
                            : $"simd_value<{staged.SimdType}>(0)";
                    AppendLine($"simd_value<{staged.SimdType}> {staged.VariableName} = {init};");
                    AppendLine($"simd_mask {staged.MaskName} = simd_mask::from_bool(false);");
                }
            }
            GenerateStatement(statement);
            if (stagedChunkWrites is { Count: > 0 } stagedWritesCommit)
            {
                string returned = _returnedMaskVar.IsEmpty
                    ? "simd_mask::from_bool(false)" : _returnedMaskVar.Text;
                AppendLine($"simd_mask __autosimd_staged_commit_mask = (~{returned}) | EntJoy::Simd::prefix_through_first_return({returned});");
                foreach (var staged in stagedWritesCommit)
                {
                    AppendLine("for (int __autosimd_stage_lane = 0; __autosimd_stage_lane < g_simdWidthInt; ++__autosimd_stage_lane)");
                    AppendLine("{");
                    AppendLine($"    if (__autosimd_staged_commit_mask.test(__autosimd_stage_lane) && {staged.MaskName}.test(__autosimd_stage_lane))");
                    string target = $"{ArrayData(staged.ArrayName)}[{LaneAt(_simdIndexVar, "__autosimd_stage_lane")}]";
                    if (!string.IsNullOrEmpty(staged.FieldName))
                        target += $".{staged.FieldName}";
                    string value = staged.IsPerLaneStruct
                        ? $"{staged.VariableName}[__autosimd_stage_lane]"
                        : $"{staged.VariableName}.lane(__autosimd_stage_lane)";
                    AppendLine($"        {target} = {value};");
                    AppendLine("}");
                }
            }
            return _builder.ToString();
        }

        private bool _nextLineIsInlineLaneLoop;

        private void AppendInlineLaneLoopLine(string loopLine)
        {
            _nextLineIsInlineLaneLoop = true;
            AppendLine(loopLine);
        }

        private static string FormatInlineLaneLoopLine(string line)
        {
            line = line.TrimEnd('\r');
            int indent = line.Length - line.TrimStart(' ').Length;
            int parens = 0;
            bool startedLine = false;
            var blockBraces = new Stack<bool>();
            var result = new StringBuilder();

            void NewLine()
            {
                result.Append('\n');
                startedLine = false;
            }
            void EnsureIndent()
            {
                if (startedLine) return;
                result.Append(' ', indent);
                startedLine = true;
            }

            for (int i = indent; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"' || c == '\'')
                {
                    char quote = c;
                    EnsureIndent();
                    result.Append(c);
                    for (++i; i < line.Length; i++)
                    {
                        result.Append(line[i]);
                        if (line[i] == '\\' && i + 1 < line.Length) result.Append(line[++i]);
                        else if (line[i] == quote) break;
                    }
                    continue;
                }
                if (c == '(') { EnsureIndent(); result.Append(c); parens++; continue; }
                if (c == ')') { EnsureIndent(); result.Append(c); parens--; continue; }
                if (c == '{')
                {
                    char previous = i > 0 ? line[i - 1] : '\0';
                    bool isBlock = parens == 0 && (previous == ')' || previous == '{' || char.IsWhiteSpace(previous) || previous == '\0');
                    blockBraces.Push(isBlock);
                    if (!isBlock) { EnsureIndent(); result.Append(c); continue; }
                    EnsureIndent();
                    if (startedLine && result.Length > 0 && result[result.Length - 1] != '{' && !char.IsWhiteSpace(result[result.Length - 1]))
                        result.Append(' ');
                    result.Append(c);
                    NewLine();
                    indent += 4;
                    continue;
                }
                if (c == '}')
                {
                    bool isBlock = blockBraces.Count > 0 && blockBraces.Pop();
                    if (!isBlock) { EnsureIndent(); result.Append(c); continue; }
                    if (startedLine) NewLine();
                    indent -= 4;
                    EnsureIndent();
                    result.Append(c);
                    continue;
                }
                if (c == ';' && parens == 0)
                {
                    EnsureIndent();
                    result.Append(c);
                    NewLine();
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (startedLine) result.Append(c);
                    continue;
                }
                EnsureIndent();
                result.Append(c);
            }
            return result.ToString().TrimEnd('\n');
        }

        /// <summary>生成前的公共扫描：for 循环变量登记 + gather 钳制变量登记。</summary>
        private void PrescanTree(SyntaxNode body)
        {
            _forLoopVars.Clear();
            foreach (var fs in body.DescendantNodesAndSelf().OfType<ForStatementSyntax>())
                if (fs.Declaration != null)
                    foreach (var v in fs.Declaration.Variables)
                        if (SourceSyntax.Original(_semanticModel, v) is VariableDeclaratorSyntax source
                            && _semanticModel.GetDeclaredSymbol(source) is { } symbol)
                            _forLoopVars.Add(symbol);

        }

        private ISymbol? DeclaredForVariable(ForStatementSyntax loop)
        {
            if (loop.Declaration?.Variables.Count is not > 0) return null;
            var declarator = loop.Declaration.Variables[0];
            return SourceSyntax.Original(_semanticModel, declarator) is VariableDeclaratorSyntax source
                ? _semanticModel.GetDeclaredSymbol(source) : null;
        }

        /// <summary>
        /// 检测 for 循环体是否 DIRECT 包含 reduction 模式（if(val &lt; best) { best = val; ... }）。
        /// 只考虑直接体中的 if，排除嵌套循环体内的 if。
        /// </summary>
        private bool IsReductionLoop(ForStatementSyntax stmt)
        {
            var body = stmt.Statement;
            foreach (var ifStmt in body.DescendantNodes().OfType<IfStatementSyntax>())
            {
                var closestFor = ifStmt.Ancestors().OfType<ForStatementSyntax>().FirstOrDefault();
                if (closestFor != stmt) continue;
                if (ifStmt.Condition is BinaryExpressionSyntax bin &&
                    (bin.IsKind(SyntaxKind.LessThanExpression) ||
                     bin.IsKind(SyntaxKind.GreaterThanExpression) ||
                     bin.IsKind(SyntaxKind.LessThanOrEqualExpression)))
                {
                    var trueBlock = ifStmt.Statement is BlockSyntax tb
                        ? tb.Statements.AsEnumerable()
                        : (IEnumerable<StatementSyntax>)new[] { ifStmt.Statement };
                    if (trueBlock.Any(s => s is ExpressionStatementSyntax es
                        && es.Expression is AssignmentExpressionSyntax))
                    {
                        bool accessesArray = body.DescendantNodes()
                            .OfType<ElementAccessExpressionSyntax>()
                            .Any(ea => ea.ArgumentList?.Arguments.Count > 0);
                        if (accessesArray) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 生成 per-lane 全 body 版本 (ISPC foreach 风格)。
        /// 当 mask=all_true 时生成简约代码匹配参考 73549457 的 0.6ms。
        /// </summary>
        /// <summary>
        /// For varying-bound loops: pure scalar code matching remainder loop perf (~0.75ms).
        /// No SIMD gather — just for(lane) + direct NativeArray reads.
        /// </summary>
        private void GeneratePerLaneFullBody(BlockSyntax body)
        {
            var scalarTranslator = new CppBatchStatementTranslator(
                _semanticModel, _jobStruct, _indexParamName, _indexParamName,
                _useFastMath);
            scalarTranslator.LowerVoidReturns("break;", markNestedAsUnsupported: true);
            string scalarBody = scalarTranslator.Translate(body);

            bool hasReturn = body.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Any(statement => statement.Expression == null);

            // NT-04：`Execute()`（IJob，无索引形参）根本没有 lane 可分 —— 索引形参名是空的，
            //   包 lane 循环只会把整段 body 跑 g_simdWidthInt 次（AVX2 ×8）且 lane 变量是个死变量。
            //   与 Generate() 里那句注释一致："整段走标量翻译"。此时 `return;` 保持原样
            //   （IJob 一次调用 ⇒ 退出整个 job，与 C# 语义一致）。
            if (string.IsNullOrEmpty(_indexParamName))
            {
                foreach (var line in scalarBody.Split('\n'))
                    if (!string.IsNullOrWhiteSpace(line))
                        AppendLine(line.TrimEnd());
                return;
            }

            // `return;` 已在翻译时降级为仅退出当前 lane；嵌套循环形态翻译为构建期拒绝标记。

            AppendLine("for (int __ej_lane = 0; __ej_lane < g_simdWidthInt; __ej_lane++)");
            AppendLine("{");
            _indent++;
            AppendLine($"int {_indexParamName} = si + __ej_lane;");
            if (hasReturn) { AppendLine("do {"); _indent++; }

            foreach (var line in scalarBody.Split('\n'))
                if (!string.IsNullOrWhiteSpace(line))
                    AppendLine(line.TrimEnd());

            if (hasReturn) { _indent--; AppendLine("} while(false);"); }
            _indent--;
            AppendLine("}");
        }

        // Statement Generators

        private void GenerateStatement(StatementSyntax stmt)
        {
            switch (stmt)
            {
                case BlockSyntax block:
                    GenerateBlock(block, skipBraces: false);
                    break;

                case LocalDeclarationStatementSyntax localDecl:
                    GenerateLocalDeclaration(localDecl);
                    break;

                case ForStatementSyntax forStmt:
                    GenerateForStatement(forStmt);
                    break;

                case WhileStatementSyntax whileStmt:
                    GenerateWhileStatement(whileStmt);
                    break;

                case DoStatementSyntax doStmt:
                    GenerateDoStatement(doStmt);
                    break;

                case IfStatementSyntax ifStmt:
                    GenerateIfStatement(ifStmt);
                    break;

                case SwitchStatementSyntax switchStmt:
                    GenerateSwitchStatement(switchStmt);
                    break;

                case ExpressionStatementSyntax exprStmt:
                    GenerateExpressionStatement(exprStmt);
                    break;

                case ReturnStatementSyntax returnStmt:
                    GenerateReturnStatement(returnStmt);
                    break;

                case BreakStatementSyntax _:
                    GenerateBreakStatement();
                    break;

                case ContinueStatementSyntax _:
                    GenerateContinueStatement();
                    break;

                case EmptyStatementSyntax _:
                    AppendLine(";");
                    break;

                default:
                    // 静默丢弃 SIMD 语句 = 编译通过但算错；改写唯一标记，由构建期扫描拦下。
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_{stmt.Kind()}");
                    break;
            }
        }


        /// <summary>
        /// 生成代码块
        /// </summary>
        private void GenerateBlock(BlockSyntax block, bool skipBraces)
        {
            if (!skipBraces)
            {
                AppendLine("{");
                _indent++;
            }

            foreach (var stmt in block.Statements)
                GenerateStatement(stmt);

            if (!skipBraces)
            {
                _indent--;
                AppendLine("}");
            }
        }

        /// <summary>
        /// 查找 varying reduction 循环中的主 gather 数组，用于 broadcast len-1 提升
        /// </summary>
        private string? FindSortedLengthVar(ForStatementSyntax stmt)
        {
            foreach (var elem in stmt.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (elem.Expression is IdentifierNameSyntax arrId &&
                    elem.ArgumentList?.Arguments.Count > 0)
                {
                    string arrName = arrId.Identifier.Text;
                    var idxExpr = elem.ArgumentList.Arguments[0].Expression;
                    VarKind idxKind = _varAnalyzer.ClassifyExpression(idxExpr);
                    if (idxKind >= VarKind.Varying)
                    {
                        _hoistedSafeMaxExpr = ArrayData(arrName);
                        return ArrayLength(arrName);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 检查语句中是否包含会翻译为 goto 的控制流（break/continue/return）。
        /// 如果为 false，则 if-body 只包含 blend/赋值操作，any_true() 守卫是冗余的。
        /// 不产生 goto → 不计入守卫判定（分支收敛：C12 条件1 消除 if 分支）。
        /// </summary>
        private static bool HasControlFlowGoto(SyntaxNode node, bool maskContinue)
        {
            foreach (var child in node.DescendantNodesAndSelf())
            {
                if (child is BreakStatementSyntax or ReturnStatementSyntax)
                    return true;
                if (child is ContinueStatementSyntax && !maskContinue)
                    return true;
            }
            return false;
        }

        // Loop Generators
        // (For / While / Do / Unroll / Reduction loop generators moved to
        // SimdLoopGenerator.cs partial)

        // Break / Continue / Return

        private void GenerateBreakStatement()
        {
            if (_switchStack.Count > 0 && _switchStack.Peek().LoopDepthAtPush == _loopStack.Count)
            {
                var switchFrame = _switchStack.Peek();
                if (switchFrame.BreakMaskVar.Length != 0)
                {
                    string current = _currentMask.Text ?? SimdMask.AllTrueText;
                    string remainder = $"__switch_not_broken_{_maskCounter++}";
                    AppendLine($"{switchFrame.BreakMaskVar} = {switchFrame.BreakMaskVar} | ({current});");
                    AppendLine($"simd_mask {remainder} = ({current}) & ~{switchFrame.BreakMaskVar};");
                    _currentMask = SimdMask.Of(remainder);
                }
                else
                {
                    _gotoTargets.Add(switchFrame.ExitLabel);
                    AppendLine($"goto {switchFrame.ExitLabel};");
                }
                return;
            }
            if (_loopStack.Count == 0)
            {
                AppendLine("// break outside loop — ignoring in SIMD context");
                return;
            }
            var frame = _loopStack.Peek();
            _gotoTargets.Add(frame.ExitLabel);
            if (frame.TrackerVar.IsEmpty)
            {
                // Uniform scalar for-loop: all lanes share the loop counter, so a
                // break is a plain goto to the exit label (no per-lane tracker to kill).
                // The old code emitted "<empty> = <empty> & ~<empty>;" here.
                AppendLine($"goto {frame.ExitLabel};");
            }
            else if (frame.IterActiveVar.IsEmpty)
            {
                // Uniform-count loop with a per-lane (varying) break condition:
                // kill the matching lanes from the tracker; only when NO lane is left
                // active do we exit the loop. Otherwise unmatched lanes must keep
                // iterating (e.g. "find first j where A>50; break").
                AppendLine($"{frame.TrackerVar} = {frame.TrackerVar} & ~{_currentMask};");
                AppendLine($"if (!({frame.TrackerVar}).any_true()) {{ goto {frame.ExitLabel}; }}");
            }
            else
            {
                // While-true / do-while 循环（有 tracker 与 body mask）：varying break。
                // mask（BodyMaskVar），使后续语句跳过已 break 的 lane；仅当所有 lane 都退出才
                // 触发即整组退出。
                AppendLine($"{frame.TrackerVar} = {frame.TrackerVar} & ~{_currentMask};");
                if (!frame.BodyMaskVar.IsEmpty)
                    AppendLine($"{frame.BodyMaskVar} = {frame.BodyMaskVar} & ~{_currentMask};");
                // 分支收敛：删除「tracker 空则立即 goto exit」——tracker 被清空后
                //   下一轮循环头（`wm = wcond & tracker; if (!wm.any_true()) break`）自然退出，
                //   语义等价（空 mask 的 blend 无副作用），省每轮 1 次 any_true + 1 分支。
            }
        }

        private void GenerateContinueStatement()
        {
            if (_loopStack.Count == 0)
            {
                if (_bodyContinueMaskVar.Length != 0)
                {
                    string current = _currentMask.Text ?? SimdMask.AllTrueText;
                    string remainder = $"__after_continue_lanes_{_maskCounter++}";
                    AppendLine($"{_bodyContinueMaskVar} = {_bodyContinueMaskVar} | ({current});");
                    AppendLine($"simd_mask {remainder} = ({current}) & ~{_bodyContinueMaskVar};");
                    _currentMask = SimdMask.Of(remainder);
                    return;
                }
                AppendLine("// continue outside loop — ignoring");
                return;
            }
            var frame = _loopStack.Peek();
            _gotoTargets.Add(frame.ContinueLabel);
            // Docs-style scalar for loop: mask already narrowed by if-body's early exit.
            //   The `if(!active.any_true()) continue;` is emitted inline by GenerateIfStatement.
            //   We just emit the goto for the loop frame (used by tracker-based while-true loops).
            if (frame.TrackerVar.IsEmpty)
            {
                // No tracker → scalar for loop → goto is actually a real C++ continue target
                // The goto is inside an `any_true()` guard, so it's fine
                AppendLine($"goto {frame.ContinueLabel};");
            }
            else
            {
                // While-true mask loop：continue 只跳过本次迭代剩余语句，lane 仍保留在
                // 循环中（下一轮继续）。不能剔除 tracker——那是 break 的语义；否则命中
                // continue 的 lane 会被永久移出循环，后续迭代不再参与（C12）。
                // 分支收敛：不再 goto——改为从循环体 mask（BodyMaskVar）排除
                //   continue lane，后续语句照常执行但 mask 为空（无副作用），消除每轮 1 次
                //   any_true + 1 分支（C12：3 any_true/4 分支 → 2/2，对齐 ISPC）。
                //   continue 语句体（如 j+=1）已在 if 块内以 blend 形式执行完毕。
                if (frame.BodyMaskVar.IsEmpty)
                {
                    // 没有 body mask 的 tracker 循环：只能整组跳到 continue 标签。
                    AppendLine($"goto {frame.ContinueLabel};");
                    return;
                }
                AppendLine($"{frame.BodyMaskVar} = {frame.BodyMaskVar} & ~{_currentMask};");
                _currentMask = frame.BodyMaskVar;
            }
        }

        private static bool HasContinueTargetingEnclosingLoop(SyntaxNode body)
        {
            foreach (var continueStatement in body.DescendantNodesAndSelf().OfType<ContinueStatementSyntax>())
            {
                bool hasInnerLoop = false;
                for (var ancestor = continueStatement.Parent;
                    ancestor != null && !ReferenceEquals(ancestor, body);
                    ancestor = ancestor.Parent)
                {
                    if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                        or CommonForEachStatementSyntax)
                    {
                        hasInnerLoop = true;
                        break;
                    }
                }
                if (!hasInnerLoop) return true;
            }
            return false;
        }

        private void GenerateReturnStatement(ReturnStatementSyntax stmt)
        {
            if (!_returnedMaskVar.IsEmpty)
            {
                EnsureNamedCurrentMask();
                // mark this lane as returned and kill from active mask.
                string returned = _chunkPrefixTermination
                    ? $"EntJoy::Simd::prefix_through_first({_currentMask})"
                    : _currentMask;
                AppendLine($"{_returnedMaskVar} = {_returnedMaskVar} | {returned};");
                AppendLine($"{_currentMask} = {_currentMask} & ~{_returnedMaskVar};");
            }
            else
            {
                AppendLine("goto __simd_exit;");
            }
        }

        // Expression Statement

        private void GenerateExpressionStatement(ExpressionStatementSyntax stmt)
        {
            string expr = TranslateExpression(stmt.Expression);
            if (!string.IsNullOrEmpty(expr))
            {
                expr = expr.TrimEnd();
                expr = expr.TrimEnd();
                if (expr.Length == 0 || expr[expr.Length - 1] != ';') expr += ";";
                AppendLine(expr);
            }
        }

        // Expression Translation (core)
        // (Expression translation methods — TranslateExpression / TranslateMath* /
        // SimdExpressionTranslator.cs partial)

        // Utilities

        private BlockSyntax EnsureBlock(StatementSyntax stmt)
        {
            return stmt is BlockSyntax block ? block
                : SyntaxFactory.Block(stmt.SyntaxTree == _semanticModel.SyntaxTree ? SourceSyntax.Annotate(stmt) : stmt);
        }

        private void AppendLine(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                _builder.AppendLine();
                return;
            }
            if (_nextLineIsInlineLaneLoop)
            {
                _nextLineIsInlineLaneLoop = false;
                _builder.AppendLine(FormatInlineLaneLoopLine(new string(' ', _indent * 4) + text));
                return;
            }
            _builder.Append(' ', _indent * 4);
            _builder.AppendLine(text);
        }

    }
}
