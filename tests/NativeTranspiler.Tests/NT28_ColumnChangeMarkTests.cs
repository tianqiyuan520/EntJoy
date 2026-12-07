using System;
using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// 原生作业写列时置列级变更位：可写访问发射掩码 OR，只读访问不发射。
    /// 位由 C# 侧按块内列下标给出（ChunkJobData.requiredColumnIndices / changedColumnMask）。
    /// </summary>
    public class NT28_ColumnChangeMarkTests
    {
        [Fact]
        public void WritableChunkArrayEmitsColumnMark()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.ECS;

public struct MarkPos { public int X; }
public struct MarkVel { public int X; }

[NativeTranspile]
public struct MarkWriteJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {
        var positions = chunk.GetComponentDataNativeArray<MarkPos>();
        var velocities = chunk.GetComponentReadOnlyDataNativeArray<MarkVel>();

        for (int i = 0; i < positions.Length; i++)
            positions[i] = default;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            string text = result.Cpp;
            Assert.True(text.Contains("changedColumnMask"), GeneratorHarness.Fail(result, "可写列没有发射置位"));
            Assert.Contains("__changedCol0", text);
            Assert.DoesNotContain("__changedCol1", text);
        }

        [Fact]
        public void ReadOnlyOnlyJobEmitsNoColumnMark()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.ECS;

public struct MarkOnlyPos { public int X; }
public struct MarkOnlyVel { public int X; }

[NativeTranspile]
public struct MarkReadJob : IJobChunk
{
    public int Sink;

    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {
        var positions = chunk.GetComponentReadOnlyDataNativeArray<MarkOnlyPos>();
        var velocities = chunk.GetComponentReadOnlyDataNativeArray<MarkOnlyVel>();

        for (int i = 0; i < positions.Length; i++)
            Sink += positions[i].X + velocities[i].X;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.True(result.Cpp.Contains("MarkReadJob_Execute"), GeneratorHarness.Fail(result, "内核没有生成 ⇒ 断言是空跑"));
            Assert.DoesNotContain("changedColumnMask", result.Cpp);
        }

        [Fact]
        public void EntityJobMarksRefParametersOnly()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.ECS;

public struct MarkEntA { public int X; }
public struct MarkEntB { public int X; }

[NativeTranspile]
public struct MarkEntityJob : IJobEntity
{
    public void Execute(ref MarkEntA a, in MarkEntB b)
    {
        a.X += b.X;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            string text = result.Cpp;
            Assert.True(text.Contains("MarkEntityJob_Execute"), GeneratorHarness.Fail(result, "内核没有生成 ⇒ 断言是空跑"));
            Assert.True(text.Contains("changedColumnMask"), GeneratorHarness.Fail(result, "ref 参数没有发射置位"));
            Assert.Contains("__changedCol0", text);
            Assert.DoesNotContain("__changedCol1", text);
        }
        [Fact]
        public void EntityBatchAdapterUsesRangeChangeTracking()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.ECS;

public struct BatchMarkPos { public int X; }
public struct BatchMarkVel { public int X; }

[NativeTranspile]
public struct BatchMarkJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {
        var positions = chunk.GetComponentDataNativeArray<BatchMarkPos>();
        var velocities = chunk.GetComponentReadOnlyDataNativeArray<BatchMarkVel>();

        for (int i = 0; i < positions.Length; i++)
            positions[i] = default;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            string text = result.Cpp;

            int batchStart = text.IndexOf("EntityBatchData* batches", StringComparison.Ordinal);
            Assert.True(batchStart > 0, GeneratorHarness.Fail(result, "没有生成 EntityBatch 适配器"));
            string batchText = text.Substring(batchStart);
            Assert.Contains("chunk.changedColumnMask = batch.changedColumnMask;", batchText);
            Assert.Contains("chunk.requiredColumnIndices = batch.requiredColumnIndices;", batchText);
            Assert.Contains("_RangeAdapter(context, &chunk, 0, 1);", batchText);
            Assert.Contains("__changedCol0", text);
            Assert.DoesNotContain("__changedCol1", text);
        }

        [Fact]
        public void IspcChunkAdapterMarksWritableColumns()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.ECS;

public struct IspcMarkPos { public int X; }
public struct IspcMarkVel { public int X; }

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct IspcMarkJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {
        var positions = chunk.GetComponentDataSpan<IspcMarkPos>();
        var velocities = chunk.GetComponentReadOnlyDataSpan<IspcMarkVel>();
        for (int i = 0; i < chunk.Count; i++)
            positions[i].X = velocities[i].X;
    }
}";
            var result = GeneratorHarness.EmitFor(source);
            Assert.DoesNotContain(result.Diagnostics, value => value.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("__chunkData->changedColumnMask", result.Cpp);
            Assert.Contains("__changedCol0", result.Cpp);
            Assert.DoesNotContain("__changedCol1", result.Cpp);
        }

    }
}
