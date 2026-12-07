using EntJoy.JobSystem;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        // Event Buffer 元数据缓存（Job 类型 → 查询结果）
        public struct EventBufferMeta
        {
            public int Count;                  // 事件类型数
            public Type[] EventTypes;          // 事件类型数组（与 adapter index 一一对应）
        }
        public static readonly ConcurrentDictionary<Type, EventBufferMeta> EventMetaCache = new();

        // Job 名登记 / 实体跟踪
        /// <summary>从 C++ 返回的 IntPtr 构造 JobHandle。</summary>
        private static JobHandle FromNative(IntPtr handle) => new JobHandle(new NativeJobHandle(handle));

        private static NativeJobHandle TrackEntityJob(EntityManager entityManager, JobHandle handle, Archetype[]? matchingArchetypes = null, ComponentType[]? writtenComponents = null)
        {
            entityManager?.TrackEntityJob(handle, matchingArchetypes, writtenComponents);
            return handle._nativeHandle;
        }

        // 托管回调层的 Chunk[] 引用表：context block 指针 → Chunk[]（无 GCHandle，无泄漏）
        internal static readonly ConcurrentDictionary<IntPtr, Chunk[]> ChunkArrayTable = new();

        public static void ClearRawChunkScheduleCaches(EntityManager entityManager)
        {
            if (entityManager == null || Volatile.Read(ref entityManager.ScheduleCaches) is not { } caches) return;
            lock (caches) caches.Clear();
        }

        // IJobChunk 调度
    }
}
