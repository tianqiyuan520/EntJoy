using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// 一次生成的事务与产物登记。可在多个 worker 线程间共享：入账与登记都在锁内完成，
    /// 因此 Job 翻译可以并行跑，发布仍是一次性的（见 <see cref="CodeGenIo.CommitTransaction"/>）。
    /// </summary>
    internal sealed class GenerationScope
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _writes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _deletes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _writtenNames = new(StringComparer.OrdinalIgnoreCase);
        private bool _trackWritten = true;

        public void StageWrite(string path, string contents)
        {
            lock (_gate) _writes[path] = contents;
        }

        public void StageDelete(string path)
        {
            lock (_gate) _deletes.Add(path);
        }

        public bool TryGetStaged(string path, out string text)
        {
            lock (_gate) return _writes.TryGetValue(path, out text);
        }

        /// <summary>登记本次产物文件名（内容未变也算本地产物，D1 据此不清它）。</summary>
        public void NoteWritten(string fileName)
        {
            lock (_gate)
            {
                if (_trackWritten) _writtenNames.Add(fileName);
            }
        }

        /// <summary>结束产物登记并返回本次登记的文件名；之后不再登记。</summary>
        public HashSet<string> StopTracking()
        {
            lock (_gate)
            {
                _trackWritten = false;
                return new HashSet<string>(_writtenNames, StringComparer.OrdinalIgnoreCase);
            }
        }

        public (Dictionary<string, string> writes, HashSet<string> deletes) TakePending()
        {
            lock (_gate)
            {
                return (new Dictionary<string, string>(_writes, StringComparer.OrdinalIgnoreCase),
                        new HashSet<string>(_deletes, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    /// <summary>
    /// NativeTranspiler 的文件 I/O 与路径工具（从 NativeTranspilerGenerator 拆出）。
    /// 负责带重试/增量比较的写出、两阶段提交、删除、仓库根探测与相对路径计算，与代码生成编排解耦。
    /// </summary>
    internal static class CodeGenIo
    {
        /// <summary>
        /// 当前线程所属的生成事务。[ThreadStatic] 只为隔离并发跑的不同项目；
        /// 同一项目的 worker 线程通过 <see cref="AttachScope"/> 挂到同一个 scope 上。
        /// </summary>
        [ThreadStatic]
        private static GenerationScope? _scope;

        /// <summary>本线程当前的事务；并行段开始前取出来，交给 <see cref="AttachScope"/> 分发给 worker。</summary>
        public static GenerationScope? CurrentScope => _scope;

        /// <summary>把当前线程挂到指定事务上（并行 worker 用）；传 null 解绑。</summary>
        public static void AttachScope(GenerationScope? scope) => _scope = scope;

        /// <summary>开始录制本次生成写出/保留的文件名。</summary>
        public static void BeginOutputTracking()
            => _scope ??= new GenerationScope();

        /// <summary>结束录制并返回本次产物文件名集合；未在录制中返回 null。</summary>
        public static HashSet<string>? EndOutputTracking()
            => _scope?.StopTracking();

        /// <summary>
        /// 开始两阶段提交：此后 <see cref="WriteAllTextWithRetry"/> 与 <see cref="DeleteIfExists"/>
        /// 只入账、不碰磁盘，直到 <see cref="CommitTransaction"/>。
        /// 生成过程中途失败/被取消时磁盘保持进入事务前的状态，不会留下新旧混杂的半套产物。
        /// </summary>
        public static void BeginTransaction()
            => _scope ??= new GenerationScope();

        /// <summary>放弃本次事务：丢弃全部入账内容，磁盘不被修改。</summary>
        public static void AbortTransaction()
            => _scope = null;

        /// <summary>
        /// 把入账内容发布到磁盘，返回实际改动的文件数。
        /// 内容与磁盘一致的条目跳过（时间戳不更新 ⇒ 不触发无关重编）。
        /// 发布顺序按路径排序，使同一输入的磁盘写序列可复现。
        /// </summary>
        public static int CommitTransaction()
        {
            var scope = _scope;
            _scope = null;
            if (scope == null) return 0;
            var (writes, deletes) = scope.TakePending();

            int changed = 0;
            foreach (var path in writes.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                string contents = writes[path];
                if (TryReadAllText(path) == contents) continue;
                WriteAtomic(path, contents);
                changed++;
            }

            foreach (var path in deletes.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (writes.ContainsKey(path)) continue;
                TryDelete(path);
            }
            return changed;
        }

        /// <summary>
        /// 带重试与内容级增量比较的文本写出。
        /// 仅当内容变化时才写文件，避免因时间戳更新触发不必要的原生重编译。
        /// 处于事务中时只入账，由 <see cref="CommitTransaction"/> 统一原子发布。
        /// </summary>
        public static void WriteAllTextWithRetry(string path, string contents, int maxRetries = 5)
        {
            var scope = _scope;
            if (scope != null)
            {
                // ⚠ 必须在"内容未变"判定之前登记：内容没变也是本次的产物，
                //   否则 D1 会把它当陈旧文件删掉（实测踩过：删掉 job 的 .h → Adapter 编译失败）。
                scope.NoteWritten(Path.GetFileName(path));
                scope.StageWrite(NormalizePath(path), contents);
                return;
            }

            // 内容级增量写入：只有内容变化时才写文件，避免因时间戳更新触发编译
            if (TryReadAllText(path) == contents)
                return;

            WriteAtomic(path, contents, maxRetries);
        }

        /// <summary>
        /// 文件存在则删除。
        /// 处于事务中时只入账，由 <see cref="CommitTransaction"/> 统一执行。
        /// </summary>
        public static void DeleteIfExists(string path)
        {
            var scope = _scope;
            if (scope != null)
            {
                scope.StageDelete(NormalizePath(path));
                return;
            }
            TryDelete(path);
        }

        /// <summary>
        /// 按"当前事务视角"读生成物：事务中已入账的新内容优先于磁盘上的旧内容。
        /// 生成过程中任何"读回自己刚写的产物"都必须走这里，否则事务期间会读到上一轮的文件。
        /// </summary>
        public static bool TryReadGeneratedText(string path, out string text)
        {
            string full = NormalizePath(path);
            if (_scope != null && _scope.TryGetStaged(full, out var staged))
            {
                text = staged;
                return true;
            }
            var onDisk = TryReadAllText(full);
            text = onDisk ?? string.Empty;
            return onDisk != null;
        }

        private static string NormalizePath(string path) => Path.GetFullPath(path);

        /// <summary>读文件内容；不存在或读失败返回 null（调用方据此判定"需要写"）。</summary>
        private static string? TryReadAllText(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch
            {
                return null;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        /// <summary>
        /// 原子发布单个文件：先写同目录临时文件，再 Replace/Move 覆盖目标。
        /// 进程在写入中途被杀时，目标文件要么是旧内容要么是新内容，不会是半截。
        /// </summary>
        private static void WriteAtomic(string path, string contents, int maxRetries = 5)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string temp = path + ".nt-tmp";
            int retryCount = 0;
            while (true)
            {
                try
                {
                    File.WriteAllText(temp, contents);
                    if (File.Exists(path))
                        File.Replace(temp, path, null);
                    else
                        File.Move(temp, path);
                    return;
                }
                catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    TryDelete(temp);
                    throw;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && retryCount < maxRetries)
                {
                    retryCount++;
                    Thread.Sleep(50 * retryCount);
                }
            }
        }

        /// <summary>
        /// 从 startDir 向上逐级探测，返回包含 <c>src/NativeDll/Exports.cpp</c> 的仓库根目录。
        /// 不依赖项目目录深度，工程无论放多深都能自动指向。找不到返回 null。
        /// </summary>
        public static string? FindRepoRoot(string startDir)
        {
            var dir = new DirectoryInfo(startDir);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "NativeDll", "Exports.cpp")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }

        /// <summary>计算相对路径（兼容 netstandard2.0，不支持 Path.GetRelativePath）</summary>
        public static string GetRelativePath(string basePath, string targetPath)
        {
            if (!basePath.EndsWith(Path.DirectorySeparatorChar.ToString()))
                basePath += Path.DirectorySeparatorChar;

            var baseUri = new Uri(basePath);
            var targetUri = new Uri(targetPath);
            var relativeUri = baseUri.MakeRelativeUri(targetUri);
            var relativePath = Uri.UnescapeDataString(relativeUri.ToString());
            return relativePath.Replace('/', Path.DirectorySeparatorChar);
        }
    }
}
