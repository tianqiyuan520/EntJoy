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

        private void RegisterNativeArrayElementAliases(BlockSyntax block)
        {
            // 必须先预扫描：别名安全判定按"存储身份"统计写入，而局部名的登记是惰性的
            //   （翻译到那条声明时才有）。顺序不当就会漏掉"别名之后才声明 / 声明在嵌套块里"的
            //   同一分量列局部写的（独立验收 F1/F2：静默错值 4093/4093）。
            PreScanChunkArrayStorageKeys(block);

            foreach (var statement in block.Statements)
            {
                if (statement is not LocalDeclarationStatementSyntax localDecl)
                    continue;
                if (!TryGetNativeArrayElementAliasLocal(localDecl, out var aliasSymbol, out var alias))
                    continue;
                if (!IsAliasSafe(block, aliasSymbol, alias))
                    continue;

                _nativeArrayElementAliases[aliasSymbol] = alias;
            }
        }

        /// <summary>
        /// 预扫描本块子树里所有 chunk 数组局部 → 存储身份（名字表 + 符号表），使别名安全判定
        /// 与翻译顺序无关。外层 Execute 体的第一次调用即覆盖整个方法体 ⇒ 符号表完整。
        /// </summary>
        private void PreScanChunkArrayStorageKeys(BlockSyntax block)
        {
            foreach (var decl in block.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>())
            {
                foreach (var variable in decl.Declaration.Variables)
                {
                    if (variable.Initializer?.Value is not InvocationExpressionSyntax invocation)
                        continue;
                    string storageKey;
                    try
                    {
                        // 这里只做"识别 + 取键"：未登记在 required 列表里的分量类型仍由真正翻译时报错，
                        // 预扫描静默跳过（不能让错误提前到错误的位置/被吞掉）。
                        if (!TryBuildChunkArrayExpression(invocation, out _, out _, out storageKey))
                            continue;
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }

                    var symbol = _semanticModel.GetDeclaredSymbol(variable);
                    if (symbol != null)
                        _chunkArraySymbolStorageKeys[symbol] = storageKey;
                }
            }
        }

        /// <summary>
        /// NT-11（Critical）：`var e = arr[i];` 在 C# 里是值拷贝，别名成 `__ej_view_arr.Data[i]` 只有在
        /// "别名作用域内 `arr[i]` 的值不会变"时才等价。旧判定只看 `block.Statements`（直接语句），
        /// 因此写在 `if` / `for` 体内的数组写看不见 ⇒ 别名读到被改写过的值（静默错值）。
        ///
        /// 这里按整块（含嵌套语句 + 元素字段写）判定，并且：
        /// · 数组在本块内的写只允许是"读-改-写回"（`arr[i] = e;`）那一处
        /// （按存储身份判定：同一分量列的另一个局部名、别名之后才声明的名字、嵌套块里的
        /// 名字、以及 `arr[i].Field = x` 这类元素字段写都算，见 <see cref="WritesAliasStorage"/>）；
        /// · 索引表达式里用到的变量在本块内不得被改写（否则别名的求值时机从"声明处一次"
        /// 变成"每次使用"，副作用/取值都会重复或错位）；
        /// · `e` 被改写却没有写回 ⇒ 别名会把改动泄漏进数组（C# 只改拷贝）。
        /// 任一条不满足就退回真拷贝（C# 语义，永远正确，只少一次优化）。
        /// </summary>
        private bool IsAliasSafe(BlockSyntax block, ISymbol aliasSymbol, NativeArrayElementAlias alias)
        {
            bool writeBack = BlockContainsAliasWriteBack(block, aliasSymbol, alias);
            int arrayWrites = CountAliasStorageWrites(block, alias);

            // 数组在本块内被改写：别名读到的是改写后的值，C# 读的是声明处的拷贝。
            if (arrayWrites != (writeBack ? 1 : 0))
                return false;

            if (alias.HasUnresolvedIndexIdentifier && block.DescendantNodes().Any(HasPotentialWrite))
                return false;
            if (alias.IndexSymbols.Count > 0 && BlockWritesAnySymbol(block, alias.IndexSymbols))
                return false;

            bool aliasWritten = BlockWritesAnySymbol(block, new[] { aliasSymbol });
            if (!writeBack && aliasWritten)
                return false;

            if (writeBack && aliasWritten)
            {
                if (block.DescendantNodes().OfType<ReturnStatementSyntax>().Any()) return false;
                foreach (var access in block.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
                {
                    if (!TargetsAliasStorage(access, alias)) continue;
                    bool initializer = access.Parent is EqualsValueClauseSyntax initial
                        && initial.Parent is VariableDeclaratorSyntax variable
                        && SymbolEqualityComparer.Default.Equals(
                            _semanticModel.GetDeclaredSymbol(variable), aliasSymbol);
                    bool write = access.Parent is AssignmentExpressionSyntax assignment && assignment.Left == access
                        && assignment.Right is IdentifierNameSyntax right
                        && SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(right).Symbol, aliasSymbol);
                    if (!initializer && !write) return false;
                }
            }

            return true;
        }

        private bool IsNativeArrayElementAliasLocal(LocalDeclarationStatementSyntax localDecl)
            => TryGetNativeArrayElementAliasLocal(localDecl, out var aliasSymbol, out _)
               && _nativeArrayElementAliases.ContainsKey(aliasSymbol);

        private bool TryGetNativeArrayElementAliasLocal(
            LocalDeclarationStatementSyntax localDecl,
            out ILocalSymbol aliasSymbol,
            out NativeArrayElementAlias alias)
        {
            aliasSymbol = null;
            alias = null!;

            if (localDecl.Declaration.Variables.Count != 1)
                return false;

            var variable = localDecl.Declaration.Variables[0];
            if (variable.Initializer?.Value is not ElementAccessExpressionSyntax elementAccess)
                return false;
            if (elementAccess.Expression is not IdentifierNameSyntax arrayIdentifier)
                return false;
            if (!IsChunkArrayLocal(arrayIdentifier))
                return false;

            var args = elementAccess.ArgumentList.Arguments;
            if (args.Count != 1)
                return false;

            // NT-11：索引表达式有副作用（`arr[cursor++]`、`arr[Next()]`…）时不得别名 ——
            // 别名会把索引的求值从"声明处一次"推迟到"每次使用"，副作用被重复执行。
            if (HasSideEffects(args[0].Expression, _semanticModel))
                return false;

            // NT-11：属性 getter 本质是方法调用（可能每次取值不同/有副作用）⇒ 同样不得别名。
            if (ContainsPropertyAccess(args[0].Expression))
                return false;

            if (!TryResolveChunkStorageKey(arrayIdentifier, out var storageKey))
                return false;

            aliasSymbol = _semanticModel.GetDeclaredSymbol(variable) as ILocalSymbol;
            if (aliasSymbol == null) return false;
            alias = new NativeArrayElementAlias
            {
                ArrayName = arrayIdentifier.Identifier.Text,
                StorageKey = storageKey,
                IndexExpression = NormalizeExpression(args[0].Expression),
                IndexSyntax = args[0].Expression
            };
            foreach (var id in args[0].Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                var symbol = _semanticModel.GetSymbolInfo(id).Symbol;
                if (symbol != null) alias.IndexSymbols.Add(symbol);
                else alias.HasUnresolvedIndexIdentifier = true;
            }
            return true;
        }

        /// <summary>索引表达式里是否有属性访问（属性 getter 是方法调用：每次取值可能不同、可能有副作用）。</summary>
        private bool ContainsPropertyAccess(ExpressionSyntax expression)
        {
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is MemberAccessExpressionSyntax memberAccess
                    && _semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol)
                    return true;
                if (node is IdentifierNameSyntax identifier
                    && _semanticModel.GetSymbolInfo(identifier).Symbol is IPropertySymbol)
                    return true;
            }

            return false;
        }


        private bool BlockContainsAliasWriteBack(BlockSyntax block, ISymbol aliasSymbol, NativeArrayElementAlias alias)
        {
            // 逐节点（而不是只看 ExpressionStatement）：写回语句也可能嵌在表达式里。
            foreach (var node in block.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (!node.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression))
                    continue;
                if (node.Right is not IdentifierNameSyntax right
                    || !SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(right).Symbol, aliasSymbol))
                    continue;
                if (!TryGetElementAccessParts(node.Left, out var baseExpression, out var indexExpression))
                    continue;
                // 按存储身份比较：透过同一分量列的另一个局部名 / 直接调用写回同样成立（符号优先 ⇒ 遮蔽安全）。
                if (TryResolveElementBaseStorageKey(baseExpression, out var key)
                    && key == alias.StorageKey
                    && indexExpression == alias.IndexExpression)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 本块（含嵌套语句 + 任意表达式上下文）里是否改写了任一 <paramref name="symbols"/>
        /// （赋值 / ++ / --）。NT-11：递归，且不能只看 ExpressionStatement。
        /// </summary>
        private bool BlockWritesAnySymbol(BlockSyntax block, IReadOnlyCollection<ISymbol> symbols)
        {
            foreach (var expression in block.DescendantNodes().OfType<ExpressionSyntax>())
            {
                foreach (var symbol in symbols)
                {
                    if (ExpressionWritesSymbol(expression, symbol))
                        return true;
                }
            }

            return false;
        }

        private bool ExpressionWritesSymbol(ExpressionSyntax expression, ISymbol symbol)
        {
            switch (expression)
            {
                case AssignmentExpressionSyntax assignment:
                    return ExpressionStartsWithSymbol(assignment.Left, symbol);
                case PrefixUnaryExpressionSyntax prefix
                    when prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                      || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression):
                    return ExpressionStartsWithSymbol(prefix.Operand, symbol);
                case PostfixUnaryExpressionSyntax postfix
                    when postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression)
                      || postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression):
                    return ExpressionStartsWithSymbol(postfix.Operand, symbol);
                default:
                    return false;
            }
        }

        private static bool HasPotentialWrite(SyntaxNode node)
            => node is AssignmentExpressionSyntax
                || node is PrefixUnaryExpressionSyntax prefix
                    && (prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                        || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression))
                || node is PostfixUnaryExpressionSyntax postfix
                    && (postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression)
                        || postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression));

        /// <summary>
        /// 本块（含嵌套语句 + 任意表达式上下文）里对别名那块内存的写次数。
        ///
        /// ⚠ 不能只看 <c>ExpressionStatementSyntax</c>：写可以嵌在任何表达式里 ——
        /// 逐节点扫赋值/++/-- 才完备（独立验收 C01–C10/C14/C32/C33/C39 实测漏判 ⇒ 静默错值）。
        /// 另外 `ref s[i]` / `arr.GetUnsafePtr()` / `ArrayElementAsRef(arr, i)` 会把该列逃逸成
        /// 引用/裸指针别名，之后透过它写的值同样改到这块内存 ⇒ 一律按"本块内被写"处理（保守）。
        /// </summary>
        private int CountAliasStorageWrites(BlockSyntax block, NativeArrayElementAlias alias)
        {
            int count = 0;
            foreach (var node in block.DescendantNodes())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment:
                        if (TargetsAliasStorage(assignment.Left, alias))
                            count++;
                        break;
                    case PrefixUnaryExpressionSyntax prefix
                        when prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                          || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression):
                        if (TargetsAliasStorage(prefix.Operand, alias))
                            count++;
                        break;
                    case PostfixUnaryExpressionSyntax postfix
                        when postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression)
                          || postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression):
                        if (TargetsAliasStorage(postfix.Operand, alias))
                            count++;
                        break;
                    case RefExpressionSyntax refExpression:
                        // ref 别名：`ref s[i]` / `ref arr[i].Field`
                        if (TargetsAliasStorage(refExpression.Expression, alias))
                            count++;
                        break;
                    case InvocationExpressionSyntax invocation
                        when InvocationEscapesAliasStorage(invocation, alias):
                        count++;
                        break;
                }
            }

            return count;
        }

        /// <summary>
        /// 该调用的结果是否是指向别名那块内存的引用/裸指针（`arr.GetUnsafePtr()`、
        /// `UnsafeUtility.ArrayElementAsRef(arr, i)`…）。命中即视为"本块内该列被写"。
        /// </summary>
        private bool InvocationEscapesAliasStorage(InvocationExpressionSyntax invocation, NativeArrayElementAlias alias)
        {
            string name = invocation.Expression switch
            {
                MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
                GenericNameSyntax generic => generic.Identifier.Text,
                IdentifierNameSyntax identifier => identifier.Identifier.Text,
                _ => ""
            };
            switch (name)
            {
                case "GetUnsafePtr":
                case "GetUnsafeReadOnlyPtr":
                case "ArrayElementAsRef":
                case "GetRef":
                case "AsRef":
                    break;
                default:
                    return false;
            }

            // 实例调用：`arr.GetUnsafePtr()`
            if (invocation.Expression is MemberAccessExpressionSyntax receiverAccess
                && IdentifierTargetsAliasStorage(receiverAccess.Expression, alias))
                return true;

            // 静态调用：`UnsafeUtility.ArrayElementAsRef(arr, i)` —— 任一实参指向该列即可
            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                if (IdentifierTargetsAliasStorage(argument.Expression, alias))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 表达式是否指向别名那块内存：`arr`（裸标识符）或 `arr[i]` / `arr[i].Field`。
        /// 符号解析不出来时保守返回 true（宁可退回真拷贝）。
        /// </summary>
        private bool IdentifierTargetsAliasStorage(ExpressionSyntax expression, NativeArrayElementAlias alias)
        {
            if (expression is IdentifierNameSyntax identifier)
            {
                if (TryResolveChunkStorageKey(identifier, out var key))
                    return key == alias.StorageKey;
                return _semanticModel.GetSymbolInfo(identifier).Symbol == null;
            }

            return TargetsAliasStorage(expression, alias);
        }

        /// <summary>写目标是否落在别名那块内存上（`arr[i]` / `arr[i].Field` / `arr[i].Field.Sub`…）。</summary>
        private bool TargetsAliasStorage(ExpressionSyntax target, NativeArrayElementAlias alias)
        {
            if (!TryGetElementAccessParts(target, out var baseExpression, out _))
                return false;

            if (TryResolveElementBaseStorageKey(baseExpression, out var key))
                return key == alias.StorageKey;

            // 基名解析不出来 ⇒ 保守当"同一块内存"；解析出来但不是分量列（普通数组/字段…）⇒ 不是。
            return baseExpression is IdentifierNameSyntax identifier
                   && _semanticModel.GetSymbolInfo(identifier).Symbol == null;
        }

        /// <summary>
        /// 元素访问的基表达式 → 存储身份。支持两类基：
        /// · 局部名：`var arr = chunk.GetComponentDataNativeArray&lt;T&gt;(); arr[i]`
        /// · 直接调用：`chunk.GetComponentDataSpan&lt;T&gt;()[i] = x`（独立验收 C10：之前完全看不见这次写）
        /// </summary>
        private bool TryResolveElementBaseStorageKey(ExpressionSyntax baseExpression, out string storageKey)
        {
            if (baseExpression is IdentifierNameSyntax identifier)
                return TryResolveChunkStorageKey(identifier, out storageKey);

            if (baseExpression is InvocationExpressionSyntax invocation)
            {
                try
                {
                    return TryBuildChunkArrayExpression(invocation, out _, out _, out storageKey);
                }
                catch (InvalidOperationException)
                {
                    storageKey = "";
                    return false;
                }
            }

            storageKey = "";
            return false;
        }

        /// <summary>
        /// 从元素访问（可带成员访问链）解出基表达式与索引文本：`arr[i]`、`arr[i].Field`、
        /// `chunk.GetComponentDataSpan&lt;T&gt;()[i]` 都返回基表达式与索引文本。
        /// </summary>
        private static bool TryGetElementAccessParts(
            ExpressionSyntax expression, out ExpressionSyntax baseExpression, out string indexExpression)
        {
            baseExpression = null!;
            indexExpression = "";

            var target = expression;
            while (target is MemberAccessExpressionSyntax memberAccess)
                target = memberAccess.Expression;
            if (target is not ElementAccessExpressionSyntax elementAccess)
                return false;

            var args = elementAccess.ArgumentList.Arguments;
            if (args.Count != 1)
                return false;

            baseExpression = elementAccess.Expression;
            indexExpression = NormalizeExpression(args[0].Expression);
            return true;
        }

        /// <summary>把标识符按绑定符号解析为 chunk 分量列的存储身份；预扫描表不依赖名字文本。</summary>
        private bool TryResolveChunkStorageKey(IdentifierNameSyntax identifier, out string storageKey)
        {
            var symbol = _semanticModel.GetSymbolInfo(identifier).Symbol;
            if (symbol != null && _chunkArraySymbolStorageKeys.TryGetValue(symbol, out storageKey))
                return true;

            storageKey = "";
            return false;
        }

        private bool IsChunkArrayLocal(IdentifierNameSyntax identifier)
            => _semanticModel.GetSymbolInfo(identifier).Symbol is { } symbol
                && _chunkArraySymbolStorageKeys.ContainsKey(symbol);

        private bool ExpressionStartsWithSymbol(ExpressionSyntax expression, ISymbol symbol)
        {
            return expression switch
            {
                IdentifierNameSyntax id => SymbolEqualityComparer.Default.Equals(
                    _semanticModel.GetSymbolInfo(id).Symbol, symbol),
                MemberAccessExpressionSyntax memberAccess => ExpressionStartsWithSymbol(memberAccess.Expression, symbol),
                ElementAccessExpressionSyntax elementAccess => ExpressionStartsWithSymbol(elementAccess.Expression, symbol),
                ParenthesizedExpressionSyntax parenthesized => ExpressionStartsWithSymbol(parenthesized.Expression, symbol),
                _ => false
            };
        }
        private bool IsNativeArrayAliasWriteBack(AssignmentExpressionSyntax assignment)
        {
            if (!assignment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression))
                return false;
            if (assignment.Right is not IdentifierNameSyntax right)
                return false;
            if (_semanticModel.GetSymbolInfo(right).Symbol is not { } aliasSymbol
                || !_nativeArrayElementAliases.TryGetValue(aliasSymbol, out var alias))
                return false;
            if (!TryGetElementAccessParts(assignment.Left, out var baseExpression, out var indexExpression))
                return false;

            // 与 BlockContainsAliasWriteBack 同口径：按符号优先的存储身份（同一分量列的另一个
            // 局部名也算写回；遮蔽时不会误判成写回而省掉一条语句）。
            return TryResolveElementBaseStorageKey(baseExpression, out var key)
                   && key == alias.StorageKey
                   && indexExpression == alias.IndexExpression;
        }

        private static string NormalizeExpression(ExpressionSyntax expression)
            => expression.NormalizeWhitespace().ToFullString();
    }
}
