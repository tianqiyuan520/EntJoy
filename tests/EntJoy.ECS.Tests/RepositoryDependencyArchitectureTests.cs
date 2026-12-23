using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class RepositoryDependencyArchitectureTests
    {
        [Fact]
        public void SourceProjectsKeepDeclaredDependencyDirection()
        {
            string root = RootDirectory();
            var expected = new Dictionary<string, string[]>
            {
                ["src/EntJoy.Mathematics"] = Array.Empty<string>(),
                ["src/EntJoy.Collections"] = new[] { "src/EntJoy.Mathematics" },
                ["src/EntJoy.Jobs"] = new[] { "src/EntJoy.Collections", "src/NativeTranspiler", "src/NativeTranspiler.Tasks" },
                ["src/EntJoy.ECS"] = new[] { "src/EntJoy.Collections", "src/EntJoy.ECS.SourceGenerator", "src/EntJoy.Jobs" },
                ["src/EntJoy.ECS.SourceGenerator"] = Array.Empty<string>(),
                ["src/NativeTranspiler"] = Array.Empty<string>(),
                ["src/NativeTranspiler.Tasks"] = Array.Empty<string>(),
            };

            string[] actual = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
                .Select(path => Path.GetDirectoryName(path)!.Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(expected.Keys.OrderBy(path => path, StringComparer.Ordinal), actual);

            foreach (var pair in expected)
            {
                string[] dependencies = ProjectReferences(root, pair.Key)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(pair.Value, dependencies);
            }
        }

        [Theory]
        [InlineData("src/EntJoy.ECS/EntJoy.ECS.csproj", "src/EntJoy.ECS.SourceGenerator/EntJoy.ECS.SourceGenerator.csproj")]
        [InlineData("src/EntJoy.Jobs/EntJoy.Jobs.csproj", "src/NativeTranspiler/NativeTranspiler.csproj")]
        [InlineData("src/EntJoy.Jobs/EntJoy.Jobs.csproj", "src/NativeTranspiler.Tasks/NativeTranspiler.Tasks.csproj")]
        public void AnalyzerAndBuildReferencesStayOutOfRuntimeCompileReferences(string consumer, string tool)
        {
            string root = RootDirectory();
            XDocument project = XDocument.Load(Path.Combine(root, consumer));
            string projectDirectory = Path.GetDirectoryName(Path.Combine(root, consumer))!;
            XElement reference = project.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Single(element => Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(
                    projectDirectory,
                    ((string?)element.Attribute("Include") ?? string.Empty).Replace('\\', Path.DirectorySeparatorChar))))
                    .Replace('\\', '/') == tool);

            Assert.Equal("false", ((string?)reference.Attribute("ReferenceOutputAssembly") ?? string.Empty).ToLowerInvariant());
            Assert.Equal("all", ((string?)reference.Attribute("PrivateAssets") ?? string.Empty).ToLowerInvariant());
        }

        private static IEnumerable<string> ProjectReferences(string root, string projectName)
        {
            string projectPath = Path.Combine(root, projectName, Path.GetFileName(projectName) + ".csproj");
            string projectDirectory = Path.GetDirectoryName(projectPath)!;
            return XDocument.Load(projectPath).Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => Path.GetFullPath(Path.Combine(
                    projectDirectory,
                    ((string?)element.Attribute("Include") ?? string.Empty).Replace('\\', Path.DirectorySeparatorChar))))
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Select(path => Path.GetDirectoryName(path)!.Replace('\\', '/'));
        }

        private static string RootDirectory([CallerFilePath] string path = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
    }
}
