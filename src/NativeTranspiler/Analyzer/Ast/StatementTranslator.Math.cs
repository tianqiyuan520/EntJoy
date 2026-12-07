using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class StatementTranslator
    {

        // 以下方法改为 protected virtual，允许 ISPC 翻译器重写
        protected virtual void TranslateMathFunctionCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            bool isMathF = method.ContainingType?.ToDisplayString() == "System.MathF";
            if (_useFastMath && isMathF)
            {
                string fastFunc = method.Name switch
                {
                    "Sin" => "EntJoy::FastMath::Sin",
                    "Cos" => "EntJoy::FastMath::Cos",
                    "Sqrt" => "EntJoy::FastMath::Sqrt",
                    "Log" => "EntJoy::FastMath::Log",
                    "Log10" => "EntJoy::FastMath::Log10",
                    _ => null
                };
                if (fastFunc != null)
                {
                    _builder.Append(fastFunc).Append('(');
                    var fastArgs = invocation.ArgumentList.Arguments;
                    for (int i = 0; i < fastArgs.Count; i++)
                    {
                        if (i > 0) _builder.Append(", ");
                        TranslateExpression(fastArgs[i].Expression);
                    }
                    _builder.Append(')');
                    return;
                }
            }

            string cppFunc = isMathF ? method.Name switch
            {
                "Abs" => "::fabsf",
                "Acos" => "EJ_ACOSF",
                "Asin" => "EJ_ASINF",
                "Atan" => "EJ_ATANF",
                "Atan2" => "EJ_ATAN2F",
                "Ceiling" => "::ceilf",
                "Clamp" => "std::clamp",
                "Cos" => "EJ_COSF",
                "Cosh" => "EJ_COSHF",
                "Exp" => "EJ_EXPF",
                "Floor" => "::floorf",
                "Log" => "EJ_LOGF",
                "Log10" => "EJ_LOG10F",
                "Max" => "::fmaxf",
                "Min" => "::fminf",
                "Pow" => "EJ_POWF",
                "Round" => "::roundf",
                "Sin" => "EJ_SINF",
                "Sinh" => "EJ_SINHF",
                "Sqrt" => "::sqrtf",
                "Tan" => "EJ_TANF",
                "Tanh" => "EJ_TANHF",
                "Truncate" => "::truncf",
                "IsNaN" => "std::isnan",
                "IsInfinity" => "std::isinf",
                _ => null
            } : method.Name switch
            {
                "Abs" => "std::abs",
                "Acos" => "std::acos",
                "Asin" => "std::asin",
                "Atan" => "std::atan",
                "Atan2" => "std::atan2",
                "Ceiling" => "std::ceil",
                "Clamp" => "std::clamp",
                "Cos" => "std::cos",
                "Cosh" => "std::cosh",
                "Exp" => "std::exp",
                "Floor" => "std::floor",
                "Log" => "std::log",
                "Log10" => "std::log10",
                "Max" => "std::max",
                "Min" => "std::min",
                "Pow" => "std::pow",
                "Round" => "std::round",
                "Sin" => "std::sin",
                "Sinh" => "std::sinh",
                "Sqrt" => "std::sqrt",
                "Tan" => "std::tan",
                "Tanh" => "std::tanh",
                "Truncate" => "std::trunc",
                "IsNaN" => "std::isnan",
                "IsInfinity" => "std::isinf",
                _ => null
            };
            if (cppFunc == null)
            {
                _builder.Append($"/*{UnsupportedMarkers.Expr}Math.{method.Name}*/");
                return;
            }
            _builder.Append(cppFunc).Append('(');
            var args = invocation.ArgumentList.Arguments;
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                TranslateExpression(args[i].Expression);
            }
            _builder.Append(')');
        }

        private static bool Is64BitType(ITypeSymbol? type)
        {
            return type != null && (type.SpecialType == SpecialType.System_Int64 ||
                                    type.SpecialType == SpecialType.System_UInt64);
        }

        protected virtual void TranslateInterlockedCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            var args = invocation.ArgumentList.Arguments;
            if (args.Count == 0) return;

            var targetExpr = args[0].Expression;
            var targetType = _semanticModel.GetTypeInfo(targetExpr).Type;
            bool is64Bit = Is64BitType(targetType);

            // 选择 32 或 64 位宏
            string macroBase = method.Name switch
            {
                "Increment" => "INTERLOCKED_INCREMENT_AND_FETCH",
                "Decrement" => "INTERLOCKED_DECREMENT_AND_FETCH",
                Config.Add => "INTERLOCKED_ADD_AND_FETCH",
                Config.Exchange => "INTERLOCKED_EXCHANGE",
                Config.CompareExchange => "INTERLOCKED_COMPARE_EXCHANGE",
                _ => null
            };

            if (macroBase == null)
            {
                // 结果是 C++ 编译器在很远的地方报一连串无关错误（B3）。
                _builder.Append($"#error ENTJOY_UNSUPPORTED_INTERLOCKED({method.Name})");
                return;
            }

            _builder.Append(macroBase).Append(is64Bit ? "64" : "32").Append('(');
            _builder.Append('&');
            TranslateExpression(targetExpr);

            if (method.Name == Config.Add && args.Count >= 2)
            {
                _builder.Append(", ");
                TranslateExpression(args[1].Expression);
            }
            else if (method.Name == Config.Exchange && args.Count >= 2)
            {
                _builder.Append(", ");
                TranslateExpression(args[1].Expression);
            }
            else if (method.Name == Config.CompareExchange && args.Count >= 3)
            {
                // C#：Interlocked.CompareExchange(ref loc, value, comparand)
                // 宏：INTERLOCKED_COMPARE_EXCHANGE32(ptr, oldVal, newVal) → _InterlockedCompareExchange(ptr, newVal, oldVal)
                //   ISPC 后端一直是正确次序（见 IspcStatementTranslator.TranslateInterlocked）。
                _builder.Append(", ");
                TranslateExpression(args[2].Expression);   // comparand（期望旧值）
                _builder.Append(", ");
                TranslateExpression(args[1].Expression);   // value（新值）
            }
            _builder.Append(')');
        }

        protected virtual void TranslateEntJoyMathCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            var args = invocation.ArgumentList.Arguments;
            bool isVectorArg = args.Count > 0 && IsVectorType(method.Parameters[0].Type);

            // 本地函数：发射函数调用形式（用于向量类型或未展开的函数）
            void EmitCall(string funcName)
            {
                _builder.Append(funcName).Append('(');
                for (int i = 0; i < args.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateExpression(args[i].Expression);
                }
                _builder.Append(')');
            }

            switch (method.Name)
            {
                case "dot":
                    // a.x()*b.x() + a.y()*b.y()
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x()*");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".x() + ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()*");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".y()");
                    return;

                case "lengthsq":
                    // v.x()*v.x() + v.y()*v.y()
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x()*");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x() + ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()*");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()");
                    return;

                case "distancesq":
                    // (a.x()-b.x())*(a.x()-b.x()) + (a.y()-b.y())*(a.y()-b.y())
                    _builder.Append('(');
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x()-");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".x())*(");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x()-");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".x()) + (");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()-");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".y())*(");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()-");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(".y())");
                    return;

                case "length":
                    // sqrtf(v.x()*v.x() + v.y()*v.y())
                    _builder.Append("::sqrtf(");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x()*");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".x() + ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y()*");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(".y())");
                    return;

                case "min":
                    if (isVectorArg)
                    {
                        // float2/int2: 无 operator<，保留函数调用
                        EmitCall("EntJoy::Mathematics::min");
                        return;
                    }
                    // scalar: a < b ? a : b
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" < ");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(" ? ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" : ");
                    TranslateExpression(args[1].Expression);
                    return;

                case "max":
                    if (isVectorArg)
                    {
                        EmitCall("EntJoy::Mathematics::max");
                        return;
                    }
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" > ");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(" ? ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" : ");
                    TranslateExpression(args[1].Expression);
                    return;

                case "abs":
                    if (isVectorArg)
                    {
                        EmitCall("EntJoy::Mathematics::abs");
                        return;
                    }
                    _builder.Append('(');
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" < 0 ? -");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" : ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(')');
                    return;

                case "clamp":
                    if (isVectorArg)
                    {
                        EmitCall("EntJoy::Mathematics::clamp");
                        return;
                    }
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" < ");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(" ? ");
                    TranslateExpression(args[1].Expression);
                    _builder.Append(" : (");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(" > ");
                    TranslateExpression(args[2].Expression);
                    _builder.Append(" ? ");
                    TranslateExpression(args[2].Expression);
                    _builder.Append(" : ");
                    TranslateExpression(args[0].Expression);
                    _builder.Append(")");
                    return;

                default:
                    // 对于未展开的函数（normalize, lerp, floor, ceil 等），保留原有函数调用形式
                    string cppFunc = method.Name switch
                    {
                        "normalize" => "EntJoy::Mathematics::normalize",
                        "lerp" => "EntJoy::Mathematics::lerp",
                        "floor" => "EntJoy::Mathematics::floor",
                        "ceil" => "EntJoy::Mathematics::ceil",
                        _ => null
                    };

                    if (cppFunc != null)
                    {
                        EmitCall(cppFunc);
                        return;
                    }

                    TranslateExpression(invocation.Expression);
                    _builder.Append('(');
                    for (int i = 0; i < args.Count; i++)
                    {
                        if (i > 0) _builder.Append(", ");
                        TranslateExpression(args[i].Expression);
                    }
                    _builder.Append(')');
                    return;
            }
        }
    }
}
