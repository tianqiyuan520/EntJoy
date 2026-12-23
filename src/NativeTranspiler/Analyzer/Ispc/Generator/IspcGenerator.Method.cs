// 静态方法的单次调用、多任务入口与 C++ wrapper。
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer.Common
{
    public static partial class IspcGenerator
    {
        /// <summary>生成单线程 ISPC 源文件</summary>
        public static string GenerateIspcSource(IMethodSymbol method, Compilation compilation, HashSet<INamedTypeSymbol> userStructs)
        {
            var sb = new StringBuilder();
            var baseName = CppGenerator.GetCppFunctionName(method);
            sb.AppendLine($"// Auto-generated ISPC source for {method.Name}");

            var fields = GetFieldsFromMethod(method);
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            var includes = CollectMethodIncludes(method, compilation, fields);
            WriteIspcPreamble(sb, includes.OrderBy(x => x));
            AppendIspcContainerHelperDeclarations(sb, baseName, fields);

            if (methodSyntax?.Body == null && methodSyntax?.ExpressionBody == null)
                return $"// {UnsupportedMarkers.Stmt}ISPC_MissingMethodBody";

            bool needResult = method.ReturnType.SpecialType != SpecialType.System_Void;
            string cppReturnType = NativeTranspiler.MapCSharpTypeToCpp(method.ReturnType);
            string ispcReturnType = IspcTypeMapper.FromCpp(cppReturnType);

            string paramList = BuildIspcParamList(fields, false, needResult ? ispcReturnType : null);
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            sb.AppendLine($"export void {baseName}_impl({paramList})");
            sb.AppendLine("{");

            // 整个方法体就是一个逐元素循环时，直接发射成 foreach：ISPC 的 uniform 循环一次
            // 只算一个元素，而这类循环正是 C++ 侧靠 clang 自动向量化拿到的收益。
            if (methodSyntax.Body != null && !needResult
                && DataParallelLoop.AnalyzeSole(methodSyntax.Body, semanticModel) is { } parallel)
            {
                var parallelTranslator = new MethodIspcTranslator(semanticModel, method, needResult: false, useUniformVars: false);
                // 边界表达式按参数映射翻译（值类型参数是 `X_ptr`，源码里的名字在 ISPC 里不存在）。
                string startText = parallelTranslator.CaptureExpression(parallel.Range.Start);
                string boundText = parallelTranslator.CaptureExpression(parallel.Range.Bound);
                parallelTranslator.SetInsideForeach(true);
                // 单条语句不能合成新节点（不在语法树里会让语义模型抛异常），走单语句入口。
                string vectorBody = parallel.Loop.Statement is BlockSyntax parallelBlock
                    ? parallelTranslator.Translate(parallelBlock)
                    : parallelTranslator.TranslateSingleStatement(parallel.Loop.Statement);
                if (AppendIspcDataParallelLoop(sb, parallel, startText, boundText, vectorBody))
                    return sb.AppendLine("}").ToString();
            }

            // 一个 lane 按源顺序执行串行循环，包括运行时相交的数组视图。
            sb.AppendLine($"{Indent}if (programIndex != 0) return;");

            var translator = new MethodIspcTranslator(semanticModel, method, needResult: needResult, useUniformVars: true);
            if (methodSyntax.Body != null)
                AppendIspcBody(sb, translator.Translate(methodSyntax.Body));
            else
            {
                AppendIspcBody(sb, translator.TranslateExpressionBody(methodSyntax.ExpressionBody!.Expression,
                    needResult ? "*__result_ptr = " : ""));
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        /// <summary>生成多线程 ISPC 源文件（将 for 循环映射为 ISPC task）</summary>
        public static string GenerateIspcMTSource(IMethodSymbol method, Compilation compilation, HashSet<INamedTypeSymbol> userStructs)
        {
            var sb = new StringBuilder();
            var baseName = CppGenerator.GetCppFunctionName(method);
            sb.AppendLine($"// Auto-generated ISPC MT source for {method.Name}");

            if (method.ReturnType.SpecialType != SpecialType.System_Void)
            {
                sb.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_MT_NonVoidMethod");
                return sb.ToString();
            }

            var fields = GetFieldsFromMethod(method);
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            var includes = CollectMethodIncludes(method, compilation, fields);
            WriteIspcPreamble(sb, includes.OrderBy(x => x));
            AppendIspcContainerHelperDeclarations(sb, baseName + "_mt", fields);

            if (methodSyntax?.Body == null) return "// Error: no body";
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            string paramList = BuildIspcParamList(fields, false);
            string callArgs = BuildIspcCallArgs(fields, false);
            string mtEntryParams = string.IsNullOrEmpty(paramList) ? "uniform int numTasks" : $"{paramList}, uniform int numTasks";
            var entry = new StringBuilder();
            entry.AppendLine($"export void {baseName}_mt_impl({mtEntryParams})");
            entry.AppendLine("{");
            AppendAt(entry, 1, "if (programIndex != 0) return;");
            var directTranslator = new MethodIspcTranslator(semanticModel, method,
                needResult: false, useUniformVars: true, helperScope: baseName + "_mt");

            int taskIdx = 0;
            foreach (var stmt in methodSyntax.Body.Statements)
            {
                if (stmt is not ForStatementSyntax loop
                    || DataParallelLoop.Analyze(loop, semanticModel) is not { } parallel
                    || semanticModel.GetConstantValue(parallel.Range.Start).Value is not 0
                    || semanticModel.GetConstantValue(parallel.Range.Bound).Value is not int limit || limit <= 0
                    || semanticModel.AnalyzeDataFlow(loop.Statement) is not { Succeeded: true } flow
                    || flow.DataFlowsIn.Any(symbol => symbol is ILocalSymbol && !SymbolEqualityComparer.Default.Equals(
                        symbol, semanticModel.GetDeclaredSymbol(loop.Declaration!.Variables[0]))))
                {
                    AppendIspcBody(entry, directTranslator.TranslateSingleStatement(stmt));
                    continue;
                }

                string taskFuncName = baseName + "_task" + taskIdx++;
                string taskParameters = string.IsNullOrEmpty(paramList) ? "uniform int __count" : $"uniform int __count, {paramList}";
                sb.AppendLine($"task void {taskFuncName}({taskParameters})");
                sb.AppendLine("{");
                AppendAt(sb, 1, "if (programIndex != 0) return;");
                AppendAt(sb, 1, "uniform int __taskSize = __count / taskCount;");
                AppendAt(sb, 1, "uniform int __taskRemainder = __count % taskCount;");
                AppendAt(sb, 1, "uniform int __taskBegin = taskIndex * __taskSize + min(taskIndex, __taskRemainder);");
                AppendAt(sb, 1, "uniform int __taskEnd = __taskBegin + __taskSize + (taskIndex < __taskRemainder ? 1 : 0);");
                AppendAt(sb, 1, $"for (uniform int {parallel.Counter} = __taskBegin; {parallel.Counter} < __taskEnd; ++{parallel.Counter}) {{");
                var translator = new MethodIspcTranslator(semanticModel, method,
                    needResult: false, useUniformVars: true, helperScope: baseName + "_mt");
                AppendIspcBody(sb, loop.Statement is BlockSyntax block
                    ? translator.Translate(block) : translator.TranslateSingleStatement(loop.Statement), 2);
                AppendAt(sb, 1, "}");
                sb.AppendLine("}");
                sb.AppendLine();

                string disjoint = parallel.DisjointRanges("uniform uint64");
                bool needsGuard = disjoint.Length != 0;
                if (needsGuard)
                    AppendAt(entry, 1, $"if ({disjoint}) {{");
                int depth = needsGuard ? 2 : 1;
                string taskArgs = string.IsNullOrEmpty(callArgs) ? $"{limit}" : $"{limit}, {callArgs}";
                AppendAt(entry, depth, $"launch[min({limit}, max(1, numTasks))] {taskFuncName}({taskArgs});");
                AppendAt(entry, depth, "sync;");
                if (needsGuard)
                {
                    AppendAt(entry, 1, "} else {");
                    AppendIspcBody(entry, directTranslator.TranslateSingleStatement(stmt), 2);
                    AppendAt(entry, 1, "}");
                }
            }

            return sb.Append(entry.AppendLine("}")).ToString();
        }

        /// <summary>生成 C++ Wrapper（单线程 ISPC 调用）</summary>
        public static string GenerateCppWrapper(IMethodSymbol method)
        {
            var sb = new StringBuilder();
            var baseName = CppGenerator.GetCppFunctionName(method);
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeContainers.h\"");
            sb.AppendLine($"#include \"{baseName}_ispc.h\"");
            sb.AppendLine("#include \"NativeGeneratedSupport.h\"");
            sb.AppendLine();

            var fields = GetFieldsFromMethod(method);
            sb.Append(BuildCppContainerHelperDeclarations(baseName, fields));

            string cppReturnType = NativeTranspiler.MapCSharpTypeToCpp(method.ReturnType);
            bool isVoid = method.ReturnType.SpecialType == SpecialType.System_Void;
            string cppParams = BuildCppWrapperParamList(fields, false);

            if (isVoid)
                sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {baseName}({cppParams})");
            else
                sb.AppendLine($"GENERATED_API {cppReturnType} CALLINGCONVENTION {baseName}({cppParams})");
            sb.AppendLine("{");

            sb.Append(BuildCppListViews(fields));
            sb.Append(BuildCppMethodContainerHandles(fields));

            string ispcCallArgs = BuildIspcCallArgsForWrapper(fields, false);
            if (isVoid)
                AppendAt(sb, 1, $"ispc::{baseName}_impl({ispcCallArgs});");
            else
            {
                AppendAt(sb, 1, $"{cppReturnType} __result_temp;");
                // ISPC _impl 函数签名中需要 __result_ptr 输出参数
                string ispcReturnType = IspcTypeMapper.FromCpp(cppReturnType);
                string resultTarget = IsVectorType(cppReturnType)
                    ? $"reinterpret_cast<ispc::{ispcReturnType}*>(&__result_temp)"
                    : IsUserStructType(method.ReturnType)
                        ? $"reinterpret_cast<ispc::{method.ReturnType.Name}*>(&__result_temp)"
                        : "&__result_temp";
                string resultArg = string.IsNullOrEmpty(ispcCallArgs) ? resultTarget : $", {resultTarget}";
                AppendAt(sb, 1, $"ispc::{baseName}_impl({ispcCallArgs}{resultArg});");
            }

            if (!isVoid) sb.AppendLine("    return __result_temp;");
            sb.AppendLine("}");
            sb.AppendLine($"EJ_CHECKED_ENTRY({baseName})");
            return sb.ToString();
        }

        /// <summary>生成 C++ Wrapper（多线程 ISPC 调用）</summary>
        public static string GenerateCppWrapperMT(IMethodSymbol method)
        {
            var sb = new StringBuilder();
            var baseName = CppGenerator.GetCppFunctionName(method);
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeContainers.h\"");
            sb.AppendLine($"#include \"{baseName}_mt_ispc.h\"");
            sb.AppendLine("#include <thread>");
            sb.AppendLine("#include \"NativeGeneratedSupport.h\"");
            sb.AppendLine();

            var fields = GetFieldsFromMethod(method);
            sb.Append(BuildCppContainerHelperDeclarations(baseName + "_mt", fields));

            string cppParams = BuildCppWrapperParamList(fields, false);
            string mtParams = string.IsNullOrEmpty(cppParams) ? "int numTasks" : cppParams + ", int numTasks";

            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {baseName}_mt({mtParams})");
            sb.AppendLine("{");
            sb.Append(BuildCppListViews(fields));
            sb.Append(BuildCppMethodContainerHandles(fields));

            string ispcCallArgs = BuildIspcCallArgsForWrapper(fields, false);
            string launchArgs = string.IsNullOrEmpty(ispcCallArgs) ? "numTasks" : ispcCallArgs + ", numTasks";
            AppendAt(sb, 1, $"ispc::{baseName}_mt_impl({launchArgs});");
            sb.AppendLine("}");
            sb.AppendLine($"EJ_CHECKED_ENTRY({baseName}_mt)");
            return sb.ToString();
        }

        //               内部类：静态方法 ISPC 翻译器

        private class MethodIspcTranslator : IspcStatementTranslator
        {
            private readonly bool _hasResult;
            public MethodIspcTranslator(SemanticModel semanticModel, IMethodSymbol method,
                int initialIndent = 0, bool needResult = false, bool useUniformVars = false,
                string helperScope = null)
                : base(semanticModel, method, useUniformVars, helperScope)
            {
                _indentLevel = initialIndent;
                _hasResult = needResult;
            }

            public new string TranslateSingleStatement(StatementSyntax stmt)
            {
                int startLen = _builder.Length;
                TranslateStatement(stmt);
                int endLen = _builder.Length;
                string result = _builder.ToString(startLen, endLen - startLen);
                _builder.Length = startLen;
                return result;
            }

            protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
            {
                string name = identifier.Identifier.Text;
                if (SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is { } symbol
                    && _valueParameterSymbols.Contains(symbol))
                {
                    _builder.Append($"(*{name}_ptr)");
                    return;
                }
                base.TranslateIdentifier(identifier);
            }

            protected override void TranslateReturnStatement(ReturnStatementSyntax returnStmt)
            {
                if (_hasResult && returnStmt.Expression != null)
                {
                    AppendIndent();
                    _builder.Append("*__result_ptr = ");
                    TranslateExpression(returnStmt.Expression);
                    _builder.AppendLine(";");
                }
                AppendIndent();
                _builder.AppendLine("return;");
            }

        }
    }
}
