#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using EntJoy.Analyzer;

namespace EntJoy.ECS.SourceGenerator
{
    // 职责：发射声明式 Schedule/Run 入口并构造托管内联方法体；原生入口只转发 NativeExports 绑定。
    internal sealed partial class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        /// <summary>为同一 adapter 补充无需 QueryBuilder 的调用重载，查询由参数化 queryExpression 提供。</summary>
        private static void AppendDeclarativeOverloads(StringBuilder sb, string jobFullName, string jobToken,
            string adapterName, string queryExpression, bool isNativeTranspiled)
        {
            bool managed = !isNativeTranspiled;
            const string exports = "NativeTranspiler.Bindings.NativeExports";
            sb.AppendLine();
            sb.AppendLine($"    public static JobHandle Schedule(this {jobFullName} job, World world = null, JobHandle dependsOn = default)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var query = {queryExpression};");
            sb.AppendLine(managed
                ? $"        return ChunkJobExtensions.Schedule(new {adapterName} {{ Job = job }}, query, world, dependsOn);"
                : $"        return {exports}.Schedule_{jobToken}(ref job, query, dependsOn, world);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    public static JobHandle ScheduleWithWorkerCap(this {jobFullName} job, int workerCap, World world = null, JobHandle dependsOn = default)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var query = {queryExpression};");
            sb.AppendLine(managed
                ? $"        return ChunkJobExtensions.ScheduleWithWorkerCap(new {adapterName} {{ Job = job }}, query, workerCap, world, dependsOn);"
                : $"        return {exports}.ScheduleWithWorkerCap_{jobToken}(ref job, query, workerCap, dependsOn, world);");
            sb.AppendLine("    }");
            if (isNativeTranspiled)
            {
                sb.AppendLine();
                sb.AppendLine($"    public static JobHandle ScheduleWithWorkerCapAndRangeSize(this {jobFullName} job, int workerCap, int rangeSize, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine("    {");
                sb.AppendLine($"        var query = {queryExpression};");
                sb.AppendLine($"        return {exports}.ScheduleWithWorkerCapAndRangeSize_{jobToken}(ref job, query, workerCap, rangeSize, dependsOn, world);");
                sb.AppendLine("    }");
            }
            sb.AppendLine();
            sb.AppendLine($"    public static void Run(this {jobFullName} job, World world = null)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var query = {queryExpression};");
            sb.AppendLine(managed
                ? $"        ChunkJobExtensions.Run(new {adapterName} {{ Job = job }}, query, world);"
                : $"        {exports}.RunImmediate_{jobToken}(ref job, query, world);");
            sb.AppendLine("    }");
            if (isNativeTranspiled)
            {
                sb.AppendLine();
                sb.AppendLine($"    public static JobHandle ScheduleManaged(this {jobFullName} job, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine("    {");
                sb.AppendLine($"        var query = {queryExpression};");
                sb.AppendLine($"        return ChunkJobExtensions.Schedule(new {adapterName} {{ Job = job }}, query, world, dependsOn);");
                sb.AppendLine("    }");
            }
        }

        /// <summary>为托管路径内联 Execute：把组件参数换成列访问、作业字段换成 adapter 状态，并保留源码行映射。</summary>
        private static string BuildInlinedBody(INamedTypeSymbol jobType, IMethodSymbol execute, SemanticModel semanticModel,
            string jobTypeName, string jobRefName, bool[] defensiveCopyParams, string prefix)
        {
            // 取 Execute 方法体，执行"managed 源码级内联"：
            //   形参 p/v (in/ref 组件)  ->  __c{i}[__idx]
            //   Job 自定义字段 (DeltaTime) -> <jobRefName>.DeltaTime（内联后字段在适配器的 Job 字段里）
            //   this -> <jobRefName>；void return; -> 当前实体循环的末尾
            if (execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax ms)
                return "";
            var body = ms.Body ?? (ms.ExpressionBody != null
                ? SyntaxFactory.Block(ms.ExpressionBody.Expression is ThrowExpressionSyntax thrown
                    ? (StatementSyntax)SyntaxFactory.ThrowStatement(thrown.Expression)
                    : SyntaxFactory.ExpressionStatement(ms.ExpressionBody.Expression))
                : null);
            if (body == null) return "";

            // 表达式体 Execute 的语句是合成的，没有源位置：退回箭头表达式自身的行。
            var fallbackSpan = ms.ExpressionBody != null
                ? ms.ExpressionBody.GetLocation().GetLineSpan()
                : default;
            var paramMap = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter))
                    paramMap[parameter] = $"{prefix}Entity{i}";
                else
                    paramMap[parameter] = parameter.RefKind == RefKind.None
                        ? $"{prefix}Value{i}"
                        : defensiveCopyParams[i] ? $"{prefix}Ref{i}" : $"{prefix}Local{i}";
            }

            var endLabel = CreateEntityEndLabel(body, prefix);
            var rewriter = new InlineBodyRewriter(semanticModel, paramMap, jobType, jobTypeName, jobRefName, endLabel);
            // 对表达式体先改写原树节点，再包装语句，确保语义查询仍关联源语法树。
            var rewritten = ms.Body != null
                ? (BlockSyntax)rewriter.Visit(ms.Body)!
                : SyntaxFactory.Block(ms.ExpressionBody!.Expression is ThrowExpressionSyntax thrownExpression
                    ? (StatementSyntax)SyntaxFactory.ThrowStatement((ExpressionSyntax)rewriter.Visit(thrownExpression.Expression)!)
                    : SyntaxFactory.ExpressionStatement((ExpressionSyntax)rewriter.Visit(ms.ExpressionBody.Expression)!));

            var sb = new StringBuilder();
            const string indent = "                ";
            // 每个形参在循环内取一次 ref 局部，body 里按名字引用：
            //   与"每处使用都写 Unsafe.Add(ref __ejBase{i}, __idx)"生成的机器码一致（实测 p50 相同），
            //   但生成物更短，也不再把 body 的每个标识符替换成一个复合表达式。
            // 需要防御性副本语义的只读参数用 ref readonly 局部。
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter))
                    sb.Append(indent).AppendLine($"var {prefix}Entity{i} = Unsafe.Add(ref {prefix}EntityBase, {prefix}Idx);");
                else if (defensiveCopyParams[i])
                    sb.Append(indent).AppendLine($"ref readonly {parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {prefix}Ref{i} = ref Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
                else if (parameter.RefKind != RefKind.None)
                    sb.Append(indent).AppendLine($"ref {parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {prefix}Local{i} = ref Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
            }
            for (int i = 0; i < execute.Parameters.Length; i++)
                if (!IsEntityParam(execute.Parameters[i]) && execute.Parameters[i].RefKind == RefKind.None)
                    sb.Append(indent).AppendLine($"var {prefix}Value{i} = Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
            bool mapped = false;
            // 保留用户方法体的作用域，提前退出时也会离开 using 声明的资源作用域。
            sb.Append(indent).AppendLine("{");
            // 位置取自改写前的原始语句：改写会生成合成节点，合成节点不带源位置。
            var originalStatements = body.Statements;
            for (int si = 0; si < rewritten.Statements.Count; si++)
            {
                var stmt = rewritten.Statements[si];
                // 映射回用户的 Execute 语句行：内联后断点与异常栈仍指向用户代码。
                var span = si < originalStatements.Count ? originalStatements[si].GetLocation().GetLineSpan() : default;
                if (string.IsNullOrEmpty(span.Path) && !string.IsNullOrEmpty(fallbackSpan.Path)) span = fallbackSpan;
                string userPath = span.Path;
                int userLine = span.StartLinePosition.Line + 1;
                if (!string.IsNullOrEmpty(userPath) && userLine > 0)
                {
                    sb.Append(indent).AppendLine($"#line {userLine} \"{userPath}\"");
                    mapped = true;
                }
                var text = stmt.NormalizeWhitespace().ToFullString();
                foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
                    sb.Append(indent).AppendLine(line);
            }
            sb.Append(indent).AppendLine("}");
            if (rewriter.HasEntityReturn)
                sb.Append(indent).Append(endLabel).AppendLine(":;");
            if (mapped)
            {
                sb.Append(indent).AppendLine("#line default");
                sb.Append(indent).AppendLine("#line hidden");
            }
            return sb.ToString();
        }

        /// <summary>生成未出现在用户方法体中的 return 标签，避免 goto 与局部标签名冲突。</summary>
        private static string CreateEntityEndLabel(BlockSyntax body, string prefix)
        {
            var identifiers = new HashSet<string>(body.DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText));
            string label = prefix + "EntityEnd";
            for (int suffix = 1; identifiers.Contains(label); suffix++)
                label = prefix + "EntityEnd" + suffix;
            return label;
        }
    }
}
