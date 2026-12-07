using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// job 结构体自身的 Pack&lt;8 / Explicit 布局也要拒绝：它是上下文布局的来源，
    /// 自然对齐镜像结构体无法复现 packed 布局，字段会整体错位。
    /// </summary>
    public class NT26_JobStructLayoutTests
    {
        [Fact]
        public void PackedJobStructIsRejected()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
using System.Runtime.InteropServices;
[NativeTranspile]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PackedJob : IJobParallelFor {
    public byte Flag;
    public long Value;
    public NativeArray<int> Data;
    public void Execute(int i) { Data[i] = (int)Value + Flag; }
}");

            Assert.Contains(result.Diagnostics, d => d.Id == "NT016");
        }

        [Fact]
        public void DefaultLayoutJobIsAccepted()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile]
public struct PlainJob : IJobParallelFor {
    public NativeArray<int> Data;
    public int Scale;
    public void Execute(int i) { Data[i] = Scale; }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Id == "NT016");
            Assert.Contains("PlainJob", result.Cpp);
        }
    }
}