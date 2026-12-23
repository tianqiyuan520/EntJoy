using System;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>Lane shape of a StraightLine SIMD IR value. Fixed at lowering time; there is no kind repair pass.</summary>
    internal enum SimdStraightLineLane
    {
        Scalar,
        Vector,
        Mask,
        MaskedLane
    }

    internal enum SimdStraightLineBaseKind
    {
        Void,
        Bool,
        Int,
        UInt,
        Long,
        ULong,
        Float,
        Double,
        IntPair,
        UIntPair,
        FloatPair
    }

    /// <summary>Explicit StraightLine value type. Every IR node carries one; conversions must be explicit.</summary>
    internal readonly struct SimdStraightLineType : IEquatable<SimdStraightLineType>
    {
        public SimdStraightLineType(SimdStraightLineBaseKind @base, SimdStraightLineLane lane)
        {
            Base = @base;
            Lane = lane;
        }

        public SimdStraightLineBaseKind Base { get; }
        public SimdStraightLineLane Lane { get; }

        public static SimdStraightLineType Void => new(SimdStraightLineBaseKind.Void, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Bool => new(SimdStraightLineBaseKind.Bool, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Int => new(SimdStraightLineBaseKind.Int, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType UInt => new(SimdStraightLineBaseKind.UInt, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Long => new(SimdStraightLineBaseKind.Long, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType ULong => new(SimdStraightLineBaseKind.ULong, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Float => new(SimdStraightLineBaseKind.Float, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Double => new(SimdStraightLineBaseKind.Double, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType IntPair => new(SimdStraightLineBaseKind.IntPair, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType UIntPair => new(SimdStraightLineBaseKind.UIntPair, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType FloatPair => new(SimdStraightLineBaseKind.FloatPair, SimdStraightLineLane.Scalar);
        public static SimdStraightLineType Mask => new(SimdStraightLineBaseKind.Bool, SimdStraightLineLane.Mask);

        public bool IsScalar => Lane is SimdStraightLineLane.Scalar or SimdStraightLineLane.MaskedLane;
        public bool IsVector => Lane == SimdStraightLineLane.Vector;
        public bool IsMask => Lane == SimdStraightLineLane.Mask;

        public bool CanVectorize => Base is not SimdStraightLineBaseKind.Void and not SimdStraightLineBaseKind.Bool;

        public SimdStraightLineType ToVector() => new(Base, SimdStraightLineLane.Vector);

        public SimdStraightLineType ToMaskedLane() => new(Base, SimdStraightLineLane.MaskedLane);

        public SimdStraightLineType ToScalar() => new(Lane == SimdStraightLineLane.Mask ? SimdStraightLineBaseKind.Bool : Base, SimdStraightLineLane.Scalar);

        public static bool SameBase(SimdStraightLineType left, SimdStraightLineType right) => left.Base == right.Base;

        public bool Equals(SimdStraightLineType other) => Base == other.Base && Lane == other.Lane;
        public override bool Equals(object? obj) => obj is SimdStraightLineType other && Equals(other);
        public override int GetHashCode() => ((int)Base * 397) ^ (int)Lane;

        public static bool operator ==(SimdStraightLineType left, SimdStraightLineType right) => left.Equals(right);
        public static bool operator !=(SimdStraightLineType left, SimdStraightLineType right) => !left.Equals(right);

        public override string ToString() => Lane switch
        {
            SimdStraightLineLane.Scalar => Base.ToString(),
            SimdStraightLineLane.Vector => "Vector<" + Base + ">",
            SimdStraightLineLane.Mask => "Mask",
            _ => "MaskedLane<" + Base + ">"
        };
    }
}
