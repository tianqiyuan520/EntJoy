using System;
using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>StraightLine collection identity: bound source symbol when known, emitted expression for printing and unbound IR.</summary>
    internal readonly struct SimdStraightLineCollection : IEquatable<SimdStraightLineCollection>
    {
        public SimdStraightLineCollection(ISymbol? symbol, string emitted)
        {
            Symbol = symbol;
            Emitted = emitted;
        }

        public ISymbol? Symbol { get; }
        public string Emitted { get; }

        public bool Equals(SimdStraightLineCollection other)
            => Symbol != null && other.Symbol != null
                ? SymbolEqualityComparer.Default.Equals(Symbol, other.Symbol)
                : string.Equals(Emitted, other.Emitted, StringComparison.Ordinal);

        public override bool Equals(object? obj)
            => obj is SimdStraightLineCollection other && Equals(other);

        public override int GetHashCode()
            => Symbol != null
                ? SymbolEqualityComparer.Default.GetHashCode(Symbol)
                : Emitted.GetHashCode();

        public override string ToString() => Emitted;

        public static implicit operator SimdStraightLineCollection(string emitted)
            => new(null, emitted);
        public static implicit operator string(SimdStraightLineCollection collection)
            => collection.Emitted;
    }

    /// <summary>StraightLine expression node. The type is set once at construction and never repaired.</summary>
    internal abstract class SimdStraightLineExpr
    {
        protected SimdStraightLineExpr(SimdStraightLineType type) => Type = type;
        public SimdStraightLineType Type { get; }
    }

    internal sealed class SimdStraightLineLiteral : SimdStraightLineExpr
    {
        public SimdStraightLineLiteral(SimdStraightLineType type, string text, object? numericValue = null)
            : base(type)
        {
            Text = text;
            NumericValue = numericValue;
        }
        public string Text { get; }
        public object? NumericValue { get; }
    }

    internal sealed class SimdStraightLineName : SimdStraightLineExpr
    {
        public SimdStraightLineName(SimdStraightLineType type, string name, string? identity = null) : base(type)
        {
            Name = name;
            Identity = identity ?? name;
        }
        public string Name { get; }
        /// <summary>Stable fact identity; display Name stays unchanged for generated C++.</summary>
        public string Identity { get; }
    }

    internal sealed class SimdStraightLineUnary : SimdStraightLineExpr
    {
        public SimdStraightLineUnary(SimdStraightLineType type, string op, SimdStraightLineExpr operand) : base(type)
        {
            Operator = op;
            Operand = operand;
        }

        public string Operator { get; }
        public SimdStraightLineExpr Operand { get; }
    }

    internal sealed class SimdStraightLineBinary : SimdStraightLineExpr
    {
        public SimdStraightLineBinary(SimdStraightLineType type, string op, SimdStraightLineExpr left, SimdStraightLineExpr right) : base(type)
        {
            Operator = op;
            Left = left;
            Right = right;
        }

        public string Operator { get; }
        public SimdStraightLineExpr Left { get; }
        public SimdStraightLineExpr Right { get; }
    }

    internal sealed class SimdStraightLineConvert : SimdStraightLineExpr
    {
        public SimdStraightLineConvert(SimdStraightLineType type, SimdStraightLineExpr operand) : base(type) => Operand = operand;
        public SimdStraightLineExpr Operand { get; }
    }

    /// <summary>Vector-indexed read of a native array after shared source-fact legality checks.</summary>
    /// <summary>Binary precision-bound vector math call, e.g. simd_value&lt;float&gt;{ EntJoy::Mathematics::Simd::High::pow(a.v, b.v) }.</summary>
    internal sealed class SimdStraightLineTieredMathCall : SimdStraightLineExpr
    {
        public SimdStraightLineTieredMathCall(SimdStraightLineType type, string tier, string function, SimdStraightLineExpr[] arguments) : base(type)
        {
            Tier = tier;
            Function = function;
            Arguments = arguments;
        }

        public string Tier { get; }
        public string Function { get; }
        public SimdStraightLineExpr[] Arguments { get; }
    }

    /// <summary>Builds a vector pair whose x/y components are separate vector lane values.</summary>
    internal sealed class SimdStraightLinePairConstruct : SimdStraightLineExpr
    {
        public SimdStraightLinePairConstruct(SimdStraightLineType type, SimdStraightLineExpr x, SimdStraightLineExpr y) : base(type)
        {
            X = x;
            Y = y;
        }

        public SimdStraightLineExpr X { get; }
        public SimdStraightLineExpr Y { get; }
    }

    internal sealed class SimdStraightLineGather : SimdStraightLineExpr
    {
        public SimdStraightLineGather(SimdStraightLineType type, SimdStraightLineCollection collection, SimdStraightLineExpr index, SimdStraightLineType laneType,
            SimdStraightLineExpr? activeMask = null) : base(type)
        {
            Collection = collection;
            Index = index;
            LaneType = laneType;
            ActiveMask = activeMask;
        }

        public SimdStraightLineCollection Collection { get; }
        public SimdStraightLineExpr Index { get; }
        public SimdStraightLineType LaneType { get; }
        public SimdStraightLineExpr? ActiveMask { get; }
    }

    internal sealed class SimdStraightLineSelect : SimdStraightLineExpr
    {
        public SimdStraightLineSelect(SimdStraightLineType type, SimdStraightLineExpr mask, SimdStraightLineExpr whenTrue, SimdStraightLineExpr whenFalse) : base(type)
        {
            Mask = mask;
            WhenTrue = whenTrue;
            WhenFalse = whenFalse;
        }

        public SimdStraightLineExpr Mask { get; }
        public SimdStraightLineExpr WhenTrue { get; }
        public SimdStraightLineExpr WhenFalse { get; }
    }

    /// <summary>Reads one lane of a vector value inside a masked lane loop.</summary>
    /// <summary>Indexed native-array access used as an assignment target (per-lane write).</summary>
    internal sealed class SimdStraightLineElementAccess : SimdStraightLineExpr
    {
        public SimdStraightLineElementAccess(SimdStraightLineType type, SimdStraightLineCollection collection, SimdStraightLineExpr index) : base(type)
        {
            Collection = collection;
            Index = index;
        }

        public SimdStraightLineCollection Collection { get; }
        public SimdStraightLineExpr Index { get; }
    }

    /// <summary>Broadcasts a scalar to every lane of a vector type.</summary>
    internal sealed class SimdStraightLineBroadcast : SimdStraightLineExpr
    {
        public SimdStraightLineBroadcast(SimdStraightLineType type, SimdStraightLineExpr operand) : base(type) => Operand = operand;
        public SimdStraightLineExpr Operand { get; }
    }

    /// <summary>Vector min/max runtime call, e.g. simd_max(a, b).</summary>
    internal sealed class SimdStraightLineMathMinMax : SimdStraightLineExpr
    {
        public SimdStraightLineMathMinMax(SimdStraightLineType type, string function, SimdStraightLineExpr left, SimdStraightLineExpr right) : base(type)
        {
            Function = function;
            Left = left;
            Right = right;
        }

        public string Function { get; }
        public SimdStraightLineExpr Left { get; }
        public SimdStraightLineExpr Right { get; }
    }

    /// <summary>Uniform scalar array element load inside a scalar-counted loop, e.g. Distances_ptr[i].</summary>
    internal sealed class SimdStraightLineScalarLoad : SimdStraightLineExpr
    {
        public SimdStraightLineScalarLoad(SimdStraightLineType type, SimdStraightLineCollection collection, SimdStraightLineExpr index) : base(type)
        {
            Collection = collection;
            Index = index;
        }

        public SimdStraightLineCollection Collection { get; }
        public SimdStraightLineExpr Index { get; }
    }

    /// <summary>Precision-bound vector math call, e.g. EntJoy::Mathematics::Simd::High::exp(x).</summary>
    internal sealed class SimdStraightLineMathCall : SimdStraightLineExpr
    {
        public SimdStraightLineMathCall(SimdStraightLineType type, string callee, SimdStraightLineExpr argument) : base(type)
        {
            Callee = callee;
            Argument = argument;
        }

        public string Callee { get; }
        public SimdStraightLineExpr Argument { get; }
    }

    /// <summary>Vector runtime helper call with explicit result type, e.g. EntJoy::Mathematics::clamp(a, b, c).</summary>
    internal sealed class SimdStraightLineFunctionCall : SimdStraightLineExpr
    {
        public SimdStraightLineFunctionCall(SimdStraightLineType type, string function, SimdStraightLineExpr[] arguments) : base(type)
        {
            Function = function;
            Arguments = arguments;
        }

        public string Function { get; }
        public SimdStraightLineExpr[] Arguments { get; }
    }

    internal sealed class SimdStraightLineLoopContinue : SimdStraightLineStmt
    {
    }

    /// <summary>Component extraction from a pair value: vector pair.x is vector float/int; scalar pair.x is scalar.</summary>
    internal sealed class SimdStraightLineLaneExtract : SimdStraightLineExpr
    {
        public SimdStraightLineLaneExtract(SimdStraightLineType type, SimdStraightLineExpr vector, string lane) : base(type)
        {
            Vector = vector;
            Lane = lane;
        }

        public SimdStraightLineExpr Vector { get; }
        public string Lane { get; }
    }

    internal abstract class SimdStraightLineStmt
    {
    }

    internal sealed class SimdStraightLineBlock : SimdStraightLineStmt
    {
        public SimdStraightLineBlock(SimdStraightLineStmt[] statements, string? annotation = null, bool isScope = false)
        {
            Statements = statements;
            Annotation = annotation;
            IsScope = isScope;
        }
        public SimdStraightLineStmt[] Statements { get; }
        /// <summary>Optional printer annotation, emitted as a C++ line comment (not part of semantics).</summary>
        public string? Annotation { get; }
        public bool IsScope { get; }
    }

    internal sealed class SimdStraightLineDeclaration : SimdStraightLineStmt
    {
        public SimdStraightLineDeclaration(string name, SimdStraightLineType type, SimdStraightLineExpr? initializer)
        {
            Name = name;
            Type = type;
            Initializer = initializer;
        }

        public string Name { get; }
        public SimdStraightLineType Type { get; }
        public SimdStraightLineExpr? Initializer { get; }
    }

    internal sealed class SimdStraightLineAssign : SimdStraightLineStmt
    {
        public SimdStraightLineAssign(SimdStraightLineExpr target, SimdStraightLineExpr value)
        {
            Target = target;
            Value = value;
        }

        public SimdStraightLineExpr Target { get; }
        public SimdStraightLineExpr Value { get; }
    }

    internal sealed class SimdStraightLineExpressionStatement : SimdStraightLineStmt
    {
        public SimdStraightLineExpressionStatement(SimdStraightLineExpr expression) => Expression = expression;
        public SimdStraightLineExpr Expression { get; }
    }

    /// <summary>Per-lane predicated store: only lanes where mask is true are written.</summary>
    internal sealed class SimdStraightLineMaskedAssign : SimdStraightLineStmt
    {
        public SimdStraightLineMaskedAssign(SimdStraightLineElementAccess target, SimdStraightLineExpr mask, SimdStraightLineExpr value)
        {
            Target = target;
            Mask = mask;
            Value = value;
        }

        public SimdStraightLineElementAccess Target { get; }
        public SimdStraightLineExpr Mask { get; }
        public SimdStraightLineExpr Value { get; }
    }

    /// <summary>Scoped block computing an entry lane mask used by nested updates and masked loops.</summary>
    internal sealed class SimdStraightLineMaskedBlock : SimdStraightLineStmt
    {
        public SimdStraightLineMaskedBlock(SimdStraightLineExpr mask, SimdStraightLineStmt[] body)
        {
            Mask = mask;
            Body = body;
        }

        public SimdStraightLineExpr Mask { get; }
        public SimdStraightLineStmt[] Body { get; }
    }

    /// <summary>Marks a batch-level finished-lanes mask for lanes leaving through an early return.</summary>
    internal sealed class SimdStraightLineMaskAccumulate : SimdStraightLineStmt
    {
        public SimdStraightLineMaskAccumulate(string maskName, SimdStraightLineExpr addedMask)
        {
            MaskName = maskName;
            AddedMask = addedMask;
        }

        public string MaskName { get; }
        public SimdStraightLineExpr AddedMask { get; }
    }

    /// <summary>Retires lane-local execution for the selected lanes and optionally narrows the enclosing SIMD loop state.</summary>
    internal sealed class SimdStraightLineLaneRetire : SimdStraightLineStmt
    {
        public SimdStraightLineLaneRetire(SimdStraightLineExpr lanes, bool updateLoopLanes)
        {
            Lanes = lanes;
            UpdateLoopLanes = updateLoopLanes;
        }

        public SimdStraightLineExpr Lanes { get; }
        public bool UpdateLoopLanes { get; }
    }

    /// <summary>Ends the current SIMD loop iteration for the selected lanes; break also removes them from the loop's active set.</summary>
    internal sealed class SimdStraightLineLoopRetire : SimdStraightLineStmt
    {
        public SimdStraightLineLoopRetire(string kind, SimdStraightLineExpr lanes)
        {
            Kind = kind;
            Lanes = lanes;
        }

        public string Kind { get; }
        public SimdStraightLineExpr Lanes { get; }
    }

    /// <summary>Varying-bound loop: each active lane runs while its own counter satisfies the bound.</summary>
    internal sealed class SimdStraightLineMaskLoop : SimdStraightLineStmt
    {
        public SimdStraightLineMaskLoop(string counterName, string endName, SimdStraightLineExpr start, SimdStraightLineExpr end, string comparison, int step,
            SimdStraightLineExpr? entryMask, SimdStraightLineStmt[] body, string? counterIdentity = null, string? endIdentity = null)
        {
            CounterName = counterName;
            EndName = endName;
            CounterIdentity = counterIdentity ?? counterName;
            EndIdentity = endIdentity ?? endName;
            Start = start;
            End = end;
            Comparison = comparison;
            Step = step;
            EntryMask = entryMask;
            Body = body;
        }

        public string CounterName { get; }
        public string EndName { get; }
        public string CounterIdentity { get; }
        public string EndIdentity { get; }
        public SimdStraightLineExpr Start { get; }
        public SimdStraightLineExpr End { get; }
        public string Comparison { get; }
        public int Step { get; }
        public SimdStraightLineExpr? EntryMask { get; }
        public SimdStraightLineStmt[] Body { get; }
    }

    /// <summary>Uniform runtime-bound loop with a scalar int counter and vector statements in its body.</summary>
    internal sealed class SimdStraightLineUniformForLoop : SimdStraightLineStmt
    {
        public SimdStraightLineUniformForLoop(string counter, SimdStraightLineExpr initializer, SimdStraightLineExpr condition,
            string updateOperator, SimdStraightLineExpr? updateOperand, SimdStraightLineStmt[] body,
            string? counterIdentity = null)
        {
            Counter = counter;
            CounterIdentity = counterIdentity ?? counter;
            Initializer = initializer;
            Condition = condition;
            UpdateOperator = updateOperator;
            UpdateOperand = updateOperand;
            Body = body;
        }

        public string Counter { get; }
        public string CounterIdentity { get; }
        public SimdStraightLineExpr Initializer { get; }
        public SimdStraightLineExpr Condition { get; }
        public string UpdateOperator { get; }
        public SimdStraightLineExpr? UpdateOperand { get; }
        public SimdStraightLineStmt[] Body { get; }
    }

    /// <summary>Uniform scalar-bool if/else; each branch has its own statement scope.</summary>
    internal sealed class SimdStraightLineIfElse : SimdStraightLineStmt
    {
        public SimdStraightLineIfElse(SimdStraightLineExpr condition, SimdStraightLineStmt[] whenTrue, SimdStraightLineStmt[]? whenFalse)
        {
            Condition = condition;
            WhenTrue = whenTrue;
            WhenFalse = whenFalse;
        }

        public SimdStraightLineExpr Condition { get; }
        public SimdStraightLineStmt[] WhenTrue { get; }
        public SimdStraightLineStmt[]? WhenFalse { get; }
    }

    /// <summary>A fully lowered masked loop: its body is already predicated on the mask and lane loops.</summary>
    internal sealed class SimdStraightLineMaskedLoop : SimdStraightLineStmt
    {
        public SimdStraightLineMaskedLoop(SimdStraightLineDeclaration[] declarations, SimdStraightLineStmt[] body) 
        {
            Declarations = declarations;
            Body = body;
        }

        public SimdStraightLineDeclaration[] Declarations { get; }
        public SimdStraightLineStmt[] Body { get; }
    }

    /// <summary>Lane loop body: per-lane scalar code. Mask decides which lanes run.</summary>
    internal sealed class SimdStraightLineLaneLoop : SimdStraightLineStmt
    {
        public SimdStraightLineLaneLoop(string lane, SimdStraightLineExpr laneCount, SimdStraightLineExpr mask, SimdStraightLineStmt[] body)
        {
            Lane = lane;
            LaneCount = laneCount;
            Mask = mask;
            Body = body;
        }

        public string Lane { get; }
        public SimdStraightLineExpr LaneCount { get; }
        public SimdStraightLineExpr Mask { get; }
        public SimdStraightLineStmt[] Body { get; }
    }
}
