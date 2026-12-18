using System;
using System.Text;

namespace EntJoy.ECS
{
    internal static class FixedStringText
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        public static bool TrySet(string value, Span<byte> buffer, out int length)
        {
            ArgumentNullException.ThrowIfNull(value);
            int byteCount = StrictUtf8.GetByteCount(value);
            if (byteCount > buffer.Length)
            {
                length = 0;
                return false;
            }
            buffer.Clear();
            StrictUtf8.GetBytes(value.AsSpan(), buffer);
            length = byteCount;
            return true;
        }

        public static string Decode(ReadOnlySpan<byte> bytes)
        {
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidOperationException("FixedString contains invalid UTF-8.", ex);
            }
        }
    }
}
