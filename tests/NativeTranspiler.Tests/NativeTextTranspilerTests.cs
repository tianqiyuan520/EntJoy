using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeTextTranspilerTests
    {
        [Fact]
        public void TextComponentsPassLayoutChecksAndEmitFieldReads()
        {
            var result = GeneratorHarness.EmitForJob(@"
using NativeTranspiler;
using EntJoy.ECS;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    public interface IComponentData { }
    public readonly struct StringId { public readonly int Value; }
    public struct FixedString64 { public ulong Word0, Word1, Word2, Word3, Word4, Word5, Word6, Word7; public int Length; }
    public struct FixedString128
    {
        public ulong Word0, Word1, Word2, Word3, Word4, Word5, Word6, Word7;
        public ulong Word8, Word9, Word10, Word11, Word12, Word13, Word14, Word15;
        public int Length;
    }
}
public struct TextProbe : IComponentData
{
    public StringId Title;
    public FixedString64 Name;
    public FixedString128 Description;
}
[NativeTranspile]
public struct TextReadJob : IJobEntity
{
    public NativeArray<int> Output;
    public void Execute(in TextProbe text)
    {
        Output[0] = text.Title.Value;
        Output[1] = text.Name.Length;
        Output[2] = (int)text.Name.Word0;
        Output[3] = text.Description.Length;
        Output[4] = (int)text.Description.Word15;
    }
}");
            string? dumpRoot = Environment.GetEnvironmentVariable("ENTJOY_NT_TEXT_DUMP");
            if (!string.IsNullOrEmpty(dumpRoot))
            {
                Directory.CreateDirectory(dumpRoot);
                File.WriteAllText(Path.Combine(dumpRoot, "text.cpp"), result.Cpp);
                File.WriteAllText(Path.Combine(dumpRoot, "text.diagnostics.txt"), result.DiagnosticSummary);
            }

            Assert.True(result.Diagnostics.All(d => d.Id != "NT016"),
                "Text component layouts must pass native layout validation. " + result.DiagnosticSummary);
            Assert.NotEmpty(result.Cpp);
            Assert.Contains("TextReadJob", result.Cpp);
            Assert.Contains("Word15", result.Cpp);
        }
    }
}
