using Microsoft.Build.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace NativeTranspiler.Tasks
{
    public partial class NativeCompileTask
    {

        private static string ComputeTextHash(string value)
        {
            using (var md5 = MD5.Create())
            {
                var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(value));
                var result = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                    result.Append(b.ToString("x2"));
                return result.ToString();
            }
        }

        /// <summary>从哈希清单中读取指定文件的已保存哈希</summary>
        private static string GetSavedFileHash(string hashFile, string filePath)
        {
            if (!File.Exists(hashFile))
                return null;

            foreach (var line in File.ReadAllLines(hashFile))
            {
                var parts = line.Split(new char[] { ' ' }, 2);
                if (parts.Length == 2 && string.Equals(parts[1], filePath, PathComparison))
                    return parts[0];
            }
            return null;
        }

        /// <summary>收集所有依赖文件的完整路径列表</summary>
        private List<string> CollectDependencies(string rootDir, string buildDir)
        {
            var files = new List<string>
            {
                Path.Combine(rootDir, "CMakeLists.txt")
            };
            if (!string.IsNullOrWhiteSpace(PrebuiltNativeDir))
                files.Add(Path.GetFullPath(Path.Combine(PrebuiltNativeDir, "NativeDll.lib")));
            var sourceDirectories = Directory.EnumerateDirectories(rootDir)
                .Where(dir => !string.Equals(dir, buildDir, PathComparison)).ToArray();
            foreach (var pattern in new[] { "*.cpp", "*.h", "*.hpp", "*.ispc" })
            {
                files.AddRange(Directory.EnumerateFiles(rootDir, pattern));
                foreach (var dir in sourceDirectories)
                    files.AddRange(Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories));
            }

            // NativeDllDir 可选：显式配置优先，未配置时自动探测仓库根
            string nativeDllDir;
            if (!string.IsNullOrEmpty(NativeDllDir))
            {
                nativeDllDir = Path.GetFullPath(NativeDllDir);
            }
            else
            {
                // 自动探测：从 NativeCodeGenDir 向上找 src/NativeDll/Exports.cpp
                nativeDllDir = FindNativeDllDir(rootDir);
                if (nativeDllDir == null)
                    nativeDllDir = Path.GetFullPath(Path.Combine(rootDir, "..", "..", "..", "src", "NativeDll"));
            }
            if (Directory.Exists(nativeDllDir))
            {
                Log.LogMessage(MessageImportance.Low, $"  Including shared native sources: {nativeDllDir}");
                foreach (var pattern in new[] { "*.h", "*.cpp", "*.hpp" })
                {
                    foreach (var f in Directory.GetFiles(nativeDllDir, pattern, SearchOption.AllDirectories))
                        files.Add(f);
                }
            }

            if (ExtraDependencies != null)
            {
                foreach (var item in ExtraDependencies)
                    files.Add(item.ItemSpec);
            }

            // 产物由一个具体生成器程序集生成，它的当前内容也是输入：生成器换了就重编一次。
            var generatorDll = StampedGeneratorAssembly();
            if (generatorDll != null)
                files.Add(generatorDll);

            return files.Distinct(PathComparer).OrderBy(f => f, PathComparer).ToList();
        }

        private static StringComparer PathComparer => PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        /// <summary>计算单个文件的 MD5 哈希（小写十六进制）</summary>
        private static string ComputeFileHash(string filePath)
        {
            try
            {
                using (var md5 = MD5.Create())
                using (var stream = File.OpenRead(filePath))
                {
                    var hashBytes = md5.ComputeHash(stream);
                    var sb = new StringBuilder(hashBytes.Length * 2);
                    foreach (var b in hashBytes)
                        sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch
            {
                // 文件不可读/不存在时返回空，触发重新编译
                return "";
            }
        }

        /// <summary>基于内容哈希判断是否最新</summary>
        private bool IsUpToDateByHash(List<string> dependencies, string hashFile)
        {
            if (!File.Exists(hashFile))
            {
                Log.LogMessage(MessageImportance.High, "Hash manifest not found. Full rebuild required.");
                return false;
            }

            // 读取上一次保存的哈希清单
            var existingHashes = new Dictionary<string, string>(PathComparer);
            foreach (var line in File.ReadAllLines(hashFile))
            {
                var parts = line.Split(new char[] { ' ' }, 2);
                if (parts.Length == 2)
                    existingHashes[parts[1]] = parts[0];
            }

            Log.LogMessage(MessageImportance.Low, $"  Checking {dependencies.Count} files against {existingHashes.Count} saved hashes...");

            // 检查每一个依赖文件的当前哈希是否与记录一致
            foreach (var dep in dependencies)
            {
                var currentHash = ComputeFileHash(dep);
                // 空哈希表示"读不到、无法比较"：两边都是空串时会误判为未变，必须按变更处理。
                if (currentHash.Length == 0 || !existingHashes.TryGetValue(dep, out var savedHash) || savedHash != currentHash)
                {
                    string reason = !existingHashes.ContainsKey(dep)
                        ? "NEW FILE (not in saved hash)"
                        : "CONTENT CHANGED";
 Log.LogMessage(MessageImportance.High, $" {reason}: {Path.GetFileName(dep)}");
                    return false;
                }
                existingHashes.Remove(dep);
            }

            // 检查是否有文件被删除了（哈希清单里有多余的记录）
            foreach (var savedFile in existingHashes.Keys)
            {
                Log.LogMessage(MessageImportance.High, $" FILE DELETED: {savedFile}");
                return false;
            }

            return true;
        }

        /// <summary>保存当前所有依赖文件的内容哈希清单</summary>
        private void SaveHashManifest(List<string> dependencies, string hashFile)
        {
            var dir = Path.GetDirectoryName(hashFile);
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            foreach (var dep in dependencies)
            {
                var hash = ComputeFileHash(dep);
                sb.AppendLine($"{hash} {dep}");
            }
            File.WriteAllText(hashFile, sb.ToString());
        }
    }
}
