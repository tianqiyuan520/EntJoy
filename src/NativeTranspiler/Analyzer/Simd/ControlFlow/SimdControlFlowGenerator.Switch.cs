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

        private void GenerateSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = SymbolHelper.GetBoundType(_semanticModel, switchStmt.Expression);
            foreach (var section in switchStmt.Sections)
            {
                foreach (var label in section.Labels)
                {
                    if (label is CaseSwitchLabelSyntax or DefaultSwitchLabelSyntax) continue;
                    if (label is CasePatternSwitchLabelSyntax patternLabel
                        && IsSupportedSwitchPattern(patternLabel.Pattern, selectorType))
                        continue;
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                    return;
                }
            }

            bool hasPatternLabel = switchStmt.Sections
                .SelectMany(section => section.Labels)
                .Any(label => label is CasePatternSwitchLabelSyntax);
            bool hasNestedSwitchBreak = switchStmt.Sections.Any(section =>
                section.Statements.Any(statement => statement is not BreakStatementSyntax
                    && statement.DescendantNodesAndSelf().OfType<BreakStatementSyntax>()
                        .Any(breakStatement => IsBreakTargetingSwitch(breakStatement, switchStmt))));
            if (hasNestedSwitchBreak)
            {
                GenerateVaryingSwitchStatement(switchStmt);
                return;
            }
            if (_varAnalyzer.ClassifyExpression(switchStmt.Expression) >= VarKind.Varying)
            {
                GenerateVaryingSwitchStatement(switchStmt);
                return;
            }
            bool hasVaryingGuard = switchStmt.Sections
                .SelectMany(section => section.Labels)
                .OfType<CasePatternSwitchLabelSyntax>()
                .Any(label => label.WhenClause != null
                    && _varAnalyzer.ClassifyExpression(label.WhenClause.Condition) >= VarKind.Varying);
            if (hasPatternLabel && hasVaryingGuard)
            {
                GenerateVaryingSwitchStatement(switchStmt);
                return;
            }
            if (hasPatternLabel)
            {
                GenerateUniformPatternSwitchStatement(switchStmt);
                return;
            }

            string switchSelector = TryTranslateSwitchConstant(switchStmt.Expression, out var foldedSelector)
                ? foldedSelector : TranslateExpression(switchStmt.Expression).Trim();
            SimdMask switchEntry = _currentMask;
            string exitLabel = $"__switch_end_{_labelCounter++}";
            _switchStack.Push(new SwitchFrame
            {
                ExitLabel = exitLabel,
                BreakMaskVar = "",
                LoopDepthAtPush = _loopStack.Count
            });
            AppendLine($"switch ({switchSelector})");
            AppendLine("{");
            _indent++;
            try
            {
                foreach (var section in switchStmt.Sections)
                {
                    foreach (var label in section.Labels)
                    {
                        if (label is CaseSwitchLabelSyntax caseLabel)
                        {
                            if (!TryTranslateSwitchConstant(caseLabel.Value, out var foldedCase))
                            {
                                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                return;
                            }
                            AppendLine($"case {foldedCase}:");
                        }
                        else
                            AppendLine("default:");
                    }
                    _indent++;
                    _currentMask = switchEntry;
                    AppendLine("{");
                    _indent++;
                    foreach (var sectionStatement in section.Statements)
                    {
                        if (sectionStatement is BreakStatementSyntax) break;
                        GenerateStatement(sectionStatement);
                    }
                    AppendLine("break;");
                    _indent--;
                    AppendLine("}");
                    _indent--;
                }
            }
            finally
            {
                _switchStack.Pop();
            }
            _indent--;
            AppendLine("}");
            AppendLine($"{exitLabel}: ;");
            _currentMask = switchEntry;
            if (!_returnedMaskVar.IsEmpty)
            {
                string current = _currentMask.Text ?? SimdMask.AllTrueText;
                string afterReturn = $"__after_switch_return_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterReturn} = ({current}) & ~{_returnedMaskVar};");
                _currentMask = SimdMask.Of(afterReturn);
            }
            if (_bodyContinueMaskVar.Length != 0)
            {
                string current = _currentMask.Text ?? SimdMask.AllTrueText;
                string afterContinue = $"__after_switch_continue_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterContinue} = ({current}) & ~{_bodyContinueMaskVar};");
                _currentMask = SimdMask.Of(afterContinue);
            }
        }

        private static bool IsBreakTargetingSwitch(BreakStatementSyntax breakStatement, SwitchStatementSyntax switchStmt)
        {
            for (var ancestor = breakStatement.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ReferenceEquals(ancestor, switchStmt)) return true;
                if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or CommonForEachStatementSyntax or SwitchStatementSyntax)
                    return false;
            }
            return false;
        }

        private bool TryTranslateSwitchConstant(ExpressionSyntax expression, out string text)
        {
            text = "";
            if (expression.SyntaxTree != _semanticModel.SyntaxTree)
            {
                if (expression is LiteralExpressionSyntax literal
                    && literal.IsKind(SyntaxKind.NumericLiteralExpression))
                {
                    text = literal.Token.Text;
                    return true;
                }
                return false;
            }
            var constant = _semanticModel.GetConstantValue(expression);
            if (!constant.HasValue || constant.Value == null) return false;
            object value = constant.Value;
            if (value is bool b) { text = b ? "true" : "false"; return true; }
            if (value is char c)
            {
                text = ((int)c).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;
            }
            if (value is sbyte or byte or short or ushort or int)
            {
                text = System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
                return true;
            }
            if (value is uint u) { text = u.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u"; return true; }
            if (value is long l) { text = l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "LL"; return true; }
            if (value is ulong ul) { text = ul.ToString(System.Globalization.CultureInfo.InvariantCulture) + "ULL"; return true; }
            if (value is System.Enum)
            {
                text = System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }
    }
}
