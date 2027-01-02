using Xunit;
using Xunit.Abstractions;

namespace NativeTranspiler.Tests
{
    public class PartialBindingIsolationTests
    {
        private readonly ITestOutputHelper _out;
        public PartialBindingIsolationTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void JobWithoutExecute_DoesNotCrashOrBlockOtherJobs()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;

[NativeTranspile]
public struct MissingExecuteJob : IJob
{
    public int Value;
}

[NativeTranspile]
public struct HealthyJob : IJob
{
    public void Execute() { }
}
");
            _out.WriteLine(result.DiagnosticSummary);
            _out.WriteLine(result.Cpp);

            Assert.True(result.HasDiagnostic("NT010"), GeneratorHarness.Fail(result, "缺少 Execute 应报 NT010"));
            Assert.True(result.HasDiagnostic("NT028"), GeneratorHarness.Fail(result, "校验失败的 job 应报 NT028"));
            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.Contains("HealthyJob", result.Cpp);
            Assert.DoesNotContain("MissingExecuteJob", result.Cpp);
            Assert.Contains("HealthyJob", result.Bindings);
            Assert.DoesNotContain("MissingExecuteJob", result.Bindings);
        }

        [Fact]
        public void SystemStructWithoutCppMapping_IsRejected()
        {
            var result = GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;

[NativeTranspile]
public struct GuidFieldJob : IJob
{
    public Guid Id;
    public void Execute() { }
}

[NativeTranspile]
public struct HealthyScalarJob : IJob
{
    public int Value;
    public void Execute() { }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.True(result.HasDiagnostic("NT009"), GeneratorHarness.Fail(result, "Guid 字段应被 NT009 拒绝"));
            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.Contains("HealthyScalarJob", result.Bindings);
            Assert.DoesNotContain("GuidFieldJob", result.Bindings);
        }

        [Fact]
        public void WorldSendEventInNonChunkJob_IsRejectedWithDedicatedDiagnostic()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.ECS;

public struct WorldSendEvent { public int Value; }

[NativeTranspile]
public struct WorldSendJob : IJob
{
    public void Execute() { World.DefaultWorld.SendEvent(new WorldSendEvent { Value = 1 }); }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT006"), GeneratorHarness.Fail(result, "SendEvent 调用链应豁免引用类型检查"));
            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.True(result.HasDiagnostic("NT050"), result.DiagnosticSummary);
            Assert.DoesNotContain("WorldSendJob", result.Bindings);
        }

        [Fact]
        public void ChunkJob_EventMetadata_IgnoresUnrelatedExecuteOverload()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;
using static EntJoy.ECS.SystemAPI;

public struct EventOverloadPayload { public int Value; }

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EventOverloadJob : IJobChunk
{
    private static void Execute(double index) { }
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {
        SendEvent(new EventOverloadPayload { Value = 1 });
    }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("RegisterEventBufferMeta", result.Bindings);
        }

        [Fact]
        public void ParallelForSendEvent_IsRejectedWithNT050()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.ECS;
using static EntJoy.ECS.SystemAPI;
public struct ParallelSendEvent { public int Value; }
[NativeTranspile]
public struct ParallelSendJob : IJobParallelFor
{
    public void Execute(int index) { SendEvent(new ParallelSendEvent { Value = index }); }
}");
            Assert.True(result.HasDiagnostic("NT050"), result.DiagnosticSummary);
            Assert.DoesNotContain("ParallelSendJob", result.Bindings);
        }

        [Fact]
        public void StaticSendEvent_IsRejectedWithNT050()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;
using static EntJoy.ECS.SystemAPI;
public struct StaticSendEvent { public int Value; }
public static class StaticSendEventProbe
{
    [NativeTranspile]
    public static void Send() { SendEvent(new StaticSendEvent { Value = 1 }); }
}");
            Assert.True(result.HasDiagnostic("NT050"), result.DiagnosticSummary);
        }

        [Fact]
        public void OverloadedExecute_SelectsInterfaceSignature()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;

[NativeTranspile]
public struct OverloadedExecuteJob : IJob
{
    public void Execute(int wrong) { int wrongParamOnly = wrong; }
    public void Execute() { int rightBodyOnly = 7; }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.Contains("OverloadedExecuteJob", result.Bindings);
            Assert.Contains("rightBodyOnly", result.Cpp);
            Assert.DoesNotContain("wrongParamOnly", result.Cpp);
        }

        [Fact]
        public void StaticExecuteHelper_CalledByJobExecute_IsEmitted()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile]
public struct StaticExecuteHelperJob : IJob
{
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Execute(7); }
    private static int Execute(int value) => value * 2;
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("SharpNative_g_StaticExecuteHelperJob_Execute", result.Cpp);
        }

        [Fact]
        public void ExplicitInterfaceExecute_WithStaticHelper_SelectsImplementation()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;

[NativeTranspile]
public struct ExplicitExecuteJob : IJob
{
    private static void Execute(int helper) { }
    private void Execute(double helper) { }
    void IJob.Execute() { int explicitBodyOnly = 7; }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("explicitBodyOnly", result.Cpp);
        }

        [Fact]
        public void OverloadedByRefKind_SelectsInterfaceSignature()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;

[NativeTranspile]
public struct RefKindExecuteJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, ChunkEnabledMask mask) { int wrongRefOnly = 1; }
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) { int rightRefOnly = 2; }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("rightRefOnly", result.Cpp);
            Assert.DoesNotContain("wrongRefOnly", result.Cpp);
        }

        [Theory]
        [InlineData("BackendTarget.Cpp", "IJobEntity")]
        [InlineData("BackendTarget.Ispc", "IJobEntity")]
        [InlineData("BackendTarget.Cpp", "IJob")]
        [InlineData("BackendTarget.Ispc", "IJob")]
        public void JobWithOnlyStaticExecuteHelper_DoesNotCrashGenerator(string target, string jobInterface)
        {
            var result = GeneratorHarness.EmitFor($@"
using NativeTranspiler;
using EntJoy.ECS;
using EntJoy.JobSystem;

[NativeTranspile(Target = {target})]
public struct StaticOnlyExecuteJob : {jobInterface}
{{
    private static void Execute(int helper) {{ }}
}}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
        }

        [Fact]
        public void OverloadedChunkExecute_SelectsChunkSignature()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;

[NativeTranspile]
public struct OverloadedChunkJob : IJobChunk
{
    public void Execute(int wrong) { int wrongChunkOnly = wrong; }
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask) { int rightChunkOnly = 7; }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.Contains("OverloadedChunkJob", result.Bindings);
            Assert.Contains("rightChunkOnly", result.Cpp);
            Assert.DoesNotContain("wrongChunkOnly", result.Cpp);
        }

        [Fact]
        public void OverloadedEntityExecute_SkipsPrimitiveHelperOverload()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;

public struct OverloadedEntityPos { public int Value; }

[NativeTranspile]
public struct OverloadedEntityJob : IJobEntity
{
    public void Execute(int wrong) { int wrongEntityOnly = wrong; }
    public void Execute(ref OverloadedEntityPos pos) { int rightEntityOnly = 7; }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT026"), GeneratorHarness.Fail(result, "生成器不应崩溃"));
            Assert.Contains("OverloadedEntityJob", result.Bindings);
            Assert.Contains("rightEntityOnly", result.Cpp);
            Assert.DoesNotContain("wrongEntityOnly", result.Cpp);
        }

        [Fact]
        public void AmbiguousComponentExecuteOverloads_ReportNT039()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.ECS;

public struct AmbiguousFirstComponent { public int Value; }
public struct AmbiguousSecondComponent { public int Value; }

[NativeTranspile]
public struct AmbiguousEntityJob : IJobEntity
{
    public void Execute(ref AmbiguousFirstComponent first) { }
    public void Execute(ref AmbiguousSecondComponent second) { }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.True(result.HasDiagnostic("NT039"), GeneratorHarness.Fail(result, "模糊 Execute 重载应报 NT039"));
        }
    }
}
