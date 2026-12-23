using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {

        // 不同源局部符号使用不同内部名字，变量表不会合并相邻作用域中的同名变量。
        private sealed class ChunkLocalNameRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly Dictionary<ISymbol, string> _names;
            public ChunkLocalNameRewriter(SemanticModel model, Dictionary<ISymbol, string> names) { _model = model; _names = names; }

            public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
            {
                var changed = (VariableDeclaratorSyntax)base.VisitVariableDeclarator(node)!;
                if (SourceSyntax.Original(_model, node) is VariableDeclaratorSyntax source
                    && _model.GetDeclaredSymbol(source) is ISymbol symbol && _names.TryGetValue(symbol, out var name))
                    changed = SourceSyntax.WithOrigin(
                        changed.WithIdentifier(SyntaxFactory.Identifier(name).WithTriviaFrom(node.Identifier)), source);
                return changed;
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
                => SymbolHelper.GetBoundSymbol(_model, node) is ISymbol symbol && _names.TryGetValue(symbol, out var name)
                    ? SourceSyntax.WithOrigin(SyntaxFactory.IdentifierName(name).WithTriviaFrom(node), node) : node;
        }

        private sealed class ComponentFieldRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly Dictionary<ISymbol, Dictionary<IFieldSymbol, string>> _copies;
            private readonly Dictionary<ISymbol, List<IFieldSymbol>> _written;
            public ComponentFieldRewriter(SemanticModel model,
                Dictionary<ISymbol, Dictionary<IFieldSymbol, string>> copies,
                Dictionary<ISymbol, List<IFieldSymbol>> written)
            {
                _model = model;
                _copies = copies;
                _written = written;
            }

            public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax node)
            {
                if (node.Expression is AssignmentExpressionSyntax assignment && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && assignment.Left is ElementAccessExpressionSyntax && assignment.Right is IdentifierNameSyntax value
                    && SymbolHelper.GetBoundSymbol(_model, value) is { } copySymbol
                    && _copies.TryGetValue(copySymbol, out var fields)
                    && _written.TryGetValue(copySymbol, out var writtenFields))
                    return SyntaxFactory.Block(writtenFields.Select(field =>
                        SyntaxFactory.ExpressionStatement(SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression,
                            SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, assignment.Left, SyntaxFactory.IdentifierName(field.Name)),
                            SyntaxFactory.IdentifierName(fields[field])))));
                return base.VisitExpressionStatement(node);
            }

            public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
                => node.Expression is IdentifierNameSyntax owner
                    && SymbolHelper.GetBoundSymbol(_model, owner) is { } ownerSymbol
                    && _copies.TryGetValue(ownerSymbol, out var fields)
                    && SymbolHelper.GetBoundSymbol(_model, node) is IFieldSymbol field
                    && fields.TryGetValue(field, out var name)
                        ? SourceSyntax.WithOrigin(SyntaxFactory.IdentifierName(name).WithTriviaFrom(node), node)
                        : base.VisitMemberAccessExpression(node);
        }

        /// <summary>
        /// SyntaxRewriter for IJobChunk SIMD preprocessing:
        /// - Removes chunk array local declarations
        /// - Replaces entity for-loop with its body (keeps body, removes for-header)
        /// </summary>
        private sealed class IJobChunkSimdRewriter : CSharpSyntaxRewriter
        {
            private readonly HashSet<ISymbol> _chunkArraySymbols;
            private readonly SemanticModel _model;
            private readonly ISymbol? _chunkParameter;
            private readonly ILocalSymbol? _entityLoopVariable;

            public IJobChunkSimdRewriter(SemanticModel model, HashSet<ISymbol> chunkArraySymbols,
                ISymbol? chunkParameter, ILocalSymbol? entityLoopVariable)
            {
                _model = model;
                _chunkArraySymbols = chunkArraySymbols;
                _chunkParameter = chunkParameter;
                _entityLoopVariable = entityLoopVariable;
            }

            public override SyntaxNode? VisitLocalDeclarationStatement(LocalDeclarationStatementSyntax node)
            {
                foreach (var variable in node.Declaration.Variables)
                {
                    if (SourceSyntax.Original(_model, variable) is VariableDeclaratorSyntax source
                        && _model.GetDeclaredSymbol(source) is { } symbol
                        && _chunkArraySymbols.Contains(symbol))
                        return null; // Remove: this is a chunk array declaration
                }
                return base.VisitLocalDeclarationStatement(node);
            }

            public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            {
                // 两种 Chunk adapter 共用实体数变量。
                if (NativeApiSurface.IsChunkCount(SymbolHelper.GetBoundSymbol(_model, node))
                    && node.Expression is IdentifierNameSyntax id
                    && SymbolEqualityComparer.Default.Equals(
                        SymbolHelper.GetBoundSymbol(_model, id), _chunkParameter))
                {
                    return SourceSyntax.WithOrigin(SyntaxFactory.IdentifierName("__entity_count"), node);
                }
                return base.VisitMemberAccessExpression(node);
            }

            public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
            {
                if (node.Declaration?.Variables.Count == 1)
                {
                    var loopVariable = node.Declaration.Variables[0];
                    var sourceVariable = SourceSyntax.Original(_model, loopVariable) as VariableDeclaratorSyntax;
                    if (sourceVariable != null
                        && SymbolEqualityComparer.Default.Equals(
                            _model.GetDeclaredSymbol(sourceVariable), _entityLoopVariable))
                    {
                        // Remove for-header, keep body
                        return Visit(node.Statement);
                    }
                }
                return base.VisitForStatement(node);
            }
        }
    }
}
