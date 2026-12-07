using System;
using System.Collections.Generic;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 显式批提交（对应 Unity JobHandle.ScheduleBatchedJobs 语义）：
    /// <code>using var batch = new BatchScope();
    /// batch.Add(ref job1);                        // 入队即快照（blittable 池拷贝）
    /// batch.Add(ref job2, dependsOn: h0);         // 依赖"已发布"句柄（批外或上批）
    /// batch.AddFor(ref forJob, 1024);
    /// batch.AddParallelFor(ref parJob, 8192, 0);
    /// var handles = batch.Submit();               // 发布：提交整批
    /// handles[i].Complete(); 或 batch.CompleteAll();</code>
    /// 语义：Job 字段 = 入队快照；引用内存（NativeArray/指针）= 活引用，批生命周期内主线程只读。
    /// </summary>
    public sealed unsafe class BatchScope : IDisposable
    {
        // 批内描述符 = native JobBatchDesc 布局（可直接 fixed 传单次 P/Invoke）
        private NativeJobCore.NativeJobBatchDesc[] _items = null!;
        private List<JobHandle>? _managedHandles;  // Managed 后端：Add 即调度存句柄（无延迟/无 desc）
        private IntPtr[]? _handleOut;   // Submit 的句柄回写缓冲区
        private List<NativeJobCore.RetainedNativeDependency>? _depLeases;
        private JobHandle[]? _handles;   // Submit 结果缓存（CompleteAll 复用）
        private int _count;
        private bool _ended;
        private JobHandle? _singleHandle;
        private bool _disposed;

        // Managed 后端（NativeDll 缺失的回退）：Add 立即泛型调度（值传递即快照），句柄留存。
        private bool IsManaged => !JobScheduler.IsNative;

        public BatchScope()
        {
            _items = new NativeJobCore.NativeJobBatchDesc[DefaultCapacity];
        }

        private const int DefaultCapacity = 64;

        public int Count => IsManaged ? (_managedHandles?.Count ?? 0) : _count;

        // 入队：IJob / IJobFor / IJobParallelFor（泛型约束 unmanaged = 编译期拒绝托管 job）
        // 注意：Debug 构建下 EntJoy.Collections 容器保持 blittable（DisposeSentinel 用静态表 + int 句柄，
        // 不嵌入 struct 字段），故含容器的 unmanaged job 在 Debug 下同样满足约束。

        private ContextSlab? _slab;

        public void Add<T>(ref T job, JobHandle dependsOn = default)
            where T : unmanaged, IJob
        {
            if (IsManaged)
            {
                EnsureWritable();
                _managedHandles ??= new List<JobHandle>();
                _managedHandles.Add(JobScheduler.Schedule(ref job, dependsOn));
                return;
            }
            EnsureWritable();
            var cache = NativeJobCore.JobDelegateCacheFor<T>.Cache;
            AddDesc(0, cache.FuncPtr, SlabAlloc(ref job), ContextSlab.CleanupPtr, dependsOn);
        }

        public void AddFor<T>(ref T job, int length, JobHandle dependsOn = default)
            where T : unmanaged, IJobFor
        {
            if (IsManaged)
            {
                EnsureWritable();
                _managedHandles ??= new List<JobHandle>();
                _managedHandles.Add(JobScheduler.ScheduleFor(ref job, length, dependsOn));
                return;
            }
            EnsureWritable();
            var cache = NativeJobCore.ForDelegateCacheFor<T>.Cache;
            AddDesc(1, cache.FuncPtr, SlabAlloc(ref job), ContextSlab.CleanupPtr,
                dependsOn, length: length);
        }

        public void AddParallelFor<T>(ref T job, int length, int innerBatchCount, JobHandle dependsOn = default)
            where T : unmanaged, IJobParallelFor
        {
            if (IsManaged)
            {
                EnsureWritable();
                _managedHandles ??= new List<JobHandle>();
                _managedHandles.Add(JobScheduler.ScheduleParallelFor(ref job, length, innerBatchCount, dependsOn));
                return;
            }
            EnsureWritable();
            var cache = NativeJobCore.GetAutoParallelForCache<T>();
            AddDesc(2, cache.FuncPtr, SlabAlloc(ref job), ContextSlab.CleanupPtr,
                dependsOn, length: length, batchSize: innerBatchCount);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private IntPtr SlabAlloc<T>(ref T job) where T : struct
        {
            _slab ??= new ContextSlab();
            return _slab.Alloc(ref job);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AddDesc(byte kind, IntPtr func, IntPtr ctx, IntPtr cleanup,
            in JobHandle dependsOn, int length = 0, int batchSize = 0)
        {
            if (_count == _items.Length)
                Array.Resize(ref _items, _items.Length * 2);

            IntPtr depPtr = IntPtr.Zero;
            if (dependsOn.IsNull) depPtr = IntPtr.Zero;
            else if (dependsOn._nativeHandle.IsValid)
            {
                var lease = new NativeJobCore.RetainedNativeDependency(dependsOn._nativeHandle);
                _depLeases ??= new List<NativeJobCore.RetainedNativeDependency>();
                _depLeases.Add(lease);
                depPtr = lease.Handle;
            }

            _items[_count] = new NativeJobCore.NativeJobBatchDesc
            {
                Kind = kind,
                Func = func,
                Context = ctx,
                Cleanup = cleanup,
                Dependency = depPtr,
                Length = length,
                BatchSize = batchSize
            };
            _count++;
        }

        // 发布 / 完成

        /// <summary>发布整批：单次 P/Invoke 提交全部 job（native 侧 defer 窗口 + 统一唤醒）。</summary>
        public JobHandle[] Submit()
        {
            if (_ended)
            {
                // 幂等：已提交则直接返回缓存句柄，不重复提交（误用只产生一次副作用）。
                if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
                return _handles ?? Array.Empty<JobHandle>();
            }

            JobScheduler.EnsureInitialized();            if (IsManaged)
            {
                // Managed 后端：Add 已立即调度（无延迟发布），Submit 仅收集返回句柄。
                _ended = true;
                _handles = _managedHandles?.ToArray() ?? Array.Empty<JobHandle>();
                _count = _handles.Length;
                return _handles;
            }
            _ended = true;
            var handles = new JobHandle[_count];
            if (_count == 0)
            {
                _handleOut = Array.Empty<IntPtr>();
                _handles = handles;
                return handles;
            }
            _handleOut = new IntPtr[_count];
            try
            {
                fixed (NativeJobCore.NativeJobBatchDesc* descPtr = _items)
                fixed (IntPtr* outPtr = _handleOut)
                {
                    NativeJobCore.JobSystem_ScheduleBatch(descPtr, _count, outPtr);
                }
                for (int i = 0; i < _count; i++)
                {
                    if (_handleOut[i] != IntPtr.Zero)
                    {
                        handles[i] = new JobHandle(new NativeJobHandle(_handleOut[i]));
                    }
                    else if (_items[i].Context != IntPtr.Zero)
                    {
                        // native 未接管该 job（部分失败/非法 descriptor）：此处兜底清理 context，
                        // 否则其所有权丢失 → 永不释放。
                        if (_items[i].Cleanup == ContextSlab.CleanupPtr)
                            ContextSlab.ReleaseBlock(_items[i].Context);
                        else
                            NativeJobCore.Cleanup(_items[i].Context);
                    }
                }
            }
            finally
            {
                // native Schedule 内部已对依赖 Acquire；此处释放 C# 侧 retain（防依赖句柄提前释放）
                if (_depLeases != null)
                {
                    foreach (var lease in _depLeases) lease.Dispose();
                    _depLeases.Clear();
                }
            }
            _handles = handles;
            return handles;
        }

        // 打包快速路径的适用条件：描述符无依赖且只产生一个 tile。
        private bool AllPackable()
        {
            for (int i = 0; i < _count; i++)
            {
                var d = _items[i];
                if (d.Dependency != IntPtr.Zero) return false;
                if (d.Kind == 0 || d.Kind == 1) continue;
                if (d.Kind == 2 && d.BatchSize > 0 && d.Length > 0 && d.Length <= d.BatchSize) continue;
                return false;
            }
            return true;
        }

        /// <summary>
        /// 整批只返回一个句柄：只关心“全部完成”的调用方用它省掉逐作业状态。
        /// 条件（单 tile、无依赖、原生可用）不满足时退回 <see cref="Submit"/> 后合并。
        /// </summary>
        public unsafe JobHandle SubmitSingleHandle()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
            if (IsManaged) return JobHandle.CombineDependencies(Submit());
            if (_singleHandle != null) return _singleHandle.Value;
            if (_ended) throw new InvalidOperationException("BatchScope already submitted.");

            JobScheduler.EnsureInitialized();
            if (_count > 0 && NativeJobCore.SupportsScheduleBatchSingle && AllPackable())
            {
                IntPtr handle = IntPtr.Zero;
                bool took = false;
                fixed (NativeJobCore.NativeJobBatchDesc* descs = _items)
                {
                    took = NativeJobCore.TryScheduleBatchSingle(descs, _count, out handle);
                }
                if (took)
                {
                    _ended = true;
                    _handles = null;
                    _singleHandle = new JobHandle(new NativeJobHandle(handle));
                    return _singleHandle.Value;
                }
            }
            return JobHandle.CombineDependencies(Submit());
        }

        /// <summary>等待整批完成；未提交（未 Submit）时先提交。</summary>
        public void CompleteAll()
        {
            if (_singleHandle != null)
            {
                _singleHandle.Value.Complete();
                return;
            }
            JobHandle[] handles = _ended ? GetSubmittedHandles() : Submit();
            foreach (var h in handles)
            {
                // 无条件 Complete：JobHandle.Complete() 本身后端无关，空句柄是 no-op。按 `h._nativeHandle.IsValid`
                // 守卫会漏掉 Managed 回退后端（NativeDll 缺失/ABI 不匹配时 _nativeHandle 恒为空），调用方随后
                // Dispose/读容器就与仍在运行的 worker 竞争（UAF 窗口）。
                h.Complete();
            }
        }

        private JobHandle[] GetSubmittedHandles()
        {
            return _handles ?? Array.Empty<JobHandle>();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void EnsureWritable()
        {
            if (_ended) throw new InvalidOperationException("BatchScope already ended.");
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _slab?.Dispose();
            if (!_ended)
            {
                // 未提交即销毁：回收已入队 job 的 native context（提交后 context 归 C++ 所有，不能重复清理）
                for (int i = 0; i < _count; i++)
                {
                    if (_items[i].Context != IntPtr.Zero)
                    {
                        if (_items[i].Cleanup == ContextSlab.CleanupPtr)
                            ContextSlab.ReleaseBlock(_items[i].Context);
                        else
                            NativeJobCore.Cleanup(_items[i].Context);
                    }
                }
                if (_depLeases != null)
                {
                    foreach (var lease in _depLeases) lease.Dispose();
                    _depLeases.Clear();
                }
            }
            _items = Array.Empty<NativeJobCore.NativeJobBatchDesc>();
            _handles = null;
            _managedHandles = null;
        }
    }
}
