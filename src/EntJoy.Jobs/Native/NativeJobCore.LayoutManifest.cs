using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        // 组件布局指纹（守卫）
        // 只换 native 时 C# 组件布局不变 ⇒ "改组件定义后只重载 native" 会让两侧对同一块内存做不同解释。
        // 故本次构建把布局假设写成 DLL 旁的 `<dll>.layout.json`，重载前逐类型比对，不一致即拒绝。
        // 键 = `程序集名|类型全名`（同名类型可来自不同程序集，裸名会互相覆盖）。
        private static readonly Dictionary<string, ulong> _componentLayoutHashes = new(StringComparer.Ordinal);
        private static readonly object _componentLayoutLock = new();

        /// <summary>登记一个组件的布局哈希（由 `ComponentMetaRegistry.Register` 在模块初始化期逐组件调用）。</summary>
        internal static void RecordComponentLayout(Assembly owner, string typeName, ulong layoutHash)
        {
            if (string.IsNullOrEmpty(typeName)) return;
            string asm = owner?.GetName().Name ?? "";
            string key = asm + "|" + typeName;
            lock (_componentLayoutLock)
            {
                if (DiagStartup && _componentLayoutHashes.Count == 0)
                    Console.Error.WriteLine("[LAYOUT] component layout fingerprint: recording (guard armed)");
                _componentLayoutHashes[key] = layoutHash;
            }
        }

        /// <summary>当前已加载程序集的组件布局指纹：逐类型哈希 异或（与顺序无关）。0 = 没有组件。</summary>
        internal static ulong ComponentLayoutFingerprint
        {
            get
            {
                ulong acc = 0;
                lock (_componentLayoutLock)
                    foreach (var kv in _componentLayoutHashes) acc ^= kv.Value;
                return acc;
            }
        }

        /// <summary>布局守卫的判定结果：把"拒因"也带上，供上层映射成 <see cref="NativeReloadOutcome"/>。</summary>
        internal readonly struct LayoutVerdict
        {
            public bool Ok { get; }
            public NativeReloadOutcome Outcome { get; }
            public string Message { get; }

            private LayoutVerdict(bool ok, NativeReloadOutcome outcome, string message)
            {
                Ok = ok;
                Outcome = outcome;
                Message = message ?? "";
            }

            public static LayoutVerdict Pass() => new LayoutVerdict(true, NativeReloadOutcome.Swapped, "");
            public static LayoutVerdict Refuse(NativeReloadOutcome outcome, string message)
                => new LayoutVerdict(false, outcome, message);
        }

        /// <summary>
        /// 把 `dllPath` 旁的布局清单与当前已登记指纹比对（含差异类型名与两侧哈希）。
        /// 规则：无清单 + 无组件 ⇒ 放行；无清单 + 有组件 ⇒ 拒；空清单 ⇒ 放行；
        /// 清单声明的程序集在本进程无组件 ⇒ 拒；作用域内缺/多/哈希不同 ⇒ 拒。
        /// </summary>
        internal static LayoutVerdict CheckComponentLayoutManifest(string dllPath)
        {
            string manifestPath = Path.ChangeExtension(dllPath, ".layout.json");
            int types;
            lock (_componentLayoutLock) types = _componentLayoutHashes.Count;

            if (!File.Exists(manifestPath))
            {
                if (types == 0)
                {
                    Console.Error.WriteLine(
                        "[LAYOUT] no manifest and no registered components => nothing to verify (accepted)");
                    return LayoutVerdict.Pass();
                }
                return LayoutVerdict.Refuse(NativeReloadOutcome.LayoutManifestMissing,
                    $"layout manifest not found next to '{dllPath}' (expected '{manifestPath}'); "
                    + $"this process has {types} component(s) whose layout cannot be verified. "
                    + "Build the project so the manifest is copied next to the DLL.");
            }

            string manifestAssembly;
            Dictionary<string, ulong> manifest;
            try { (manifestAssembly, manifest) = ParseLayoutManifest(File.ReadAllText(manifestPath)); }
            catch (Exception ex)
            {
                return LayoutVerdict.Refuse(NativeReloadOutcome.LayoutManifestInvalid,
                    $"layout manifest '{manifestPath}' could not be parsed: {ex.GetType().Name}: {ex.Message}");
            }

            // 空清单 = 该 DLL 声明"对组件布局没有任何假设" ⇒ 放行（它不可能按偏移读组件）
            if (manifest.Count == 0)
            {
                Console.Error.WriteLine(
                    $"[LAYOUT] manifest '{Path.GetFileName(manifestPath)}' declares no components "
                    + "=> that DLL makes no component-layout assumptions (accepted)");
                return LayoutVerdict.Pass();
            }

            // 作用域：清单没写程序集名（老格式）时退回"全部已登记"
            string prefix = string.IsNullOrEmpty(manifestAssembly) ? null : manifestAssembly + "|";
            if (prefix == null)
                Console.Error.WriteLine(
                    $"[LAYOUT] manifest '{Path.GetFileName(manifestPath)}' has no \"assembly\" field; "
                    + "falling back to comparing ALL registered components");

            var scope = new Dictionary<string, ulong>(StringComparer.Ordinal);
            lock (_componentLayoutLock)
            {
                foreach (var kv in _componentLayoutHashes)
                {
                    if (prefix == null) { scope[StripScope(kv.Key)] = kv.Value; continue; }
                    if (kv.Key.StartsWith(prefix, StringComparison.Ordinal)) scope[StripScope(kv.Key)] = kv.Value;
                }
            }

            if (scope.Count == 0)
            {
                // 清单声明了组件，本进程该作用域里一个都没有 ⇒ 无法证明安全
                return LayoutVerdict.Refuse(NativeReloadOutcome.LayoutScopeMissing,
                    $"the new NativeTranspiled was built for assembly '{manifestAssembly}' with {manifest.Count} "
                    + "component(s), but this process has none of them registered (the managed assembly is not "
                    + "loaded yet, or it is a different build). Refusing: the layout cannot be verified.");
            }

            var problems = new List<string>();
            int matched = 0;
            foreach (var kv in scope)
            {
                if (!manifest.TryGetValue(kv.Key, out var expected))
                {
                    problems.Add($"{kv.Key}: missing from manifest");
                    continue;
                }
                if (expected != kv.Value)
                    problems.Add($"{kv.Key}: layout changed (0x{kv.Value:X16} -> 0x{expected:X16})");
                else
                    matched++;
            }
            foreach (var name in manifest.Keys)
            {
                if (!scope.ContainsKey(name)) problems.Add($"{name}: in manifest but not registered in this process");
            }

            if (problems.Count > 0)
            {
                int show = Math.Min(problems.Count, 8);
                string more = problems.Count > show ? $" …(+{problems.Count - show} more)" : "";
                return LayoutVerdict.Refuse(NativeReloadOutcome.LayoutMismatch,
                    $"component layout changed: {string.Join("; ", problems.GetRange(0, show))}{more} "
                    + "=> the new NativeTranspiled was generated for a DIFFERENT component layout than the "
                    + "assembly loaded in this process; rebuild the World (or reload the managed assembly) "
                    + "instead of hot-reloading the native DLL.");
            }

            Console.Error.WriteLine(
                $"[LAYOUT] verified: {matched} component(s) match '{Path.GetFileName(manifestPath)}' (fingerprint=0x{ComponentLayoutFingerprint:X16})");
            return LayoutVerdict.Pass();
        }

        /// <summary>把 `程序集名|类型全名` 的键剥成类型全名（对外消息里只报类型名，键是本框架内部约定）。</summary>
        private static string StripScope(string key)
        {
            int bar = key.IndexOf('|');
            return bar >= 0 ? key.Substring(bar + 1) : key;
        }

        /// <summary>解析布局清单：`{"version":1,"assembly":"…","entries":[{"type":"…","hash":"0x…"}]}`。</summary>
        private static (string AssemblyName, Dictionary<string, ulong> Entries) ParseLayoutManifest(string text)
        {
            var map = new Dictionary<string, ulong>(StringComparer.Ordinal);
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new FormatException("manifest root is not an object");
            if (!doc.RootElement.TryGetProperty("entries", out var entries))
                throw new FormatException("manifest has no 'entries' array");
            string assembly = "";
            if (doc.RootElement.TryGetProperty("assembly", out var asmEl)
                && asmEl.ValueKind == System.Text.Json.JsonValueKind.String)
                assembly = asmEl.GetString() ?? "";
            foreach (var e in entries.EnumerateArray())
            {
                string name = e.GetProperty("type").GetString();
                string hex = e.GetProperty("hash").GetString() ?? "";
                if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex.Substring(2);
                if (!string.IsNullOrEmpty(name)) map[name] = Convert.ToUInt64(hex, 16);
            }
            return (assembly, map);
        }

    }
}
