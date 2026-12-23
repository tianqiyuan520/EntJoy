using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.Collections
{
    /// <summary>Collections 生命周期快照的原始无管理值读写；调用方负责稳定的填充字节与完整帧校验。</summary>
    internal static class NativeSnapshotCodec
    {
        internal static void Write<T>(BinaryWriter writer, in T value) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(writer);
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in value), 1));
            writer.Write(bytes);
        }

        internal static void Read<T>(BinaryReader reader, ref T value, string truncatedMessage = null) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(reader);
            Span<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
            if (reader.Read(bytes) != bytes.Length)
                throw new EndOfStreamException(truncatedMessage);
        }
    }
}
