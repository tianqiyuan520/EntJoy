using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {
        // 批入口统一传 Job 地址及区间，声明、实现和适配器共用此签名。
        private const string BatchJobParameters = "void* __job, int __startIndex, int __count";

        /// <summary>
        /// 收集 Job Execute 直接/间接调用的同程序集静态方法（用于生成 #include）。
        /// </summary>
        private static HashSet<IMethodSymbol> CollectAllCalledStaticMethods(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var result = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null) return result;

            var queue = new Queue<IMethodSymbol>();
            foreach (var m in CppGenerator.CollectCalledStaticMethods(executeMethod, compilation))
                queue.Enqueue(m);
            while (queue.Count > 0)
            {
                var m = queue.Dequeue();
                if (!result.Add(m)) continue;
                foreach (var d in CppGenerator.CollectCalledStaticMethods(m, compilation))
                    queue.Enqueue(d);
            }
            return result;
        }

        public static string GenerateJobImplementation(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(compilation);
            var sb = new StringBuilder();
            if (SymbolHelper.FindExecuteMethod(jobStruct) == null)
            {
                sb.AppendLine("// Error: missing Execute method.");
                return sb.ToString();
            }
            var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            bool useFastMath = AttributeHelper.HasFastCppMathLib(jobStruct, attrSymbol);
            var autoSIMD = AttributeHelper.GetEffectiveAutoSimd(jobStruct, attrSymbol, compilation);
            var simdMathPrecision = AttributeHelper.GetMathPrecision(jobStruct, attrSymbol);
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeContainers.h\"");
            if (IsChunkScheduledJob(jobStruct))
            {
                sb.AppendLine("#include \"ChunkJobData.h\"");
                sb.AppendLine("#include \"ChunkNativeArray.h\"");
                sb.AppendLine("#include <cstring>");
            }
            // 字段里 NativeArray<用户结构体> 的元素类型头文件：签名直接写限定名，缺头会 use of undeclared identifier。
            foreach (var include in CollectJobStructIncludes(jobStruct, compilation))
                sb.AppendLine($"#include \"{include}.h\"");
            sb.AppendLine("#include \"NativeGeneratedSupport.h\"");
            // 依赖的静态方法头文件（Execute 内调用的同程序集静态方法，含传递依赖）
            foreach (var dep in CollectAllCalledStaticMethods(jobStruct, compilation))
                sb.AppendLine($"#include \"{CppGenerator.GetCppFunctionName(dep)}.h\"");
            sb.AppendLine("#include <algorithm>");
            sb.AppendLine("#include <cmath>");
            sb.AppendLine("#include <cstdio>");
            sb.AppendLine("#include \"NativeSIMD.h\"");
            sb.AppendLine("#include \"NativeSIMD_math.h\"");
            sb.AppendLine("#include \"SimdValue.h\"");
            sb.AppendLine();

            var contextSlots = BuildFieldLayout(jobStruct);
            if (contextSlots.Count > 0)
            {
                sb.AppendLine($"#include \"{GetCppJobFunctionName(jobStruct)}.abi.inl\"");
                sb.AppendLine($"using {GetCppJobContextName(jobStruct)} = {GetCppJobAbiNamespace(jobStruct)}::Context;");
                sb.AppendLine();
            }

            // chunk 作业只保留范围入口；函数体随适配器一起发射。
            if (IsChunkScheduledJob(jobStruct))
                return sb.ToString();

            if (IsRangeScheduledJob(jobStruct))
            {
                var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
                var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
                if (methodSyntax == null)
                {
                    sb.AppendLine("// Error: Could not find method syntax");
                    return sb.ToString();
                }

                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                // IJobParallelForBatch：Execute(startIndex, count) 自身就是一段区间，C++ 侧不再包 index 循环。
                bool isRangeJob = IsParallelForBatchJob(jobStruct);
                GenerateBatchFunction(jobStruct, semanticModel, methodSyntax, sb,
                    new NumericSettings(useFastMath, autoSIMD, simdMathPrecision), isRangeJob);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Generates the private ABI include for one C++ job. It is included only by that job's
        /// translation unit; the named namespace plus stable hash keeps unity builds collision-free.
        /// </summary>
        public static string GenerateJobAbiInl(INamedTypeSymbol jobStruct)
        {
            var slots = BuildFieldLayout(jobStruct);
            if (slots.Count == 0) return "";
            var sb = new StringBuilder();
            sb.AppendLine("#pragma once");
            sb.AppendLine($"// Private generated ABI for {jobStruct.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.");
            sb.AppendLine($"namespace {GetCppJobAbiNamespace(jobStruct)}");
            sb.AppendLine("{");
            AppendContextStruct("Context", slots, sb, nativeArrayViews: true);
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
