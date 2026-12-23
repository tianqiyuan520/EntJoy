using Microsoft.CodeAnalysis;
using System.Linq;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeQueueBoundaryTests
    {
        [Fact]
        public void JobReadsQueuesThroughReadOnlyViews()
        {
            var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeQueueReadJob : IJob
{
    public NativeQueue<int> Queue;
    public NativeRingQueue<int> Ring;
    public NativeArray<int> Output;
    public void Execute()
    {
        int value = 0;
        Output[0] = Queue.Count + Queue.Capacity;
        Output[1] = Queue.TryPeek(out value) ? value : -1;
        Output[2] = Queue.IsEmpty ? 1 : 0;
        Output[3] = Queue.IsCreated ? 1 : 0;
        int ringValue = 0;
        Output[4] = Ring.Count + Ring.Capacity;
        Output[5] = Ring.TryPeek(out ringValue) ? ringValue : -1;
        Output[6] = Ring.IsEmpty ? 1 : 0;
        Output[7] = Ring.IsFull ? 1 : 0;
        Output[8] = Ring.IsCreated ? 1 : 0;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("NativeQueueReadOnlyView<int> Queue;", result.Cpp);
            Assert.Contains("NativeRingQueueReadOnlyView<int> Ring;", result.Cpp);
            Assert.Contains("Queue.Count()", result.Cpp);
            Assert.Contains("Queue.Capacity()", result.Cpp);
            Assert.Contains("Queue.TryPeek(value)", result.Cpp);
            Assert.Contains("Queue.IsEmpty()", result.Cpp);
            Assert.Contains("Queue.IsCreated()", result.Cpp);
            Assert.Contains("Ring.Count()", result.Cpp);
            Assert.Contains("Ring.TryPeek(ringValue)", result.Cpp);
            Assert.Contains("Ring.IsFull()", result.Cpp);
            Assert.Contains("Unsafe.As<EntJoy.Collections.NativeQueue<int>, NativeArray<int>>", result.Bindings);
            Assert.Contains("Unsafe.As<EntJoy.Collections.NativeRingQueue<int>, NativeArray<int>>", result.Bindings);
        }

        [Theory]
        [InlineData("NativeQueue<int>", "NativeQueueReadOnlyView<int>")]
        [InlineData("NativeRingQueue<int>", "NativeRingQueueReadOnlyView<int>")]
        public void IspcQueuesUseReadOnlyHelpers(string fieldType, string viewType)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct QueueBoundaryJob : IJob
{{
    public {fieldType} Items;
    public NativeArray<int> Output;
    public void Execute() {{ Output[0] = Items.Count; Output[1] = Items.Capacity; }}
}}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("_count(Items_handle)", result.Cpp);
            Assert.Contains(viewType, result.Cpp);
            Assert.Contains("auto* Items_handle = reinterpret_cast<int32_t*>(Items_ptr);", result.Cpp);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_QueueBoundaryJob_Execute.ispc"));
            Assert.Contains("uniform int32* uniform Items_handle", ispc);
            Assert.Contains("_count(Items_handle)", ispc);
            Assert.Contains("_capacity(Items_handle)", ispc);
            Assert.DoesNotContain("NativeQueueReadOnlyView", ispc);
            Assert.DoesNotContain("NativeRingQueueReadOnlyView", ispc);
        }

        [Theory]
        [InlineData("NativeQueue<int>", "Items.Enqueue(1);", "Enqueue")]
        [InlineData("NativeQueue<int>", "Items.Dequeue();", "Dequeue")]
        [InlineData("NativeQueue<int>", "Items.Clear();", "Clear")]
        [InlineData("NativeQueue<int>", "Items.Dispose();", "Dispose")]
        [InlineData("NativeQueue<int>", "Items.TryDequeue(out int value);", "TryDequeue")]
        [InlineData("NativeRingQueue<int>", "Items.TryEnqueue(1);", "TryEnqueue")]
        [InlineData("NativeRingQueue<int>", "Items.Enqueue(1);", "Enqueue")]
        [InlineData("NativeRingQueue<int>", "Items.Dequeue();", "Dequeue")]
        [InlineData("NativeRingQueue<int>", "Items.Clear();", "Clear")]
        [InlineData("NativeRingQueue<int>", "Items.Dispose();", "Dispose")]
        public void IspcQueueMutationsAreRejectedDuringGeneration(string fieldType, string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct QueueIspcWriteJob : IJob
{{
    public {fieldType} Items;
    public void Execute() {{ {statement} }}
}}");

            Assert.True(result.Diagnostics.Any(diagnostic => diagnostic.Id == "NT047"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation)), result.DiagnosticSummary + "\nCPP:\n" + result.Cpp);
        }

        [Fact]
        public void IspcNativeQueueVaryingTryPeekUsesDirectAssignment()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeQueueIspcVaryingJob : IJobFor
{
    public NativeQueue<int> Queue;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = 7;
        Output[index * 2] = Queue.TryPeek(out value) ? 1 : 0;
        Output[index * 2 + 1] = value;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_NativeQueueIspcVaryingJob_Execute.ispc"));
            Assert.Contains("_peek_value(Queue_handle)", ispc);
            Assert.Contains("_peek_success(Queue_handle)", ispc);
            Assert.DoesNotContain("([&]", ispc);
        }

        [Theory]
        [InlineData("NativeQueue<int>")]
        [InlineData("NativeRingQueue<int>")]
        public void AutoSimdEnabledQueuesFallBackToScalarCpp(string fieldType)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct QueueAutoSimdJob : IJob
{{
    public {fieldType} Items;
    public NativeArray<int> Output;
    public void Execute() {{ Output[0] = Items.Count; }}
}}");
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("Items.Count", result.Cpp);
        }

        [Theory]
        [InlineData("NativeQueue<int>", "Items.Enqueue(1);", "Enqueue")]
        [InlineData("NativeQueue<int>", "Items.Dequeue();", "Dequeue")]
        [InlineData("NativeQueue<int>", "Items.Clear();", "Clear")]
        [InlineData("NativeQueue<int>", "Items.Dispose();", "Dispose")]
        [InlineData("NativeQueue<int>", "Items.TryDequeue(out int value);", "TryDequeue")]
        [InlineData("NativeRingQueue<int>", "Items.TryEnqueue(1);", "TryEnqueue")]
        [InlineData("NativeRingQueue<int>", "Items.Enqueue(1);", "Enqueue")]
        [InlineData("NativeRingQueue<int>", "Items.Dequeue();", "Dequeue")]
        [InlineData("NativeRingQueue<int>", "Items.Clear();", "Clear")]
        [InlineData("NativeRingQueue<int>", "Items.Dispose();", "Dispose")]
        public void NativeQueueMutationsAreRejectedDuringGeneration(string fieldType, string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct QueueWriteJob : IJob
{{
    public {fieldType} Items;
    public void Execute() {{ {statement} }}
}}");

            Assert.True(result.Diagnostics.Any(diagnostic => diagnostic.Id == "NT047"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation)), result.DiagnosticSummary + "\nCPP:\n" + result.Cpp + "\nBindings:\n" + result.Bindings);
        }

        [Theory]
        [InlineData("NativeQueue<int>")]
        [InlineData("NativeRingQueue<int>")]
        public void InlineOutDeclarationIsRejectedForQueuePeek(string fieldType)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct QueueInlinePeekJob : IJob
{{
    public {fieldType} Items;
    public void Execute() {{ if (Items.TryPeek(out int value)) {{ }} }}
}}");

            Assert.True(result.Diagnostics.Any(diagnostic => diagnostic.Id == "NT047" && diagnostic.Severity == DiagnosticSeverity.Error), result.DiagnosticSummary);
        }
    }
}
