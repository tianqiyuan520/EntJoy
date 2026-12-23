using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public sealed partial class CppChunkStatementTranslator : CppPointerStatementTranslator
    {
        protected override bool ContextScalarFieldsByReference => true;

        protected override bool SupportsNativeArrayForEach => false;

        private sealed class NativeArrayElementAlias
        {
            public string ArrayName { get; set; } = "";

            /// <summary>
            /// 该局部数组名背后的存储身份（`component:&lt;idx&gt;` / `shared:&lt;idx&gt;`）。
            /// 同一个分量列可以用多个局部名绑定（`componentArrays[i]` 是同一块内存）⇒ 任何按"名字"
            /// 判定的读/写分析都会漏掉"透过另一个名字的写"（独立验收实测：静默错值 1344/4093）。
            /// </summary>
            public string StorageKey { get; set; } = "";

            public string IndexExpression { get; set; } = "";

            /// <summary>
            /// 索引表达式的语法节点：别名每次使用都重新翻译它（而不是原样抄 C# 文本）。
            /// 抄文本会让 `arr[Indices[k]]`（NativeArray 字段索引）漏出未声明的 `Indices`、
            /// 让 `arr[this.Offset]` 漏出 `this.` ⇒ 生成物编译失败。
            /// </summary>
            public ExpressionSyntax IndexSyntax { get; set; } = null!;

            /// <summary>索引表达式里出现的标识符（别名要求它们在别名作用域内不被改写，见 <see cref="IsAliasSafe"/>）。</summary>
            public HashSet<ISymbol> IndexSymbols { get; } = new(SymbolEqualityComparer.Default);

            public bool HasUnresolvedIndexIdentifier { get; set; }
        }

        private readonly List<INamedTypeSymbol> _requiredComponentTypes;
        private readonly List<INamedTypeSymbol> _requiredSharedTypes;  // SharedComponent 类型（blittable，per-chunk 值指针）

        /// <summary>被以可写方式访问的 required 下标：原生侧按这些下标置列级变更位。</summary>
        public HashSet<int> WritableRequiredIndices { get; } = new();
        private bool _hasCountSnapshot;
        private bool _suppressCountSnapshotDeclaration;
        private bool _suppressChunkArrayDeclarations;
        private string _entityCountExpression = "__chunk_entity_count";
        private ILocalSymbol? _overriddenLoopVariable;
        private string? _overriddenLoopInitializer;
        /// <summary>局部变量符号 → 存储身份（预扫描填充，符号优先 ⇒ 遮蔽/顺序安全）。</summary>
        private readonly Dictionary<ISymbol, string> _chunkArraySymbolStorageKeys =
            new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, NativeArrayElementAlias> _nativeArrayElementAliases =
            new(SymbolEqualityComparer.Default);

        // SendEvent 支持
        /// <summary>Execute 中发现的 SendEvent 事件类型（有序，index 对应 eventBufferHeaders 数组）。</summary>
        private readonly List<INamedTypeSymbol> _eventTypes = new();

        public CppChunkStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct, List<INamedTypeSymbol> requiredComponentTypes, List<INamedTypeSymbol>? requiredSharedTypes = null, bool useFastMath = false)
            : base(semanticModel, jobStruct, useFastMath)
        {
            _requiredComponentTypes = requiredComponentTypes;
            _requiredSharedTypes = requiredSharedTypes ?? new List<INamedTypeSymbol>();
        }

        public string TranslateRemainder(BlockSyntax body, ILocalSymbol loopVariable,
            string loopInitializer, string entityCountExpression)
        {
            _suppressCountSnapshotDeclaration = true;
            _suppressChunkArrayDeclarations = true;
            _hasCountSnapshot = true;
            _entityCountExpression = entityCountExpression;
            _overriddenLoopVariable = loopVariable;
            _overriddenLoopInitializer = loopInitializer;
            return Translate(body);
        }

        protected override void TranslateBlock(BlockSyntax block, bool skipOuterBraces)
        {
            if (skipOuterBraces)
            {
                // ArchetypeChunk is a value view; its count is fixed for this invocation.
                if (!_suppressCountSnapshotDeclaration)
                    _builder.AppendLine($"const int {_entityCountExpression} = __chunkData->entityCount;");
                _hasCountSnapshot = true;
            }
            var previousAliases = new Dictionary<ISymbol, NativeArrayElementAlias>(
                _nativeArrayElementAliases, SymbolEqualityComparer.Default);
            RegisterNativeArrayElementAliases(block);

            base.TranslateBlock(block, skipOuterBraces);

            _nativeArrayElementAliases.Clear();
            foreach (var pair in previousAliases)
                _nativeArrayElementAliases[pair.Key] = pair.Value;
        }

        protected override void TranslateLocalDeclaration(LocalDeclarationStatementSyntax localDecl)
        {
            if (TryTranslateEnableBitMapLocal(localDecl))
                return;

            if (TryTranslateChunkArrayLocal(localDecl))
                return;

            if (IsNativeArrayElementAliasLocal(localDecl))
                return;

            base.TranslateLocalDeclaration(localDecl);
        }

        /// <summary>
        ///`ulong* mask = chunk.GetEnableBitMapPtr&lt;T&gt;();` →
        /// C++ `auto* mask = reinterpret_cast&lt;unsigned long long*&gt;(__chunkData-&gt;requiredEnableBitMaps[requiredIdx]);`
        /// </summary>
        private bool TryTranslateEnableBitMapLocal(LocalDeclarationStatementSyntax localDecl)
        {
            if (localDecl.Declaration.Variables.Count != 1) return false;
            var variable = localDecl.Declaration.Variables[0];
            if (variable.Initializer?.Value is not InvocationExpressionSyntax invocation) return false;
            if (!TryBuildEnableBitMapExpression(invocation, out var expression)) return false;

            AppendIndent();
            _builder.Append("auto* ");
            _builder.Append(variable.Identifier.Text);
            _builder.Append(" = ");
            _builder.Append(expression);
            _builder.AppendLine(";");
            return true;
        }

        private bool TryBuildEnableBitMapExpression(InvocationExpressionSyntax invocation, out string expression)
        {
            expression = "";
            if (_semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol methodSymbol)
                return false;
            if (methodSymbol.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk)
                return false;
            if (methodSymbol.Name != Config.GetEnableBitMapPtr || methodSymbol.TypeArguments.Length != 1)
                return false;

            var componentType = methodSymbol.TypeArguments[0];
            int requiredIndex = _requiredComponentTypes.FindIndex(t => SymbolEqualityComparer.Default.Equals(t, componentType));
            if (requiredIndex < 0)
            {
                // 用户写法问题（没有同时读该组件列 ⇒ required 序号对不上）：发标记而不是抛异常。
                expression = $"/*{UnsupportedMarkers.Expr}EnableBitMapTypeNotRequired*/ 0";
                return true;
            }

            expression = $"reinterpret_cast<unsigned long long*>(__chunkData->requiredEnableBitMaps[{requiredIndex}])";
            return true;
        }

        protected override void TranslateExpressionStatement(ExpressionStatementSyntax exprStmt)
        {
            if (exprStmt.Expression is AssignmentExpressionSyntax assignment && IsNativeArrayAliasWriteBack(assignment))
                return;

            // SendEvent 拦截
            if (exprStmt.Expression is InvocationExpressionSyntax invocation
                && TryTranslateSendEvent(invocation))
                return;

            base.TranslateExpressionStatement(exprStmt);
        }

        protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            if (_semanticModel.GetSymbolInfo(identifier).Symbol is { } aliasSymbol
                && _nativeArrayElementAliases.TryGetValue(aliasSymbol, out var alias))
            {
                _builder.Append(NativeArrayViewAccess.Data(alias.ArrayName)).Append('[');
                // 重新翻译索引（见 IndexSyntax 注释）：抄文本会漏出未声明的字段名/`this.`
                TranslateExpression(alias.IndexSyntax);
                _builder.Append(']');
                return;
            }

            base.TranslateIdentifier(identifier);
        }

        /// <summary>
        /// `arr.GetUnsafePtr()` / `arr.GetUnsafeReadOnlyPtr()`（chunk 数组局部）→ `__ej_view_arr.Data`。
        /// 同时识别 chunk 数组局部与字段；局部按绑定符号匹配，生成本地视图的数据指针。
        /// </summary>
        private bool TryTranslateChunkArrayUnsafePtr(InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
                return false;
            string methodName = memberAccess.Name.Identifier.Text;
            if (methodName != Config.GetUnsafePtr && methodName != "GetUnsafeReadOnlyPtr")
                return false;
            if (memberAccess.Expression is not IdentifierNameSyntax target)
                return false;
            if (!IsChunkArrayLocal(target))
                return false;

            _builder.Append(NativeArrayViewAccess.Data(target.Identifier.Text));
            return true;
        }

        private bool TryTranslateChunkArrayLocal(LocalDeclarationStatementSyntax localDecl)
        {
            if (localDecl.Declaration.Variables.Count == 0)
                return false;

            var localType = _semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
            bool isSpan = (localType?.Name == Config.Span || localType?.Name == Config.ReadOnlySpan) && localType.ContainingNamespace?.ToDisplayString() == Config.NamespaceSystem;
            bool isNativeArray = localType != null && (NativeTranspiler.IsEntJoyContainerNamed(localType, Config.NativeArray)
                || localType.Name == Config.ReadOnly && localType.ContainingType != null
                    && NativeTranspiler.IsEntJoyContainerNamed(localType.ContainingType, Config.NativeArray));
            if (!isSpan && !isNativeArray)
                return false;

            var lines = new StringBuilder();
            foreach (var variable in localDecl.Declaration.Variables)
            {
                if (variable.Initializer?.Value is not InvocationExpressionSyntax invocation)
                    return false;
                if (!TryBuildChunkArrayExpression(invocation, out var cppType, out var expression, out var storageKey))
                    return false;

                if (_semanticModel.GetDeclaredSymbol(variable) is ISymbol symbol)
                    _chunkArraySymbolStorageKeys[symbol] = storageKey;
                lines.Append(new string(' ', _indentLevel * 4));
                lines.Append("auto ");
                lines.Append(NativeArrayViewAccess.View(variable.Identifier.Text));
                lines.Append(" = EntJoy::Collections::NativeArrayView<");
                lines.Append(cppType);
                lines.Append(">{ reinterpret_cast<");
                lines.Append(cppType);
                lines.Append("*>(");
                lines.Append(expression);
                lines.Append("), ");
                lines.Append(_hasCountSnapshot ? _entityCountExpression : "__chunkData->entityCount");
                lines.AppendLine(" };");
            }

            if (!_suppressChunkArrayDeclarations)
                _builder.Append(lines);
            return true;
        }

        protected override void TranslateForVariableInitializer(VariableDeclaratorSyntax variable,
            ExpressionSyntax initializer)
        {
            if (_overriddenLoopVariable != null && _overriddenLoopInitializer != null
                && SymbolEqualityComparer.Default.Equals(
                    _semanticModel.GetDeclaredSymbol(variable), _overriddenLoopVariable))
            {
                _builder.Append(_overriddenLoopInitializer);
                return;
            }
            base.TranslateForVariableInitializer(variable, initializer);
        }

        protected override bool IsReductionArray(IdentifierNameSyntax identifier, ISymbol symbol)
            => _chunkArraySymbolStorageKeys.ContainsKey(symbol)
                || base.IsReductionArray(identifier, symbol);

        protected override void TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            if (_semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol maskMethod
                && maskMethod.ContainingType.ToDisplayString() == Config.TypeChunkEnabledMask)
            {
                _builder.Append("__queryMask.").Append(maskMethod.Name).Append('(');
                for (int i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateExpression(invocation.ArgumentList.Arguments[i].Expression);
                }
                _builder.Append(')');
                return;
            }
            if (TryTranslateChunkArrayUnsafePtr(invocation))
                return;

            if (TryBuildEnableBitMapExpression(invocation, out var bitmapExpression))
            {
                _builder.Append(bitmapExpression);
                return;
            }

            if (TryBuildChunkArrayExpression(invocation, out _, out var expression, out _))
            {
                _builder.Append(expression);
                return;
            }

            base.TranslateInvocation(invocation);
        }

        private bool TryBuildChunkArrayExpression(InvocationExpressionSyntax invocation, out string cppType, out string expression, out string storageKey)
        {
            cppType = "";
            expression = "";
            storageKey = "";

            var symbolInfo = _semanticModel.GetSymbolInfo(invocation);
            if (symbolInfo.Symbol is not IMethodSymbol methodSymbol)
                return false;
            if (methodSymbol.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk)
                return false;

            // SharedComponent：GetSharedComponent<T>() → 单值指针
            // 返回 per-chunk 共享值（blittable，内联于 chunk 内存块 Shared values 区）。
            // 翻译为 `reinterpret_cast<T*>(__chunkData->sharedValuePtrs[sharedIndex])`。
            if (methodSymbol.Name == Config.GetSharedComponent && methodSymbol.TypeArguments.Length == 1)
            {
                var sharedType = methodSymbol.TypeArguments[0];
                int sharedIndex = _requiredSharedTypes.FindIndex(t => SymbolEqualityComparer.Default.Equals(t, sharedType));
                if (sharedIndex < 0)
                {
                    throw new InvalidOperationException(
                        $"SharedComponent type {sharedType.ToDisplayString()} used in chunk job body but " +
                        "was not found in requiredSharedTypes. Fix CollectSharedComponentTypes " +
                        "to include this type.");
                }
                cppType = NativeTranspiler.MapCSharpTypeToCpp(sharedType);
                // 解引用指针：GetSharedComponent<T>() 返回值，C++ 侧需 *reinterpret_cast<T*>(...)
                expression = $"*reinterpret_cast<{cppType}*>(__chunkData->sharedValuePtrs[{sharedIndex}])";
                storageKey = $"shared:{sharedIndex}";
                return true;
            }

            // 原有：GetComponentDataNativeArray / GetComponentDataSpan → 数组指针
            if (!Config.IsChunkArrayAccess(methodSymbol.Name))
                return false;
            if (methodSymbol.TypeArguments.Length == 0)
                return false;

            var componentType = methodSymbol.TypeArguments[0];
            int componentIndex = _requiredComponentTypes.FindIndex(t => SymbolEqualityComparer.Default.Equals(t, componentType));
            if (componentIndex < 0)
            {
                throw new InvalidOperationException(
                    $"Component type {componentType.ToDisplayString()} used in chunk job body but " +
                    "was not found in requiredComponentTypes. Fix CollectChunkNativeArrayTypes " +
                    "to include this type, or mark the parameter with proper attributes.");
            }

            cppType = NativeTranspiler.MapCSharpTypeToCpp(componentType);
            bool readOnlyAccess = Config.IsReadOnlyChunkArrayAccess(methodSymbol.Name);
            if (readOnlyAccess) cppType = "const " + cppType;
            else WritableRequiredIndices.Add(componentIndex);
            expression = $"__chunkData->requiredComponentArrays[{componentIndex}]";
            storageKey = $"component:{componentIndex}";
            return true;
        }

        protected override void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            if (SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess) is IPropertySymbol maskProperty
                && maskProperty.ContainingType.ToDisplayString() == Config.TypeChunkEnabledMask)
            {
                // 掩码属性在原生侧是成员变量，只有 HasFilter 是方法（与 C# 属性一一对应）。
                _builder.Append("__queryMask.").Append(maskProperty.Name);
                if (maskProperty.Name == Config.HasFilter) _builder.Append("()");
                return;
            }
            if (NativeApiSurface.IsChunkMaskLength(SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess))
                && memberAccess.Expression is MemberAccessExpressionSyntax bits
                && NativeApiSurface.IsChunkMaskBits(_semanticModel.GetSymbolInfo(bits).Symbol))
            {
                _builder.Append("__queryMask.UlongCount");
                return;
            }
            if (SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess) is IPropertySymbol property
                && property.Name == Config.Count && property.ContainingType.ToDisplayString() == Config.TypeArchetypeChunk)
            {
                _builder.Append(_hasCountSnapshot ? _entityCountExpression : "__chunkData->entityCount");
                return;
            }
            if (memberAccess.Expression is IdentifierNameSyntax identifier
                && IsChunkArrayLocal(identifier)
                && IsChunkArrayLengthAccess(memberAccess))
            {
                _builder.Append(NativeArrayViewAccess.Length(identifier.Identifier.Text));
                return;
            }

            base.TranslateMemberAccess(memberAccess);
        }

        private bool IsChunkArrayLengthAccess(MemberAccessExpressionSyntax memberAccess)
        {
            return NativeApiSurface.IsLengthProperty(SymbolHelper.GetBoundSymbol(_semanticModel, memberAccess));
        }

        protected override void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            if (elementAccess.Expression is IdentifierNameSyntax identifier &&
                IsChunkArrayLocal(identifier))
            {
                _builder.Append(NativeArrayViewAccess.Data(identifier.Identifier.Text)).Append('[');
                var args = elementAccess.ArgumentList.Arguments;
                if (args.Count > 0)
                    TranslateExpression(args[0].Expression);
                _builder.Append(']');
                return;
            }

            base.TranslateElementAccess(elementAccess);
        }

        // ——— 向量化提示 ———
        protected override void TranslateForStatement(ForStatementSyntax forStmt)
        {
            AppendIndent();
            base.TranslateForStatement(forStmt);
        }

        // ——— 向量类型运算 ———
        // 不做 x()/y() 分量拆解，交由基类 StatementTranslator 直接生成
        // SIMD 自动向量化。

        // SendEvent 翻译

        private bool TryTranslateSendEvent(InvocationExpressionSyntax invocation)
        {
            var eventType = CppJobGenerator.GetSendEventType(_semanticModel, invocation);
            if (eventType == null || !NativeTranspileValidator.IsUnmanagedType(eventType)) return false;
            if (_eventTypes.Count == 0)
                _eventTypes.AddRange(CppJobGenerator.CollectSendEventTypes(_semanticModel, invocation.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Body));
            int typeIndex = _eventTypes.FindIndex(type => SymbolEqualityComparer.Default.Equals(type, eventType));
            if (typeIndex < 0) return false;

            string cppEventType = NativeTranspiler.MapCSharpTypeToCpp(eventType);
            string tempVar = $"__evt_{eventType.Name}_{typeIndex}";

            _builder.AppendLine("{");
            _builder.AppendLine($"    if (__header != nullptr && __header->eventBufferHeaders != nullptr && {typeIndex} < __header->eventBufferCount) {{");
            _builder.AppendLine($"    auto* {tempVar}_buf = ((__EntJoyEventBuffer**)__header->eventBufferHeaders)[{typeIndex}];");
            _builder.AppendLine($"    if ({tempVar}_buf != nullptr && sizeof({cppEventType}) == {tempVar}_buf->elementSize) {{");
            _builder.AppendLine($"    auto {tempVar}_idx = static_cast<unsigned int>(INTERLOCKED_FETCH_ADD32({tempVar}_buf->count, 1));");
            _builder.AppendLine($"    if ({tempVar}_idx < static_cast<unsigned int>({tempVar}_buf->capacity)) {{");

            // 翻译事件对象初始化
            if (invocation.ArgumentList.Arguments.Count > 0)
            {
                var argExpr = invocation.ArgumentList.Arguments[0].Expression;
                if (argExpr is ObjectCreationExpressionSyntax objCreate)
                {
                    _builder.Append($"        auto {tempVar}_evt = ");
                    TranslateExpression(objCreate);
                    _builder.AppendLine(";");
                    foreach (var init in objCreate.Initializer?.Expressions ?? Enumerable.Empty<ExpressionSyntax>())
                    {
                        if (init is AssignmentExpressionSyntax assign && assign.Left is IdentifierNameSyntax field)
                        {
                            _builder.Append($"        {tempVar}_evt.{field.Identifier.ValueText} = ");
                            TranslateExpression(assign.Right);
                            _builder.AppendLine(";");
                        }
                    }
                    _builder.AppendLine($"        (({cppEventType}*){tempVar}_buf->data)[{tempVar}_idx] = {tempVar}_evt;");
                }
                else
                {
                    _builder.AppendLine($"        auto {tempVar}_evt = ");
                    TranslateExpression(argExpr);
                    _builder.AppendLine(";");
                    _builder.AppendLine($"        (({cppEventType}*){tempVar}_buf->data)[{tempVar}_idx] = {tempVar}_evt;");
                }
            }

            _builder.AppendLine("    }");
            _builder.AppendLine("    }");
            _builder.AppendLine("    }");
            _builder.AppendLine("}");
            return true;
        }
    }
}
