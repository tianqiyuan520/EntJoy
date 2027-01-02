using System;
using System.Collections.Generic;
using System.Globalization;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>
    /// Rejects cross-index dependencies before StraightLine emits C++. Every write pair must prove
    /// injective, disjoint addresses; reads require injective writes, and write indices depending on a
    /// non-injective varying loop counter fall back to scalar.
    /// </summary>
    internal static class SimdStraightLineDependencies
    {
        private readonly struct ArrayAccess
        {
            public ArrayAccess(SimdStraightLineCollection collection, SimdStraightLineExpr index, bool isVector)
            {
                Collection = collection;
                Index = index;
                IsVector = isVector;
            }

            public SimdStraightLineCollection Collection { get; }
            public SimdStraightLineExpr Index { get; }
            public bool IsVector { get; }
        }

        private sealed class IndexFacts
        {
            public IndexFacts(string indexName)
            {
                if (!string.IsNullOrEmpty(indexName)) Bases.Add(indexName);
            }

            public HashSet<string> Bases { get; } = new();
            public HashSet<string> UnprovenCounters { get; } = new();
            public Dictionary<string, CounterFact> Counters { get; } = new();
            public Dictionary<string, SimdStraightLineExpr> Declarations { get; } = new();
            public HashSet<string> Reassigned { get; } = new();
        }

        private readonly struct CounterFact
        {
            public CounterFact(IndexForm start, int step, long? tripCount)
            {
                Start = start;
                Step = step;
                TripCount = tripCount;
            }

            public IndexForm Start { get; }
            public int Step { get; }
            /// <summary>Exact per-lane iteration count when provable from constant/affine loop bounds; null = unknown.</summary>
            public long? TripCount { get; }
        }

        /// <summary>Affine index over the lane basis and at most one loop-iteration basis.</summary>
        private readonly struct IndexForm
        {
            public IndexForm(string? laneBasis, long laneSlope, string? iterBasis, long iterSlope, long offset)
            {
                if (laneSlope == 0) laneBasis = null;
                if (iterSlope == 0) iterBasis = null;
                LaneBasis = laneBasis;
                LaneSlope = laneSlope == 0 ? 0 : laneSlope;
                IterBasis = iterBasis;
                IterSlope = iterSlope == 0 ? 0 : iterSlope;
                Offset = offset;
            }

            public string? LaneBasis { get; }
            public long LaneSlope { get; }
            public string? IterBasis { get; }
            public long IterSlope { get; }
            public long Offset { get; }
            public bool HasIteration => IterBasis != null;
            public bool IsConstant => LaneBasis == null && IterBasis == null;

            public static IndexForm Constant(long offset) => new(null, 0, null, 0, offset);
            public static IndexForm Lane(string basis) => new(basis, 1, null, 0, 0);
        }

        // The widest NSIMD_WIDTH emitted by CmakeGenerator (AVX/AVX2 = 8).
        private const int MaxVectorLanes = 8;

        private sealed class CollectionGroup
        {
            public CollectionGroup(SimdStraightLineCollection collection) => Collection = collection;
            public SimdStraightLineCollection Collection { get; }
            public List<ArrayAccess> Reads { get; } = new();
            public List<ArrayAccess> Writes { get; } = new();
        }

        public static bool TryValidate(SimdStraightLineStmt[] body, string indexName, out string? reason)
        {
            var facts = new IndexFacts(indexName);
            CollectIndexFacts(body, facts);
            var reads = new List<ArrayAccess>();
            var writes = new List<ArrayAccess>();
            if (!CollectStatements(body, reads, writes))
            {
                reason = "dependency analysis rejected an unknown StraightLine node";
                return false;
            }

            // Group source lists directly by collection identity.
            var byCollection = new List<CollectionGroup>();
            foreach (var read in reads)
            {
                FindCollection(byCollection, read.Collection).Reads.Add(read);
            }
            foreach (var write in writes)
            {
                FindCollection(byCollection, write.Collection).Writes.Add(write);
            }

            foreach (var collection in byCollection)
            {
                var writesForCollection = collection.Writes;
                var readsForCollection = collection.Reads;
                if (writesForCollection.Count == 0) continue;
                foreach (var write in writesForCollection)
                {
                    if (!write.Index.Type.IsVector)
                    {
                        reason = $"non-injective write index on {collection.Collection.Emitted} requires scalar execution";
                        return false;
                    }
                    if (TryProveAffine(write.Index, facts, out var writeForm))
                    {
                        if (!IsInjective(writeForm, facts))
                        {
                            reason = $"non-injective write index on {collection.Collection.Emitted} requires scalar execution";
                            return false;
                        }
                    }
                    else if (FactsReferenceCounter(write.Index, facts)
                        || HasUnprovenLaneTransform(write.Index, facts))
                    {
                        reason = $"write index on {collection.Collection.Emitted} cannot be proven injective; requires scalar execution";
                        return false;
                    }
                }

                if (readsForCollection.Count > 0)
                {
                    foreach (var write in writesForCollection)
                    {
                        foreach (var read in readsForCollection)
                        {
                            if (!read.IsVector)
                            {
                                reason = $"cross-index read/write dependency on {collection.Collection.Emitted} requires scalar execution";
                                return false;
                            }
                            if (SameIndex(read.Index, write.Index))
                            {
                                if (!TryProveAffine(write.Index, facts, out var sameForm)
                                    || !IsInjective(sameForm, facts))
                                {
                                    reason = $"non-injective write index on {collection.Collection.Emitted} requires scalar execution";
                                    return false;
                                }
                                continue;
                            }
                            if (!TryProveAffine(read.Index, facts, out var readForm)
                                || !TryProveAffine(write.Index, facts, out var writeForm)
                                || !IsSafeReadWriteForm(readForm, writeForm, facts))
                            {
                                reason = $"cross-index read/write dependency on {collection.Collection.Emitted} requires scalar execution";
                                return false;
                            }
                        }
                    }
                }

                for (int i = 0; i < writesForCollection.Count; i++)
                {
                    for (int j = i + 1; j < writesForCollection.Count; j++)
                    {
                        var left = writesForCollection[i];
                        var right = writesForCollection[j];
                        if (!TryProveAffine(left.Index, facts, out var leftForm)
                            || !TryProveAffine(right.Index, facts, out var rightForm))
                        {
                            reason = $"non-injective write index on {collection.Collection.Emitted} requires scalar execution";
                            return false;
                        }
                        if (SameIndex(left.Index, right.Index) || SameForm(leftForm, rightForm)) continue;
                        if (!AreDisjointWriteForms(leftForm, rightForm, facts))
                        {
                            reason = $"overlapping writes on {collection.Collection.Emitted} require scalar execution";
                            return false;
                        }
                    }
                }
            }

            reason = null;
            return true;
        }

        private static CollectionGroup FindCollection(List<CollectionGroup> groups, SimdStraightLineCollection collection)
        {
            foreach (var group in groups)
                if (group.Collection.Equals(collection) || collection.Equals(group.Collection)) return group;
            var created = new CollectionGroup(collection);
            groups.Add(created);
            return created;
        }

        private static void CollectIndexFacts(IEnumerable<SimdStraightLineStmt> statements, IndexFacts facts)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case SimdStraightLineBlock block:
                        CollectIndexFacts(block.Statements, facts);
                        break;
                    case SimdStraightLineDeclaration declaration:
                        if (facts.Declarations.ContainsKey(declaration.Name)) facts.Reassigned.Add(declaration.Name);
                        else facts.Declarations[declaration.Name] = declaration.Initializer!;
                        break;
                    case SimdStraightLineAssign assignment:
                        MarkLocalWrite(assignment.Target, facts);
                        break;
                    case SimdStraightLineMaskedBlock block:
                        CollectIndexFacts(block.Body, facts);
                        break;
                    case SimdStraightLineMaskLoop loop:
                    {
                        IndexForm startForm = default;
                        bool modeled = loop.Step != 0
                            && TryProveAffine(loop.Start, facts, out startForm)
                            && !startForm.HasIteration;
                        if (modeled)
                            facts.Counters[loop.CounterIdentity] = new CounterFact(startForm, loop.Step, null);
                        else if (!string.IsNullOrEmpty(loop.CounterIdentity))
                            facts.UnprovenCounters.Add(loop.CounterIdentity);
                        CollectIndexFacts(loop.Body, facts);
                        if (modeled)
                        {
                            if (facts.Reassigned.Contains(loop.CounterName))
                            {
                                facts.Counters.Remove(loop.CounterIdentity);
                                facts.UnprovenCounters.Add(loop.CounterIdentity);
                            }
                            else
                            {
                                long? tripCount = TryComputeMaskTripCount(startForm, loop.End, loop.Comparison, loop.Step, facts);
                                facts.Counters[loop.CounterIdentity] = new CounterFact(startForm, loop.Step, tripCount);
                            }
                        }
                        break;
                    }
                    case SimdStraightLineMaskedLoop loop:
                        foreach (var declaration in loop.Declarations)
                        {
                            if (facts.Declarations.ContainsKey(declaration.Name)) facts.Reassigned.Add(declaration.Name);
                            else facts.Declarations[declaration.Name] = declaration.Initializer!;
                        }
                        CollectIndexFacts(loop.Body, facts);
                        break;
                    case SimdStraightLineUniformForLoop loop:
                    {
                        IndexForm startForm = default;
                        bool modeled = TryGetUniformStep(loop, out int step)
                            && step != 0
                            && TryProveAffine(loop.Initializer, facts, out startForm)
                            && !startForm.HasIteration
                            && startForm.LaneSlope == 0;
                        var constantStart = modeled ? IndexForm.Constant(startForm.Offset) : default;
                        if (modeled)
                            facts.Counters[loop.CounterIdentity] = new CounterFact(constantStart, step, null);
                        else
                            facts.UnprovenCounters.Add(loop.CounterIdentity);
                        CollectIndexFacts(loop.Body, facts);
                        if (modeled)
                        {
                            if (facts.Reassigned.Contains(loop.Counter))
                            {
                                facts.Counters.Remove(loop.CounterIdentity);
                                facts.UnprovenCounters.Add(loop.CounterIdentity);
                            }
                            else
                            {
                                long? tripCount = TryComputeUniformTripCount(loop, startForm.Offset, step, facts);
                                facts.Counters[loop.CounterIdentity] = new CounterFact(constantStart, step, tripCount);
                            }
                        }
                        break;
                    }
                    case SimdStraightLineIfElse branch:
                        CollectIndexFacts(branch.WhenTrue, facts);
                        if (branch.WhenFalse != null) CollectIndexFacts(branch.WhenFalse, facts);
                        break;
                    case SimdStraightLineLaneLoop loop:
                        CollectIndexFacts(loop.Body, facts);
                        break;
                    case SimdStraightLineMaskedAssign masked:
                        MarkLocalWrite(masked.Target, facts);
                        break;
                }
            }
        }

        private static void MarkLocalWrite(SimdStraightLineExpr target, IndexFacts facts)
        {
            if (target is SimdStraightLineName name) facts.Reassigned.Add(name.Name);
        }

        private static bool FactsReferenceCounter(SimdStraightLineExpr expression, IndexFacts facts)
            => FactsReferenceCounter(expression, facts, new HashSet<string>());

        private static bool FactsReferenceCounter(SimdStraightLineExpr expression, IndexFacts facts,
            HashSet<string> visiting)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral:
                    return false;
                case SimdStraightLineName name:
                    if (facts.UnprovenCounters.Contains(name.Identity)
                        || facts.Counters.ContainsKey(name.Identity)) return true;
                    if (!facts.Declarations.TryGetValue(name.Name, out var declaration)
                        || facts.Reassigned.Contains(name.Name)
                        || !visiting.Add(name.Name)) return false;
                    bool result = FactsReferenceCounter(declaration, facts, visiting);
                    visiting.Remove(name.Name);
                    return result;
                case SimdStraightLineUnary unary:
                    return FactsReferenceCounter(unary.Operand, facts, visiting);
                case SimdStraightLineBinary binary:
                    return FactsReferenceCounter(binary.Left, facts, visiting)
                        || FactsReferenceCounter(binary.Right, facts, visiting);
                case SimdStraightLineConvert convert:
                    return FactsReferenceCounter(convert.Operand, facts, visiting);
                case SimdStraightLineBroadcast broadcast:
                    return FactsReferenceCounter(broadcast.Operand, facts, visiting);
                case SimdStraightLineTieredMathCall call:
                    return FactsReferenceCounter(call.Arguments, facts, visiting);
                case SimdStraightLinePairConstruct construct:
                    return FactsReferenceCounter(construct.X, facts, visiting)
                        || FactsReferenceCounter(construct.Y, facts, visiting);
                case SimdStraightLineGather gather:
                    return FactsReferenceCounter(gather.Index, facts, visiting);
                case SimdStraightLineSelect select:
                    return FactsReferenceCounter(select.Mask, facts, visiting)
                        || FactsReferenceCounter(select.WhenTrue, facts, visiting)
                        || FactsReferenceCounter(select.WhenFalse, facts, visiting);
                case SimdStraightLineElementAccess element:
                    return FactsReferenceCounter(element.Index, facts, visiting);
                case SimdStraightLineMathMinMax minMax:
                    return FactsReferenceCounter(minMax.Left, facts, visiting)
                        || FactsReferenceCounter(minMax.Right, facts, visiting);
                case SimdStraightLineScalarLoad load:
                    return FactsReferenceCounter(load.Index, facts, visiting);
                case SimdStraightLineMathCall call:
                    return FactsReferenceCounter(call.Argument, facts, visiting);
                case SimdStraightLineFunctionCall call:
                    return FactsReferenceCounter(call.Arguments, facts, visiting);
                case SimdStraightLineLaneExtract extract:
                    return FactsReferenceCounter(extract.Vector, facts, visiting);
                default:
                    return false;
            }
        }

        private static bool FactsReferenceCounter(SimdStraightLineExpr[] expressions, IndexFacts facts,
            HashSet<string> visiting)
        {
            foreach (var expression in expressions)
                if (FactsReferenceCounter(expression, facts, visiting)) return true;
            return false;
        }

        private static bool TryProveInjective(SimdStraightLineExpr index, IndexFacts facts, out IndexForm form)
            => TryProveAffine(index, facts, out form) && IsInjective(form, facts);

        private static bool HasUnprovenLaneTransform(SimdStraightLineExpr expression, IndexFacts facts)
            => HasUnprovenLaneTransform(expression, facts, new HashSet<string>());

        private static bool HasUnprovenLaneTransform(SimdStraightLineExpr expression, IndexFacts facts, HashSet<string> visiting)
        {
            switch (expression)
            {
                case SimdStraightLineName name:
                    if (!facts.Declarations.TryGetValue(name.Name, out var declaration)
                        || facts.Reassigned.Contains(name.Name) || !visiting.Add(name.Name)) return false;
                    bool nested = HasUnprovenLaneTransform(declaration, facts, visiting);
                    visiting.Remove(name.Name);
                    return nested;
                case SimdStraightLineUnary unary:
                    if (unary.Operator != "UnaryMinusExpression"
                        && ReferencesLane(unary.Operand, facts, new HashSet<string>())) return true;
                    return HasUnprovenLaneTransform(unary.Operand, facts, visiting);
                case SimdStraightLineBinary binary:
                    bool leftLane = ReferencesLane(binary.Left, facts, new HashSet<string>());
                    bool rightLane = ReferencesLane(binary.Right, facts, new HashSet<string>());
                    if (binary.Operator == "MultiplyExpression")
                    {
                        if ((leftLane && !IsConstantIndexExpression(binary.Right, facts))
                            || (rightLane && !IsConstantIndexExpression(binary.Left, facts)))
                            return true;
                    }
                    else if (binary.Operator is "DivideExpression" or "ModuloExpression"
                        or "LeftShiftExpression" or "RightShiftExpression"
                        or "BitwiseAndExpression" or "BitwiseOrExpression" or "ExclusiveOrExpression")
                    {
                        if (leftLane || rightLane) return true;
                    }
                    return HasUnprovenLaneTransform(binary.Left, facts, visiting)
                        || HasUnprovenLaneTransform(binary.Right, facts, visiting);
                case SimdStraightLineConvert convert:
                    return HasUnprovenLaneTransform(convert.Operand, facts, visiting);
                case SimdStraightLineBroadcast broadcast:
                    return HasUnprovenLaneTransform(broadcast.Operand, facts, visiting);
                case SimdStraightLineSelect select:
                    return ReferencesLane(select.Mask, facts, new HashSet<string>())
                        || ReferencesLane(select.WhenTrue, facts, new HashSet<string>())
                        || ReferencesLane(select.WhenFalse, facts, new HashSet<string>());
                case SimdStraightLineMathMinMax minMax:
                    return ReferencesLane(minMax.Left, facts, new HashSet<string>())
                        || ReferencesLane(minMax.Right, facts, new HashSet<string>());
                case SimdStraightLineMathCall call:
                    return ReferencesLane(call.Argument, facts, new HashSet<string>());
                case SimdStraightLineFunctionCall call:
                    foreach (var argument in call.Arguments)
                        if (ReferencesLane(argument, facts, new HashSet<string>())) return true;
                    return false;
                case SimdStraightLineTieredMathCall call:
                    foreach (var argument in call.Arguments)
                        if (ReferencesLane(argument, facts, new HashSet<string>())) return true;
                    return false;
                case SimdStraightLinePairConstruct construct:
                    return ReferencesLane(construct.X, facts, new HashSet<string>())
                        || ReferencesLane(construct.Y, facts, new HashSet<string>());
                case SimdStraightLineGather gather:
                    return ReferencesLane(gather.Index, facts, new HashSet<string>());
                case SimdStraightLineElementAccess element:
                    return ReferencesLane(element.Index, facts, new HashSet<string>());
                case SimdStraightLineScalarLoad load:
                    return ReferencesLane(load.Index, facts, new HashSet<string>());
                case SimdStraightLineLaneExtract extract:
                    return ReferencesLane(extract.Vector, facts, new HashSet<string>());
                default:
                    return false;
            }
        }

        private static bool ReferencesLane(SimdStraightLineExpr expression, IndexFacts facts, HashSet<string> visiting)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral:
                    return false;
                case SimdStraightLineName name:
                    if (facts.Bases.Contains(name.Identity)) return true;
                    if (!facts.Declarations.TryGetValue(name.Name, out var declaration)
                        || facts.Reassigned.Contains(name.Name) || !visiting.Add(name.Name)) return false;
                    bool nested = ReferencesLane(declaration, facts, visiting);
                    visiting.Remove(name.Name);
                    return nested;
                case SimdStraightLineUnary unary:
                    return ReferencesLane(unary.Operand, facts, visiting);
                case SimdStraightLineBinary binary:
                    return ReferencesLane(binary.Left, facts, visiting)
                        || ReferencesLane(binary.Right, facts, visiting);
                case SimdStraightLineConvert convert:
                    return ReferencesLane(convert.Operand, facts, visiting);
                case SimdStraightLineBroadcast broadcast:
                    return ReferencesLane(broadcast.Operand, facts, visiting);
                case SimdStraightLineSelect select:
                    return ReferencesLane(select.Mask, facts, visiting)
                        || ReferencesLane(select.WhenTrue, facts, visiting)
                        || ReferencesLane(select.WhenFalse, facts, visiting);
                case SimdStraightLineMathMinMax minMax:
                    return ReferencesLane(minMax.Left, facts, visiting)
                        || ReferencesLane(minMax.Right, facts, visiting);
                case SimdStraightLineMathCall call:
                    return ReferencesLane(call.Argument, facts, visiting);
                case SimdStraightLineTieredMathCall call:
                    foreach (var argument in call.Arguments)
                        if (ReferencesLane(argument, facts, visiting)) return true;
                    return false;
                case SimdStraightLineFunctionCall call:
                    foreach (var argument in call.Arguments)
                        if (ReferencesLane(argument, facts, visiting)) return true;
                    return false;
                case SimdStraightLinePairConstruct construct:
                    return ReferencesLane(construct.X, facts, visiting)
                        || ReferencesLane(construct.Y, facts, visiting);
                case SimdStraightLineGather gather:
                    return ReferencesLane(gather.Index, facts, visiting);
                case SimdStraightLineElementAccess element:
                    return ReferencesLane(element.Index, facts, visiting);
                case SimdStraightLineScalarLoad load:
                    return ReferencesLane(load.Index, facts, visiting);
                case SimdStraightLineLaneExtract extract:
                    return ReferencesLane(extract.Vector, facts, visiting);
                default:
                    return false;
            }
        }

        private static bool IsConstantIndexExpression(SimdStraightLineExpr expression, IndexFacts facts)
            => TryProveAffine(expression, facts, out var form) && form.IsConstant;

        private static bool TryProveAffine(SimdStraightLineExpr expression, IndexFacts facts, out IndexForm form)
            => TryProveAffine(expression, facts, new HashSet<string>(), out form);

        private static bool TryProveAffine(SimdStraightLineExpr expression, IndexFacts facts,
            HashSet<string> visiting, out IndexForm form)
        {
            form = default;
            switch (expression)
            {
                case SimdStraightLineLiteral literal:
                    if (!TryGetLiteralOffset(literal, out long value)) return false;
                    form = IndexForm.Constant(value);
                    return true;
                case SimdStraightLineName name:
                    if (facts.UnprovenCounters.Contains(name.Identity)) return false;
                    if (facts.Counters.TryGetValue(name.Identity, out var counter))
                    {
                        form = new IndexForm(counter.Start.LaneBasis, counter.Start.LaneSlope,
                            name.Identity, counter.Step, counter.Start.Offset);
                        return true;
                    }
                    if (facts.Bases.Contains(name.Identity))
                    {
                        form = IndexForm.Lane(name.Identity);
                        return true;
                    }
                    if (facts.Declarations.TryGetValue(name.Name, out var declaration)
                        && !facts.Reassigned.Contains(name.Name)
                        && visiting.Add(name.Name))
                    {
                        bool ok = TryProveAffine(declaration, facts, visiting, out form);
                        visiting.Remove(name.Name);
                        return ok;
                    }
                    return false;
                case SimdStraightLineConvert convert:
                    return TryProveAffine(convert.Operand, facts, visiting, out form);
                case SimdStraightLineBroadcast broadcast:
                    return TryProveAffine(broadcast.Operand, facts, visiting, out form);
                case SimdStraightLineUnary unary when unary.Operator == "UnaryMinusExpression":
                    if (!TryProveAffine(unary.Operand, facts, visiting, out var operand)
                        || !TryNegateForm(operand, out form)) return false;
                    return true;
                case SimdStraightLineBinary binary:
                    if (!TryProveAffine(binary.Left, facts, visiting, out var left)
                        || !TryProveAffine(binary.Right, facts, visiting, out var right)) return false;
                    if (binary.Operator == "MultiplyExpression")
                    {
                        if (left.IsConstant && TryMultiplyForm(right, left, out form)) return true;
                        if (right.IsConstant && TryMultiplyForm(left, right, out form)) return true;
                        return false;
                    }
                    if (binary.Operator is not ("AddExpression" or "SubtractExpression")) return false;
                    if (binary.Operator == "SubtractExpression" && !TryNegateForm(right, out right)) return false;
                    return TryAddForm(left, right, out form);
                default:
                    return false;
            }
        }

        private static bool TryGetLiteralOffset(SimdStraightLineLiteral literal, out long value)
        {
            switch (literal.NumericValue)
            {
                case int i: value = i; return true;
                case uint u: value = u; return true;
                case long l: value = l; return true;
                case short s: value = s; return true;
                case ushort us: value = us; return true;
                case byte b: value = b; return true;
                case sbyte sb: value = sb; return true;
            }
            if (int.TryParse(literal.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
                return true;
            }
            value = 0;
            return false;
        }

        private static bool TryAddForm(IndexForm left, IndexForm right, out IndexForm result)
        {
            result = default;
            if (left.LaneBasis != null && right.LaneBasis != null && left.LaneBasis != right.LaneBasis) return false;
            if (left.IterBasis != null && right.IterBasis != null && left.IterBasis != right.IterBasis) return false;
            try
            {
                result = new IndexForm(left.LaneBasis ?? right.LaneBasis,
                    checked(left.LaneSlope + right.LaneSlope),
                    left.IterBasis ?? right.IterBasis,
                    checked(left.IterSlope + right.IterSlope),
                    checked(left.Offset + right.Offset));
                return true;
            }
            catch (OverflowException) { return false; }
        }

        private static bool TryNegateForm(IndexForm value, out IndexForm result)
        {
            result = default;
            try
            {
                result = new IndexForm(value.LaneBasis, checked(-value.LaneSlope),
                    value.IterBasis, checked(-value.IterSlope), checked(-value.Offset));
                return true;
            }
            catch (OverflowException) { return false; }
        }

        private static bool TryMultiplyForm(IndexForm value, IndexForm factor, out IndexForm result)
        {
            result = default;
            if (!factor.IsConstant) return false;
            try
            {
                result = new IndexForm(value.LaneBasis, checked(value.LaneSlope * factor.Offset),
                    value.IterBasis, checked(value.IterSlope * factor.Offset),
                    checked(value.Offset * factor.Offset));
                return true;
            }
            catch (OverflowException) { return false; }
        }

        private static bool TryGetUniformStep(SimdStraightLineUniformForLoop loop, out int step)
        {
            switch (loop.UpdateOperator)
            {
                case "++": step = 1; return true;
                case "--": step = -1; return true;
                case "+=":
                case "-=":
                    if (loop.UpdateOperand is SimdStraightLineLiteral literal
                        && TryParseInt(literal.Text, out int magnitude))
                    {
                        step = loop.UpdateOperator == "+=" ? magnitude : -magnitude;
                        return true;
                    }
                    break;
            }
            step = 0;
            return false;
        }

        private static bool TryParseInt(string text, out int value)
            => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        private static long? TryComputeMaskTripCount(IndexForm start, SimdStraightLineExpr endExpr,
            string comparison, int step, IndexFacts facts)
        {
            if (step == 0 || !TryProveAffine(endExpr, facts, out var end)) return null;
            if (end.HasIteration || end.LaneBasis != start.LaneBasis || end.LaneSlope != start.LaneSlope)
                return null;
            long diff;
            try { diff = checked(end.Offset - start.Offset); }
            catch (OverflowException) { return null; }
            return TryCountIterations(diff, comparison, step);
        }

        private static long? TryComputeUniformTripCount(SimdStraightLineUniformForLoop loop,
            long startOffset, int step, IndexFacts facts)
        {
            if (step == 0 || loop.Condition is not SimdStraightLineBinary condition) return null;
            if (condition.Left is not SimdStraightLineName counter
                || (counter.Name != loop.Counter && counter.Identity != loop.CounterIdentity)) return null;
            string? comparison = condition.Operator switch
            {
                "LessThanExpression" => "<",
                "LessThanOrEqualExpression" => "<=",
                "GreaterThanExpression" => ">",
                "GreaterThanOrEqualExpression" => ">=",
                _ => null
            };
            if (comparison == null || !TryProveAffine(condition.Right, facts, out var bound)) return null;
            if (bound.HasIteration || bound.LaneSlope != 0) return null;
            long diff;
            try { diff = checked(bound.Offset - startOffset); }
            catch (OverflowException) { return null; }
            return TryCountIterations(diff, comparison, step);
        }

        private static long? TryCountIterations(long diff, string comparison, int step)
        {
            try
            {
                if (step > 0)
                {
                    if (comparison == "<")
                        return diff <= 0 ? 0 : checked(((diff - 1) / step) + 1);
                    if (comparison == "<=")
                        return diff < 0 ? 0 : checked((diff / step) + 1);
                    return null;
                }
                long magnitude = -(long)step;
                if (comparison == ">")
                    return diff >= 0 ? 0 : checked(((-diff - 1) / magnitude) + 1);
                if (comparison == ">=")
                    return diff > 0 ? 0 : checked(((-diff) / magnitude) + 1);
                return null;
            }
            catch (OverflowException) { return null; }
        }

        private static bool IsInjective(IndexForm form, IndexFacts facts)
        {
            if (form.LaneSlope == 0) return false;
            if (!form.HasIteration) return true;
            if (form.LaneSlope == long.MinValue || form.IterSlope == long.MinValue) return false;
            long laneStep = Math.Abs(form.LaneSlope);
            long iterStep = Math.Abs(form.IterSlope);
            if (iterStep == 0) return true;
            long gcd = Gcd(laneStep, iterStep);
            if (iterStep / gcd >= MaxVectorLanes) return true;
            if (!facts.Counters.TryGetValue(form.IterBasis!, out var counter) || counter.TripCount is not long trip)
                return false;
            return trip <= laneStep / gcd;
        }

        private static bool IsSafeReadWriteForm(IndexForm read, IndexForm write, IndexFacts facts)
        {
            if (!IsInjective(write, facts)) return false;
            if (SameForm(read, write)) return true;
            return !HasCrossLaneCollision(read, write, facts);
        }

        private static bool AreDisjointWriteForms(IndexForm left, IndexForm right, IndexFacts facts)
        {
            if (SameForm(left, right)) return IsInjective(left, facts);
            if (!IsInjective(left, facts) || !IsInjective(right, facts)) return false;
            return !HasCrossLaneCollision(left, right, facts);
        }

        /// <summary>
        /// Same-lane accesses at different iterations are ordered by the sequential loop; only a
        /// collision between different lanes can change results or race in the vector path.
        /// </summary>
        private static bool HasCrossLaneCollision(IndexForm left, IndexForm right, IndexFacts facts)
        {
            if (left.LaneBasis != right.LaneBasis || left.LaneSlope != right.LaneSlope) return true;
            bool leftHasIteration = left.HasIteration;
            bool rightHasIteration = right.HasIteration;
            long iterStep = 0;
            string? iterBasis = null;
            if (leftHasIteration && rightHasIteration)
            {
                if (left.IterBasis != right.IterBasis || left.IterSlope != right.IterSlope) return true;
                iterBasis = left.IterBasis;
                iterStep = left.IterSlope;
            }
            else if (leftHasIteration)
            {
                iterBasis = left.IterBasis;
                iterStep = left.IterSlope;
            }
            else if (rightHasIteration)
            {
                iterBasis = right.IterBasis;
                iterStep = right.IterSlope;
            }
            long? trip = iterBasis != null && facts.Counters.TryGetValue(iterBasis, out var counter)
                ? counter.TripCount : null;
            long laneStep = left.LaneSlope;
            long delta;
            try { delta = checked(right.Offset - left.Offset); }
            catch (OverflowException) { return true; }
            for (long laneDelta = -(MaxVectorLanes - 1); laneDelta <= MaxVectorLanes - 1; laneDelta++)
            {
                if (laneDelta == 0) continue;
                long remaining;
                try { remaining = checked(delta - laneStep * laneDelta); }
                catch (OverflowException) { return true; }
                if (iterStep == 0)
                {
                    if (remaining == 0) return true;
                    continue;
                }
                if (remaining % iterStep != 0) continue;
                long iterDelta = remaining / iterStep;
                if (IterationDeltaReachable(iterDelta, leftHasIteration, rightHasIteration, trip)) return true;
            }
            return false;
        }

        private static bool IterationDeltaReachable(long delta, bool leftHasIteration, bool rightHasIteration, long? trip)
        {
            if (!leftHasIteration && !rightHasIteration) return delta == 0;
            if (trip is not long iterations) return true;
            long limit = iterations - 1;
            if (leftHasIteration && rightHasIteration) return delta >= -limit && delta <= limit;
            if (leftHasIteration) return delta >= 0 && delta <= limit;
            return delta <= 0 && delta >= -limit;
        }

        private static bool SameForm(IndexForm left, IndexForm right)
            => left.LaneBasis == right.LaneBasis && left.LaneSlope == right.LaneSlope
                && left.IterBasis == right.IterBasis && left.IterSlope == right.IterSlope
                && left.Offset == right.Offset;

        private static long Gcd(long left, long right)
        {
            while (right != 0)
            {
                long remainder = left % right;
                left = right;
                right = remainder;
            }
            return left;
        }

        private static bool CollectStatements(IEnumerable<SimdStraightLineStmt> statements,
            List<ArrayAccess> reads, List<ArrayAccess> writes)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case SimdStraightLineBlock block:
                        if (!CollectStatements(block.Statements, reads, writes)) return false;
                        break;
                    case SimdStraightLineDeclaration declaration:
                        if (declaration.Initializer != null && !CollectExpression(declaration.Initializer, reads, writes)) return false;
                        break;
                    case SimdStraightLineAssign assignment:
                        if (!CollectAssignmentTarget(assignment.Target, reads, writes)) return false;
                        if (!CollectExpression(assignment.Value, reads, writes)) return false;
                        break;
                    case SimdStraightLineExpressionStatement expressionStatement:
                        if (!CollectExpression(expressionStatement.Expression, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedAssign masked:
                        if (!CollectAssignmentTarget(masked.Target, reads, writes)) return false;
                        if (!CollectExpression(masked.Mask, reads, writes)
                            || !CollectExpression(masked.Value, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedBlock block:
                        if (!CollectExpression(block.Mask, reads, writes)
                            || !CollectStatements(block.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskAccumulate accumulate:
                        if (!CollectExpression(accumulate.AddedMask, reads, writes)) return false;
                        break;
                    case SimdStraightLineLaneRetire retire:
                        if (!CollectExpression(retire.Lanes, reads, writes)) return false;
                        break;
                    case SimdStraightLineLoopRetire retire:
                        if (!CollectExpression(retire.Lanes, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskLoop loop:
                        if (!CollectExpression(loop.Start, reads, writes) || !CollectExpression(loop.End, reads, writes)) return false;
                        if (loop.EntryMask != null && !CollectExpression(loop.EntryMask, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineUniformForLoop loop:
                        if (!CollectExpression(loop.Initializer, reads, writes) || !CollectExpression(loop.Condition, reads, writes)) return false;
                        if (loop.UpdateOperand != null && !CollectExpression(loop.UpdateOperand, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineIfElse branch:
                        if (!CollectExpression(branch.Condition, reads, writes)) return false;
                        if (!CollectStatements(branch.WhenTrue, reads, writes)) return false;
                        if (branch.WhenFalse != null && !CollectStatements(branch.WhenFalse, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedLoop loop:
                        foreach (var declaration in loop.Declarations)
                            if (declaration.Initializer != null && !CollectExpression(declaration.Initializer, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineLaneLoop loop:
                        if (!CollectExpression(loop.LaneCount, reads, writes) || !CollectExpression(loop.Mask, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineLoopContinue:
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool CollectAssignmentTarget(SimdStraightLineExpr target, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            if (target is SimdStraightLineElementAccess element)
            {
                writes.Add(new ArrayAccess(element.Collection, element.Index, element.Type.IsVector));
                return CollectExpression(element.Index, reads, writes);
            }
            return CollectExpression(target, reads, writes);
        }

        private static bool CollectExpression(SimdStraightLineExpr expression, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral or SimdStraightLineName:
                    return true;
                case SimdStraightLineUnary unary:
                    return CollectExpression(unary.Operand, reads, writes);
                case SimdStraightLineBinary binary:
                    return CollectExpression(binary.Left, reads, writes) && CollectExpression(binary.Right, reads, writes);
                case SimdStraightLineConvert convert:
                    return CollectExpression(convert.Operand, reads, writes);
                case SimdStraightLineTieredMathCall call:
                    return CollectExpressions(call.Arguments, reads, writes);
                case SimdStraightLinePairConstruct construct:
                    return CollectExpression(construct.X, reads, writes) && CollectExpression(construct.Y, reads, writes);
                case SimdStraightLineGather gather:
                    reads.Add(new ArrayAccess(gather.Collection, gather.Index, true));
                    return CollectExpression(gather.Index, reads, writes)
                        && (gather.ActiveMask == null || CollectExpression(gather.ActiveMask, reads, writes));
                case SimdStraightLineSelect select:
                    return CollectExpression(select.Mask, reads, writes)
                        && CollectExpression(select.WhenTrue, reads, writes)
                        && CollectExpression(select.WhenFalse, reads, writes);
                case SimdStraightLineElementAccess element:
                    reads.Add(new ArrayAccess(element.Collection, element.Index, element.Type.IsVector));
                    return CollectExpression(element.Index, reads, writes);
                case SimdStraightLineBroadcast broadcast:
                    return CollectExpression(broadcast.Operand, reads, writes);
                case SimdStraightLineMathMinMax minMax:
                    return CollectExpression(minMax.Left, reads, writes) && CollectExpression(minMax.Right, reads, writes);
                case SimdStraightLineScalarLoad load:
                    reads.Add(new ArrayAccess(load.Collection, load.Index, false));
                    return CollectExpression(load.Index, reads, writes);
                case SimdStraightLineMathCall call:
                    return CollectExpression(call.Argument, reads, writes);
                case SimdStraightLineFunctionCall call:
                    return CollectExpressions(call.Arguments, reads, writes);
                case SimdStraightLineLaneExtract extract:
                    return CollectExpression(extract.Vector, reads, writes);
                default:
                    return false;
            }
        }

        private static bool CollectExpressions(SimdStraightLineExpr[] expressions, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            foreach (var expression in expressions)
                if (!CollectExpression(expression, reads, writes)) return false;
            return true;
        }

        private static bool SameIndex(SimdStraightLineExpr left, SimdStraightLineExpr right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left.Type != right.Type) return false;
            return (left, right) switch
            {
                (SimdStraightLineLiteral l, SimdStraightLineLiteral r) => l.Text == r.Text,
                (SimdStraightLineName l, SimdStraightLineName r) => l.Identity == r.Identity,
                (SimdStraightLineUnary l, SimdStraightLineUnary r) => l.Operator == r.Operator && SameIndex(l.Operand, r.Operand),
                (SimdStraightLineBinary l, SimdStraightLineBinary r) => l.Operator == r.Operator
                    && SameIndex(l.Left, r.Left) && SameIndex(l.Right, r.Right),
                (SimdStraightLineConvert l, SimdStraightLineConvert r) => SameIndex(l.Operand, r.Operand),
                _ => false
            };
        }
    }
}
