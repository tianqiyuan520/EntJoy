using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public sealed class IspcChunkStatementTranslator : IspcStatementTranslator
    {
        private readonly HashSet<ISymbol> _chunkNativeArraySymbols =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, string> _chunkNativeArrayLengthAliases =
            new(SymbolEqualityComparer.Default);
        private readonly string? _foreachStartName;
        private readonly string? _foreachEndName;

        /// <summary>本次翻译发过串行循环：调用方要在函数体首部补 `if (programIndex != 0) return;`。</summary>
        public bool UsesSerialChunkLoop { get; private set; }

        public IspcChunkStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct, bool useUniformVars = false)
            : base(semanticModel, jobStruct, useUniformVars)
        {
        }

        public IspcChunkStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct, string foreachStartName, string foreachEndName, bool useUniformVars = false)
            : base(semanticModel, jobStruct, useUniformVars)
        {
            _foreachStartName = foreachStartName;
            _foreachEndName = foreachEndName;
        }

        protected override void TranslateLocalDeclaration(LocalDeclarationStatementSyntax declaration)
        {
            if (declaration.Declaration.Variables.All(variable => IsChunkNativeArrayInitializer(variable.Initializer?.Value)))
            {
                foreach (var variable in declaration.Declaration.Variables)
                {
                    if (_semanticModel.GetDeclaredSymbol(variable) is { } symbol)
                        _chunkNativeArraySymbols.Add(symbol);
                }
                return;
            }
            foreach (var variable in declaration.Declaration.Variables)
                if (TryGetChunkNativeArrayLengthAlias(variable.Initializer?.Value, out var array)
                    && CanDeclareUniformLocal(declaration, variable)
                    && _semanticModel.GetDeclaredSymbol(variable) is { } aliasSymbol)
                    _chunkNativeArrayLengthAliases[aliasSymbol] = array;
            base.TranslateLocalDeclaration(declaration);
        }

        protected override bool IsUniformArrayReceiver(IdentifierNameSyntax array)
            => IsChunkNativeArray(array) || base.IsUniformArrayReceiver(array);

        protected override void TranslateForStatement(ForStatementSyntax forStmt)
        {
            if (TryTranslateChunkArrayForEach(forStmt))
            {
                return;
            }
            if (!_insideForeach && UsesChunkView(forStmt))
            {
                AppendIndent();
                _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_ChunkLoopRequiresEntityLengthBound");
                return;
            }

            base.TranslateForStatement(forStmt);
        }

        /// <summary>把下标表达式解析成「循环变量 + 常量偏移」。不是该形态返回 false。</summary>
        private bool TryGetCounterOffset(ExpressionSyntax expression, System.Func<ExpressionSyntax, bool> isCounter, out int offset)
        {
            offset = 0;
            if (isCounter(expression)) return true;
            if (expression is not BinaryExpressionSyntax binary) return false;
            bool subtract = binary.IsKind(SyntaxKind.SubtractExpression);
            if (!binary.IsKind(SyntaxKind.AddExpression) && !subtract) return false;
            if (isCounter(binary.Left))
            {
                if (_semanticModel.GetConstantValue(binary.Right).Value is not int right) return false;
                offset = subtract ? -right : right;
                return true;
            }
            if (subtract) return false;
            if (isCounter(binary.Right) && _semanticModel.GetConstantValue(binary.Left).Value is int left)
            {
                offset = left;
                return true;
            }
            return false;
        }

        protected override void TranslateWhileStatement(WhileStatementSyntax statement)        {
            if (!_insideForeach && UsesChunkView(statement))
                _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_ChunkLoopRequiresEntityLengthBound");
            else base.TranslateWhileStatement(statement);
        }

        protected override void TranslateDoStatement(DoStatementSyntax statement)
        {
            if (!_insideForeach && UsesChunkView(statement))
                _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_ChunkLoopRequiresEntityLengthBound");
            else base.TranslateDoStatement(statement);
        }

        private bool UsesChunkView(SyntaxNode statement) => statement.DescendantNodes().OfType<ElementAccessExpressionSyntax>()
            .Any(access => access.Expression is IdentifierNameSyntax array && IsChunkNativeArray(array));

        protected override void TranslateExpressionStatement(ExpressionStatementSyntax statement)
        {
            if (!_insideForeach && statement.Expression is InvocationExpressionSyntax call && !IsScalarMetadataCall(call))
                _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_ChunkScalarCall");
            else base.TranslateExpressionStatement(statement);
        }

        protected override void TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            if (_semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol maskMethod
                && maskMethod.ContainingType.ToDisplayString() == Config.TypeChunkEnabledMask && maskMethod.Name == Config.IsEnabled)
            {
                string index = CaptureExpressionText(invocation.ArgumentList.Arguments[0].Expression);
                // 无过滤时 Length 为 0、__query_bits 为空：整块参与，不能再解引用位图。
                _builder.Append("((__query_length == 0) || ((__query_bits[(").Append(index).Append(") >> 6] & ((uint64)1 << ((")
                    .Append(index).Append(") & 63))) != 0))");
                return;
            }
            if (!_insideForeach && !IsScalarMetadataCall(invocation))
                _builder.Append($"/*{UnsupportedMarkers.Expr}ISPC_ChunkScalarCall*/");
            else base.TranslateInvocation(invocation);
        }

        private bool IsScalarMetadataCall(InvocationExpressionSyntax invocation)
        {
            if (_semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
            if (method.ContainingType.ToDisplayString() is "System.Math" or "System.MathF"
                || method.ContainingNamespace.ToDisplayString() == Config.NamespaceEntJoyMathematics) return true;
            return NativeTranspiler.IsEntJoyNativeContainerType(method.ContainingType)
                && method.Name is "GetUnsafePtr" or "GetUnsafeReadOnlyPtr";
        }

        protected override void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            if (SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess) is IPropertySymbol maskProperty
                && maskProperty.ContainingType.ToDisplayString() == Config.TypeChunkEnabledMask)
            {
                _builder.Append(maskProperty.Name == Config.Length ? "__query_length"
                    : maskProperty.Name == Config.UlongCount ? "((__query_length + 63) / 64)"
                    : maskProperty.Name == Config.HasFilter ? "(__query_length != 0)"
                    : "__query_bits");
                return;
            }
            if (SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess) is IPropertySymbol property
                && property.Name == Config.Count && property.ContainingType.ToDisplayString() == Config.TypeArchetypeChunk)
            {
                _builder.Append("__entity_count");
                return;
            }
            if (memberAccess.Expression is IdentifierNameSyntax id &&
                IsChunkNativeArray(id) &&
                NativeApiSurface.IsNativeArrayLength(SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess)))
            {
                _builder.Append("__entity_count");
                return;
            }

            base.TranslateMemberAccess(memberAccess);
        }

        protected override void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            if (elementAccess.Expression is IdentifierNameSyntax id && IsChunkNativeArray(id))
            {
                _builder.Append(id.Identifier.Text).Append("_ptr[");
                var args = elementAccess.ArgumentList.Arguments;
                if (args.Count > 0)
                {
                    TranslateExpression(args[0].Expression);
                }
                _builder.Append(']');
                return;
            }

            base.TranslateElementAccess(elementAccess);
        }

        private bool TryTranslateChunkArrayForEach(ForStatementSyntax forStmt)
        {
            if (forStmt.Declaration == null ||
                forStmt.Declaration.Variables.Count != 1 ||
                forStmt.Condition is not BinaryExpressionSyntax condition ||
                !condition.OperatorToken.IsKind(SyntaxKind.LessThanToken) ||
                condition.Left is not IdentifierNameSyntax conditionIndex ||
                !TryGetChunkNativeArrayLengthBound(condition.Right, out _, out int boundOffset))
            {
                return false;
            }

            string indexName = forStmt.Declaration.Variables[0].Identifier.Text;
            if (!SymbolEqualityComparer.Default.Equals(
                _semanticModel.GetDeclaredSymbol(forStmt.Declaration.Variables[0]),
                _semanticModel.GetSymbolInfo(conditionIndex).Symbol))
            {
                return false;
            }


            if (!IntForLoop.TryAnalyze(forStmt, _semanticModel, out var loop)
                || loop.Step != 1 || loop.Comparison != SyntaxKind.LessThanExpression
                || _semanticModel.GetConstantValue(loop.Start).Value is not int start || start != 0)
            {
                AppendIndent();
                _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_ChunkLoopRequiresZeroBasedUnitStride");
                return true;
            }
            string startName2 = _foreachStartName ?? "0";
            string endName2 = _foreachEndName ?? "__entity_count";
            if (boundOffset != 0) endName2 = $"({endName2}) - {boundOffset}";
            var counter = _semanticModel.GetDeclaredSymbol(forStmt.Declaration.Variables[0]);
            if (!IsLaneIndependent(forStmt, counter))
            {
                EmitSerialUniformLoop(forStmt, indexName, startName2, endName2);
                return true;
            }
            // 注：SendEvent 场景保持 foreach_tiled（SIMD）。
            // ISPC atomic_add_global 是 fetch-add，对 uniform 地址 + varying 值每个 active lane 独立原子，
            // 返回各自唯一旧值 → SIMD 下 per-lane 槽位分配正确（实测 PASS），无需退化为标量。
            AppendIndent();
            _builder.Append("foreach_tiled (").Append(indexName).Append(" = ").Append(startName2).Append(" ... ").Append(endName2).Append(") ");
            var savedForeach = _insideForeach;
            var savedBatch = _insideBatchIndexLoop;
            _insideBatchIndexLoop = true;
            _insideForeach = true;
            if (forStmt.Statement is BlockSyntax block)
            {
                _builder.AppendLine("{");
                _indentLevel++;
                foreach (var statement in block.Statements)
                {
                    TranslateStatement(statement);
                }
                _indentLevel--;
                AppendIndent();
                _builder.AppendLine("}");
            }
            else
            {
                _builder.AppendLine("{");
                _indentLevel++;
                TranslateStatement(forStmt.Statement);
                _indentLevel--;
                AppendIndent();
                _builder.AppendLine("}");
            }
            _insideForeach = savedForeach;
            _insideBatchIndexLoop = savedBatch;

            return true;
        }

        /// <summary>
        /// 能否「一个 lane 处理一个实体」：chunk 数组访问全部用循环变量、不在本层 break、
        /// 不写循环外的局部。任一不成立就退化为串行循环，而不是把整条循环丢掉。
        /// </summary>
        private bool IsLaneIndependent(ForStatementSyntax forStmt, ISymbol counter)
        {
            bool IsCounter(ExpressionSyntax expression)
                => SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(expression).Symbol, counter);
            // 被写的列：stencil 读另一列时，只要读列不在写列里且组件类型不同，就还是「一 lane 一实体」。
            var writtenArrays = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var assignment in forStmt.Statement.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left is ElementAccessExpressionSyntax target
                    && target.Expression is IdentifierNameSyntax owner)
                    writtenArrays.Add(_semanticModel.GetSymbolInfo(owner).Symbol);
            }
            ITypeSymbol ElementOf(ISymbol array)
            {
                foreach (var identifier in forStmt.Statement.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    if (!SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(identifier).Symbol, array)) continue;
                    if (_semanticModel.GetTypeInfo(identifier).Type is INamedTypeSymbol named && named.TypeArguments.Length == 1)
                        return named.TypeArguments[0];
                }
                return null;
            }

            foreach (var access in forStmt.Statement.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
            {
                if (access.Expression is not IdentifierNameSyntax array || !IsChunkNativeArray(array)) continue;
                var arraySymbol = _semanticModel.GetSymbolInfo(array).Symbol;
                ExpressionSyntax index = access.ArgumentList.Arguments[0].Expression;
                while (index is ParenthesizedExpressionSyntax parentheses) index = parentheses.Expression;
                if (IsCounter(index)) continue;
                if (!TryGetCounterOffset(index, IsCounter, out int offset)) return false;
                // 零基循环里 `[i-k]` 读列首之前的内存：源程序本来就越界，不按 lane 并行。
                if (offset < 0) return false;
                if (writtenArrays.Contains(arraySymbol)) return false;
                ITypeSymbol readElement = ElementOf(arraySymbol);
                if (readElement == null) return false;
                foreach (var written in writtenArrays)
                {
                    if (SymbolEqualityComparer.Default.Equals(readElement, ElementOf(written))) return false;
                }
            }
            if (forStmt.Statement.DescendantNodesAndSelf().OfType<BreakStatementSyntax>().Any(statement =>
                statement.Ancestors().FirstOrDefault(node => node is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax) == forStmt))
                return false;
            var flow = _semanticModel.AnalyzeDataFlow(forStmt.Statement);
            return flow != null && flow.Succeeded && !flow.WrittenInside.OfType<ILocalSymbol>().Any(local =>
                !flow.VariablesDeclared.Contains(local, SymbolEqualityComparer.Default)
                && !_chunkNativeArraySymbols.Contains(local));
        }

        /// <summary>
        /// 逐实体串行循环 `for (uniform int i ...)`：跨索引（stencil）、break、循环外累加都成立，
        /// 但没有 SIMD 收益。chunk 元素是 varying struct，写入 uniform 定位必须用 uniform 局部
        /// （varying 值赋给 uniform 定位是 ISPC 编译错误，G297C951C），故循环体内按 uniform 翻译。
        /// 调用方据 <see cref="UsesSerialChunkLoop"/> 在函数体首部补 `if (programIndex != 0) return;`，
        /// 否则每个 lane 都会把整条循环跑一遍。
        /// </summary>
        private void EmitSerialUniformLoop(ForStatementSyntax forStmt, string indexName, string startName, string endName)
        {
            UsesSerialChunkLoop = true;
            AppendIndent();
            _builder.Append("for (uniform int ").Append(indexName).Append(" = ").Append(startName)
                .Append("; ").Append(indexName).Append(" < ").Append(endName)
                .Append("; ").Append(indexName).Append("++) ");
            var savedForeach = _insideForeach;
            var savedBatch = _insideBatchIndexLoop;
            var savedUniformVars = _useUniformVars;
            _insideForeach = false;
            _insideBatchIndexLoop = true;
            _useUniformVars = true;
            if (forStmt.Statement is BlockSyntax block)
            {
                _builder.AppendLine("{");
                _indentLevel++;
                foreach (var statement in block.Statements)
                    TranslateStatement(statement);
                _indentLevel--;
                AppendIndent();
                _builder.AppendLine("}");
            }
            else
            {
                _builder.AppendLine("{");
                _indentLevel++;
                TranslateStatement(forStmt.Statement);
                _indentLevel--;
                AppendIndent();
                _builder.AppendLine("}");
            }
            _insideForeach = savedForeach;
            _insideBatchIndexLoop = savedBatch;
            _useUniformVars = savedUniformVars;
        }

        private bool TryGetChunkNativeArrayLengthAlias(ExpressionSyntax? expression, out string arrayName)
        {
            arrayName = string.Empty;
            if (expression is MemberAccessExpressionSyntax countAccess
                && SymbolHelper.GetBoundSymbol(_semanticModel, countAccess) is IPropertySymbol count
                && count.Name == Config.Count && count.ContainingType.ToDisplayString() == Config.TypeArchetypeChunk)
                return true;
            if (expression is MemberAccessExpressionSyntax memberAccess &&
                NativeApiSurface.IsNativeArrayLength(SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess)) &&
                memberAccess.Expression is IdentifierNameSyntax id &&
                IsChunkNativeArray(id))
            {
                arrayName = id.Identifier.Text;
                return true;
            }

            return false;
        }

        private bool TryGetChunkNativeArrayLengthBound(ExpressionSyntax expression, out string arrayName)
            => TryGetChunkNativeArrayLengthBound(expression, out arrayName, out _);

        /// <summary>循环上界：`X.Length` 或 `X.Length - k`。offset 是那个常量 k。</summary>
        private bool TryGetChunkNativeArrayLengthBound(ExpressionSyntax expression, out string arrayName, out int offset)
        {
            offset = 0;
            if (TryGetChunkNativeArrayLengthBoundCore(expression, out arrayName)) return true;
            if (expression is BinaryExpressionSyntax binary
                && binary.IsKind(SyntaxKind.SubtractExpression)
                && _semanticModel.GetConstantValue(binary.Right).Value is int right
                && TryGetChunkNativeArrayLengthBoundCore(binary.Left, out arrayName))
            {
                offset = right;
                return true;
            }
            arrayName = string.Empty;
            return false;
        }

        private bool TryGetChunkNativeArrayLengthBoundCore(ExpressionSyntax expression, out string arrayName)
        {
            if (TryGetChunkNativeArrayLengthAlias(expression, out arrayName))
            {
                return true;
            }

            if (expression is IdentifierNameSyntax id &&
                _semanticModel.GetSymbolInfo(id).Symbol is { } aliasSymbol &&
                _chunkNativeArrayLengthAliases.TryGetValue(aliasSymbol, out arrayName))
            {
                return true;
            }

            arrayName = string.Empty;
            return false;
        }

        private bool IsChunkNativeArray(IdentifierNameSyntax identifier)
            => _semanticModel.GetSymbolInfo(identifier).Symbol is { } symbol
                && _chunkNativeArraySymbols.Contains(symbol);

        private bool IsChunkNativeArrayInitializer(ExpressionSyntax? expression)
        {
            if (expression is not InvocationExpressionSyntax invocation)
            {
                return false;
            }

            return _semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol methodSymbol &&
                   methodSymbol.ContainingType?.ToDisplayString() == Config.TypeArchetypeChunk &&
                   Config.IsChunkArrayAccess(methodSymbol.Name);
        }
    }
}
