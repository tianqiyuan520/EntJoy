using EntJoy.JobSystem;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;

namespace EntJoy.ECS.JobSystem
{
    /// <summary>
    /// 托管回调层：C++ worker 反向 P/Invoke 进入托管侧的入口。
    /// 每 job 类型 T 缓存一个区间回调 thunk；执行期解析 job 与 chunk 并调用用户 Execute。
    /// Mask 计算委托给共享工具 <see cref="ChunkJobScheduler.ComputeChunkMask"/>（单一真值来源）。
    /// </summary>
    public static unsafe class ChunkJobCallbacks
    {
        internal static class ChunkRangeDelegateCacheFor<T> where T : struct, IJobChunk
        {
            public static readonly NativeJobCore.DelegateCache Cache = new(CreateChunkRangeCallback<T>());
        }

        [SkipLocalsInit]
        internal unsafe static ChunkRangeJobFuncDelegate CreateChunkRangeCallback<T>() where T : struct, IJobChunk
        {
            return (IntPtr ctx, ChunkJobData* chunks, int startIndex, int count) =>
            {
                NativeJobCore.EnterJobExecution();
                NativeJobCore.RegisterCurrentBatchJobName(typeof(T).Name);
                // 并行写冲突检测按 ctx 分组：同一 job 的 chunk range 共享同一个 context block。
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    var header = (ChunkContextHeader*)ctx;
                    ref var job = ref ResolveJob<T>(ctx, header);
                    var query = header->jobIsBoxed != 0 ? GetJobBox<T>(ctx, header).Query : default;
                    if (!ChunkJobScheduler.ChunkArrayTable.TryGetValue(ctx, out var chunkTable)) return;
                    ChunkJobScheduler.ManagedChunkMaskTable.TryGetValue(ctx, out var precomputedMasks);
                    // 绑定 job 所属 World：worker 线程上的 SystemAPI.SendEvent/DefaultWorld 不应串写到其它 World。
                    bool hasWorld = header->eventWorldHandle != IntPtr.Zero;
                    var prevWorld = World.DefaultWorld;
                    if (hasWorld) World.DefaultWorld = (World)GCHandle.FromIntPtr(header->eventWorldHandle).Target;
                    try
                    {
                        RunChunkRange(chunks, chunkTable, startIndex, count, ref job, header, query, precomputedMasks);
                    }
                    finally
                    {
                        if (hasWorld) World.DefaultWorld = prevWorld;
                    }
                }
                catch (Exception exception)
                {
                    NativeJobCore.RecordJobException(NativeJobCore.CurrentBatchId, exception);
                }
                finally
                {
                    NativeJobCore.ExitJobExecution();
                    // 读写声明按 job（context block）计：一个 job 会被切成多段并发派发，
                    // 逐段释放会让另一段仍在写时被认定"无人写"。释放点在 ChunkCleanup。
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        // 逐块求启用位掩码后执行作业；掩码缓冲优先用调用方给的栈空间，超出才分配。
        private static unsafe void RunChunkRange<T>(ChunkJobData* chunks, Chunk[] chunkTable, int startIndex, int count,
            ref T job, ChunkContextHeader* header, QueryBuilder query, ulong[][] precomputedMasks) where T : struct, IJobChunk
        {
            int end = startIndex + count;
            Span<ulong> scratch = stackalloc ulong[64];
            for (int index = startIndex; index < end; index++)
            {
                var cd = chunks + index;
                var chunk = chunkTable[cd->chunkHandle.ToInt32()];
                if (chunk.MemoryBlock == nint.Zero) continue;
                ChunkEnabledMask mask;
                if (precomputedMasks != null)
                {
                    mask = new ChunkEnabledMask(precomputedMasks[cd->chunkHandle.ToInt32()], chunk.EntityCount);
                }
                else
                {
                    var enabledTypes = ChunkJobScheduler.ResolveEnabledTypes(header, chunk);
                    int words = (enabledTypes.Length > 0 || query.HasRelationshipFilter) ? ChunkEnabledMask.GetWordCount(chunk.EntityCount) : 0;
#pragma warning disable CS9080
                    mask = ChunkJobScheduler.ComputeChunkMask(chunk, enabledTypes, query, words <= scratch.Length ? scratch : new ulong[words]);
#pragma warning restore CS9080
                }
                if (!mask.HasMatches) continue;
                job.Execute(new ArchetypeChunk(chunk), mask);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe static ref T ResolveJob<T>(IntPtr ctx, ChunkContextHeader* header) where T : struct
        {
            if (header->jobIsBoxed != 0)
                return ref GetBoxedJobFromContext<T>(ctx, header);
            return ref ResolveJobFromContext<T>(ctx, out _);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe static ref T GetBoxedJobFromContext<T>(IntPtr ctx, ChunkContextHeader* header) where T : struct
            => ref GetJobBox<T>(ctx, header).Job;

        private unsafe static ManagedJobBox<T> GetJobBox<T>(IntPtr ctx, ChunkContextHeader* header) where T : struct
        {
            byte* jobPtr = (byte*)ctx + NativeChunkJobs.JobPayloadOffset(header);

            return (ManagedJobBox<T>)GCHandle.FromIntPtr(*(IntPtr*)jobPtr).Target;
        }

        /// <summary>从 context block 解析裸字节 job 引用。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe static ref T ResolveJobFromContext<T>(IntPtr ctx, out ChunkContextHeader* header) where T : struct
        {
            header = (ChunkContextHeader*)ctx;
            byte* jobPtr = (byte*)ctx + NativeChunkJobs.JobPayloadOffset(header);

            return ref Unsafe.AsRef<T>(jobPtr);
        }
    }
}
