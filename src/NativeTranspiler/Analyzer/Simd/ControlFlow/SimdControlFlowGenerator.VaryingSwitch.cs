using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class SimdControlFlowGenerator
    {
        private void GenerateVaryingSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = SymbolHelper.GetBoundType(_semanticModel, switchStmt.Expression);
            string cppType = selectorType != null ? NativeTranspiler.MapCSharpTypeToCpp(selectorType) : "";
            string? simdType = GetSIMDTypeString(cppType);
            if (simdType == null && cppType == "unsigned int")
                simdType = "simd_value<int>";
            if (simdType == null
                && SimdVectorTypes.LeafName(cppType) is "unsigned char" or "signed char" or "unsigned short" or "short")
                simdType = "simd_value<int>";
            if (simdType != "simd_value<int>" && simdType != "simd_value<uint>")
            {
                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchStatement");
                return;
            }

            SwitchSectionSyntax? defaultSection = null;
            var caseSections = new List<SwitchSectionSyntax>();
            foreach (var section in switchStmt.Sections)
            {
                bool hasDefault = section.Labels.Any(label => label is DefaultSwitchLabelSyntax);
                bool hasCase = section.Labels.Any(label => label is CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax);
                if (section.Statements.Count == 0 || (!hasDefault && !hasCase) || (hasDefault && defaultSection != null))
                {
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchStatement");
                    return;
                }
                if (hasDefault)
                    defaultSection = section;
                if (hasCase)
                    caseSections.Add(section);
            }

            foreach (var section in switchStmt.Sections)
                foreach (var statement in section.Statements)
                {
                    var modified = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                    CollectWrites(statement, modified);
                    foreach (var symbol in modified)
                        PredeclareBranchVar(symbol);
                }

            SimdMask entry = _currentMask;
            SimdMask remaining = entry;
            string selectorTemp = $"__autosimd_switch_selector_{_maskCounter++}";
            string selectorExpression;
            if (_varAnalyzer.ClassifyExpression(switchStmt.Expression) >= VarKind.Varying)
                selectorExpression = selectorType?.SpecialType == SpecialType.System_Boolean
                    ? TranslateVaryingValue(switchStmt.Expression, "bool")
                    : TranslateExpression(switchStmt.Expression).Trim();
            else if (selectorType?.SpecialType == SpecialType.System_Boolean)
                selectorExpression = TranslateVaryingValue(switchStmt.Expression, "bool");
            else
            {
                string scalarSelector = TranslateExpression(switchStmt.Expression).Trim();
                selectorExpression = simdType == "simd_value<uint>"
                    ? $"{simdType}::broadcast(static_cast<unsigned int>({scalarSelector}))"
                    : $"{simdType}::broadcast(static_cast<int>({scalarSelector}))";
            }
            AppendLine($"{simdType} {selectorTemp} = {selectorExpression};");

            foreach (var section in caseSections)
            {
                var parts = new List<string>();
                var sectionPatternSymbols = new List<ILocalSymbol>();
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax) continue;
                    if (label is CaseSwitchLabelSyntax caseLabel)
                    {
                        if (!TryTranslateSwitchConstant(caseLabel.Value, out var caseText))
                        {
                            AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                            return;
                        }
                        parts.Add($"{selectorTemp} == {simdType}({NormalizeSwitchConstantForSimd(simdType, caseText)})");
                        continue;
                    }
                    if (label is CasePatternSwitchLabelSyntax declarationLabel
                        && TryExtractDeclarationPatterns(declarationLabel.Pattern, out var declarations, out var remainingPatterns)
                        && declarations.Count > 0)
                    {
                        if (sectionPatternSymbols.Count != 0
                            || declarations.Any(declaration => !IsMatchingDeclarationPattern(declaration, selectorType)))
                        {
                            AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                            return;
                        }
                        string declMask = "simd_mask::all_true()";
                        foreach (var remainingPattern in remainingPatterns)
                        {
                            if (!TryTranslateSwitchPatternMask(selectorTemp, simdType, remainingPattern, selectorType, out var partMask))
                            {
                                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                return;
                            }
                            declMask = $"({declMask} & ({partMask}))";
                        }
                        foreach (var declaration in declarations)
                        {
                            if (declaration.Designation is SingleVariableDesignationSyntax variable)
                            {
                                var sourceVariable = SourceSyntax.Original(_semanticModel, variable) as SingleVariableDesignationSyntax
                                    ?? variable;
                                if (_semanticModel.GetDeclaredSymbol(sourceVariable) is not ILocalSymbol patternSymbol)
                                {
                                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                    return;
                                }
                                if (!TryGetDeclarationPatternCppType(declaration, out string patternCppType, out _))
                                {
                                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                    return;
                                }
                                _varAnalyzer.RegisterPatternVariable(patternSymbol, patternCppType);
                                _patternVariableExpressions[patternSymbol] = selectorTemp;
                                sectionPatternSymbols.Add(patternSymbol);
                            }
                            else if (declaration.Designation is not DiscardDesignationSyntax)
                            {
                                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                return;
                            }
                        }
                        if (declarationLabel.WhenClause != null)
                        {
                            string guardMask = TranslateCondition(declarationLabel.WhenClause.Condition);
                            declMask = $"({declMask} & ({guardMask}))";
                        }
                        parts.Add(declMask);
                        continue;
                    }
                    if (label is CasePatternSwitchLabelSyntax patternLabel
                        && TryTranslateSwitchPatternMask(selectorTemp, simdType, patternLabel.Pattern, selectorType, out var patternMask))
                    {
                        if (patternLabel.WhenClause != null)
                        {
                            string guardMask = TranslateCondition(patternLabel.WhenClause.Condition);
                            patternMask = $"({patternMask} & ({guardMask}))";
                        }
                        parts.Add(patternMask);
                        continue;
                    }
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                    return;
                }

                string matched = $"__switch_matched_{_maskCounter++}";
                string next = $"__switch_remaining_{_maskCounter++}";
                AppendLine($"simd_mask {matched} = {remaining} & ({string.Join(" | ", parts)});");
                AppendLine($"simd_mask {next} = {remaining} & ~{matched};");
                remaining = SimdMask.Of(next);
                string sectionBreak = $"__switch_break_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {sectionBreak} = simd_mask::from_bool(false);");
                _switchStack.Push(new SwitchFrame
                {
                    ExitLabel = "",
                    BreakMaskVar = sectionBreak,
                    LoopDepthAtPush = _loopStack.Count
                });
                try
                {
                    EmitMaskedSwitchSection(section, SimdMask.Of(matched));
                }
                finally
                {
                    _switchStack.Pop();
                }
                foreach (var sectionPatternSymbol in sectionPatternSymbols)
                {
                    _varAnalyzer.UnregisterPatternVariable(sectionPatternSymbol);
                    _patternVariableExpressions.Remove(sectionPatternSymbol);
                }
            }

            if (defaultSection != null)
                EmitMaskedSwitchSection(defaultSection, remaining);

            _currentMask = entry;
            if (!_returnedMaskVar.IsEmpty)
            {
                string afterReturn = $"__after_switch_return_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterReturn} = {entry} & ~{_returnedMaskVar};");
                _currentMask = SimdMask.Of(afterReturn);
            }
            if (_bodyContinueMaskVar.Length != 0)
            {
                string current = _currentMask.Text ?? SimdMask.AllTrueText;
                string afterContinue = $"__after_switch_continue_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {afterContinue} = ({current}) & ~{_bodyContinueMaskVar};");
                _currentMask = SimdMask.Of(afterContinue);
            }
            if (_loopStack.Count > 0 && !_loopStack.Peek().BodyMaskVar.IsEmpty
                && entry != _loopStack.Peek().BodyMaskVar)
            {
                string postMask = $"__after_switch_lanes_{_maskCounter++}";
                AppendLine($"simd_mask {postMask} = {_currentMask} & {_loopStack.Peek().BodyMaskVar};");
                _currentMask = SimdMask.Of(postMask);
            }
        }

        private void EmitMaskedSwitchSection(SwitchSectionSyntax section, SimdMask active)
        {
            var statements = new List<StatementSyntax>();
            foreach (var statement in section.Statements)
            {
                if (statement is BreakStatementSyntax) break;
                statements.Add(statement);
            }
            if (statements.Count == 0) return;
            _currentMask = active;
            bool maskContinue = _loopStack.Count > 0 && !_loopStack.Peek().BodyMaskVar.IsEmpty;
            if (statements.Any(statement => HasControlFlowGoto(statement, maskContinue)))
                AppendLine($"if ({active}.any_true())");
            AppendLine("{");
            _indent++;
            string? switchBreak = _switchStack.Count > 0
                && _switchStack.Peek().LoopDepthAtPush == _loopStack.Count
                ? _switchStack.Peek().BreakMaskVar : null;
            for (var i = 0; i < statements.Count; i++)
            {
                if (i > 0 && switchBreak != null && switchBreak.Length != 0
                    && section.Statements.Any(statement => statement is not BreakStatementSyntax
                        && statement.DescendantNodesAndSelf().OfType<BreakStatementSyntax>().Any()))
                {
                    string live = $"__switch_live_lanes_{_maskCounter++}";
                    AppendLine($"simd_mask {live} = {active} & ~{switchBreak};");
                    _currentMask = SimdMask.Of(live);
                }
                GenerateStatement(statements[i]);
            }
            _indent--;
            AppendLine("}");
        }

        private void GenerateUniformPatternSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = SymbolHelper.GetBoundType(_semanticModel, switchStmt.Expression);
            SwitchSectionSyntax? defaultSection = null;
            var caseSections = new List<SwitchSectionSyntax>();
            foreach (var section in switchStmt.Sections)
            {
                bool hasDefault = false, hasCase = false;
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax)
                    {
                        hasDefault = true;
                        continue;
                    }
                    if (label is CaseSwitchLabelSyntax)
                    {
                        hasCase = true;
                        continue;
                    }
                    if (label is CasePatternSwitchLabelSyntax patternLabel
                        && IsSupportedSwitchPattern(patternLabel.Pattern, selectorType)
                        && (patternLabel.WhenClause == null
                            || _varAnalyzer.ClassifyExpression(patternLabel.WhenClause.Condition) < VarKind.Varying))
                    {
                        hasCase = true;
                        continue;
                    }
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                    return;
                }
                if (!hasDefault && !hasCase)
                {
                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                    return;
                }
                if (hasDefault)
                {
                    if (defaultSection != null)
                    {
                        AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchStatement");
                        return;
                    }
                    defaultSection = section;
                }
                if (hasCase) caseSections.Add(section);
            }

            string selectorName = $"__autosimd_uniform_switch_selector_{_maskCounter++}";
            AppendLine($"auto {selectorName} = {TranslateExpression(switchStmt.Expression).Trim()};");
            var modified = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var section in switchStmt.Sections)
                foreach (var sectionStatement in section.Statements)
                    CollectWrites(sectionStatement, modified);
            foreach (var symbol in modified)
                PredeclareBranchVar(symbol);
            SimdMask entry = _currentMask;
            string switchExitLabel = $"__switch_end_{_labelCounter++}";
            _switchStack.Push(new SwitchFrame
            {
                ExitLabel = switchExitLabel,
                BreakMaskVar = "",
                LoopDepthAtPush = _loopStack.Count
            });
            try
            {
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
                            {
                                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                return;
                            }
                            var parts = new List<string>();
                            foreach (var part in remainingPatterns)
                            {
                                string partCondition = BuildUniformSwitchPatternCondition(selectorName, part, selectorType);
                                if (partCondition.Length == 0)
                                {
                                    AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                    return;
                                }
                                parts.Add(partCondition);
                            }
                            condition = parts.Count == 0 ? "true" : string.Join(" && ", parts.Select(part => $"({part})"));
                            if (patternLabel.WhenClause != null)
                            {
                                string guard = TranslateExpression(patternLabel.WhenClause.Condition).Trim();
                                condition = $"({condition} && ({guard}))";
                            }
                        }
                        else
                        {
                            condition = BuildUniformSwitchLabelCondition(selectorName, label, selectorType);
                            if (condition.Length == 0)
                            {
                                AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                                return;
                            }
                        }
                        string initPrefix = init.Length != 0 ? init + "; " : "";
                        AppendLine($"{(first ? "if" : "else if")} ({initPrefix}{condition})");
                        EmitUniformPatternSwitchSection(section);
                        first = false;
                    }
                    continue;
                }
                var conditions = new List<string>();
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax) continue;
                    string condition = BuildUniformSwitchLabelCondition(selectorName, label, selectorType);
                    if (condition.Length == 0)
                    {
                        AppendLine($"// {UnsupportedMarkers.Stmt}SIMD_SwitchLabel");
                        return;
                    }
                    conditions.Add(condition);
                }
                if (conditions.Count == 0) continue;
                AppendLine($"{(first ? "if" : "else if")} ({string.Join(" || ", conditions)})");
                EmitUniformPatternSwitchSection(section);
                first = false;
            }
            if (defaultSection != null)
            {
                if (!first) AppendLine("else");
                EmitUniformPatternSwitchSection(defaultSection);
            }
            }
            finally
            {
                _switchStack.Pop();
            }
            AppendLine($"{switchExitLabel}: ;");
            _currentMask = entry;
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

        private void EmitUniformPatternSwitchSection(SwitchSectionSyntax section)
        {
            bool hasStatement = false;
            foreach (var statement in section.Statements)
            {
                if (statement is BreakStatementSyntax) break;
                if (!hasStatement)
                {
                    AppendLine("{");
                    _indent++;
                    hasStatement = true;
                }
                GenerateStatement(statement);
            }
            if (!hasStatement) return;
            _indent--;
            AppendLine("}");
        }

        private string BuildUniformSwitchLabelCondition(string selector, SwitchLabelSyntax label, ITypeSymbol? selectorType)
        {
            if (label is CaseSwitchLabelSyntax caseLabel)
            {
                if (!TryTranslateSwitchConstant(caseLabel.Value, out var caseText)) return "";
                return $"({selector} == {caseText})";
            }
            if (label is not CasePatternSwitchLabelSyntax patternLabel) return "";
            string condition = BuildUniformSwitchPatternCondition(selector, patternLabel.Pattern, selectorType);
            if (condition.Length == 0) return "";
            if (patternLabel.WhenClause != null)
            {
                string guard = TranslateExpression(patternLabel.WhenClause.Condition).Trim();
                condition = $"({condition} && ({guard}))";
            }
            return condition;
        }

        private string BuildUniformSwitchPatternCondition(string selector, PatternSyntax pattern, ITypeSymbol? selectorType)
        {
            bool unsigned32 = IsUnsigned32SwitchSelector(selectorType);
            if (pattern is ConstantPatternSyntax constant)
            {
                if (!TryTranslateSwitchConstant(constant.Expression, out var text)) return "";
                return unsigned32
                    ? $"({selector} == static_cast<unsigned int>({text}))"
                    : $"({selector} == {text})";
            }
            if (pattern is RelationalPatternSyntax relational
                && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=" or "==" or "!=")
            {
                if (!TryTranslateSwitchConstant(relational.Expression, out var text)) return "";
                return unsigned32
                    ? $"({selector} {relational.OperatorToken.Text} static_cast<unsigned int>({text}))"
                    : $"({selector} {relational.OperatorToken.Text} {text})";
            }
            if (pattern is TypePatternSyntax typePattern
                && IsMatchingTypePattern(typePattern, selectorType))
                return "true";
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return BuildUniformSwitchPatternCondition(selector, parenthesized.Pattern, selectorType);
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
            {
                string inner = BuildUniformSwitchPatternCondition(selector, negated.Pattern, selectorType);
                return inner.Length == 0 ? "" : $"!({inner})";
            }
            if (pattern is BinaryPatternSyntax binary
                && binary.OperatorToken.Text is "and" or "or")
            {
                string left = BuildUniformSwitchPatternCondition(selector, binary.Left, selectorType);
                string right = BuildUniformSwitchPatternCondition(selector, binary.Right, selectorType);
                if (left.Length == 0 || right.Length == 0) return "";
                return $"({left} {(binary.OperatorToken.Text == "and" ? "&&" : "||")} {right})";
            }
            return "";
        }

        private bool TryTranslateSwitchPatternMask(string selector, string simdType, PatternSyntax pattern,
            ITypeSymbol? selectorType, out string mask)
        {
            mask = "";
            bool unsigned32 = IsUnsigned32SwitchSelector(selectorType);
            if (pattern is ConstantPatternSyntax constant)
            {
                if (!TryTranslateSwitchConstant(constant.Expression, out var text)) return false;
                mask = $"({selector} == {TranslateSwitchMaskConstant(simdType, text, unsigned32)})";
                return true;
            }
            if (pattern is RelationalPatternSyntax relational
                && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=" or "==" or "!="
                && TryTranslateSwitchConstant(relational.Expression, out var constantText))
            {
                string vectorConstant = TranslateSwitchMaskConstant(simdType, constantText, unsigned32);
                if (unsigned32 && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=")
                {
                    string helper = relational.OperatorToken.Text switch
                    {
                        "<" => "simd_lt_u32",
                        "<=" => "simd_le_u32",
                        ">" => "simd_gt_u32",
                        _ => "simd_ge_u32"
                    };
                    mask = $"{helper}({selector}, {vectorConstant})";
                }
                else
                    mask = $"({selector} {relational.OperatorToken.Text} {vectorConstant})";
                return true;
            }
            if (pattern is TypePatternSyntax typePattern
                && IsMatchingTypePattern(typePattern, selectorType))
            {
                mask = "simd_mask::all_true()";
                return true;
            }
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return TryTranslateSwitchPatternMask(selector, simdType, parenthesized.Pattern, selectorType, out mask);
            if (pattern is UnaryPatternSyntax negated
                && negated.OperatorToken.Text == "not"
                && TryTranslateSwitchPatternMask(selector, simdType, negated.Pattern, selectorType, out var innerMask))
            {
                mask = $"(~{innerMask})";
                return true;
            }
            if (pattern is BinaryPatternSyntax binary
                && binary.OperatorToken.Text is "and" or "or"
                && TryTranslateSwitchPatternMask(selector, simdType, binary.Left, selectorType, out var leftMask)
                && TryTranslateSwitchPatternMask(selector, simdType, binary.Right, selectorType, out var rightMask))
            {
                mask = $"({leftMask} {(binary.OperatorToken.Text == "and" ? "&" : "|")} {rightMask})";
                return true;
            }
            return false;
        }

        private bool IsSupportedSwitchPattern(PatternSyntax pattern, ITypeSymbol? selectorType)
        {
            if (TryExtractDeclarationPatterns(pattern, out var declarations, out var remainingPatterns)
                && declarations.Count > 0)
            {
                if (declarations.Any(declaration => !IsMatchingDeclarationPattern(declaration, selectorType))) return false;
                foreach (var part in remainingPatterns)
                    if (!IsSupportedSwitchPattern(part, selectorType)) return false;
                return true;
            }
            return TryTranslateSwitchPatternMask("__autosimd_selector", "simd_value<int>", pattern, selectorType, out _);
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
        {
            if (selectorType == null
                || pattern.Designation is not (SingleVariableDesignationSyntax or DiscardDesignationSyntax))
                return false;
            if (pattern.SyntaxTree != _semanticModel.SyntaxTree)
                return TryGetDeclarationPatternCppType(pattern, out _, out var specialType)
                    && specialType == selectorType.SpecialType;
            return _semanticModel.GetTypeInfo(pattern.Type).Type is { } declaredType
                && SymbolEqualityComparer.Default.Equals(declaredType, selectorType);
        }

        private bool TryGetDeclarationPatternCppType(DeclarationPatternSyntax declaration,
            out string cppType, out SpecialType specialType)
        {
            cppType = "";
            specialType = SpecialType.None;
            if (declaration.SyntaxTree == _semanticModel.SyntaxTree)
            {
                if (_semanticModel.GetTypeInfo(declaration.Type).Type is not { } declaredType) return false;
                cppType = NativeTranspiler.MapCSharpTypeToCpp(declaredType);
                specialType = declaredType.SpecialType;
                return cppType.Length != 0;
            }
            if (declaration.Type is not PredefinedTypeSyntax predefined) return false;
            specialType = predefined.Keyword.Kind() switch
            {
                SyntaxKind.BoolKeyword => SpecialType.System_Boolean,
                SyntaxKind.ByteKeyword => SpecialType.System_Byte,
                SyntaxKind.SByteKeyword => SpecialType.System_SByte,
                SyntaxKind.ShortKeyword => SpecialType.System_Int16,
                SyntaxKind.UShortKeyword => SpecialType.System_UInt16,
                SyntaxKind.IntKeyword => SpecialType.System_Int32,
                SyntaxKind.UIntKeyword => SpecialType.System_UInt32,
                SyntaxKind.LongKeyword => SpecialType.System_Int64,
                SyntaxKind.ULongKeyword => SpecialType.System_UInt64,
                SyntaxKind.CharKeyword => SpecialType.System_Char,
                SyntaxKind.FloatKeyword => SpecialType.System_Single,
                SyntaxKind.DoubleKeyword => SpecialType.System_Double,
                _ => SpecialType.None
            };
            if (specialType == SpecialType.None) return false;
            cppType = NativeTranspiler.MapCSharpTypeToCpp(_semanticModel.Compilation.GetSpecialType(specialType));
            return cppType.Length != 0;
        }

        private bool TryGetDeclarationPatternsInit(List<DeclarationPatternSyntax> declarations, string selectorName,
            out string init)
        {
            init = "";
            string? cppType = null;
            var pieces = new List<string>();
            foreach (var declaration in declarations)
            {
                if (!TryGetDeclarationPatternCppType(declaration, out string declarationCppType, out _)) return false;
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

        private static bool TryExtractDeclarationPattern(PatternSyntax pattern,
            out DeclarationPatternSyntax? declaration, out List<PatternSyntax> remainingPatterns)
        {
            declaration = null;
            remainingPatterns = new List<PatternSyntax>();
            return CollectDeclarationPattern(pattern, ref declaration, remainingPatterns);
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

        private static bool CollectDeclarationPattern(PatternSyntax pattern,
            ref DeclarationPatternSyntax? declaration, List<PatternSyntax> remainingPatterns)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized)
                pattern = parenthesized.Pattern;
            if (pattern is DeclarationPatternSyntax declared)
            {
                if (declaration != null) return false;
                declaration = declared;
                return true;
            }
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text == "and")
                return CollectDeclarationPattern(binary.Left, ref declaration, remainingPatterns)
                    && CollectDeclarationPattern(binary.Right, ref declaration, remainingPatterns);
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

        private static string NormalizeSwitchConstantForSimd(string simdType, string text)
            => simdType == "simd_value<int>" && text == "true" ? "1"
                : simdType == "simd_value<int>" && text == "false" ? "0"
                : text;

        private static string TranslateSwitchMaskConstant(string simdType, string text, bool unsigned32)
            => unsigned32
                ? $"simd_value<int>(static_cast<int>(static_cast<unsigned int>({text})))"
                : $"{simdType}({NormalizeSwitchConstantForSimd(simdType, text)})";

        private static bool IsUnsigned32SwitchSelector(ITypeSymbol? selectorType)
        {
            if (selectorType == null) return false;
            if (selectorType.TypeKind == TypeKind.Enum && selectorType is INamedTypeSymbol enumType)
                selectorType = enumType.EnumUnderlyingType;
            return selectorType?.SpecialType == SpecialType.System_UInt32;
        }

    }
}
