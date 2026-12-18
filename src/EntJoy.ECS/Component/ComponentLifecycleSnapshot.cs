using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    /// <summary>SourceGen 生成的生命周期钩子用原始字节读写普通无管理字段。</summary>
    public static class ComponentLifecycleSnapshot
    {
        public static void Write<T>(BinaryWriter writer, in T value) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(writer);
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in value), 1));
            writer.Write(bytes);
        }

        public static void Read<T>(BinaryReader reader, ref T value) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(reader);
            Span<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
            if (reader.Read(bytes) != bytes.Length) throw new EndOfStreamException();
        }
    }
}
