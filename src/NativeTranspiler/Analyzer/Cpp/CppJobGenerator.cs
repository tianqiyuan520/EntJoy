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
        /// 获取所有 bool 条件字段列表
        /// 与 CppGenerator.GenerateImplementation 对静态方法的处理对齐。
        /// </summary>
        private static List<IFieldSymbol> GetBoolConditionalFields(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.Name == Config.Execute);
            if (executeMethod == null) return new List<IFieldSymbol>();
            
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax == null) return new List<IFieldSymbol>();
            
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            var conditionalFields = NativeTranspileValidator.GetConditionalReadOnlyFields(jobStruct, semanticModel);
            return conditionalFields.Where(f => f.Type.SpecialType == SpecialType.System_Boolean).ToList();
        }

        /// <summary>
        /// 收集 Job Execute 直接/间接调用的同程序集静态方法（用于生成 #include）。
        /// </summary>
        private static HashSet<IMethodSymbol> CollectAllCalledStaticMethods(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var result = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.Name == Config.Execute);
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
            var sb = new StringBuilder();
            var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            bool useFastMath = AttributeHelper.HasFastCppMathLib(jobStruct, attrSymbol);
            var autoSIMD = AttributeHelper.GetAutoSIMD(jobStruct, attrSymbol);
            var simdMathPrecision = AttributeHelper.GetMathPrecision(jobStruct, attrSymbol);
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeContainers.h\"");
            if (IsChunkScheduledJob(jobStruct))
            {
                sb.AppendLine("#include \"ChunkJobData.h\"");
                sb.AppendLine("#include \"ChunkNativeArray.h\"");
                sb.AppendLine("#include \"EntityBatchData.h\"");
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
            // 逐 job 精度覆盖：CMake 的 NATIVE_SIMD_MATH_PRECISION 是全库一刀切，
            // 这里按 job 的 MathPrecision 覆盖（3 = IEEE，逐通道标量，与 C# 逐位一致）。
            sb.AppendLine($"#define SIMD_MATH_PRECISION {(int)simdMathPrecision + 1}");
            sb.AppendLine("#include \"NativeSIMD.h\"");
        sb.AppendLine("#include \"NativeSIMD_math.h\"");
            sb.AppendLine("#include \"SimdValue.h\"");
            sb.AppendLine();

            // IJobChunk: 生成独立 Execute 函数
            if (IsChunkJob(jobStruct))
            {
                if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                    GenerateChunkFunctionSIMD(jobStruct, compilation, sb, useFastMath, simdMathPrecision);
                else
                    GenerateChunkFunctionStandard(jobStruct, compilation, sb, useFastMath);
            }
            // IJobEntity：生成独立的 Chunk 级 Execute 函数（与 IJobChunk 一致）
            else if (IsEntityJob(jobStruct))
            {
                if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                    GenerateEntityFunctionStandard(jobStruct, compilation, sb, useFastMath);
                else
                    GenerateEntityChunkFunctionStandard(jobStruct, compilation, sb, useFastMath);
            }
            else if (IsParallelForJob(jobStruct) || IsForJob(jobStruct) || IsParallelForBatchJob(jobStruct))
            {
                var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
                var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
                if (methodSyntax == null)
                {
                    sb.AppendLine("// Error: Could not find method syntax");
                    return sb.ToString();
                }

                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var boolFields = GetBoolConditionalFields(jobStruct, compilation);
                // IJobParallelForBatch：Execute(startIndex, count) 自身就是一段区间，C++ 侧不再包 index 循环。
                bool isRangeJob = IsParallelForBatchJob(jobStruct);

                if (boolFields.Count > 0)
                {
                    // 上下文镜像结构体只发一次（文件作用域），各变体共用：省掉 2^n 份重复的成员声明与 static_assert。
                    var ctxSlots = BuildFieldLayout(jobStruct);
                    if (ctxSlots.Count > 0)
                        AppendContextStruct("__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name), ctxSlots, sb, atFileScope: true);
                    // 函数体只发一次（首次迭代），其余变体只发实例化包装
                    bool bodyEmitted = false;
                    foreach (var (_, values) in BoolVariants.Enumerate(boolFields.Count))
                    {
                        var variant = new BoolVariant(boolFields, values);
                        if (!bodyEmitted)
                        {
                            GenerateBatchFunction(jobStruct, semanticModel, methodSyntax, sb, new NumericSettings(useFastMath, autoSIMD, simdMathPrecision), isRangeJob, variant, hoistedContext: ctxSlots.Count > 0, emitBoolImpl: true);
                            bodyEmitted = true;
                        }
                        GenerateBatchFunction(jobStruct, semanticModel, methodSyntax, sb, new NumericSettings(useFastMath, autoSIMD, simdMathPrecision), isRangeJob, variant, hoistedContext: ctxSlots.Count > 0, emitBoolImpl: false);
                    }
                    sb.AppendLine();
                }
                else
                {
                    GenerateBatchFunction(jobStruct, semanticModel, methodSyntax, sb, new NumericSettings(useFastMath, autoSIMD, simdMathPrecision), isRangeJob);
                }
            }
            else
            {
                GenerateSingleFunctionStandard(jobStruct, compilation, sb, useFastMath, autoSIMD, simdMathPrecision);
            }

            return sb.ToString();
        }
    }
}
