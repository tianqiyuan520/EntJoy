namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>Stable generated-code markers shared by every AutoSIMD lowering strategy.</summary>
    internal static class AutoSimdProvenance
    {
        internal const string VectorizedMarker = "// AutoSIMD: vectorized";
        internal const string RangeLoopHeader = VectorizedMarker + " (full-width lane loop, scalar remainder below)";
        internal const string IntegerSumHeader = VectorizedMarker + " (integer sum reduction)";
        internal const string ScalarFallbackPrefix = "// AutoSIMD: scalar fallback: ";
        internal const string NotApplicablePrefix = "// AutoSIMD: not applicable: ";
    }
}
