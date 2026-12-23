using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// 掩码字段就是普通字段：入口按同一份偏移解包，不再为零值生成模板特化或二次分发。
    /// </summary>
    public class NT19_ZeroMaskTests
    {
        [Fact]
        public void ChunkMaskFieldBindsDirectly()
        {
            var emitted = GeneratorHarness.EmitForJob(@"
using EntJoy.ECS; using NativeTranspiler;
public struct MaskValue { public int Number; }
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ChunkMaskJob : IJobChunk
{
    public uint Flags;
    public void Execute(ArchetypeChunk chunk)
    {
        var values = chunk.GetComponentDataSpan<MaskValue>();
        for (int i = 0; i < values.Length; i++)
        {
            int n = 0;
            if ((Flags & 1u) == 0) n += i;
            if ((Flags & 2u) == 0) n += 10;
            if ((Flags & 4u) == 0) n += 100;
            values[i].Number = n;
        }
    }
}");
            Assert.DoesNotContain(emitted.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            string source = File.ReadAllText(Assert.Single(Directory.GetFiles(
                emitted.OutputDir, "*ChunkMaskJob*_Execute.cpp", SearchOption.AllDirectories)));
            Assert.Contains("const unsigned int& Flags = __ctx.Flags;", source);
            Assert.DoesNotContain("__ejZeroMask", source);
            Assert.DoesNotContain("kOff_Flags", source);
            Assert.DoesNotContain("_MaskImpl", source);
        }
    }
}
