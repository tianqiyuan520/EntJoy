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

        // IfStatement → mask push/pop

        private void GenerateIfStatement(IfStatementSyntax stmt)
        {
            foreach (var symbol in AnalyzeModifiedVars(stmt))
                PredeclareBranchVar(symbol);

            SimdMask entry = _currentMask;
            if (_isUniformScalarLoop && stmt.Else == null && IsSingleContinue(stmt.Statement))
            {
                string active = $"__active_{_labelCounter++}";
                AppendLine($"simd_mask {active} = {entry} & ~({TranslateCondition(stmt.Condition)});");
                _currentMask = active;
                if (_loopStack.Count > 0 && _loopStack.Peek().TrackerVar.IsEmpty)
                {
                    string label = _loopStack.Peek().ContinueLabel;
                    _gotoTargets.Add(label);
                    AppendLine($"if (!{active}.any_true()) {{ goto {label}; }}");
                }
                else
                    AppendLine($"if (!{active}.any_true()) {{ continue; }}");
                return;
            }

            SimdMask remaining = entry;
            for (var branch = stmt; ; )
            {
                _currentMask = remaining;
                string condition = TranslateCondition(branch.Condition);
                string active;
                if (branch.Else == null)
                {
                    active = remaining.IsAllTrue ? $"({condition})" : $"({remaining} & {condition})";
                }
                else
                {
                    string matched = $"__condition_{_maskCounter++}";
                    AppendLine($"simd_mask {matched} = {condition};");
                    active = matched;
                    if (!remaining.IsAllTrue)
                    {
                        active = $"__matched_{_maskCounter++}";
                        AppendLine($"simd_mask {active} = {remaining} & {matched};");
                    }

                    string next = $"__remaining_lanes_{_maskCounter++}";
                    AppendLine($"simd_mask {next} = {remaining} & ~{matched};");
                    remaining = next;
                }
                EmitMaskedBranch(branch.Statement, active);
                if (branch.Else != null && _chunkPrefixTermination && !_returnedMaskVar.IsEmpty)
                {
                    string nextRemaining = $"__remaining_after_return_{_maskCounter++}";
                    AppendLine($"simd_mask {nextRemaining} = {remaining} & ~{_returnedMaskVar};");
                    remaining = nextRemaining;
                }
                if (branch.Else == null) break;
                if (branch.Else.Statement is IfStatementSyntax nextBranch)
                    branch = nextBranch;
                else
                {
                    EmitMaskedBranch(branch.Else.Statement, remaining);
                    break;
                }
            }

            _currentMask = entry;
            if (!_returnedMaskVar.IsEmpty)
            {
                string afterReturn = $"__after_return_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterReturn} = {entry} & ~{_returnedMaskVar};");
                _currentMask = SimdMask.Of(afterReturn);
            }
            if (_switchStack.Count > 0
                && _switchStack.Peek().LoopDepthAtPush == _loopStack.Count
                && _switchStack.Peek().BreakMaskVar.Length != 0)
            {
                string afterSwitchBreak = $"__after_switch_break_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterSwitchBreak} = {_currentMask} & ~{_switchStack.Peek().BreakMaskVar};");
                _currentMask = SimdMask.Of(afterSwitchBreak);
            }
            if (_bodyContinueMaskVar.Length != 0)
            {
                string current = _currentMask.Text ?? SimdMask.AllTrueText;
                string afterContinue = $"__after_if_continue_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterContinue} = ({current}) & ~{_bodyContinueMaskVar};");
                _currentMask = SimdMask.Of(afterContinue);
            }
            // A branch that breaks or continues removes lanes from the loop body mask.
            if (_loopStack.Count > 0 && !_loopStack.Peek().BodyMaskVar.IsEmpty
                && entry != _loopStack.Peek().BodyMaskVar)
            {
                string postMask = $"__after_if_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {postMask} = {_currentMask} & {_loopStack.Peek().BodyMaskVar};");
                _currentMask = SimdMask.Of(postMask);
            }
        }

        private void EmitMaskedBranch(StatementSyntax statement, SimdMask active)
        {
            if (statement is BlockSyntax { Statements.Count: 0 }) return;
            _currentMask = active;
            bool maskContinue = _loopStack.Count > 0 && !_loopStack.Peek().BodyMaskVar.IsEmpty;
            if (HasControlFlowGoto(statement, maskContinue))
                AppendLine($"if ({active}.any_true())");
            GenerateBlock(EnsureBlock(statement), skipBraces: false);
        }
        private static bool IsSingleContinue(StatementSyntax stmt)
        {
            if (stmt is ContinueStatementSyntax) return true;
            if (stmt is BlockSyntax blk && blk.Statements.Count == 1
                && blk.Statements[0] is ContinueStatementSyntax) return true;
            return false;
        }

        // Save-blend: precise variable modification analysis

        /// <summary>
        /// Analyze an if-else chain and collect all variables that are written in any branch.
        /// </summary>
        private HashSet<ISymbol> AnalyzeModifiedVars(IfStatementSyntax ifStmt)
        {
            var modified = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var current = ifStmt;

            while (true)
            {
                CollectWrites(current.Statement, modified);
                if (current.Else == null) break;
                if (current.Else.Statement is IfStatementSyntax nextIf)
                    current = nextIf;
                else
                {
                    CollectWrites(current.Else.Statement, modified);
                    break;
                }
            }
            return modified;
        }

        /// <summary>
        /// Recursively collect variable write targets from a statement.
        /// Handles: assignments (a = ..., a += ..., a ^= ...), ++/--, ref parameters (conservative).
        /// </summary>
        private void CollectWrites(StatementSyntax stmt, HashSet<ISymbol> vars)
        {
            foreach (var node in stmt.DescendantNodesAndSelf())
            {
                if (node is AssignmentExpressionSyntax assign && assign.Left is IdentifierNameSyntax id
                    && SymbolHelper.GetBoundSymbol(_semanticModel, id) is { } assignmentSymbol
                    && assignmentSymbol is ILocalSymbol or IParameterSymbol)
                    vars.Add(assignmentSymbol);
                else if (node is PostfixUnaryExpressionSyntax postfix && postfix.Operand is IdentifierNameSyntax id2
                    && SymbolHelper.GetBoundSymbol(_semanticModel, id2) is { } postfixSymbol
                    && postfixSymbol is ILocalSymbol or IParameterSymbol)
                    vars.Add(postfixSymbol);
                // Prefix unary: ONLY ++a / --a are writes. Unary minus (-a) / !a / ~a are reads —
                //   treating them as writes caused redundant save/blend (e.g. else v = -a * 3f
                //   wrongly saved+blended v_a even though a is never modified).
                else if (node is PrefixUnaryExpressionSyntax prefix
                    && prefix.Operand is IdentifierNameSyntax id3
                    && (prefix.OperatorToken.IsKind(SyntaxKind.PlusPlusToken)
                        || prefix.OperatorToken.IsKind(SyntaxKind.MinusMinusToken)))
                {
                    if (SymbolHelper.GetBoundSymbol(_semanticModel, id3) is { } prefixSymbol
                        && prefixSymbol is ILocalSymbol or IParameterSymbol)
                        vars.Add(prefixSymbol);
                }
            }
        }

        /// <summary>Pre-declare a branch-written varying var at the outer scope.</summary>
        private void PredeclareBranchVar(ISymbol symbol)
        {
            if (symbol.Name == _indexParamName) return;
            if (!_variableSymbols.TryGetValue(symbol, out var mInfo)) return;
            if (_forLoopVars.Contains(symbol)) return;
            if (mInfo.Kind < VarKind.Varying || _varDeclEmitted.Contains(mInfo)) return;
            string name = mInfo.Name;
            string vType = GetSIMDTypeString(mInfo.CppType);
            if (vType == null) return;
            // 初始化为 broadcast(0)：移除 save-blend 后，首个分支的 blend 会读旧值；
            //   未初始化的 varying 局部变量（float r; 由 if/else 定值）需先归零避免读垃圾。
            AppendLine($"{vType} {VectorVariableName(name)} = {(mInfo.CppType == "float" ? "0.0f" : "0")};");
            _varDeclEmitted.Add(mInfo);
        }
    }
}
