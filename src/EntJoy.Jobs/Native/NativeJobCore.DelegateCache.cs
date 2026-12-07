using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        // 委托缓存换代
        // 这些缓存持有指向某个具体模块导出的 thunk，换 DLL 后会命中旧指针 ⇒ 换代：清字典 + 自增代次，
        // 下游静态泛型缓存按代次惰性重建（闭泛型静态无法从外部枚举）。
        // 起始值 1：0 永远不是合法代次，于是"字段默认 0"能可靠表示"从未解析"，懒缓存不必另设哨兵。
        private static int _delegateCacheGeneration = 1;
        internal static int DelegateCacheGeneration => Volatile.Read(ref _delegateCacheGeneration);

        internal static void InvalidateDelegateCaches()
        {
            Interlocked.Increment(ref _delegateCacheGeneration);
        }

        // 委托缓存槽位：per (T, 工厂) 一组静态字段 + 代次校验，换代后惰性重建。
        // 并发换代时可能重复重建（最后写入者胜出，各实例都有效），代价只在换代瞬间。
        internal interface IDelegateCacheFactory<T> where T : struct
        {
            static abstract DelegateCache Create();
        }

        internal static class DelegateCacheSlot<T, TFactory>
            where T : struct
            where TFactory : struct, IDelegateCacheFactory<T>
        {
            private static DelegateCache _cache;
            private static int _gen = -1;

            public static DelegateCache Get()
            {
                int g = DelegateCacheGeneration;
                if (_gen != g) { _cache = TFactory.Create(); _gen = g; }
                return _cache;
            }
        }

        internal readonly struct JobFactory<T> : IDelegateCacheFactory<T> where T : struct, IJob
        {
            public static DelegateCache Create() => new(CreateJobCallback<T>());
        }

        internal readonly struct ForFactory<T> : IDelegateCacheFactory<T> where T : struct, IJobFor
        {
            public static DelegateCache Create() => new(CreateForCallback<T>());
        }

        internal readonly struct ParallelForBatchFactory<T> : IDelegateCacheFactory<T> where T : struct, IJobParallelForBatch
        {
            public static DelegateCache Create() => new(CreateParallelForBatchCallback<T>());
        }

        internal readonly struct AutoParallelFactory<T> : IDelegateCacheFactory<T> where T : struct, IJobParallelFor
        {
            public static DelegateCache Create() => new(CreateParallelForIndexCallback<T>());
        }

        internal static class JobDelegateCacheFor<T> where T : struct, IJob
        {
            public static DelegateCache Cache => DelegateCacheSlot<T, JobFactory<T>>.Get();
        }

        internal static class ForDelegateCacheFor<T> where T : struct, IJobFor
        {
            public static DelegateCache Cache => DelegateCacheSlot<T, ForFactory<T>>.Get();
        }

        internal static class ParallelForBatchDelegateCacheFor<T> where T : struct, IJobParallelForBatch
        {
            public static DelegateCache Cache => DelegateCacheSlot<T, ParallelForBatchFactory<T>>.Get();
        }

        /// <summary>
        /// 自动批处理回调（per 泛型 T 缓存一次）：T 实现 IJobParallelForBatch 时用批回调
        /// （一次 Execute(start,count)），否则逐元素 Execute(i)，减轻轻任务调度开销。
        /// </summary>
        private static class AutoParallelForCallback<T> where T : struct, IJobParallelFor
        {
            public static DelegateCache GetCache() => DelegateCacheSlot<T, AutoParallelFactory<T>>.Get();
        }

        internal static DelegateCache GetAutoParallelForCache<T>() where T : struct, IJobParallelFor
            => AutoParallelForCallback<T>.GetCache();
    }
}
