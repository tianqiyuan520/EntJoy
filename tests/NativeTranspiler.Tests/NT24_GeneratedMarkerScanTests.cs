using System;
using System.IO;
using System.Linq;
using NativeTranspiler.Tasks;
using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// 构建期静默降级扫描的覆盖范围：生成的 `.h`（头内联助手函数体）与 `.cpp` 一样要被扫到，
    /// ispc.exe 产出的 `*_ispc.h` 是常量头，不应误报。
    /// </summary>
    public class NT24_GeneratedMarkerScanTests : IDisposable
    {
        private readonly string _dir;

        public NT24_GeneratedMarkerScanTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "nt-marker-scan-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string Write(string name, string content)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, content);
            return path;
        }

        [Fact]
        public void HeaderInlineBodyIsScanned()
        {
            string h = Write("SharpNative_Helper.h",
                "// helper inline body\n" +
                "void Helper() { /*__ENTJOY_UNSUPPORTED_STMT__Switch*/ }\n");

            var offenders = GeneratedMarkerScan.FindOffenders(new[] { h });

            Assert.Single(offenders);
            Assert.Contains("SharpNative_Helper.h(2)", offenders[0]);
        }

        [Fact]
        public void CollectSourcesIncludesHeadersAndIspcButNotIspcConstants()
        {
            Write("Job.cpp", "void f() {}");
            Write("Job.ispc", "export void g() {}");
            Write("Job_ispc.h", "// generated constants");
            Write("Helper.h", "void h() {}");

            var sources = GeneratedMarkerScan.CollectSources(_dir, Directory.GetFiles(_dir, "*.cpp"));

            Assert.Contains(sources, s => s.EndsWith("Helper.h", StringComparison.Ordinal));
            Assert.Contains(sources, s => s.EndsWith("Job.ispc", StringComparison.Ordinal));
            Assert.Contains(sources, s => s.EndsWith("Job.cpp", StringComparison.Ordinal));
            Assert.DoesNotContain(sources, s => s.EndsWith("_ispc.h", StringComparison.Ordinal));
        }

        [Fact]
        public void CleanArtifactsProduceNoOffenders()
        {
            string h = Write("Clean.h", "// nothing unsupported here\n");
            string cpp = Write("Clean.cpp", "void f() {}\n");

            Assert.Empty(GeneratedMarkerScan.FindOffenders(new[] { h, cpp }));
        }
    }
}
