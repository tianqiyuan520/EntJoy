using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>
    /// blittable 实体定位条目：原生内核与 job 直接读的「实体 → 组件列」定位信息，可按值传给并行 job 只读共享。
    /// 顺序布局与 <c>src/NativeDll/ecs/NativeEntityLookup.h</c> 对应。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct EntityLocateB
    {
        public void* ChunkMemory;
        public int* ChunkOffsets;
        public int SlotInChunk;
        public int Version;

        /// <summary>槽位是否被占用（未分配或已销毁为 false）。null 基址与 -1 slot 都判为未占用。</summary>
        public bool IsAllocated => ChunkMemory != null && SlotInChunk >= 0;
    }

    /// <summary>
    /// 非托管定位表/列偏移表的分配与释放（框架内部）。
    /// 用 <see cref="Marshal.AllocHGlobal"/>：表在 World 生命周期内长期存在，且必须能被原生内核直接读。
    /// </summary>
    public static unsafe class NativeLocateStorage
    {
        /// <summary>分配容量为 <paramref name="capacity"/> 的定位表，全部初始化为"未分配"。</summary>
        public static EntityLocateB* AllocateLocate(int capacity)
        {
            if (capacity <= 0) return null;
            var ptr = (EntityLocateB*)Marshal.AllocHGlobal(checked((nint)capacity * sizeof(EntityLocateB)));
            InitRange(ptr, 0, capacity);
            return ptr;
        }

        /// <summary>扩容定位表：拷贝旧内容，新区域初始化为"未分配"。旧的块被释放。</summary>
        public static EntityLocateB* GrowLocate(EntityLocateB* old, int oldCapacity, int newCapacity)
        {
            if (newCapacity <= oldCapacity) return old;
            var ptr = (EntityLocateB*)Marshal.AllocHGlobal(checked(newCapacity * sizeof(EntityLocateB)));
            if (old != null && oldCapacity > 0)
                Buffer.MemoryCopy(old, ptr, (long)newCapacity * sizeof(EntityLocateB), (long)oldCapacity * sizeof(EntityLocateB));
            InitRange(ptr, oldCapacity, newCapacity);
            if (old != null) Marshal.FreeHGlobal((IntPtr)old);
            return ptr;
        }

        /// <summary>把托管偏移数组镜像成非托管一份（每个 Archetype 一份，生命周期同 Archetype）。</summary>
        public static int* AllocateOffsets(int[] offsets)
        {
            if (offsets == null || offsets.Length == 0) return null;
            var ptr = (int*)Marshal.AllocHGlobal(checked(offsets.Length * sizeof(int)));
            for (int i = 0; i < offsets.Length; i++) ptr[i] = offsets[i];
            return ptr;
        }

        public static void Free(void* ptr)
        {
            if (ptr != null) Marshal.FreeHGlobal((IntPtr)ptr);
        }

        private static void InitRange(EntityLocateB* ptr, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                ptr[i].ChunkMemory = null;
                ptr[i].ChunkOffsets = null;
                ptr[i].SlotInChunk = -1;
                ptr[i].Version = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct NativeEntityLocations
    {
        private static readonly EntityLocateB Empty = new() { SlotInChunk = -1 };

        public EntityLocateB* Dense;
        public nint* Root;
        public int RowShift;
        public int DirectoryShift;
        public int RootShift;

        public static implicit operator NativeEntityLocations(EntityLocateB* dense) => new() { Dense = dense };

        public ref readonly EntityLocateB this[int id]
        {
            get
            {
                var location = Find(id);
                if (location == null) return ref Empty;
                return ref *location;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal EntityLocateB* Find(int id)
        {
            if (id < 0) return null;
            if (Dense != null) return Dense + id;
            var directory = Root;
            if (directory == null) return null;
            int page = id >> RowShift;
            int directoryMask = (1 << DirectoryShift) - 1;
            for (int shift = RootShift; shift > 0; shift -= DirectoryShift)
            {
                directory = (nint*)Volatile.Read(ref directory[(page >> shift) & directoryMask]);
                if (directory == null) return null;
            }
            var rows = (EntityLocateB*)Volatile.Read(ref directory[page & directoryMask]);
            return rows == null ? null : rows + (id & ((1 << RowShift) - 1));
        }
    }

    /// <summary>
    /// job-safe 的组件随机访问句柄（值语义，可作 job 字段被多线程只读共享）：跨 chunk 随机访问，
    /// 绑定一个 Archetype；任意 Archetype 的托管查询使用 <see cref="ComponentLookup{T}"/>。
    /// 组件地址 = <c>(byte*)locate.ChunkMemory + locate.ChunkOffsets[ComponentIndex] + locate.SlotInChunk * sizeof(T)</c>。
    /// </summary>
    public unsafe struct NativeComponentLookup<T> where T : unmanaged
    {
        /// <summary>定位表视图（索引 = 实体 Id）。</summary>
        public NativeEntityLocations Locate;
        /// <summary>目标组件在该 Archetype 内的列下标（宿主用 <c>Archetype.GetComponentTypeIndex&lt;T&gt;()</c> 预解析）。</summary>
        public int ComponentIndex;
        /// <summary>定位表容量（实体 Id 上界）；越界 Id 一律视为不存在。</summary>
        public int Length;
        /// <summary>预解析 Archetype 的列数。手动构造的连续视图可省略。</summary>
        public int ColumnCount;
        /// <summary>预解析 Archetype 的列偏移表。</summary>
        public int* ExpectedOffsets;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private EntityLocateB* Find(int entityId) => (uint)entityId < (uint)Length ? Locate.Find(entityId) : null;

        /// <summary>该实体是否已分配（不校验版本）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsAllocated(int entityId)
        {
            var location = Find(entityId);
            return location != null && location->IsAllocated;
        }

        /// <summary>无校验解析（调用方保证实体有效）。热路径用。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T* UnsafeResolve(int entityId)
            => Resolve(in Locate[entityId]);

        private T* Resolve(in EntityLocateB entry) => (T*)((byte*)entry.ChunkMemory
            + entry.ChunkOffsets[ComponentIndex] + (nint)entry.SlotInChunk * sizeof(T));

        private bool CanResolve(EntityLocateB* entry) => entry != null && entry->IsAllocated
            && entry->ChunkOffsets != null && (ExpectedOffsets == null || entry->ChunkOffsets == ExpectedOffsets)
            && ComponentIndex >= 0 && (ColumnCount == 0 || ComponentIndex < ColumnCount);

        /// <summary>解析并检查"已分配"。不校验版本（结构变更后 Id 可能被复用）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryResolve(int entityId, out T* ptr)
        {
            var entry = Find(entityId);
            ptr = CanResolve(entry) ? Resolve(in *entry) : null;
            return ptr != null;
        }

        /// <summary>解析并校验版本（防悬垂/防读到复用后的新实体）。慢一档，用于调试与校验路径。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryResolveValidated(int entityId, int version, out T* ptr)
        {
            var entry = Find(entityId);
            ptr = CanResolve(entry) && entry->Version == version ? Resolve(in *entry) : null;
            return ptr != null;
        }
    }

    /// <summary>
    /// job-safe 的位置查询句柄（实体 → chunk 基址 / slotInChunk / version），
    /// 对齐 Unity <c>EntityStorageInfoLookup</c> 的用途（不含托管 Archetype 引用）。
    /// </summary>
    public unsafe struct NativeEntityLookup
    {
        public NativeEntityLocations Locate;
        public int Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private EntityLocateB* Find(int entityId) => (uint)entityId < (uint)Length ? Locate.Find(entityId) : null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsAllocated(int entityId)
        {
            var location = Find(entityId);
            return location != null && location->IsAllocated;
        }

        /// <summary>取出该实体的 chunk 基址、槽位与版本；未分配返回 false。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGet(int entityId, out void* chunkMemory, out int slotInChunk, out int version)
        {
            var entry = Find(entityId);
            if (entry != null && entry->IsAllocated)
            {
                chunkMemory = entry->ChunkMemory;
                slotInChunk = entry->SlotInChunk;
                version = entry->Version;
                return true;
            }
            chunkMemory = null;
            slotInChunk = -1;
            version = 0;
            return false;
        }
    }

}
