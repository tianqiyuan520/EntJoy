using System;
using System.Runtime.CompilerServices;

namespace EntJoy.Collections
{
    /// <summary>
    /// 堆上分配的底层列表结构，包含实际数据。
    /// 该结构不包含安全检查，由外层的 NativeList 负责。
    /// </summary>
    public unsafe struct UnsafeList<T> where T : unmanaged
    {
        public T* Ptr;          // 数据缓冲区指针
        public int Length;       // 当前元素个数
        public int Capacity;     // 容量
        public Allocator Allocator; // 分配器类型
        internal uint BufferVersion;
        internal ulong AllocationToken;

        public UnsafeList(int initialCapacity, Allocator allocator)
        {
            if (initialCapacity < 0)
                throw new ArgumentOutOfRangeException(nameof(initialCapacity));

            long sizeL = (long)initialCapacity * sizeof(T);
            if (sizeL > int.MaxValue)
                throw new OverflowException($"UnsafeList<{typeof(T).Name}> total byte size {sizeL} exceeds int.MaxValue.");
            int size = (int)sizeL;
            if (allocator == Allocator.Persistent)
            {
                var handle = PersistentAllocator.AllocTracked(size, ValueAlignment<T>.Bytes);
                Ptr = (T*)handle.Pointer;
                AllocationToken = (ulong)handle.Generation;
            }
            else
            {
                Ptr = UnsafeUtility.Malloc<T>(size, allocator);
                AllocationToken = 0;
            }
            Length = 0;
            Capacity = initialCapacity;
            Allocator = allocator;
            BufferVersion = 1;
        }

        public void Dispose()
        {
            if (Ptr != null)
            {
                if (Allocator == Allocator.Persistent)
                    PersistentAllocator.FreeTracked(new PersistentAllocator.AllocationHandle(Ptr, (long)AllocationToken));
                else
                    UnsafeUtility.Free(Ptr, Allocator);
                Ptr = null;
                Length = 0;
                Capacity = 0;
                AllocationToken = 0;
                ++BufferVersion;
            }
        }

        public void EnsureCapacity(int min)
        {
            if (min < 0) throw new ArgumentOutOfRangeException(nameof(min));
            if (Capacity >= min) return;
            int maxCapacity = int.MaxValue / sizeof(T);
            if (min > maxCapacity)
                throw new OverflowException($"UnsafeList<{typeof(T).Name}> cannot hold {min} elements.");
            int newCapacity = (int)Math.Min(maxCapacity, Math.Max(4L, Math.Max((long)min, 2L * Capacity)));
            SetCapacity(newCapacity);
        }

        internal void SetCapacity(int newCapacity)
        {
            if (newCapacity < 0)
                throw new ArgumentOutOfRangeException(nameof(newCapacity));
            if (newCapacity < Length)
                throw new ArgumentOutOfRangeException(nameof(newCapacity), "Capacity cannot be smaller than Length.");
            if (newCapacity == 0) { Dispose(); return; }
            long newSizeL = (long)newCapacity * sizeof(T);
            if (newSizeL > int.MaxValue)
                throw new OverflowException($"UnsafeList<{typeof(T).Name}> total byte size {newSizeL} exceeds int.MaxValue.");
            int newSize = (int)newSizeL;
            T* newPtr;
            ulong newToken = 0;
            if (Allocator == Allocator.Persistent)
            {
                var handle = PersistentAllocator.AllocTracked(newSize, ValueAlignment<T>.Bytes);
                newPtr = (T*)handle.Pointer;
                newToken = (ulong)handle.Generation;
            }
            else
            {
                newPtr = UnsafeUtility.Malloc<T>(newSize, Allocator);
            }
            if (Ptr != null)
            {
                UnsafeUtility.MemCpy(newPtr, Ptr, Length * sizeof(T));
                if (Allocator == Allocator.Persistent)
                    PersistentAllocator.FreeTracked(new PersistentAllocator.AllocationHandle(Ptr, (long)AllocationToken));
                else
                    UnsafeUtility.Free(Ptr, Allocator);
            }
            Ptr = newPtr;
            Capacity = newCapacity;
            AllocationToken = newToken;
            ++BufferVersion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T value)
        {
            if (Length == int.MaxValue) throw new OverflowException("UnsafeList length exceeds Int32.MaxValue.");
            EnsureCapacity(Length + 1);
            Ptr[Length++] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Insert(int index, T value)
        {
            if ((uint)index > (uint)Length)
                throw new ArgumentOutOfRangeException(nameof(index));

            if (Length == int.MaxValue) throw new OverflowException("UnsafeList length exceeds Int32.MaxValue.");
            EnsureCapacity(Length + 1);
            int elementsToMove = Length - index;
            if (elementsToMove > 0)
                new Span<T>(Ptr + index, elementsToMove).CopyTo(new Span<T>(Ptr + index + 1, elementsToMove));
            Ptr[index] = value;
            Length++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAt(int index)
        {
            if ((uint)index >= (uint)Length)
                throw new ArgumentOutOfRangeException(nameof(index));

            Length--;
            int elementsToMove = Length - index;
            if (elementsToMove > 0)
                new Span<T>(Ptr + index + 1, elementsToMove).CopyTo(new Span<T>(Ptr + index, elementsToMove));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAtSwapBack(int index)
        {
            if ((uint)index >= (uint)Length)
                throw new ArgumentOutOfRangeException(nameof(index));

            Length--;
            if (index < Length)
            {
                Ptr[index] = Ptr[Length];
            }
        }

        public void Resize(int newLength, NativeArrayOptions options = NativeArrayOptions.ClearMemory)
        {
            if (newLength < 0)
                throw new ArgumentOutOfRangeException(nameof(newLength));

            if (newLength > Capacity)
            {
                EnsureCapacity(newLength);
            }

            if (newLength > Length && options == NativeArrayOptions.ClearMemory)
            {
                int newElements = newLength - Length;
                byte* start = (byte*)Ptr + Length * sizeof(T);
                UnsafeUtility.MemClear(start, (long)newElements * sizeof(T));
            }

            Length = newLength;
        }
    }
}
