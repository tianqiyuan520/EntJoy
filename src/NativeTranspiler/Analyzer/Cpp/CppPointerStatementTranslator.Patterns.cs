using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class CppPointerStatementTranslator : StatementTranslator
    {

        /// <summary>
        /// `switch` 语句 → C++ `switch`（仅常量 case + 整数/字符/布尔选择子）。任何不确定的形态
        /// 都返回 false，由基类写唯一标记让构建失败（绝不静默降级）。
        /// </summary>
        private bool TryTranslateSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = _semanticModel.GetTypeInfo(switchStmt.Expression).Type;
            if (selectorType == null || !IsSwitchableSelectorType(selectorType))
                return false;
            if (switchStmt.Sections.SelectMany(section => section.Labels).Any(label => label is CasePatternSwitchLabelSyntax))
                return TryTranslatePatternSwitchStatement(switchStmt);

            foreach (var section in switchStmt.Sections)
            {
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax)
                        continue;
                    if (label is not CaseSwitchLabelSyntax caseLabel)
                        return false;   // 模式 case（`case int x when ...`）/ `case var`
                    if (!_semanticModel.GetConstantValue(caseLabel.Value).HasValue)
                        return false;   // 非常量 case 值：C++ 要求整型常量表达式
                }
            }

            AppendIndent();
            _builder.Append("switch (");
            TranslateExpression(switchStmt.Expression);
            _builder.AppendLine(")");
            AppendIndent();
            _builder.AppendLine("{");
            _indentLevel++;
            foreach (var section in switchStmt.Sections)
            {
                foreach (var label in section.Labels)
                {
                    AppendIndent();
                    if (label is CaseSwitchLabelSyntax caseLabel)
                    {
                        _builder.Append("case ");
                        TranslateExpression(caseLabel.Value);
                        _builder.AppendLine(":");
                    }
                    else
                    {
                        _builder.AppendLine("default:");
                    }
                }

                _indentLevel++;
                foreach (var sectionStatement in section.Statements)
                    TranslateStatement(sectionStatement);
                _indentLevel--;
            }

            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            return true;
        }

        private bool TryTranslatePatternSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = _semanticModel.GetTypeInfo(switchStmt.Expression).Type;
            SwitchSectionSyntax? defaultSection = null;
            var caseSections = new List<SwitchSectionSyntax>();
            foreach (var section in switchStmt.Sections)
            {
                bool hasDefault = false, hasCase = false;
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax)
                    {
                        if (hasDefault) return false;
                        hasDefault = true;
                        continue;
                    }
                    if (label is CaseSwitchLabelSyntax)
                    {
                        hasCase = true;
                        continue;
                    }
                    if (label is CasePatternSwitchLabelSyntax patternLabel
                        && IsSupportedSwitchPattern(patternLabel.Pattern, selectorType))
                    {
                        hasCase = true;
                        continue;
                    }
                    return false;
                }
                if (!hasDefault && !hasCase) return false;
                if (hasDefault)
                {
                    if (defaultSection != null) return false;
                    defaultSection = section;
                }
                if (hasCase) caseSections.Add(section);
            }

            string selectorName = $"__ej_switch_value_{switchStmt.SpanStart}";
            AppendIndent();
            _builder.Append("auto ").Append(selectorName).Append(" = ");
            TranslateExpression(switchStmt.Expression);
            _builder.AppendLine(";");

            string exitLabel = PatternSwitchLabelScope.Length == 0
                ? $"__ej_pattern_switch_end_{_patternSwitchExitCounter++}"
                : $"__ej_pattern_switch_end_{PatternSwitchLabelScope}_{_patternSwitchExitCounter++}";
            _patternSwitchExitLabels[switchStmt] = exitLabel;
            bool first = true;
            foreach (var section in caseSections)
            {
                var labels = section.Labels.Where(label => label is not DefaultSwitchLabelSyntax).ToList();
                if (labels.Count == 0) continue;
                bool hasDeclarationPattern = labels.Any(label =>
                    label is CasePatternSwitchLabelSyntax patternLabel
                    && TryExtractDeclarationPatterns(patternLabel.Pattern, out var extracted, out _)
                    && extracted.Count > 0);
                if (hasDeclarationPattern)
                {
                    foreach (var label in labels)
                    {
                        string init = "";
                        string condition;
                        if (label is CasePatternSwitchLabelSyntax patternLabel
                            && TryExtractDeclarationPatterns(patternLabel.Pattern, out var declarations, out var remainingPatterns)
                            && declarations.Count > 0)
                        {
                            if (declarations.Any(declaration => !IsMatchingDeclarationPattern(declaration, selectorType))
                                || !TryGetDeclarationPatternsInit(declarations, selectorName, out init))
                                return false;
                            var parts = new List<string>();
                            foreach (var part in remainingPatterns)
                            {
                                string partCondition = BuildSwitchPatternCondition(selectorName, part, selectorType);
                                if (partCondition.Length == 0) return false;
                                parts.Add(partCondition);
                            }
                            condition = parts.Count == 0 ? "true" : string.Join(" && ", parts.Select(part => $"({part})"));
                            if (patternLabel.WhenClause != null)
                            {
                                string guard = CaptureExpression(patternLabel.WhenClause.Condition);
                                if (guard.Length == 0) return false;
                                condition = $"({condition} && ({guard}))";
                            }
                        }
                        else
                        {
                            condition = BuildSwitchPatternCondition(selectorName, label, selectorType);
                            if (condition.Length == 0) return false;
                        }
                        AppendIndent();
                        _builder.Append(first ? "if (" : "else if (");
                        if (init.Length != 0) _builder.Append(init).Append("; ");
                        _builder.Append(condition).AppendLine(")");
                        AppendPatternSwitchBody(section);
                        first = false;
                    }
                    continue;
                }
                var conditions = new List<string>();
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax) continue;
                    string condition = BuildSwitchPatternCondition(selectorName, label, selectorType);
                    if (condition.Length == 0) return false;
                    conditions.Add(condition);
                }
                if (conditions.Count == 0) continue;
                AppendIndent();
                _builder.Append(first ? "if (" : "else if (")
                    .Append(string.Join(" || ", conditions)).AppendLine(")");
                AppendPatternSwitchBody(section);
                first = false;
            }
            if (defaultSection != null)
            {
                if (first)
                {
                    AppendPatternSwitchBody(defaultSection);
                }
                else
                {
                    AppendIndent();
                    _builder.AppendLine("else");
                    AppendPatternSwitchBody(defaultSection);
                }
            }
            _patternSwitchExitLabels.Remove(switchStmt);
            AppendIndent();
            _builder.AppendLine($"{exitLabel}: ;");
            return true;
        }

        private bool TryGetPatternSwitchExitLabel(BreakStatementSyntax breakStatement, out string exitLabel)
        {
            exitLabel = "";
            for (var ancestor = breakStatement.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor is SwitchStatementSyntax switchStatement)
                    return _patternSwitchExitLabels.TryGetValue(switchStatement, out exitLabel!);
                if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or CommonForEachStatementSyntax)
                    return false;
            }
            return false;
        }

        private static bool TryExtractDeclarationPatterns(PatternSyntax pattern,
            out List<DeclarationPatternSyntax> declarations, out List<PatternSyntax> remainingPatterns)
        {
            declarations = new List<DeclarationPatternSyntax>();
            remainingPatterns = new List<PatternSyntax>();
            return CollectDeclarationPatterns(pattern, declarations, remainingPatterns);
        }

        private static bool CollectDeclarationPatterns(PatternSyntax pattern,
            List<DeclarationPatternSyntax> declarations, List<PatternSyntax> remainingPatterns)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized)
                pattern = parenthesized.Pattern;
            if (pattern is DeclarationPatternSyntax declared)
            {
                declarations.Add(declared);
                return true;
            }
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text == "and")
                return CollectDeclarationPatterns(binary.Left, declarations, remainingPatterns)
                    && CollectDeclarationPatterns(binary.Right, declarations, remainingPatterns);
            if (ContainsDeclarationPattern(pattern)) return false;
            remainingPatterns.Add(pattern);
            return true;
        }

        private static bool ContainsDeclarationPattern(PatternSyntax pattern)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized)
                pattern = parenthesized.Pattern;
            return pattern is DeclarationPatternSyntax
                || pattern is UnaryPatternSyntax unary && ContainsDeclarationPattern(unary.Pattern)
                || pattern is BinaryPatternSyntax binary
                && (ContainsDeclarationPattern(binary.Left) || ContainsDeclarationPattern(binary.Right));
        }

        private void AppendPatternSwitchBody(SwitchSectionSyntax section)
        {
            AppendIndent();
            _builder.AppendLine("{");
            _indentLevel++;
            foreach (var statement in section.Statements)
            {
                if (statement is BreakStatementSyntax) break;
                TranslateStatement(statement);
            }
            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
        }

        private bool IsSupportedSwitchPattern(PatternSyntax pattern, ITypeSymbol? selectorType)
        {
            if (pattern is ConstantPatternSyntax) return true;
            if (pattern is RelationalPatternSyntax relational
                && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=" or "==" or "!=")
                return true;
            if (pattern is TypePatternSyntax typePattern)
                return IsMatchingTypePattern(typePattern, selectorType);
            if (pattern is DeclarationPatternSyntax declaration)
                return IsMatchingDeclarationPattern(declaration, selectorType)
                    && TryGetDeclarationPatternInit(declaration, "__ej_switch_value", out _);
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return IsSupportedSwitchPattern(parenthesized.Pattern, selectorType);
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
                return IsSupportedSwitchPattern(negated.Pattern, selectorType);
            if (pattern is BinaryPatternSyntax binary
                && binary.OperatorToken.Text is "and" or "or")
                return IsSupportedSwitchPattern(binary.Left, selectorType)
                    && IsSupportedSwitchPattern(binary.Right, selectorType);
            return false;
        }

        private bool IsMatchingTypePattern(TypePatternSyntax pattern, ITypeSymbol? selectorType)
        {
            if (selectorType == null) return false;
            var patternType = _semanticModel.GetTypeInfo(pattern.Type).Type;
            return patternType != null
                && (SymbolEqualityComparer.Default.Equals(patternType, selectorType)
                    || patternType.SpecialType == SpecialType.System_Object);
        }

        private bool IsMatchingDeclarationPattern(DeclarationPatternSyntax pattern, ITypeSymbol? selectorType)
            => selectorType != null
                && _semanticModel.GetTypeInfo(pattern.Type).Type is { } declaredType
                && SymbolEqualityComparer.Default.Equals(declaredType, selectorType)
                && pattern.Designation is SingleVariableDesignationSyntax or DiscardDesignationSyntax;

        private bool TryGetDeclarationPatternInit(DeclarationPatternSyntax declaration, string selectorName,
            out string init)
            => TryGetDeclarationPatternsInit(new List<DeclarationPatternSyntax> { declaration }, selectorName, out init);

        private bool TryGetDeclarationPatternsInit(List<DeclarationPatternSyntax> declarations, string selectorName,
            out string init)
        {
            init = "";
            string? cppType = null;
            var pieces = new List<string>();
            foreach (var declaration in declarations)
            {
                if (_semanticModel.GetTypeInfo(declaration.Type).Type is not { } declaredType) return false;
                string declarationCppType = NativeTranspiler.MapCSharpTypeToCpp(declaredType);
                if (declarationCppType.Length == 0) return false;
                if (cppType == null) cppType = declarationCppType;
                else if (cppType != declarationCppType) return false;
                if (declaration.Designation is SingleVariableDesignationSyntax variable)
                    pieces.Add($"{variable.Identifier.Text} = {selectorName}");
                else if (declaration.Designation is not DiscardDesignationSyntax)
                    return false;
            }
            if (pieces.Count != 0)
                init = $"{cppType} {string.Join(", ", pieces)}";
            return cppType != null;
        }

        private string BuildSwitchPatternCondition(string selectorName, SwitchLabelSyntax label, ITypeSymbol? selectorType)
        {
            if (label is CaseSwitchLabelSyntax caseLabel)
                return $"({selectorName} == {CaptureExpression(caseLabel.Value)})";
            if (label is not CasePatternSwitchLabelSyntax patternLabel)
                return "";
            string condition = BuildSwitchPatternCondition(selectorName, patternLabel.Pattern, selectorType);
            if (condition.Length == 0) return "";
            if (patternLabel.WhenClause != null)
            {
                string guard = CaptureExpression(patternLabel.WhenClause.Condition);
                if (guard.Length == 0) return "";
                condition = $"({condition} && ({guard}))";
            }
            return condition;
        }

        private string BuildSwitchPatternCondition(string selectorName, PatternSyntax pattern, ITypeSymbol? selectorType)
        {
            if (pattern is ConstantPatternSyntax constant)
                return $"({selectorName} == {CaptureExpression(constant.Expression)})";
            if (pattern is RelationalPatternSyntax relational
                && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=" or "==" or "!=")
                return $"({selectorName} {relational.OperatorToken.Text} {CaptureExpression(relational.Expression)})";
            if (pattern is TypePatternSyntax typePattern
                && IsMatchingTypePattern(typePattern, selectorType))
                return "true";
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return BuildSwitchPatternCondition(selectorName, parenthesized.Pattern, selectorType);
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
            {
                string inner = BuildSwitchPatternCondition(selectorName, negated.Pattern, selectorType);
                return inner.Length == 0 ? "" : $"!({inner})";
            }
            if (pattern is BinaryPatternSyntax binary
                && binary.OperatorToken.Text is "and" or "or")
            {
                string left = BuildSwitchPatternCondition(selectorName, binary.Left, selectorType);
                string right = BuildSwitchPatternCondition(selectorName, binary.Right, selectorType);
                if (left.Length == 0 || right.Length == 0) return "";
                return $"({left} {(binary.OperatorToken.Text == "and" ? "&&" : "||")} {right})";
            }
            return "";
        }

        private static bool IsSwitchableSelectorType(ITypeSymbol type)
        {
            if (type.TypeKind == TypeKind.Enum
                && type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
                return IsSwitchableSelectorType(underlying);
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_Char:
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                    return true;
                default:
                    return false;
            }
        }

    }
}
