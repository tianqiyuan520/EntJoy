using System.IO;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NT20_ArrayPointerTests
    {
        private static string Emit(string body, string outputType = "int")
        {
            var result = GeneratorHarness.EmitForJob(@"
using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile] public unsafe struct AliasJob : IJobParallelFor {
 public NativeArray<int> A;
 public NativeArray<" + outputType + @"> B;
 public void Execute(int index) { " + body + @" }
}");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            return File.ReadAllText(Path.Combine(result.OutputDir, "SharpNative_Job_g_AliasJob_Execute.cpp"));
        }

        [Theory]
        [InlineData("B[index] = A[index];")]
        [InlineData("A[index] = B[index];")]
        [InlineData("this.B[index] = this.A[index];")]
        [InlineData("B[index + 1] = A[index];")]
        [InlineData("B[index] = A[index] + 1;")]
        [InlineData("int* input = (int*)A.GetUnsafePtr(); int* output = (int*)B.GetUnsafePtr(); output[index] = input[index];")]
        public void StableHandles_CachePointers_WithoutAliasAssumptions(string body)
        {
            var cpp = Emit(body);
            Assert.Contains("auto& __ej_view_A = __ctx.A;", cpp);
            Assert.Contains("auto& __ej_view_B = __ctx.B;", cpp);
            Assert.DoesNotContain("__restrict", cpp);
        }

        [Fact]
        public void ArrayLengths_RemainIndependent()
        {
            var cpp = Emit("if (index < A.Length && index < B.Length) B[index] = A[index];");
            Assert.Contains("__ej_view_A.Length", cpp);
            Assert.Contains("__ej_view_B.Length", cpp);
            Assert.Contains("__ej_view_A.Data", cpp);
        }

        [Theory]
        [InlineData("B = A; B[index] = A[index];")]
        [InlineData("this.B = A; B[index] = A[index];")]
        [InlineData("NativeArray<int> A = B; B[index] = A[index];")]
        public void MutableOrEscapedHandle_DoesNotCache(string body)
            => Assert.Contains("auto& __ej_view_A = __ctx.A;", Emit(body));

        [Fact]
        public void DifferentElementTypes_CacheIndependently()
        {
            var cpp = Emit("B[index] = A[index];", "float");
            Assert.Contains("auto& __ej_view_A = __ctx.A;", cpp);
            Assert.Contains("auto& __ej_view_B = __ctx.B;", cpp);
            Assert.Contains("__ej_view_B.Data", cpp);
        }

        [Fact]
        public void ReassignedOutput_PreservesItsPointerSlot()
        {
            var cpp = Emit("B = default; A[index] = index;");
            Assert.Contains("auto& __ej_view_A = __ctx.A;", cpp);
            Assert.Contains("auto& __ej_view_B = __ctx.B;", cpp);
        }

        [Theory]
        [InlineData("Reset(ref B);", "public static void Reset(ref NativeArray<int> value) { value = default; }")]
        [InlineData("ref NativeArray<int> alias = ref B; alias = A;", "")]
        [InlineData("NativeArray<int>* escaped = &B;", "")]
        public void IndirectWrites_PreserveMutableBindings(string action, string helper)
        {
            var result = GeneratorHarness.EmitForJob(@"
using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile] public unsafe struct AliasJob : IJobParallelFor {
 public NativeArray<int> A, B;
 public void Execute(int index) { " + action + @" B[index] = A[index]; }
 " + helper + @"
}");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            var cpp = File.ReadAllText(Path.Combine(result.OutputDir, "SharpNative_Job_g_AliasJob_Execute.cpp"));
            Assert.Contains("auto& __ej_view_B = __ctx.B;", cpp);
        }

        [Fact]
        public void AllStableArrays_AreCachedAsConstPointers()
        {
            var result = GeneratorHarness.EmitForJob(@"
using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile] public struct AliasJob : IJobParallelFor {
 public NativeArray<int> A, B, C; public int Flags;
 public void Execute(int index) {
  for(int k=0;k<8;k++) {
   if((Flags & 1)==0) A[index] += k;
   if((Flags & 2)==0) B[index] += 2;
   if((Flags & 4)==0) C[index] += 3;
  }
 }
}");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            var cpp = File.ReadAllText(Path.Combine(result.OutputDir, "SharpNative_Job_g_AliasJob_Execute.cpp"));
            Assert.DoesNotContain("__ejZeroMask", cpp);
            foreach (var name in new[] { "A", "B", "C" }) Assert.Contains($"auto& __ej_view_{name} = __ctx.{name};", cpp);
        }
    }
}
