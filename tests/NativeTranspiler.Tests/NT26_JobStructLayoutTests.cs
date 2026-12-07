using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NativeTranspiler.Analyzer;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NT26_JobStructLayoutTests
    {
        [Theory]
        [InlineData("win-x64")]
        [InlineData("win-x86")]
        public void PackedJobFailsTranslation(string rid)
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
}
[NativeTranspile]
public struct OtherJob : IJobParallelFor {
    public NativeArray<int> Data;
    public void Execute(int i) { Data[i] = i; }
}", extraProperties: new Dictionary<string, string> { ["build_property.RuntimeIdentifier"] = rid });

            var diagnostic = Assert.Single(result.Of("NT016"));
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains("type 'PackedJob' uses Pack=1", diagnostic.GetMessage());
            Assert.DoesNotContain("Schedule_PackedJob", result.Bindings);
            Assert.Empty(result.Cpp);
        }

        [Theory]
        [InlineData("new Overlay { Integer = value }.Integer")]
        [InlineData("default(Overlay).Integer")]
        [InlineData("sizeof(Overlay)")]
        public void ExplicitLayoutUsedInTransitiveHelperReportsTypeAndFieldOffsets(string expression)
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler;
using System.Runtime.InteropServices;
[StructLayout(LayoutKind.Explicit)]
public struct Overlay { [FieldOffset(0)] public int Integer; [FieldOffset(0)] public float Real; }
public static unsafe class Work {
    [NativeTranspile] public static int Run(int value) => Helper(value);
    private static int Helper(int value) => " + expression + @";
}");
            var diagnostic = Assert.Single(result.Of("NT016"));
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            string message = diagnostic.GetMessage();
            Assert.Contains("Work.Run(int)", message);
            Assert.Contains("type 'Overlay' uses LayoutKind.Explicit", message);
            Assert.Contains("Integer at offset 0", message);
            Assert.Contains("Real at offset 0", message);
            Assert.DoesNotContain("global::Work.@Run(@value)", result.Bindings);
            Assert.Empty(result.Cpp);
        }

        [Fact]
        public void FixedBufferLayoutReportsFieldName()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler;
public unsafe struct Frame { public fixed byte Payload[16]; }
public static unsafe class Work {
    [NativeTranspile] public static int Run(Frame* frame) => frame->Payload[0];
}");

            var diagnostic = Assert.Single(result.Of("NT016"));
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains("type 'Frame' uses a fixed buffer in field 'Payload'", diagnostic.GetMessage());
        }

        [Theory]
        [InlineData("[StructLayout(LayoutKind.Sequential, Pack = 1)] public struct Wire { public byte Tag; public int Value; }", "Pack=1")]
        [InlineData("[StructLayout(LayoutKind.Explicit)] public struct Wire { [FieldOffset(0)] public int Value; [FieldOffset(0)] public float Real; }",
            "LayoutKind.Explicit (Value at offset 0, Real at offset 0)")]
        public void ReferencedAssemblyLayoutIsChecked(string declaration, string limitation)
        {
            var library = GeneratorHarness.CreateCompilation("using System.Runtime.InteropServices;\n" + declaration,
                out _).WithAssemblyName("LayoutLibrary");
            using var assembly = new MemoryStream();
            var emit = library.Emit(assembly);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

            var consumer = GeneratorHarness.CreateCompilation(@"using NativeTranspiler;
public static class Work { [NativeTranspile] public static int Run(Wire wire) => wire.Value; }", out var projectDir)
                .AddReferences(MetadataReference.CreateFromImage(assembly.ToArray()));
            var run = CSharpGeneratorDriver.Create(new[] { new NativeTranspilerGenerator().AsSourceGenerator() },
                    optionsProvider: GeneratorHarness.CreateOptions(projectDir))
                .RunGenerators(consumer).GetRunResult();

            var diagnostic = Assert.Single(run.Diagnostics, d => d.Id == "NT016");
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains("type 'Wire' uses " + limitation, diagnostic.GetMessage());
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
