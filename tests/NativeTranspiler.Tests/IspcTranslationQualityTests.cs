using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class IspcTranslationQualityTests
{
    private static string Emit(string body, string kind = "IJobParallelFor")
    {
        var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target=BackendTarget.Ispc)]
public unsafe struct TranslationJob : " + kind + @" {
 public NativeArray<int> Input; public NativeArray<int> Output;
 public int Begin; public int End;
 public void Execute(int index) { " + body + @" }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        return File.ReadAllText(Path.Combine(result.OutputDir,
            "SharpNative_Job_g_TranslationJob_Execute_Batch.ispc"));
    }

    [Theory]
    [InlineData("IJobParallelFor")]
    [InlineData("IJobFor")]
    public void BatchRangeComesFromTheScheduler(string kind)
    {
        var source = Emit("Output[index]=Input[index % Input.Length]+index;", kind);
        Assert.Contains("foreach (__batchRel = 0 ... __count)", source);
        Assert.Contains("int index = __batchRel + __startIndex;", source);
        Assert.DoesNotContain("min(__startIndex + __count", source);
    }

    [Fact]
    public void AffineIndexUsesShiftedBasePointer()
    {
        var source = Emit("Output[index]=Input[index+1]+Input[index];");
        Assert.Contains("(Input_ptr + __startIndex)[__batchRel]", source);
        Assert.Contains("(Input_ptr + __startIndex)[__batchRel + (1)]", source);
        Assert.Contains("(Output_ptr + __startIndex)[__batchRel]", source);
    }

    [Fact]
    public void NegativeOffsetKeepsItsSign()
    {
        var source = Emit("Output[index]=Input[index-1]+Input[index];");
        Assert.Contains("(Input_ptr + __startIndex)[__batchRel - (1)]", source);
        Assert.Contains("(Input_ptr + __startIndex)[__batchRel]", source);
    }

    [Fact]
    public void ShadowedIndexLocalIsNotTheBatchIndex()
    {
        // 体内 for 自带同名局部 index：里面那次访问用的是内层局部，不能当成批索引折算。
        var source = Emit("int acc=0; for (int index = 0; index < 4; index++) acc += Input[index]; Output[index]=acc;");
        Assert.Contains("Input_ptr[index]", source);
        Assert.DoesNotContain("(Input_ptr + __startIndex)[__batchRel]", source);
    }

    [Fact]
    public void NonAffineIndexKeepsAbsoluteAddressing()
    {
        var source = Emit("Output[index]=Input[index % Input.Length];");
        Assert.DoesNotContain("(Input_ptr + __startIndex)[", source);
        Assert.Contains("Input_ptr[index % ", source);
    }

    [Fact]
    public void SoleElementwiseLoopBecomesForeach()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler; using EntJoy.Collections;
public static class StcFuncs {
    [NativeTranspile(Target=BackendTarget.Ispc)]
    public static void StcIspc(NativeArray<float> a, NativeArray<float> b, NativeArray<float> result, int count) {
        for (int i = 0; i < count; i++) result[i] = a[i] * b[i];
    }
}");
        var source = ReadGenerated(result, "StcIspc.ispc");
        Assert.Contains("foreach (i = 0 ... ", source);
        Assert.Contains("result_length * sizeof(result_ptr[0])", source);
        Assert.Contains("programIndex != 0", source);
    }

    [Fact]
    public void CrossIterationDependencyKeepsScalarLoop()
    {
        // a[i] 读 a[i-1]：跨迭代依赖，foreach 会算错。
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler; using EntJoy.Collections;
public static class StcFuncs {
    [NativeTranspile(Target=BackendTarget.Ispc)]
    public static void StcIspc(NativeArray<float> a, int count) {
        for (int i = 1; i < count; i++) a[i] = a[i - 1] + 1.0f;
    }
}");
        var source = ReadGenerated(result, "StcIspc.ispc");
        Assert.DoesNotContain("foreach", source);
        Assert.Contains("programIndex != 0", source);
    }

    [Fact]
    public void SingleJobElementwiseLoopBecomesForeach()
    {
        // IJob 没有调度索引，唯一的数据循环同样要摊到整条 gang 上。
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target=BackendTarget.Ispc)]
public struct ReduceJob : IJob {
    public NativeArray<float> A;
    public NativeArray<float> Result;
    public int Count;
    public void Execute() {
        for (int i = 0; i < Count; i++) Result[i] = A[i] * 2.0f;
    }
}");
        var source = ReadGenerated(result, "ReduceJob_Execute.ispc");
        Assert.Contains("foreach (i = 0 ... ", source);
        Assert.Contains("Result_length * sizeof(Result_ptr[0])", source);
        Assert.Contains("programIndex != 0", source);
    }

    [Fact]
    public void StaticMethodAndJobPathsAgreeOnShape()
    {
        // 两条"没有调度索引"的入口必须发同样的形态，否则后续改动会只改一边。
        string body = @"
        for (int i = 0; i < Count; i++) Out[i] = In[i] * 2.0f;";
        var job = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target=BackendTarget.Ispc)]
public struct ParJob : IJob {
    public NativeArray<float> In;
    public NativeArray<float> Out;
    public int Count;
    public void Execute() {" + body + @"
    }
}");
        var method = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class ParFuncs {
    [NativeTranspile(Target=BackendTarget.Ispc)]
    public static void ParFunc(NativeArray<float> In, NativeArray<float> Out, int Count) {" + body + @"
    }
}");
        var jobSource = ReadGenerated(job, "ParJob_Execute.ispc");
        var methodSource = ReadGenerated(method, "ParFunc.ispc");
        foreach (var source in new[] { jobSource, methodSource })
        {
            Assert.Contains("foreach (i = 0 ... ", source);
            Assert.Contains("Out_length * sizeof(Out_ptr[0])", source);
            Assert.Contains("programIndex != 0", source);
        }
    }

    [Fact]
    public void ChunkCrossIndexReadStaysSerial()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler; using EntJoy.ECS; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
public struct FlatC2 { public float2 Value; }
[NativeTranspile(Target=BackendTarget.Ispc)]
public struct OffsetChunkJob : IJobChunk {
    public float DeltaTime;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask) {
        NativeArray<FlatC2> ps = chunk.GetComponentDataNativeArray<FlatC2>();
        NativeArray<FlatC2> vs = chunk.GetComponentDataNativeArray<FlatC2>();
        for (int index = 0; index < ps.Length; index++) {
            FlatC2 t = ps[index];
            t.Value += vs[index + 1].Value * DeltaTime;
            ps[index] = t;
        }
    }
}");
        var source = ReadGenerated(result, "OffsetChunkJob_Execute.ispc");
        // 跨索引读使循环不是 lane 独立的：整条循环按单 lane 串行跑。
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", source);
        Assert.Contains("if (programIndex != 0) return;", source);
        Assert.Contains("for (uniform int index = 0; index < __entity_count; index++)", source);
        Assert.Contains("vs_ptr[index + 1]", source);
    }

    private static string ReadGenerated(EmitResult result, string nameFragment)
    {
        foreach (var file in Directory.GetFiles(result.OutputDir, "*.ispc", SearchOption.AllDirectories))
            if (Path.GetFileName(file).EndsWith(nameFragment, StringComparison.OrdinalIgnoreCase))
                return File.ReadAllText(file);
        throw new InvalidOperationException($"没有找到包含 {nameFragment} 的 ISPC 产物");
    }

    [Fact]
    public void AtomicBatchRangeAlsoComesFromTheScheduler()
    {
        var source = Emit("Output[index]=System.Threading.Interlocked.Increment(ref ((int*)Input.GetUnsafePtr())[index % Input.Length]);");
        Assert.Contains("for (uniform int index = __startIndex; index < __startIndex + __count;", source);
        Assert.DoesNotContain("min(__startIndex + __count", source);
    }

    [Theory]
    [InlineData("for(int k=0;k<9;k++) Output[index]=Output[index]*3+Input[k % Input.Length];")]
    [InlineData("for(int k=0;k<9;k++) { if(k==3) continue; if(k==7) break; Output[index]=Input[k % Input.Length]; }")]
    [InlineData("int k=0; while(k<9) { Output[index]=Output[index]*3+k; k++; }")]
    public void InnerLoopsKeepTheirSequentialSemantics(string body)
    {
        var source = Emit(body);
        Assert.Contains("foreach (__batchRel =", source);
        Assert.Single(Regex.Matches(source, @"foreach\s*\("));
        Assert.DoesNotContain("foreach (k", source);
    }

    [Theory]
    [InlineData("Begin", "End")]
    [InlineData("(int)Begin", "Input.Length")]
    [InlineData("Input.Length - 5", "Input.Length")]
    public void UniformRuntimeBoundsUseUniformCounters(string begin, string end)
    {
        var source = Emit("int sum=index; for(int k=" + begin + ";k<" + end
            + ";k+=2) sum+=Input[k % Input.Length]; Output[index]=sum;");
        Assert.Contains("for (uniform int k", source);
        Assert.DoesNotContain("#pragma", source);
    }

    [Fact]
    public void VaryingBoundsKeepVaryingCounters()
    {
        var source = Emit("int sum=index; for(int k=Input[index % Input.Length];k<End;k++) sum+=k; Output[index]=sum;");
        Assert.Contains("for (int k", source);
        Assert.DoesNotContain("for (uniform int k", source);
    }

    [Fact]
    public void NestedReturnIsNotTranslatedAsAnInnerContinue()
    {
        var source = Emit("for(int k=0;k<9;k++) { if(k==index) return; Output[index]=k; } Output[index]=99;");
        Assert.Contains("__ENTJOY_UNSUPPORTED_STMT__ISPC_ReturnInsideNestedLoopInBatch", source);
    }

    [Fact]
    public void IndexLevelReturnStillEndsOnlyThatIndex()
    {
        var source = Emit("if(index==3) return; Output[index]=index;");
        Assert.Contains("continue;", source);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", source);
    }

    [Theory]
    [InlineData("for(int k=0;k<4;k++) value=value*3+k;", "for (uniform int k")]
    [InlineData("for(int k=0;k<limit;k++) value=value*3+k;", "for (int k")]
    public void LaneCallableHelpersKeepEveryIteration(string body, string loop)
    {
        var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target=BackendTarget.Ispc)] public struct HelperJob : IJobParallelFor {
 public NativeArray<int> Output;
 public void Execute(int index) { Output[index]=Fold(index, index%5); }
 private static int Fold(int value, int limit) { " + body + @" return value; }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var source = File.ReadAllText(Path.Combine(result.OutputDir,
            "SharpNative_g_HelperJob_Fold_helper.ispc"));
        Assert.Contains(loop, source);
        Assert.DoesNotContain("foreach", source);
        var cmake = File.ReadAllText(Path.Combine(result.OutputDir, "CMakeLists.txt"));
        Assert.Contains(cmake.Split('\n'), line => line.Contains("DEPENDS")
            && line.Contains("HelperJob_Execute_Batch.ispc") && line.Contains("HelperJob_Fold_helper.ispc")
            && line.Contains("EntJoyCommon.ispc"));
    }
}
