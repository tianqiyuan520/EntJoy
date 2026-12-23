using EntJoy.JobSystem;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, ulong[][]> ManagedChunkMaskTable = new();

        internal static ulong[][] PrecomputeStructuralMasks(Chunk[] chunks, QueryBuilder query)
        {
            var result = new ulong[chunks.Length][];
            for (int i = 0; i < chunks.Length; i++)
            {
                var chunk = chunks[i];
                int words = ChunkEnabledMask.GetWordCount(chunk.EntityCount);
                Span<ulong> scratch = words <= 64 ? stackalloc ulong[words] : new ulong[words];
                result[i] = ComputeChunkMask(chunk, query.AllEnabled, query, scratch).Bits.ToArray();
            }
            return result;
        }

        private static IntPtr CreateChunkContextBlock<T>(ref T job, ChunkJobData* chunksPtr, int chunkCount,
            int[] requiredComponentTypeIds, IDisposable cacheLease, World world, Chunk[]? chunkArray = null,
            QueryBuilder query = default) where T : struct
        {
            IntPtr block = IntPtr.Zero;
            try
            {
                bool managedCallback = chunkArray != null;
                bool jobBoxed = managedCallback && (NativeJobCore.JobHasManagedReferences<T>() || query.HasRelationshipFilter
                    || ManagedValueLayout.AlignmentOf<T>() > IntPtr.Size);
                NativeJobCore.JobContextWriter writer = default;
                if (!managedCallback && !NativeJobCore.TryGetJobFieldWriter(typeof(T), out writer)
                    && (NativeJobCore.JobHasManagedReferences<T>() || ManagedValueLayout.AlignmentOf<T>() > IntPtr.Size))
                    throw new ArgumentException("The raw chunk job requires a native context writer for its layout.", nameof(job));
                int jobSize = jobBoxed ? sizeof(IntPtr) : writer.Size > 0 ? writer.Size : Unsafe.SizeOf<T>();
                int headerSize = sizeof(ChunkContextHeader);
                var enabledTypes = chunkArray != null ? query.AllEnabled : null;
                int typesDataSize = checked((enabledTypes?.Length ?? 0) * sizeof(int));
                int requiredTypesDataSize = checked((requiredComponentTypeIds?.Length ?? 0) * sizeof(int));
                int jobOffset = NativeChunkJobs.JobPayloadOffset(enabledTypes?.Length ?? 0, requiredComponentTypeIds?.Length ?? 0);
                int totalSize = checked(jobOffset + jobSize);
                int pooledSize = checked(IntPtr.Size + totalSize);

                var pooledBlock = NativeJobCore.ContextPool.Rent(pooledSize);
                *(int*)pooledBlock = pooledSize;
                block = pooledBlock + IntPtr.Size;
                Unsafe.InitBlockUnaligned((void*)block, 0, (uint)totalSize);

                var header = (ChunkContextHeader*)block;
                header->chunkCount = chunkCount;
                header->gcHandleStartIndex = -1;
                header->chunksPtr = (IntPtr)chunksPtr;
                header->jobIsBoxed = jobBoxed ? 1 : 0;
                if (chunkArray != null)
                {
                    ChunkArrayTable[block] = chunkArray;
                    header->chunkArrayHandle = (IntPtr)1;
                    if (query.HasStructuralEventFilter)
                        ManagedChunkMaskTable[block] = PrecomputeStructuralMasks(chunkArray, query);
                }

                WriteEnabledTypeHashes(header, (byte*)block, headerSize, enabledTypes);
                WriteRequiredTypeIds(header, (byte*)block, headerSize, typesDataSize, requiredComponentTypeIds);
                AttachContextEvents<T>(header, world, managedCallback);
                WriteJobPayload((byte*)block + jobOffset, ref job, jobBoxed, query, jobSize, writer.Write);

                if (cacheLease != null) NativeChunkJobs.ChunkContextLeases[block] = cacheLease;
                return block;
            }
            catch
            {
                try { NativeChunkJobs.ReleaseChunkContext(block, deliverEvents: false); }
                finally { cacheLease?.Dispose(); }
                throw;
            }
        }

        private static void WriteEnabledTypeHashes(ChunkContextHeader* header, byte* block, int headerSize, ComponentType[]? enabledTypes)
        {
            if (enabledTypes == null || enabledTypes.Length == 0) return;
            var typeHashes = (int*)(block + headerSize);
            for (int i = 0; i < enabledTypes.Length; i++) typeHashes[i] = enabledTypes[i].GetHashCode();
            header->hasEnabledFilter = 1;
            header->allEnabledCount = enabledTypes.Length;
            header->queryAllEnabledTypes = (IntPtr)typeHashes;
        }

        private static unsafe void WriteRequiredTypeIds(ChunkContextHeader* header, byte* block, int headerSize, int typesDataSize, int[] requiredComponentTypeIds)
        {
            if (requiredComponentTypeIds == null || requiredComponentTypeIds.Length == 0)
            {
                header->requiredComponentTypeIdCount = 0;
                header->requiredComponentTypeIds = IntPtr.Zero;
                return;
            }
            var requiredTypePtr = (int*)(block + headerSize + typesDataSize);
            for (int i = 0; i < requiredComponentTypeIds.Length; i++) requiredTypePtr[i] = requiredComponentTypeIds[i];
            header->requiredComponentTypeIdCount = requiredComponentTypeIds.Length;
            header->requiredComponentTypeIds = (IntPtr)requiredTypePtr;
        }


        private static unsafe void WriteJobPayload<T>(byte* jobPtr, ref T job, bool jobBoxed, QueryBuilder query,
            int jobSize, Delegate fieldWriter) where T : struct
        {
            if (jobBoxed)
            {
                *(IntPtr*)jobPtr = GCHandle.ToIntPtr(GCHandle.Alloc(new ManagedJobBox<T> { Job = job, Query = query }, GCHandleType.Normal));
            }
            else if (fieldWriter != null)
            {
                ((NativeJobScheduler.JobFieldWriter<T>)fieldWriter)(jobPtr, ref job);
            }
            else
            {
                Unsafe.CopyBlockUnaligned(ref *jobPtr, ref Unsafe.As<T, byte>(ref job), (uint)jobSize);
            }
        }

        // Managed fallback（NativeDll 不可用时）
        /// <summary>
        /// Managed fallback：收集 chunks 到 ManagedChunkParallelJob 再 ManagedJobScheduler.ScheduleParallelFor。
        /// 纯 C# 路径，无 P/Invoke、无 ChunkJobCallbacks、无 ContextBlock。
        /// </summary>
        private static JobHandle ScheduleChunkManagedFallback<T>(ref T job, EntityManager entityManager,
            QueryBuilder query, ComponentType[]? writtenComponents, JobHandle dependsOn, World world)
            where T : struct, IJobChunk
        {
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            var allEnabledTypes = query.AllEnabled;
            var chunkArray = ChunkJobCollector.CollectMatchingChunks(entityManager, query, out var archetypes).ToArray();
            int chunkCount = chunkArray.Length;
            if (chunkCount == 0) return dependsOn;

            var parallelJob = new ManagedChunkParallelJob<T>
            {
                Job = job, Chunks = chunkArray, ChunkCount = chunkCount, AllEnabledTypes = allEnabledTypes, World = world, Query = query,
                PrecomputedMasks = query.HasStructuralEventFilter ? PrecomputeStructuralMasks(chunkArray, query) : null
            };
            var mhandle = JobScheduler.ScheduleParallelFor(ref parallelJob, chunkCount, innerBatchCount: 1, dependsOn);
            // 托管路径也需 TrackEntityJob：用于 Selective Wait（结构变更时只等影响的 archetype 的 job）
            TrackEntityJob(entityManager, mhandle, query.HasRelationshipFilter ? null : archetypes, writtenComponents);
            return mhandle;
        }

        /// <summary>托管调度 payload：直接在 ManagedWorker 上执行，无 P/Invoke 回调。实现 IJobParallelFor。</summary>
        internal unsafe struct ManagedChunkParallelJob<T> : IJobParallelFor where T : struct, IJobChunk
        {
            public T Job;
            public Chunk[] Chunks;
            public int ChunkCount;
            public ComponentType[]? AllEnabledTypes;
            public World World;
            public QueryBuilder Query;
            public ulong[][]? PrecomputedMasks;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Execute(int index)
            {
                if ((uint)index >= (uint)ChunkCount) return;
                var chunk = Chunks[index];
                if (chunk.EntityCount == 0) return;
                ChunkEnabledMask mask;
                if (PrecomputedMasks != null)
                {
                    mask = new ChunkEnabledMask(PrecomputedMasks[index], chunk.EntityCount);
                }
                else
                {
                    int words = (AllEnabledTypes?.Length > 0 || Query.HasRelationshipFilter) ? ChunkEnabledMask.GetWordCount(chunk.EntityCount) : 0;
                    Span<ulong> scratch = words <= 64 ? stackalloc ulong[words] : new ulong[words];
#pragma warning disable CS9080
                    mask = ComputeChunkMask(chunk, AllEnabledTypes, Query, scratch);
#pragma warning restore CS9080
                }
                if (!mask.HasMatches) return;
                // 绑定 job 所属 World：worker 线程内 SystemAPI.SendEvent/DefaultWorld 访问不串写到其他 World
                var prev = World.DefaultWorld;
                if (World != null) World.DefaultWorld = World;
                try
                {
                    Job.Execute(new ArchetypeChunk(chunk), mask);
                }
                finally
                {
                    World.DefaultWorld = prev;
                }
            }
        }

        // Run 路径（主线程同步执行）
        internal static unsafe void ExecuteOnQuery<T>(ref T job, EntityManager entityManager, QueryBuilder query)
            where T : struct, IJobChunk
        {
            using var queryLease = entityManager.EnterQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            var allEnabledTypes = query.AllEnabled;
            bool hasChunkFilters = query.HasSharedFilter || query.HasChangeFilter;
            bool hasEntityFilters = allEnabledTypes?.Length > 0 || query.HasRelationshipFilter || query.HasStructuralEventFilter;
            Span<ulong> scratch = stackalloc ulong[64];
            // 读令牌按调用借用一次：逐 Chunk 借用会在热路径上重复取令牌与校验。
            QueryReadState plainState = default;
            QueryReadState relationshipState = default;
            bool plainBorrowed = false;
            bool relationshipBorrowed = false;
            foreach (var archetype in entityManager.GetArchetypeQuery(query).MatchingArchetypesSnapshot)
            {
                QueryReadState readState;
                if (archetype.HasRelationships)
                {
                    if (!relationshipBorrowed)
                    {
                        relationshipState = new QueryReadState(entityManager, trackRelationships: true);
                        relationshipBorrowed = true;
                    }
                    readState = relationshipState;
                }
                else
                {
                    if (!plainBorrowed)
                    {
                        plainState = new QueryReadState(entityManager, trackRelationships: false);
                        plainBorrowed = true;
                    }
                    readState = plainState;
                }
                var chunks = archetype.ChunkSpan;
                for (int ci = 0; ci < chunks.Length; ci++)
                {
                    var chunk = chunks[ci];
                    if (chunk.EntityCount == 0) continue;
                    // job.Run(query) 同样必须应用 Shared / Changed 过滤
                    if (hasChunkFilters && !entityManager.MatchesChunk(query, chunk)) continue;
                    ChunkEnabledMask mask = ChunkEnabledMask.All(chunk.EntityCount);
                    if (hasEntityFilters)
                    {
                        int words = ChunkEnabledMask.GetWordCount(chunk.EntityCount);
                        // scratch 是调用方栈缓冲，仅在本次 ComputeChunkMask 调用内使用。
#pragma warning disable CS9080
                        mask = ComputeChunkMask(chunk, allEnabledTypes, query, words <= scratch.Length ? scratch : new ulong[words]);
#pragma warning restore CS9080
                    }
                    if (!mask.HasMatches) continue;
                    job.Execute(new ArchetypeChunk(chunk, readState), mask);
                }
            }
        }

        // Phase C：共享 mask 工具（单一真值来源）
        /// <summary>
        /// 关系条件与 Enabled 位图取交集；default 仅表示无过滤，空结果保留实际长度。
        /// </summary>
        internal static unsafe ChunkEnabledMask ComputeChunkMask(Chunk chunk, ComponentType[] allEnabledTypes, QueryBuilder query, Span<ulong> scratch)
            => QueryFilterMask.Compute(chunk, allEnabledTypes, query, scratch);

        internal static unsafe ComponentType[] ResolveEnabledTypes(ChunkContextHeader* header, Chunk chunk)
        {
            int count = header->allEnabledCount;
            if (count == 0) return Array.Empty<ComponentType>();
            int* hashes = (int*)header->queryAllEnabledTypes;
            var archTypes = chunk.Archetype.Types;
            var result = new ComponentType[count];
            for (int i = 0; i < count; i++)
            {
                int h = hashes[i];
                for (int k = 0; k < archTypes.Length; k++)
                {
                    if (archTypes[k].GetHashCode() == h) { result[i] = archTypes[k]; break; }
                }
            }
            return result;
        }

    }
}
