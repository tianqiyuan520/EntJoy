using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdChunkSwitchTests
{
    [Fact]
    public void ChunkEntityLoopCanUseUniformSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkSwitchValue : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchJob : IJobChunk
{
    public int Mode;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkSwitchValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            switch (Mode)
            {
                case 0:
                    value.Value += 1;
                    break;
                default:
                    value.Value += 2;
                    break;
            }
            values[index] = value;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("switch (Mode)", result.Cpp);
        Assert.Contains("case 0:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }
}
