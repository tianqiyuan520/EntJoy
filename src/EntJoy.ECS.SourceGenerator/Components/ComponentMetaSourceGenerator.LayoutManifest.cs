#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    // 职责：把本次编译的组件布局汇总成稳定清单；内容未变化时不重写磁盘文件，避免无谓触发下游原生重新配置。
    internal sealed partial class ComponentMetaSourceGenerator : IIncrementalGenerator
    {
        /// <summary>写布局清单（只在内容变化时落盘：重写会抖动时间戳，触发下游 CMake reconfigure 与重编）。</summary>
        private static void WriteLayoutManifest(
            Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider options,
            System.Collections.Immutable.ImmutableArray<MetaResult?> results)
        {
            try
            {
                var entries = new List<MetaResult>();
                var seenTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in results)
                    if (r is not null && seenTypes.Add(r.LayoutTypeName)) entries.Add(r);
                // 无组件也要产出（entries:[]）：让"本工程没有组件"成为明确声明，而不是"文件缺失"
                // —— 否则下游分不开这两者，守卫只能要么 fail-open 要么误拒。

                entries.Sort(static (a, b) => string.CompareOrdinal(a.LayoutTypeName, b.LayoutTypeName));
                string assemblyName = entries.Count > 0 ? (entries[0].AssemblyName ?? "") : "";
                if (assemblyName.Length == 0
                    && options.GlobalOptions.TryGetValue("build_property.msbuildprojectname", out var projectName)
                    && !string.IsNullOrEmpty(projectName))
                    assemblyName = projectName;
                var body = new StringBuilder();
                for (int i = 0; i < entries.Count; i++)
                {
                    if (i > 0) body.Append(',');
                    body.Append("{\"type\":\"").Append(entries[i].LayoutTypeName)
                        .Append("\",\"hash\":\"0x").Append(entries[i].LayoutHash.ToString("X16")).Append("\"}");
                }
                string json = "{\"version\":1,\"assembly\":\"" + assemblyName + "\",\"entries\":[" + body + "]}";

                if (!options.GlobalOptions.TryGetValue("build_property.projectdir", out var projectDir)
                    || string.IsNullOrWhiteSpace(projectDir))
                    return;
                options.GlobalOptions.TryGetValue("build_property.EntJoyNativeCodeGenDir", out var configuredOutput);
                string dir = string.IsNullOrWhiteSpace(configuredOutput)
                    ? Path.Combine(projectDir, "NativeTranspiler_Generated")
                    : configuredOutput!;
                string path = Path.Combine(dir, "LayoutFingerprint.json");
                // RS1035（分析器禁止文件 IO）有意收窄屏蔽：这份清单是构建产物，与 NativeTranspiler
                // 写 CMakeLists/*.cpp 同一类。内容不变则不落盘。
#pragma warning disable RS1035
                Directory.CreateDirectory(dir);
                if (!File.Exists(path) || File.ReadAllText(path) != json) File.WriteAllText(path, json);
#pragma warning restore RS1035
            }
            catch
            {
                // 生成器不应因写清单失败而打断编译；失败只表现为"清单缺失" ⇒ 重载时由守卫显式拒绝并说明。
            }
        }
    }
}
