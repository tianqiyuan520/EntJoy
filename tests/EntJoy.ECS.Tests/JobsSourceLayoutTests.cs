using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class JobsSourceLayoutTests
    {
        [Fact]
        public void RuntimeSourcesStayInResponsibilityDirectories()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!,
                "..", "..", "src", "EntJoy.Jobs"));
            Assert.Equal(new[]
            {
                "ClaimPolicy.cs",
                "JobConfig.cs",
                "JobHandle.cs",
                "JobInterface.cs",
                "JobRuntimeStatus.cs",
                "NativeJobHandle.cs",
                "SchedulerInitPolicy.cs",
                "ThreadCounter.cs"
            }, Files(root, "Contracts"));
            Assert.Equal(new[]
            {
                "BatchScope.cs",
                "JobExtensions.cs",
                "JobScheduler.cs"
            }, Files(root, "Scheduling"));
            Assert.Equal(new[]
            {
                "CSharpPhaseDiag.cs",
                "JobProfiler.cs"
            }, Files(root, "Diagnostics"));
            Assert.Empty(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
        }

        private static string[] Files(string root, string relativeDirectory)
        {
            string directory = Path.Combine(root, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
            return Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
                .Select(path => Path.GetFileName(path)!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
