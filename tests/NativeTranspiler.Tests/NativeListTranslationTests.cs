using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeListTranslationTests
    {
        [Fact]
        public void UnsafeListFieldIsRejectedWithNT051()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct UnsafeListFieldJob : IJob
{
    public UnsafeList<int> Items;
    public void Execute() { }
}");
            Assert.True(result.Diagnostics.Any(d => d.Id == "NT051"
                && d.Severity == DiagnosticSeverity.Error
                && d.GetMessage().Contains("Items")), result.DiagnosticSummary);
        }

        [Fact]
        public void UnsafeListParameterAndLocalAreRejectedWithNT051()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class UnsafeListProbe
{
    [NativeTranspile]
    public static void Run(UnsafeList<int> items)
    {
        UnsafeList<int> local = default;
        int len = local.Length;
    }
}");
            var messages = result.Diagnostics.Where(d => d.Id == "NT051").Select(d => d.GetMessage()).ToArray();
            Assert.Contains(messages, text => text.Contains("items"));
            Assert.Contains(messages, text => text.Contains("local"));
        }

        [Fact]
        public void SupportedNativeListOperationsEmitUnsafeListCalls()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeListOpsJob : IJob
{
    public NativeList<int> Items;
    public void Execute()
    {
        Items.Add(1);
        Items.Insert(0, 2);
        Items.RemoveAt(0);
        Items.RemoveAtSwapBack(0);
        Items.EnsureCapacity(8);
        Items.Resize(4, NativeArrayOptions.ClearMemory);
        Items.TrimExcess();
        Items.Clear();
        Items[0] = Items.Length + Items.Capacity;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("EntJoy::Collections::UnsafeList<int>& Items", result.Cpp);
            Assert.Contains("Items.Add(1)", result.Cpp);
            Assert.Contains("Items.Insert(0, 2)", result.Cpp);
            Assert.Contains("Items.RemoveAt(0)", result.Cpp);
            Assert.Contains("Items.RemoveAtSwapBack(0)", result.Cpp);
            Assert.Contains("Items.EnsureCapacity(8)", result.Cpp);
            Assert.Contains("Items.Resize(4,", result.Cpp);
            Assert.Contains("Items.TrimExcess()", result.Cpp);
            Assert.Contains("Items.Clear()", result.Cpp);
        }

        [Theory]
        [InlineData("Items.Dispose();", "Dispose")]
        [InlineData("var array = Items.AsArray();", "AsArray")]
        [InlineData("var span = Items.AsSpan();", "AsSpan")]
        [InlineData("var span = Items.AsReadOnlySpan();", "AsReadOnlySpan")]
        [InlineData("var data = Items.GetListData();", "GetListData")]
        [InlineData("var created = Items.IsCreated;", "IsCreated")]
        public void ManagedOnlyListMembersAreRejectedWithNT048(string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeListUnsupportedJob : IJob
{{
    public NativeList<int> Items;
    public void Execute() {{ {statement} }}
}}");

            Assert.True(result.Diagnostics.Any(d => d.Id == "NT048"
                && d.Severity == DiagnosticSeverity.Error
                && d.GetMessage().Contains(operation)), result.DiagnosticSummary);
        }
    }
}
