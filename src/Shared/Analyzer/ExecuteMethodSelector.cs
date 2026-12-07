using System.Linq;
using Microsoft.CodeAnalysis;

namespace EntJoy.Analyzer
{
    /// <summary>
    /// 按 job 接口声明的 Execute 签名选择实现重载；IJobEntity 等标记接口没有声明，
    /// 退回参数全为值类型结构体的重载（跳过 int 等原始类型辅助重载）。
    /// </summary>
    internal readonly struct ExecuteSelection
    {
        internal ExecuteSelection(IMethodSymbol? method, bool ambiguous)
        {
            Method = method;
            Ambiguous = ambiguous;
        }

        internal IMethodSymbol? Method { get; }
        internal bool Ambiguous { get; }
    }

    internal static class ExecuteMethodSelector
    {
        public static ExecuteSelection Select(INamedTypeSymbol jobStruct, string executeName)
        {
            var candidates = jobStruct.GetMembers().OfType<IMethodSymbol>()
                .Where(m => m.Name == executeName && !m.IsStatic && !m.IsGenericMethod
                    && m.MethodKind == MethodKind.Ordinary && m.ReturnsVoid)
                .ToList();
            foreach (var iface in jobStruct.AllInterfaces)
            {
                if (!IsEntJoyJobInterface(iface)) continue;
                foreach (var contract in iface.GetMembers(executeName).OfType<IMethodSymbol>()
                    .Where(m => m.MethodKind == MethodKind.Ordinary))
                {
                    var match = candidates.FirstOrDefault(m => MatchesSignature(m, contract));
                    if (match != null) return new ExecuteSelection(match, false);
                    foreach (var member in jobStruct.GetMembers().OfType<IMethodSymbol>())
                        if (member.MethodKind == MethodKind.ExplicitInterfaceImplementation
                            && member.ExplicitInterfaceImplementations.Any(e =>
                                SymbolEqualityComparer.Default.Equals(e, contract)))
                            return new ExecuteSelection(member, false);
                }
            }

            if (candidates.Count == 0) return new ExecuteSelection(null, false);

            var componentCandidates = candidates
                .Where(m => m.Parameters.Length > 0 && m.Parameters.All(p => IsComponentParameter(p.Type)))
                .ToList();
            if (componentCandidates.Count > 0)
                return new ExecuteSelection(componentCandidates[0], componentCandidates.Count > 1);

            var parameterCandidates = candidates.Where(m => m.Parameters.Length > 0).ToList();
            if (parameterCandidates.Count > 0)
                return new ExecuteSelection(parameterCandidates[0], parameterCandidates.Count > 1);

            return new ExecuteSelection(candidates[0], candidates.Count > 1);
        }

        private static bool MatchesSignature(IMethodSymbol method, IMethodSymbol contract)
        {
            if (method.Parameters.Length != contract.Parameters.Length) return false;
            for (int i = 0; i < contract.Parameters.Length; i++)
            {
                if (!SymbolEqualityComparer.Default.Equals(
                        method.Parameters[i].Type, contract.Parameters[i].Type))
                    return false;
                if (method.Parameters[i].RefKind != contract.Parameters[i].RefKind)
                    return false;
            }
            return true;
        }

        private static bool IsComponentParameter(ITypeSymbol type)
            => type.IsValueType && type.TypeKind == TypeKind.Struct && type.SpecialType == SpecialType.None;

        private static bool IsEntJoyJobInterface(INamedTypeSymbol iface)
        {
            string ns = iface.ContainingNamespace?.ToDisplayString() ?? "";
            return (ns == "EntJoy.JobSystem" && iface.Name is ("IJob" or "IJobParallelFor" or "IJobParallelForBatch" or "IJobFor"))
                || (ns == "EntJoy.ECS" && iface.Name is "IJobChunk");
        }
    }
}
