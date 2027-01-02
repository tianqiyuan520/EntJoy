using System;
using System.IO;

namespace EntJoy.Collections
{
    /// <summary>
    /// 拥有单个 unmanaged 值的原生容器。宿主单线程写；Job 只读取 Value。
    /// 通过内部单元素 NativeArray 复用分配器与安全句柄；直接复制结构体会共享所有权，
    /// 独立复制调用 OnCopy，快照只保存逻辑值。
    /// </summary>
    public struct NativeReference<T> : IDisposable
        where T : unmanaged
    {
        private NativeArray<T> _value;

        public NativeReference(T value, Allocator allocator = Allocator.Persistent)
        {
            _value = new NativeArray<T>(1, allocator);
            _value[0] = value;
        }

        public bool IsCreated => _value.IsCreated;
        public int Length => _value.Length;

        /// <summary>读写当前值；访问会通过底层安全句柄登记当前 Job 或线程。</summary>
        public T Value
        {
            get => _value[0];
            set => _value[0] = value;
        }

        /// <summary>暴露内部单元素地址给原生 Job ABI；调用方保证生命周期与并发访问契约。</summary>
        public unsafe T* GetUnsafePtr() => (T*)_value.GetUnsafePtr();

        public void Dispose() => _value.Dispose();

        public void OnCopy(in NativeReference<T> src, ref NativeReference<T> dst)
        {
            dst = default;
            if (!src.IsCreated) return;
            // 独立拷贝恒用 Persistent：源可能是 Temp/TempJob 宿主，帧末会被 TempAllocator 回收。
            var copy = new NativeReference<T>(src.Value, Allocator.Persistent);
            dst = copy;
        }

        public void WriteSnapshot(BinaryWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);
            T value = Value;
            NativeSnapshotCodec.Write(writer, in value);
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            T value = default;
            NativeSnapshotCodec.Read(reader, ref value);
            var restored = new NativeReference<T>(value, Allocator.Persistent);
            try
            {
                _value.Dispose();
            }
            catch
            {
                restored.Dispose();
                throw;
            }
            _value = restored._value;
        }
    }
}
