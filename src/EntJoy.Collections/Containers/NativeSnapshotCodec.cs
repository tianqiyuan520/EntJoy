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

        /// <summary>
        /// 在按快照头分配缓冲区之前调用：元素数量必须能被剩余载荷字节容纳，且分配字节数不得超过
        /// <see cref="NativeSnapshotLimits.MaxAllocationBytes"/>。不可定位的流只应用分配上限。
        /// </summary>
        internal static void ValidateAllocation(BinaryReader reader, long elementCount, long elementBytes,
            long allocationBytes, string what)
        {
            ArgumentNullException.ThrowIfNull(reader);
            if (elementCount < 0 || elementBytes <= 0 || allocationBytes < 0)
                throw new InvalidDataException($"{what} has invalid allocation dimensions.");

            long limit = NativeSnapshotLimits.MaxAllocationBytes;
            if (allocationBytes > limit)
                throw new InvalidDataException(
                    $"{what} requires {allocationBytes} bytes, exceeding the native snapshot allocation limit of {limit} bytes.");

            if (!reader.BaseStream.CanSeek) return;
            long remaining;
            try
            {
                remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            }
            catch (NotSupportedException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            if (remaining < 0 || elementCount > remaining / elementBytes)
                throw new EndOfStreamException(
                    $"{what} declares {elementCount} elements but only {remaining} payload bytes remain.");
        }
    }
}
