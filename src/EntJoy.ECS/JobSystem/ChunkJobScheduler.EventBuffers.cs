using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        private const int NativeEventCapacity = 1024;

        private sealed record EventDestination(World World, Type[] EventTypes);

        /// <summary>注册生成代码使用的事件类型，顺序与原生缓冲索引一致。</summary>
        public static void RegisterEventBufferMeta(Type jobType, Type[] eventTypes)
        {
            var types = (Type[])eventTypes.Clone();
            EventMetaCache[jobType] = new EventBufferMeta { Count = types.Length, EventTypes = types };
        }

        private static void AttachContextEvents<T>(ChunkContextHeader* header, World world, bool managedCallback)
        {
            if (managedCallback)
            {
                if (world != null) header->eventWorldHandle = GCHandle.ToIntPtr(GCHandle.Alloc(world));
                return;
            }

            if (!EventMetaCache.TryGetValue(typeof(T), out var meta) || meta.Count == 0) return;
            var types = meta.EventTypes;
            if (types == null || types.Length != meta.Count)
                throw new InvalidOperationException("Invalid native event buffer metadata.");

            header->eventBufferHeaders = (IntPtr)AllocateEventBuffers(types);
            header->eventBufferCount = types.Length;
            if (world != null)
                header->eventWorldHandle = GCHandle.ToIntPtr(GCHandle.Alloc(new EventDestination(world, types)));
        }

        internal static EventBufferHeader** AllocateEventBuffers(ReadOnlySpan<Type> types)
        {
            int count = types.Length;
            if (count == 0) return null;
            Span<(int Offset, int Size)> layouts = count <= 32 ? stackalloc (int, int)[count] : new (int, int)[count];
            int headerBytes = checked(count * (sizeof(nint) + sizeof(EventBufferHeader)));
            long bytes = headerBytes + (long)count * sizeof(int);
            int alignment = Math.Max(IntPtr.Size, ManagedValueLayout.AlignmentOf<EventBufferHeader>());
            for (int i = 0; i < count; i++)
            {
                int elementSize = ManagedValueLayout.SizeOf(types[i]);
                int elementAlignment = ManagedValueLayout.AlignmentOf(types[i]);
                alignment = Math.Max(alignment, elementAlignment);
                bytes = ManagedValueLayout.Align(bytes, elementAlignment);
                layouts[i] = (checked((int)bytes), elementSize);
                bytes += (long)NativeEventCapacity * elementSize;
            }

            // ABI 为指针表。表、描述、计数和数据区由同一块内存持有。
            nuint allocationSize = (nuint)checked((int)ManagedValueLayout.Align(bytes, alignment));
            var table = (EventBufferHeader**)NativeMemory.AlignedAlloc(allocationSize, (nuint)alignment);
            NativeMemory.Clear(table, allocationSize);
            var headers = (EventBufferHeader*)(table + count);
            var counters = (int*)((byte*)table + headerBytes);
            for (int i = 0; i < count; i++)
            {
                headers[i] = new EventBufferHeader
                {
                    dataPtr = (IntPtr)((byte*)table + layouts[i].Offset),
                    countPtr = (IntPtr)(counters + i),
                    capacity = NativeEventCapacity,
                    elementSize = layouts[i].Size
                };
                table[i] = headers + i;
            }
            return table;
        }

        internal static void ReleaseContextEvents(ChunkContextHeader* header, bool deliverEvents)
        {
            var buffers = (EventBufferHeader**)header->eventBufferHeaders;
            var handle = header->eventWorldHandle == IntPtr.Zero ? default : GCHandle.FromIntPtr(header->eventWorldHandle);
            try
            {
                if (!deliverEvents || buffers == null || !handle.IsAllocated) return;
                var destination = (EventDestination)handle.Target;
                for (int i = 0; i < header->eventBufferCount; i++)
                {
                    var buffer = buffers[i];
                    int attempted = Volatile.Read(ref *(int*)buffer->countPtr);
                    int written = Math.Min(attempted, buffer->capacity);
                    if (written > 0)
                        destination.World.GetEventStream(destination.EventTypes[i])
                            ?.DrainFromBuffer((void*)buffer->dataPtr, written, buffer->elementSize, attempted - written);
                }
            }
            finally
            {
                if (buffers != null) NativeMemory.AlignedFree(buffers);
                if (handle.IsAllocated) handle.Free();
            }
        }
    }
}
