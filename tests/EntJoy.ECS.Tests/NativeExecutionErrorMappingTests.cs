using System;
using System.Text;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class NativeExecutionErrorMappingTests
    {
        private static unsafe Exception Decode(byte kind, string message)
        {
            byte[] payload = Encoding.UTF8.GetBytes("\u001f" + (char)kind + message + "\0");
            fixed (byte* pointer = payload)
                return NativeJobCore.ReadExecutionError(pointer);
        }

        [Fact]
        public void DivideByZeroKind_MapsToDivideByZeroException()
        {
            Exception error = Decode(6, "Attempted to divide by zero.");
            Assert.IsType<DivideByZeroException>(error);
            Assert.Equal("Attempted to divide by zero.", error.Message);
        }

        [Fact]
        public void OverflowKind_MapsToOverflowException()
        {
            Exception error = Decode(4, "Arithmetic operation resulted in an overflow.");
            Assert.IsType<OverflowException>(error);
        }

        [Fact]
        public void ArithmeticKind_MapsToArithmeticException()
        {
            Exception error = Decode(5, "Function does not accept floating point Not-a-Number values.");
            Assert.IsType<ArithmeticException>(error);
        }
    }
}
