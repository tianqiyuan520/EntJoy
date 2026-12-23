using Xunit;
using Xunit.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Linq;

namespace NativeTranspiler.Tests
{
    /// <summary>用户写的窄化转换必须保留在加法/乘法之前。</summary>
    public class WrapOperandNarrowingCastTests
    {
        private readonly ITestOutputHelper _out;
        public WrapOperandNarrowingCastTests(ITestOutputHelper output) => _out = output;

        private static string Emit(string body)
        {
            string source = @"
using NativeTranspiler;
using EntJoy.Collections;

[NativeTranspile]
public struct NarrowCastJob : IJob
{
    public void Execute()
    {
" + body + @"
    }
}";
            var cpp = GeneratorHarness.EmitFor(source).Cpp;
            return cpp.Replace("\r\n", "\n");
        }

        [Fact]
        public void UserCastOfFloatOperand_KeepsTruncationBeforeMultiply()
        {
            string cpp = Emit(@"
        float f = 1.5f;
        int k = 2;
        int r = (int)(f) * k;");
            _out.WriteLine(cpp);

            Assert.Contains("(int)(f) * k", cpp);
        }

        [Fact]
        public void UserCastOfLongProduct_KeepsTruncationBeforeAdd()
        {
            string cpp = Emit(@"
        long long a = 3L;
        long long b = 4L;
        int r = (int)(a * b) + 1;");
            _out.WriteLine(cpp);

            // (int)(a * b) 是一个 64 位乘法后截断，必须整体作为左操作数，不能退化成 int 加法。
            Assert.Contains("(int)(a * b) + 1", cpp);
        }
        [Fact]
        public void DiscardedCompoundAssign_WithSideEffectingRhs_KeepsOrderedLambda()
        {
            string cpp = Emit(@"
        int count = 1;
        count += Next(ref count);");
            _out.WriteLine(cpp);

            // 右值可能写同一对象 ⇒ 必须保留"先读旧值、再算右值"的顺序
            Assert.Contains("__ej_old", cpp);
        }

        [Fact]
        public void DiscardedCompoundAssign_WithConstantRhs_StaysFlat()
        {
            string cpp = Emit(@"
        int i = 0;
        i += 2;");
            _out.WriteLine(cpp);

            Assert.Contains("i += 2;", cpp);
            Assert.DoesNotContain("__ej_old", cpp);
        }
    }
}
