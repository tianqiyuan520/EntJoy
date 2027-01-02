using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineTypeRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineMathRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineBindingRules;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    internal sealed partial class SimdStraightLine
    {

        /// <summary>Unrolls a canonical ascending/descending fixed-trip-count for-loop into straight-line statements.</summary>
        private SimdStraightLineStmt? LowerFixedForLoop(ForStatementSyntax forLoop)
        {
            if (forLoop.Declaration == null || !IsInt32Type(_model, forLoop.Declaration.Type)
                || forLoop.Declaration.Variables.Count != 1
                || forLoop.Declaration.Variables[0].Initializer is not { } initializer
                || !TryGetIntConstant(initializer.Value, out var start))
                return RejectStatement("only fixed int for-loops with a literal start and single declarator can be unrolled by StraightLine");
            var loopName = forLoop.Declaration.Variables[0].Identifier.Text;
            if (forLoop.Condition is not BinaryExpressionSyntax condition)
                return RejectStatement("fixed-loop condition must be a comparison");
            int bound;
            bool ascending, inclusive;
            if (TryGetIdentifier(condition.Left, out var leftName) && leftName == loopName
                && TryGetIntConstant(condition.Right, out bound))
            {
                if (condition.IsKind(SyntaxKind.LessThanExpression)) { ascending = true; inclusive = false; }
                else if (condition.IsKind(SyntaxKind.LessThanOrEqualExpression)) { ascending = true; inclusive = true; }
                else if (condition.IsKind(SyntaxKind.GreaterThanExpression)) { ascending = false; inclusive = false; }
                else if (condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)) { ascending = false; inclusive = true; }
                else return RejectStatement("unsupported fixed-loop comparison operator");
            }
            else if (TryGetIdentifier(condition.Right, out var rightName) && rightName == loopName
                && TryGetIntConstant(condition.Left, out bound))
            {
                if (condition.IsKind(SyntaxKind.GreaterThanExpression)) { ascending = true; inclusive = false; }
                else if (condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)) { ascending = true; inclusive = true; }
                else if (condition.IsKind(SyntaxKind.LessThanExpression)) { ascending = false; inclusive = false; }
                else if (condition.IsKind(SyntaxKind.LessThanOrEqualExpression)) { ascending = false; inclusive = true; }
                else return RejectStatement("unsupported fixed-loop comparison operator");
            }
            else return RejectStatement("fixed-loop condition must compare the loop counter with a constant");

            if (forLoop.Incrementors.Count != 1)
                return RejectStatement("only a single constant-step fixed-loop incrementor can be unrolled by StraightLine");
            int step = 0;
            var incrementor = forLoop.Incrementors[0];
            if (incrementor is PostfixUnaryExpressionSyntax postfix && TryGetIdentifier(postfix.Operand, out var postfixName)
                && postfixName == loopName
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
                step = postfix.IsKind(SyntaxKind.PostIncrementExpression) ? 1 : -1;
            else if (incrementor is PrefixUnaryExpressionSyntax prefix && TryGetIdentifier(prefix.Operand, out var prefixName)
                && prefixName == loopName
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                step = prefix.IsKind(SyntaxKind.PreIncrementExpression) ? 1 : -1;
            else if (incrementor is AssignmentExpressionSyntax stepAssignment
                && TryGetIdentifier(stepAssignment.Left, out var stepTarget) && stepTarget == loopName)
            {
                if (stepAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && stepAssignment.Right is BinaryExpressionSyntax stepBinary
                    && (stepBinary.IsKind(SyntaxKind.AddExpression) || stepBinary.IsKind(SyntaxKind.SubtractExpression))
                    && TryGetIdentifier(stepBinary.Left, out var stepLeft) && stepLeft == loopName
                    && TryGetIntConstant(stepBinary.Right, out var delta))
                    step = stepBinary.IsKind(SyntaxKind.AddExpression) ? delta : -delta;
                else if (stepAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && stepAssignment.Right is BinaryExpressionSyntax addBinary && addBinary.IsKind(SyntaxKind.AddExpression)
                    && TryGetIntConstant(addBinary.Left, out var commutative) && TryGetIdentifier(addBinary.Right, out var stepRight)
                    && stepRight == loopName)
                    step = commutative;
                else if ((stepAssignment.IsKind(SyntaxKind.AddAssignmentExpression)
                        || stepAssignment.IsKind(SyntaxKind.SubtractAssignmentExpression))
                    && TryGetIntConstant(stepAssignment.Right, out var compoundDelta))
                    step = stepAssignment.IsKind(SyntaxKind.AddAssignmentExpression) ? compoundDelta : -compoundDelta;
                else return RejectStatement("only ++/-- or additive constant fixed-loop increments can be unrolled by StraightLine");
            }
            else return RejectStatement("only ++/-- or additive constant fixed-loop increments can be unrolled by StraightLine");
            if (step == 0)
                return RejectStatement("fixed-loop step must be non-zero");
            if ((step > 0) != ascending)
                return RejectStatement("fixed-loop condition and step direction disagree");

            if (forLoop.Statement.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>().Any()
                || forLoop.Statement.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                    .Any(a => TryGetIdentifier(a.Left, out var assignedName) && assignedName == loopName)
                || forLoop.Statement.DescendantNodesAndSelf().OfType<PrefixUnaryExpressionSyntax>()
                    .Any(u => (u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression))
                        && TryGetIdentifier(u.Operand, out var prefixMutated) && prefixMutated == loopName)
                || forLoop.Statement.DescendantNodesAndSelf().OfType<PostfixUnaryExpressionSyntax>()
                    .Any(u => (u.IsKind(SyntaxKind.PostIncrementExpression) || u.IsKind(SyntaxKind.PostDecrementExpression))
                        && TryGetIdentifier(u.Operand, out var postfixMutated) && postfixMutated == loopName)
                || forLoop.Statement.DescendantNodesAndSelf().OfType<ArgumentSyntax>()
                    .Any(arg => arg.RefOrOutKeyword.RawKind != 0
                        && TryGetIdentifier(arg.Expression, out var byRefName) && byRefName == loopName))
                return RejectStatement("nested loops, declarations or counter writes inside an unrolled loop body are not supported by StraightLine");

            var iterationValues = new List<int>();
            var tooManyIterations = false;
            for (long value = start; ascending ? (inclusive ? value <= bound : value < bound) : (inclusive ? value >= bound : value > bound); value += step)
            {
                if (iterationValues.Count >= 64)
                {
                    tooManyIterations = true;
                    break;
                }
                iterationValues.Add((int)value);
            }
            if (tooManyIterations)
                return RejectStatement("fixed loop exceeds the StraightLine unroll limit of 64 iterations");
            if (iterationValues.Count == 0)
                return new SimdStraightLineBlock(new SimdStraightLineStmt[0], "Unrolled loop: 0 iterations");

            var savedLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(_locals, SymbolEqualityComparer.Default);
            var savedSites = new Dictionary<ILocalSymbol, (List<SimdStraightLineStmt> List, int Index)>(_declarationSites, SymbolEqualityComparer.Default);
            var savedIdentities = new Dictionary<ILocalSymbol, string>(_nameIdentities, SymbolEqualityComparer.Default);
            var savedLaneGuard = _laneGuard;
            var savedBreakMask = _unrollBreakMaskName;
            var breakMaskName = HasDirectLoopBreak(forLoop.Statement) ? $"__autosimd_break_lanes_{_laneGuardCounter++}" : null;
            _unrollBreakMaskName = breakMaskName;
            SimdStraightLineExpr? iterationGuard = savedLaneGuard;
            if (breakMaskName != null)
            {
                var alive = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression",
                    new SimdStraightLineName(SimdStraightLineType.Mask, breakMaskName));
                iterationGuard = savedLaneGuard == null ? alive
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedLaneGuard, alive);
            }
            var statements = new List<SimdStraightLineStmt>();
            if (breakMaskName != null)
                statements.Add(new SimdStraightLineDeclaration(breakMaskName, SimdStraightLineType.Mask,
                    new SimdStraightLineLiteral(SimdStraightLineType.Mask, "simd_mask::from_bool(false)")));
            var loopType = SimdStraightLineType.Int;
            if (DeclaredLocal(_model, forLoop.Declaration.Variables[0]) is { } unrolledSymbol)
                _declarationSites[unrolledSymbol] = (statements, statements.Count);
            statements.Add(new SimdStraightLineDeclaration(loopName, loopType,
                new SimdStraightLineLiteral(loopType, iterationValues[0].ToString(System.Globalization.CultureInfo.InvariantCulture))));
            if (DeclaredLocal(_model, forLoop.Declaration.Variables[0]) is { } unrolledCounterSymbol)
                _locals[unrolledCounterSymbol] = loopType;
            for (var iteration = 0; iteration < iterationValues.Count; iteration++)
            {
                if (iteration > 0)
                    statements.Add(new SimdStraightLineAssign(new SimdStraightLineName(loopType, loopName),
                        new SimdStraightLineLiteral(loopType, iterationValues[iteration].ToString(System.Globalization.CultureInfo.InvariantCulture))));
                var previousUnrolling = _insideUnrolling;
                _insideUnrolling = true;
                _laneGuard = iterationGuard;
                SimdStraightLineStmt[]? bodyStatements;
                try { bodyStatements = LowerBranchStatements(forLoop.Statement); }
                finally
                {
                    _insideUnrolling = previousUnrolling;
                    _laneGuard = savedLaneGuard;
                }
                if (bodyStatements == null)
                {
                    _unrollBreakMaskName = savedBreakMask;
                    return null;
                }
                statements.AddRange(bodyStatements);
            }
            _laneGuard = savedLaneGuard;
            _unrollBreakMaskName = savedBreakMask;
            foreach (var pair in _locals)
                if (savedLocals.TryGetValue(pair.Key, out var prior) && prior != pair.Value && pair.Value.IsVector)
                    savedLocals[pair.Key] = pair.Value;
            RestoreLocals(savedLocals);
            _declarationSites.Clear();
            foreach (var pair in savedSites) _declarationSites[pair.Key] = pair.Value;
            return new SimdStraightLineBlock(statements.ToArray(), $"Unrolled loop: {iterationValues.Count} iterations", isScope: true);
        }

        private static bool HasDirectLoopBreak(StatementSyntax statement)
        {
            if (statement is BreakStatementSyntax) return true;
            if (statement is ForStatementSyntax || statement is WhileStatementSyntax || statement is DoStatementSyntax) return false;
            if (statement is BlockSyntax block)
            {
                foreach (var child in block.Statements)
                    if (HasDirectLoopBreak(child)) return true;
                return false;
            }
            if (statement is IfStatementSyntax branch)
                return HasDirectLoopBreak(branch.Statement) || (branch.Else != null && HasDirectLoopBreak(branch.Else.Statement));
            return false;
        }

        private static bool TryGetLoopTerminatedBlock(StatementSyntax statement, out StatementSyntax[] prefix, out bool isBreak)
        {
            StatementSyntax[] statements;
            if (statement is BlockSyntax block)
            {
                statements = new StatementSyntax[block.Statements.Count];
                for (var i = 0; i < statements.Length; i++) statements[i] = block.Statements[i];
            }
            else
            {
                statements = new[] { statement };
            }
            prefix = statements;
            isBreak = false;
            if (statements.Length == 0) return false;
            var last = statements[statements.Length - 1];
            if (!last.IsKind(SyntaxKind.BreakStatement) && !last.IsKind(SyntaxKind.ContinueStatement)) return false;
            isBreak = last.IsKind(SyntaxKind.BreakStatement);
            prefix = new StatementSyntax[statements.Length - 1];
            for (var i = 0; i < prefix.Length; i++) prefix[i] = statements[i];
            return true;
        }

        /// <summary>Keeps a uniform runtime-bound int for-loop as a real C++ loop with StraightLine statements in its body.</summary>
        private SimdStraightLineStmt? LowerUniformRuntimeForLoop(ForStatementSyntax forLoop)
        {
            if (forLoop.Declaration == null || !IsInt32Type(_model, forLoop.Declaration.Type)
                || forLoop.Declaration.Variables.Count != 1
                || forLoop.Declaration.Variables[0].Initializer is not { } initializer
                || forLoop.Condition is not BinaryExpressionSyntax condition || forLoop.Incrementors.Count != 1)
                return RejectStatement("only single-counter int for-loops with one comparison condition and incrementor are supported by StraightLine");
            var name = forLoop.Declaration.Variables[0].Identifier.Text;
            if (DeclaredLocal(_model, forLoop.Declaration.Variables[0]) is not { } uniformLoopSymbol)
                return RejectStatement("uniform runtime loop requires a bound counter symbol");
            var savedLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(_locals, SymbolEqualityComparer.Default);
            var savedSites = new Dictionary<ILocalSymbol, (List<SimdStraightLineStmt> List, int Index)>(_declarationSites, SymbolEqualityComparer.Default);
            var savedIdentities = new Dictionary<ILocalSymbol, string>(_nameIdentities, SymbolEqualityComparer.Default);
            var initialValue = LowerExpression(initializer.Value, false);
            if (initialValue == null) { RestoreLocals(savedLocals); return null; }
            if (!initialValue.Type.IsScalar || initialValue.Type.Base != SimdStraightLineBaseKind.Int)
            {
                RestoreLocals(savedLocals);
                return RejectStatement("uniform runtime loop initializer must be scalar int");
            }
            _locals[uniformLoopSymbol] = SimdStraightLineType.Int;
            int serial = ++_loopCounterSerial;
            var counterIdentity = $"loop_counter:{name}#{serial}";
            var left = LowerExpression(condition.Left, false);
            var right = left == null ? null : LowerExpression(condition.Right, false);
            if (left == null || right == null) { RestoreLocals(savedLocals); return null; }
            if (!left.Type.IsScalar || !right.Type.IsScalar
                || !(condition.IsKind(SyntaxKind.LessThanExpression) || condition.IsKind(SyntaxKind.LessThanOrEqualExpression)
                    || condition.IsKind(SyntaxKind.GreaterThanExpression) || condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)))
            {
                RestoreLocals(savedLocals);
                return RejectStatement("uniform runtime loop condition must compare scalar bounds");
            }
            SimdStraightLineExpr loweredCondition;
            if (right is SimdStraightLineName { Name: var rightName } && rightName == name
                && (condition.IsKind(SyntaxKind.GreaterThanExpression) || condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)))
            {
                var mapped = condition.IsKind(SyntaxKind.GreaterThanExpression)
                    ? SyntaxKind.LessThanExpression : SyntaxKind.LessThanOrEqualExpression;
                loweredCondition = new SimdStraightLineBinary(SimdStraightLineType.Mask, mapped.ToString(), right, left);
            }
            else
            {
                if (left is not SimdStraightLineName { Name: var leftName } || leftName != name)
                {
                    RestoreLocals(savedLocals);
                    return RejectStatement("uniform runtime loop condition must reference the counter on the left or as `bound > counter`");
                }
                loweredCondition = new SimdStraightLineBinary(SimdStraightLineType.Mask, condition.Kind().ToString(), left, right);
            }
            string updateOperator;
            SimdStraightLineExpr? updateOperand = null;
            var incrementor = forLoop.Incrementors[0];
            if (incrementor is PostfixUnaryExpressionSyntax postfix && TryGetIdentifier(postfix.Operand, out var postfixName) && postfixName == name
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
                updateOperator = postfix.IsKind(SyntaxKind.PostIncrementExpression) ? "++" : "--";
            else if (incrementor is PrefixUnaryExpressionSyntax prefix && TryGetIdentifier(prefix.Operand, out var prefixName) && prefixName == name
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                updateOperator = prefix.IsKind(SyntaxKind.PreIncrementExpression) ? "++" : "--";
            else if (incrementor is AssignmentExpressionSyntax increment && TryGetIdentifier(increment.Left, out var updateName) && updateName == name
                && (increment.IsKind(SyntaxKind.AddAssignmentExpression) || increment.IsKind(SyntaxKind.SubtractAssignmentExpression))
                && TryGetIntConstant(increment.Right, out var delta))
            {
                var magnitude = increment.IsKind(SyntaxKind.AddAssignmentExpression) ? delta : -delta;
                updateOperator = magnitude >= 0 ? "+=" : "-=";
                if (magnitude != 1)
                    updateOperand = new SimdStraightLineLiteral(SimdStraightLineType.Int,
                        System.Math.Abs(magnitude).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                RestoreLocals(savedLocals);
                return RejectStatement("only ++/-- or constant additive increments are supported for uniform runtime loops by StraightLine");
            }
            var savedUniformGuard = _laneGuard;
            var counterSymbol = uniformLoopSymbol;
            foreach (var headerExpression in new[] { initializer.Value, condition.Left, condition.Right })
                foreach (var identifier in headerExpression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    if (!SymbolEqualityComparer.Default.Equals(
                            _model?.GetSymbolInfo(identifier).Symbol, counterSymbol)
                        && TryGetLocal(identifier, out var headerType) && headerType.IsScalar)
                        if (BoundLocal(_model, identifier) is { } headerReadLocal)
                            _localUsedBeforePromotion.Add(headerReadLocal);
            _nameIdentities[uniformLoopSymbol] = counterIdentity;
            _uniformLoopDepth++;
            if (forLoop.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>()
                .Any(returnStatement => returnStatement.Expression == null))
                _finishedLanesName = "__autosimd_finished_lanes";
            var body = LowerBranchStatements(forLoop.Statement);
            _uniformLoopDepth--;
            _laneGuard = savedUniformGuard;
            var promotedOuterLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(SymbolEqualityComparer.Default);
            foreach (var pair in _locals)
                if (savedLocals.TryGetValue(pair.Key, out var previousType)
                    && previousType != pair.Value && pair.Value.IsVector)
                    promotedOuterLocals[pair.Key] = pair.Value;
            RestoreLocals(savedLocals);
            _nameIdentities.Clear();
            foreach (var pair in savedIdentities) _nameIdentities[pair.Key] = pair.Value;
            if (body != null)
                foreach (var pair in promotedOuterLocals) _locals[pair.Key] = pair.Value;
            _declarationSites.Clear();
            foreach (var pair in savedSites) _declarationSites[pair.Key] = pair.Value;
            if (body == null) return null;
            return new SimdStraightLineUniformForLoop(name, initialValue, loweredCondition, updateOperator, updateOperand, body, counterIdentity);
        }

        private SimdStraightLineExpr? CurrentValidLanes()
        {
            SimdStraightLineExpr? lanes = _maskedLoopLanesName != null
                ? new SimdStraightLineName(SimdStraightLineType.Mask, _maskedLoopLanesName) : null;
            if (_entryMaskName != null)
            {
                var entry = new SimdStraightLineName(SimdStraightLineType.Mask, _entryMaskName);
                lanes = lanes == null ? entry
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", lanes, entry);
            }
            if (_finishedLanesName != null)
            {
                var alive = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression",
                    new SimdStraightLineName(SimdStraightLineType.Mask, _finishedLanesName));
                lanes = lanes == null ? alive
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", lanes, alive);
            }
            if (_iterationExitMaskName != null)
            {
                var activeInIteration = new SimdStraightLineUnary(SimdStraightLineType.Mask,
                    "BitwiseNotExpression",
                    new SimdStraightLineName(SimdStraightLineType.Mask, _iterationExitMaskName));
                lanes = lanes == null ? activeInIteration
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression",
                        lanes, activeInIteration);
            }
            if (_laneGuard != null)
                lanes = lanes == null ? _laneGuard
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", lanes, _laneGuard);
            return lanes;
        }

        private string EmittedName(IdentifierNameSyntax identifier)
            => BoundLocal(_model, identifier) is { } local && _nameAliases.TryGetValue(local, out var emitted)
                ? emitted : identifier.Identifier.Text;

        private string EmittedIdentity(IdentifierNameSyntax identifier)
            => BoundLocal(_model, identifier) is { } local && _nameIdentities.TryGetValue(local, out var identity)
                ? identity : EmittedName(identifier);

        /// <summary>Lowers a per-lane varying-bound loop into a masked while-loop with a predicate guard.</summary>
        private SimdStraightLineStmt? LowerMaskedForLoop(ForStatementSyntax forLoop)
        {
            if (forLoop.Declaration == null || !IsInt32Type(_model, forLoop.Declaration.Type)
                || forLoop.Declaration.Variables.Count != 1
                || forLoop.Declaration.Variables[0].Initializer is not { } initializer
                || forLoop.Condition is not BinaryExpressionSyntax condition || forLoop.Incrementors.Count != 1)
                return RejectStatement("a varying-bound loop requires one counter, comparison and incrementor");
            var counter = forLoop.Declaration.Variables[0].Identifier.Text;
            var startValue = LowerExpression(initializer.Value, false);
            if (startValue == null) return null;
            if (startValue.Type.IsScalar && startValue.Type.Base == SimdStraightLineBaseKind.Int)
                startValue = new SimdStraightLineBroadcast(SimdStraightLineType.Int.ToVector(), startValue);
            if (!startValue.Type.IsVector || startValue.Type.Base != SimdStraightLineBaseKind.Int)
                return RejectStatement("varying-bound loop start must be a vector<int> expression");
            ExpressionSyntax boundSyntax;
            string comparison;
            if (TryGetIdentifier(condition.Left, out var leftName) && leftName == counter)
            {
                boundSyntax = condition.Right;
                if (condition.IsKind(SyntaxKind.LessThanExpression)) { comparison = "<"; }
                else if (condition.IsKind(SyntaxKind.LessThanOrEqualExpression)) { comparison = "<="; }
                else if (condition.IsKind(SyntaxKind.GreaterThanExpression)) { comparison = ">"; }
                else if (condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)) { comparison = ">="; }
                else return RejectStatement("unsupported varying loop comparison");
            }
            else if (TryGetIdentifier(condition.Right, out var rightName) && rightName == counter)
            {
                boundSyntax = condition.Left;
                if (condition.IsKind(SyntaxKind.GreaterThanOrEqualExpression)) { comparison = "<="; }
                else if (condition.IsKind(SyntaxKind.GreaterThanExpression)) { comparison = "<"; }
                else if (condition.IsKind(SyntaxKind.LessThanOrEqualExpression)) { comparison = ">="; }
                else if (condition.IsKind(SyntaxKind.LessThanExpression)) { comparison = ">"; }
                else return RejectStatement("unsupported varying loop comparison");
            }
            else return RejectStatement("varying loop condition must compare the counter with a bound expression");
            var endValue = LowerExpression(boundSyntax, false);
            if (endValue == null) return null;
            if (endValue.Type.IsScalar && endValue.Type.Base == SimdStraightLineBaseKind.Int)
                endValue = new SimdStraightLineBroadcast(SimdStraightLineType.Int.ToVector(), endValue);
            if (!endValue.Type.IsVector || endValue.Type.Base != SimdStraightLineBaseKind.Int)
                return RejectStatement("varying-bound loop end must be a vector<int> expression");

            int step;
            var incrementor = forLoop.Incrementors[0];
            if (incrementor is PostfixUnaryExpressionSyntax postfix && TryGetIdentifier(postfix.Operand, out var postfixName)
                && postfixName == counter
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
                step = postfix.IsKind(SyntaxKind.PostIncrementExpression) ? 1 : -1;
            else if (incrementor is PrefixUnaryExpressionSyntax prefix && TryGetIdentifier(prefix.Operand, out var prefixName)
                && prefixName == counter
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                step = prefix.IsKind(SyntaxKind.PreIncrementExpression) ? 1 : -1;
            else if (incrementor is AssignmentExpressionSyntax stepAssignment
                && TryGetIdentifier(stepAssignment.Left, out var updateName) && updateName == counter)
            {
                if ((stepAssignment.IsKind(SyntaxKind.AddAssignmentExpression) || stepAssignment.IsKind(SyntaxKind.SubtractAssignmentExpression))
                    && TryGetIntConstant(stepAssignment.Right, out var delta))
                    step = stepAssignment.IsKind(SyntaxKind.AddAssignmentExpression) ? delta : -delta;
                else if (stepAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && stepAssignment.Right is BinaryExpressionSyntax stepBinary
                    && (stepBinary.IsKind(SyntaxKind.AddExpression) || stepBinary.IsKind(SyntaxKind.SubtractExpression))
                    && TryGetIdentifier(stepBinary.Left, out var binaryTarget) && binaryTarget == counter
                    && TryGetIntConstant(stepBinary.Right, out var binaryDelta))
                    step = stepBinary.IsKind(SyntaxKind.AddExpression) ? binaryDelta : -binaryDelta;
                else return RejectStatement("only constant additive varying loop increments are supported by StraightLine");
            }
            else return RejectStatement("only constant additive varying loop increments are supported by StraightLine");
            if (step == 0 || ((comparison is "<" or "<=") != (step > 0)))
                return RejectStatement("varying loop direction and step disagree");

            return LowerGeneralMaskedForLoop(forLoop, counter, startValue, endValue, comparison, step);
        }

        private SimdStraightLineStmt? LowerGeneralMaskedForLoop(ForStatementSyntax forLoop, string counter,
            SimdStraightLineExpr startValue, SimdStraightLineExpr endValue, string comparison, int step)
        {
            var savedLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(_locals, SymbolEqualityComparer.Default);
            var savedAliases = new Dictionary<ILocalSymbol, string>(_nameAliases, SymbolEqualityComparer.Default);
            var savedIdentities = new Dictionary<ILocalSymbol, string>(_nameIdentities, SymbolEqualityComparer.Default);
            var savedSites = new Dictionary<ILocalSymbol, (List<SimdStraightLineStmt> List, int Index)>(_declarationSites, SymbolEqualityComparer.Default);
            var savedLanes = _maskedLoopLanesName;
            var savedIterationExit = _iterationExitMaskName;
            var savedLaneGuard = _laneGuard;
            var counterName = $"simd_{counter}";
            var endName = $"simd_end_{counter}";
            int serial = ++_loopCounterSerial;
            var counterIdentity = $"loop_counter:{counter}#{serial}";
            var endIdentity = $"loop_end:{counter}#{serial}";
            if (DeclaredLocal(_model, forLoop.Declaration.Variables[0]) is { } generalCounterSymbol)
            {
                _locals[generalCounterSymbol] = SimdStraightLineType.Int.ToVector();
                _nameAliases[generalCounterSymbol] = counterName;
                _nameIdentities[generalCounterSymbol] = counterIdentity;
            }
            _maskedLoopLanesName = "__autosimd_lanes";
            _iterationExitMaskName = "__autosimd_skipped";
            _laneGuard = savedLaneGuard;
            void RestoreState()
            {
                RestoreLocals(savedLocals);
                _nameAliases.Clear();
                foreach (var pair in savedAliases) _nameAliases[pair.Key] = pair.Value;
                _nameIdentities.Clear();
                foreach (var pair in savedIdentities) _nameIdentities[pair.Key] = pair.Value;
                _declarationSites.Clear();
                foreach (var pair in savedSites) _declarationSites[pair.Key] = pair.Value;
                _maskedLoopLanesName = savedLanes;
                _iterationExitMaskName = savedIterationExit;
                _laneGuard = savedLaneGuard;
            }
            var loweredBody = LowerBranchStatements(forLoop.Statement);
            if (loweredBody == null)
            {
                RestoreState();
                return null;
            }
            var promotedOuterLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(SymbolEqualityComparer.Default);
            foreach (var pair in _locals)
                if (savedLocals.TryGetValue(pair.Key, out var previousType)
                    && previousType != pair.Value && pair.Value.IsVector)
                    promotedOuterLocals[pair.Key] = pair.Value;
            RestoreState();
            foreach (var pair in promotedOuterLocals) _locals[pair.Key] = pair.Value;
            var entryMask = CurrentValidLanes();
            return new SimdStraightLineMaskLoop(counterName, endName, startValue, endValue, comparison, step,
                entryMask, loweredBody, counterIdentity, endIdentity);
        }

        private SimdStraightLineCollection ResolveCollection(IdentifierNameSyntax collection)
        {
            var name = collection.Identifier.Text;
            if (TryGetPointerAlias(collection, out var pointerAlias)) return pointerAlias.Collection;
            var symbol = _model == null ? null : SymbolHelper.GetBoundSymbol(_model, collection);
            if (_model?.GetTypeInfo(collection).Type is INamedTypeSymbol named
                && named.OriginalDefinition.Name == "NativeList") return new SimdStraightLineCollection(symbol, name + ".Ptr");
            if (_model?.GetSymbolInfo(collection).Symbol is IFieldSymbol field)
            {
                if (_model.Compilation.GetTypeByMetadataName("__StraightLineStaticLoopSynthetic") is { } synthetic
                    && SymbolEqualityComparer.Default.Equals(field.ContainingType, synthetic))
                    return new SimdStraightLineCollection(symbol, name + "_ptr");
                if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeArray))
                    return new SimdStraightLineCollection(symbol, NativeArrayViewAccess.Data(name));
                return new SimdStraightLineCollection(symbol, name + "_ptr");
            }
            return new SimdStraightLineCollection(symbol, name + "_ptr");
        }

    }
}
