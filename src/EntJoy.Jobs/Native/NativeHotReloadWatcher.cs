using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 文件监视 + 自动重载（开发期可选）：盯住目录里最新的 `NativeTranspiled*.dll`，内容变了就 copy 成
    /// 新文件名并排队（同路径 `Load` 会返回旧模块），伴生布局清单一起搬。
    /// ⚠ 检测与重载分离：换模块必须由宿主在安全点（已停派发）调 <see cref="TryProcessPending"/> 完成。
    /// </summary>
    public sealed class NativeHotReloadWatcher : IDisposable
    {
        private readonly string _dir;
        private readonly int _pollMs;
        private readonly object _lock = new();
        private Thread _thread;
        private volatile bool _stop;

        private string _lastSeenSha = "";
        private const int MaxLoadRetries = 3;
        private readonly record struct PendingReload(string Path, int Retries, long ReadyAt);
        private PendingReload? _pending;
        private int _processed;

        /// <summary>监视 <paramref name="directory"/> 里 `<c>NativeTranspiled*.dll</c> 的变化。</summary>
        public NativeHotReloadWatcher(string directory, int pollMilliseconds = 200)
        {
            if (string.IsNullOrEmpty(directory)) throw new ArgumentNullException(nameof(directory));
            _dir = Path.GetFullPath(directory);
            _pollMs = pollMilliseconds < 50 ? 50 : pollMilliseconds;
        }

        /// <summary>已被宿主处理（或处理失败）的次数（诊断/验收用）。</summary>
        public int ProcessedCount { get { lock (_lock) return _processed; } }

        public void Start()
        {
            var existing = _thread;
            if (existing != null)
            {
                if (existing.IsAlive)
                {
                    if (!_stop) return;
                    if (!existing.Join(1000) || existing.IsAlive)
                        throw new InvalidOperationException("NativeHotReloadWatcher is still stopping; retry after it exits.");
                }
                _thread = null;
            }
            _stop = false;
            lock (_lock) _pending = null;
            PruneStaleCopies();
            // 记下基线：启动时已有的那份不算"变化"
            try
            {
                // 只取基线指纹（返回值 = 最新文件路径，这里不需要）
                FindNewest(out string sha, out long ticks);
                _lastSeenSha = sha;
            }
            catch { /* 目录还没东西：下一轮自然会检测到 */ }

            _thread = new Thread(PollLoop) { IsBackground = true, Name = "EntJoyHotReloadWatcher" };
            _thread.Start();
        }

        /// <summary>
        /// 清掉监视目录里上一次运行留下的改名副本（本次运行还没加载任何副本，删得掉）。
        /// 宿主的旧模块不 Free ⇒ 本进程自己产生的副本只能等进程退出后由下一次启动来清；
        /// 仍被别的进程加载的删不掉（Windows 锁）—— 忽略失败。
        /// </summary>
        private void PruneStaleCopies()
        {
            int removed = 0;
            try
            {
                foreach (var filter in new[] { "NativeTranspiled.auto*.dll", "NativeTranspiled.auto*.layout.json" })
                {
                    foreach (var f in Directory.EnumerateFiles(_dir, filter))
                    {
                        try { File.Delete(f); removed++; } catch { }
                    }
                }
            }
            catch { /* 目录不存在等：无可清 */ }
            if (removed > 0)
                Console.Error.WriteLine($"[HOTRELOAD] pruned {removed} stale auto cop{(removed == 1 ? "y" : "ies")} in {_dir}");
        }

        public void Stop()
        {
            _stop = true;
            var t = _thread;
            if (t != null && t.IsAlive) t.Join(1000);
            // 线程仍未退出（慢 I/O）时保留引用：下一次 Start 看到它就不会再起第二个轮询线程，
            // 否则两个线程会各自推进 _lastSeenSha、各搬一份副本。
            if (t == null || !t.IsAlive) _thread = null;
        }

        private void PollLoop()
        {
            while (!_stop)
            {
                try
                {
                    string newest = FindNewest(out string sha, out long ticks);
                    // "写完了"的判定：文件时间戳要有一小段稳定期，避免读到编译到一半的文件
                    if (newest != null && sha != _lastSeenSha
                        && DateTime.UtcNow.Ticks - ticks > TimeSpan.TicksPerMillisecond * 250)
                    {
                        string copyTo = Path.Combine(_dir, "NativeTranspiled.auto" + sha.Substring(0, 8) + ".dll");
                        if (!File.Exists(copyTo)) File.Copy(newest, copyTo, overwrite: false);
                        string srcManifest = Path.ChangeExtension(newest, ".layout.json");
                        string dstManifest = Path.ChangeExtension(copyTo, ".layout.json");
                        if (File.Exists(srcManifest) && !File.Exists(dstManifest))
                            File.Copy(srcManifest, dstManifest, overwrite: false);
                        lock (_lock) _pending = new PendingReload(copyTo, 0, Environment.TickCount64);
                        _lastSeenSha = sha;
                        Console.Error.WriteLine($"[HOTRELOAD] auto-detected {Path.GetFileName(newest)} sha={sha.Substring(0, 8)} -> {Path.GetFileName(copyTo)}");
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[HOTRELOAD] watcher poll error: {ex.GetType().Name}: {ex.Message}");
                }
                Thread.Sleep(_pollMs);
            }
        }

        /// <summary>目录里最新的 `NativeTranspiled*.dll`（按最后写时间）+ 它的 sha256 与 mtime。</summary>
        private string FindNewest(out string sha, out long ticks)
        {
            sha = ""; ticks = 0;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (var f in Directory.EnumerateFiles(_dir, "NativeTranspiled*.dll"))
            {
                // 排除自动重载自己 copy 出来的那些，避免自激
                if (Path.GetFileName(f).StartsWith("NativeTranspiled.auto", StringComparison.OrdinalIgnoreCase)) continue;
                var t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime) { bestTime = t; best = f; }
            }
            if (best == null) return null;
            ticks = bestTime.Ticks;
            using var fs = File.Open(best, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var h = SHA256.Create();
            sha = Convert.ToHexString(h.ComputeHash(fs));
            return best;
        }

        /// <summary>
        /// 宿主在安全点（已停派发）调用：若有待处理的变化就换模块，返回 true 并给出结果与耗时。
        /// </summary>
        public bool TryProcessPending(out NativeReloadResult result, out double elapsedMs)
        {
            PendingReload pending;
            lock (_lock)
            {
                if (_stop || _pending is not { } next || Environment.TickCount64 < next.ReadyAt)
                {
                    result = default;
                    elapsedMs = 0;
                    return false;
                }
                pending = next;
                _pending = null;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            result = NativeJobScheduler.ReloadNativeLibrary(pending.Path);
            sw.Stop();
            bool retry = false;
            lock (_lock)
            {
                // 新编译结果优先。重试仍由宿主在安全点执行，并复用已复制的同一份文件。
                if (!_stop && _pending == null && result.Outcome == NativeReloadOutcome.LoadFailed && pending.Retries < MaxLoadRetries)
                {
                    _pending = new PendingReload(pending.Path, pending.Retries + 1, Environment.TickCount64 + _pollMs);
                    retry = true;
                }
                _processed++;
            }
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            if (retry) Console.Error.WriteLine($"[HOTRELOAD] load failed, retry {pending.Retries + 1}/{MaxLoadRetries} pending");
            Console.Error.WriteLine(
                $"[HOTRELOAD] auto-processed {Path.GetFileName(pending.Path)} outcome={result.Outcome} in {elapsedMs:F0} ms");
            return true;
        }

        public void Dispose() => Stop();
    }
}
