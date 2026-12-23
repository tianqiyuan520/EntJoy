using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.Collections
{
    internal static class ValueAlignment<T> where T : struct
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Probe
        {
            public byte Prefix;
            public T Value;
        }

        internal static readonly int Bytes = Measure();

        private static int Measure()
        {
            // Take field addresses only. Materializing a probe would put a full T on the stack.
            byte anchor = 0;
            ref var probe = ref Unsafe.As<byte, Probe>(ref anchor);
            return (int)Unsafe.ByteOffset(ref probe.Prefix, ref Unsafe.As<T, byte>(ref probe.Value));
        }
    }
}
