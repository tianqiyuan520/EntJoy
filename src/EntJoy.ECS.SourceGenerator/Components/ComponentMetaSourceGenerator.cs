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
    /// <summary>
    /// 组件元数据生成器：扫描 IComponentData / [ECSComponent] 组件的字段（递归展开嵌套 struct），
    /// 生成 ComponentMeta 注册代码（[ModuleInitializer] 自动注册，Unsafe.ByteOffset 算偏移，AOT 安全无反射）。
    /// 供序列化 / 数据导航 / 调试共用。
    /// </summary>
    internal sealed partial class ComponentMetaSourceGenerator : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor EJ2036 = new(
            "EJ2036", "Component with resource field must implement lifecycle hooks",
            "Component '{0}' contains native resource field(s) '{1}' but does not implement IDisposable or use [ECSComponentLifecycle]",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            // 唯一管线入口：源码输出按 HintName 去重；布局清单是同一收集结果上的独立文件输出。
            var provider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => IsCandidate(node),
                    transform: static (ctx, ct) => Transform(ctx, ct));
            var collected = provider.Where(static r => r is not null).Collect();

            context.RegisterSourceOutput(collected, static (spc, results) =>
            {
                // 一个 partial 类型有多个声明时，每个声明都会产出同一结果；按 HintName 去重只发一次。
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var result in results)
                {
                    if (result is null || !seen.Add(result.HintName)) continue;
                    foreach (Diagnostic diagnostic in result.Diagnostics) spc.ReportDiagnostic(diagnostic);
                    spc.AddSource(result.HintName, SourceText.From(result.Source, Encoding.UTF8));
                }
            });

            // 布局清单与转译产物共用本次构建的生成目录。
            var withOptions = context.AnalyzerConfigOptionsProvider.Combine(collected);
            context.RegisterSourceOutput(withOptions, static (_, pair) => WriteLayoutManifest(pair.Left, pair.Right));
        }

        private sealed class FieldEntry
        {
            public string Path = "";
            public string TypeKeyword = "";
            public string Kind = "";
        }

        private static string EscapePath(string path) => "@" + path.Replace(".", ".@");

        private sealed class MetaResult
        {
            public string HintName = "";
            public string Source = "";
            public readonly List<Diagnostic> Diagnostics = new();
            /// <summary>布局指纹（生成期算好的字面量）与其清单键（全限定类型名）。</summary>
            public ulong LayoutHash;
            public string LayoutTypeName = "";
            /// <summary>产出该组件的程序集简单名（清单的作用域；与运行时 `Type.Assembly.GetName().Name` 对齐）。</summary>
            public string AssemblyName = "";
        }
    }
}
