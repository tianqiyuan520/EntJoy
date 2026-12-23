using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class ClosedGenericNamesTests
{
    [Fact]
    public void DifferentValueTypesAndHelpers_KeepDistinctDefinitions()
    {
        var result = GeneratorHarness.EmitForJob(@"
using NativeTranspiler; using EntJoy.JobSystem;
namespace App {
public unsafe struct View<T> where T : unmanaged { public T* Data; }
public static unsafe class Access {
 public static T* At<T>(View<T> view, int index) where T : unmanaged { return view.Data + index; }
}
[NativeTranspile] public unsafe struct ReadJob : IJobParallelFor {
 public View<int> Ints; public View<long> Longs;
 public void Execute(int index) {
  *Access.At(Ints, index) = index;
  *Access.At(Longs, index) = index;
 }
}}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        // 用户结构体全部合并在一个头文件里：两个封闭泛型实例必须各自给出独立定义
        var mergedHeader = File.ReadAllText(Path.Combine(result.OutputDir, "EntJoyGeneratedComponents.h"));
        var helpers = Directory.GetFiles(result.OutputDir, "SharpNative_App_Access_At*.h");
        Assert.Equal(2, helpers.Length);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mergedHeader, @"int\* Data;").Cast<System.Text.RegularExpressions.Match>());
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mergedHeader, @"long long\* Data;").Cast<System.Text.RegularExpressions.Match>());
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(mergedHeader, @"\bData;").Count);
        var functions = helpers.Select(File.ReadAllText).ToArray();
        Assert.Single(functions.Where(s => s.Contains("int* SharpNative_")));
        Assert.Single(functions.Where(s => s.Contains("long long* SharpNative_")));
        Assert.Contains("EntJoyGeneratedComponents.h", result.Cpp);
    }
}
