using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// 生成物发布的不变量（两阶段提交 + 原子替换 + 确定性排序）。
    ///
    /// 缺陷形态：生成器边算边写，21 处写入散落在编排里。中途抛异常或被取消时，
    /// 磁盘上留下**新旧混杂的半套产物** —— 一部分 job 文件是新的、一部分还是旧的、
    /// CMakeLists.txt 可能没更新，D1 清理还认为它们都是合法产物不会删。
    /// 这类故障与具体哪个 job 无关，只能由"发布前后"的整份产物判据覆盖。
    ///
    /// 判据：
    ///   1. CMake 会消费的每个生成单元都必须真实存在且有内容（缺失/空文件在写盘前显式失败）；
    ///   2. 发布过程不留临时文件（原子替换的中间态不残留）；
    ///   3. 同一输入重复生成，原生源逐字节相同（文件集合、内容、顺序都稳定）。
    /// </summary>
    public class EmitPublishContractTests
    {
        private const string Source = @"
using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct PublishCppJob : IJobParallelFor {
    public NativeArray<int> Values;
    public void Execute(int index) { Values[index] += 1; }
}
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct PublishIspcJob : IJobParallelFor {
    public NativeArray<float> Values;
    public void Execute(int index) { Values[index] = Values[index] * 2.0f + 1.0f; }
}
public static class PublishHelpers {
    [NativeTranspile(Target = BackendTarget.Cpp)]
    public static void Scale(NativeArray<float> a, int n) { for (int i = 0; i < n; i++) a[i] *= 0.5f; }
}";

        [Fact]
        public void RangeJobsUseSingleExecuteEntry()
        {
            var emitted = GeneratorHarness.EmitForJob(Source);
            var cpp = string.Concat(Directory.GetFiles(emitted.OutputDir, "*.cpp", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
            Assert.Contains("PublishCppJob_Execute(void* ", cpp);
            Assert.Contains("PublishIspcJob_Execute(void* ", cpp);
            Assert.DoesNotContain("_Execute_Adapter", cpp);
            Assert.DoesNotContain("_Execute_Batch", cpp);
        }

        [Fact]
        public void EveryCmakeListedUnitExistsAndHasContent()
        {
            var result = GeneratorHarness.EmitForJob(Source);
            string cmake = File.ReadAllText(Path.Combine(result.OutputDir, "CMakeLists.txt"));

            var listed = new List<string>();
            foreach (var line in cmake.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.EndsWith(".cpp", StringComparison.Ordinal) && !trimmed.Contains("${"))
                    listed.Add(trimmed);
            }
            foreach (Match m in Regex.Matches(cmake, @"\$\{CMAKE_CURRENT_SOURCE_DIR\}/([^""]+\.ispc)"))
                listed.Add(m.Groups[1].Value);

            Assert.NotEmpty(listed);
            foreach (var name in listed.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string path = Path.Combine(result.OutputDir, name.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path), $"CMake 列出的生成单元不存在: {name}");
                Assert.True(new FileInfo(path).Length > 0, $"CMake 列出的生成单元为空: {name}");
            }
        }

        [Theory]
        [InlineData("EntJoyNativeDllDir")]
        [InlineData("EntJoyPrebuiltNativeDir")]
        public void CmakeUsesTheResolvedNativeDirectory(string property)
        {
            string projectDir = Path.Combine(Path.GetTempPath(), "entjoy-nt-tests", Guid.NewGuid().ToString("N"));
            string nativeDir = Path.Combine(projectDir, "native files");
            var result = GeneratorHarness.EmitFor(Source, existingProjectDir: projectDir,
                extraProperties: new Dictionary<string, string> { ["build_property." + property] = nativeDir });
            string cmake = File.ReadAllText(Path.Combine(result.OutputDir, "CMakeLists.txt"));
            string expected = nativeDir.Replace('\\', '/');

            Assert.Contains($"include_directories(\"{expected}/include\")", cmake);
            Assert.Contains($"set(TASKSYS_SRC \"{expected}/runtime/tasksys.cpp\")", cmake);
        }

        [Fact]
        public void PublishLeavesNoTemporaryArtifacts()
        {
            var result = GeneratorHarness.EmitForJob(Source);
            var leftovers = Directory.GetFiles(result.OutputDir, "*.nt-tmp", SearchOption.AllDirectories);
            Assert.Empty(leftovers);
        }

        [Fact]
        public void RepeatedGenerationIsByteIdentical()
        {
            var a = GeneratorHarness.EmitForJob(Source);
            var b = GeneratorHarness.EmitForJob(Source);
            Assert.True(a.Cpp == b.Cpp,
                GeneratorHarness.Fail(a, "同一输入两次生成的原生产物不一致（文件内容或发射顺序非确定性）"));
            Assert.True(a.Bindings == b.Bindings,
                GeneratorHarness.Fail(a, "同一输入两次生成的绑定文本不一致（发射顺序非确定性）"));
        }

        [Fact]
        public void EveryBindingEntryPointHasAMatchingNativeExport()
        {
            const string source = @"
using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
public struct ExportValue { public float Value; public int Limit; }
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ExportCppJob : IJobParallelFor {
    public NativeArray<int> Values;
    public void Execute(int index) { Values[index] += 1; }
}
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct ExportIspcJob : IJobParallelFor {
    public NativeArray<float> Values;
    public void Execute(int index) { Values[index] *= 2.0f; }
}
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ExportChunkJob : IJobChunk {
    public int Iterations;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<ExportValue>();
        for (int index = 0; index < values.Length; index++) {
            var value = values[index];
            value.Value += value.Limit;
            values[index] = value;
        }
    }
}";

            var result = GeneratorHarness.EmitForJob(source);

            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(result.Bindings, "(?:GetNativeExportPtr|ValidateNativeExport|_slot\\.GetScoped)\\(\"([^\"]+)\"\\)"))
                referenced.Add(m.Groups[1].Value);
            Assert.NotEmpty(referenced);

            var exported = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(result.Cpp, @"GENERATED_API\s+[^\r\n]*?\b(\w+)\s*\("))
                exported.Add(m.Groups[1].Value);

            var missing = referenced.Where(n => !exported.Contains(n))
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.True(missing.Count == 0,
                GeneratorHarness.Fail(result, "bindings 引用了生成物里不存在的原生导出：" + string.Join(", ", missing)));
        }

        [Fact]
        public void StaleGeneratorOwnedFilesArePrunedOnRegeneration()
        {
            var first = GeneratorHarness.EmitForJob(Source);
            string outputDir = first.OutputDir;
            string projectDir = Directory.GetParent(outputDir).FullName;

            // 三类"上一次遗留"的文件：本生成器写的结构体文件（应删）、
            // ispc.exe 产的头（不归生成器管，删了会让整批 ISPC 重编）、无标记的外来文件（应留）。
            string staleStruct = Path.Combine(outputDir, "LegacyStruct_UserStruct.h");
            File.WriteAllText(staleStruct,
                "struct LegacyStruct { int a; };" + Environment.NewLine +
                "static_assert(sizeof(LegacyStruct) == 4, \"Size mismatch for LegacyStruct\");" + Environment.NewLine);
            string ispcHeader = Path.Combine(outputDir, "LegacyJob_ispc.h");
            File.WriteAllText(ispcHeader, "// generated by ispc.exe" + Environment.NewLine);
            string foreign = Path.Combine(outputDir, "HandWritten_Note.h");
            File.WriteAllText(foreign, "// 手写文件，不带生成器标记" + Environment.NewLine);

            GeneratorHarness.EmitForJob(Source, existingProjectDir: projectDir);

            Assert.False(File.Exists(staleStruct), "带结构体标记的陈旧生成物没有被清理，会随布局变更一直堆积");
            Assert.True(File.Exists(ispcHeader), "ispc.exe 的头被误删：会让 CMake 判定 ISPC 步骤输出缺失并整批重跑");
            Assert.True(File.Exists(foreign), "无生成器标记的外来文件被误删");
        }
    }
}
