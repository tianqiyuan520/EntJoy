using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer.Common
{
    internal static class SimdGuardEmitter
    {
        // All addresses and byte sizes use unsigned arithmetic, including on 32-bit targets.
        public static string DisjointRanges(SimdLoopModel model, string addressType)
        {
            string Start(string name) => $"(({addressType}){name}_ptr)";
            string End(string name) => $"({Start(name)} + ({addressType}){name}_length * sizeof({name}_ptr[0]))";
            return string.Join(" && ", model.AliasGuards.Select(pair =>
                $"({End(pair.Left.Name)} <= {Start(pair.Right.Name)} || {End(pair.Right.Name)} <= {Start(pair.Left.Name)})"));
        }

        public static List<string> CppHelperCalls(IReadOnlyList<SimdAliasGuard> guards, bool useNativeArrayViews = false)
        {
            string Pointer(string name) => useNativeArrayViews ? NativeArrayViewAccess.Data(name) : $"{name}_ptr";
            string Length(string name) => useNativeArrayViews ? NativeArrayViewAccess.Length(name) : $"{name}_length";
            return new List<string>(guards.Select(pair =>
                $"EntJoy::Simd::AutoSimd::{(pair.SameViewSafe ? "ranges_disjoint_or_same_view" : "ranges_disjoint")}({Pointer(pair.Left.Name)}, {Length(pair.Left.Name)}, {Pointer(pair.Right.Name)}, {Length(pair.Right.Name)})"));
        }
    }
}
