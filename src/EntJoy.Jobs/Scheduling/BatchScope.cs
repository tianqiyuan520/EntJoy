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
    /// 线程契约：一个批归创建它的线程独占（Add/Submit/CompleteAll/Dispose 都校验线程），批内不切换后端。
    /// 未 Submit 就 Dispose：托管后端的 Add 已即时调度，Dispose 会等这些作业结束再返回；
    /// 原生后端的 context 仍归本批，逐块归还。
    /// </summary>
    public sealed unsafe class BatchScope : IDisposable
    {
        // 批内描述符 = native JobBatchDesc 布局（可直接 fixed 传单次 P/Invoke）
        private NativeJobCore.NativeJobBatchDesc[] _items = null!;
        private List<JobHandle>? _immediateHandles;  // 托管后端：Add 即调度存句柄（无延迟/无 desc）
        private IntPtr[]? _handleOut;   // Submit 的句柄回写缓冲区
        private List<NativeJobCore.RetainedNativeDependency>? _depLeases;
        private JobHandle[]? _handles;   // Submit 结果缓存（CompleteAll 复用）
        private int _count;
        private bool _sealed;               // 已发布：禁止继续 Add；未发布时才允许回滚 context
        private bool _ownershipTransferred; // native 已接管 context 所有权，Dispose 不再回收
        private JobHandle? _singleHandle;
        private bool _disposed;
        // 提交失败后整批已回滚：再提交只能显式失败，不能返回"0 个作业"的假成功。
        private bool _abandoned;

        // 后端在构造期冻结：批内混用两个后端会让已提交的句柄无人等待。
        private readonly bool _native;
        private readonly int _ownerThreadId;

        public BatchScope()
        {
            // 构造即定后端：之后的 Add/Submit 全部按同一后端执行，不再受首次提交时的自动初始化影响。
            JobScheduler.EnsureInitialized();
            _native = JobScheduler.IsNative;
            _ownerThreadId = Environment.CurrentManagedThreadId;
            _items = new NativeJobCore.NativeJobBatchDesc[DefaultCapacity];
        }

        private const int DefaultCapacity = 64;

        public int Count => _native ? _count : (_immediateHandles?.Count ?? 0);

        private ContextSlab? _slab;

        // 入队：IJob / IJobFor / IJobParallelFor（泛型约束 unmanaged = 编译期拒绝托管 job）
        // 注意：Debug 构建下 EntJoy.Collections 容器保持 blittable（DisposeSentinel 用静态表 + int 句柄，
        // 不嵌入 struct 字段），故含容器的 unmanaged job 在 Debug 下同样满足约束。

        public void Add<T>(ref T job, JobHandle dependsOn = default)
            where T : unmanaged, IJob
        {
            EnsureWritable();
            if (!_native)
            {
                _immediateHandles ??= new List<JobHandle>();
                _immediateHandles.Add(JobScheduler.Schedule(ref job, dependsOn));
                return;
            }
            var cache = NativeJobCore.JobDelegateCacheFor<T>.Cache;
            AddNativeDesc(0, cache.FuncPtr, ref job, dependsOn);
        }

        public void AddFor<T>(ref T job, int length, JobHandle dependsOn = default)
            where T : unmanaged, IJobFor
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            EnsureWritable();
            if (!_native)
            {
                _immediateHandles ??= new List<JobHandle>();
                _immediateHandles.Add(JobScheduler.ScheduleFor(ref job, length, dependsOn));
                return;
            }
            var cache = NativeJobCore.ForDelegateCacheFor<T>.Cache;
            AddNativeDesc(1, cache.FuncPtr, ref job, dependsOn, length: length);
        }

        public void AddParallelFor<T>(ref T job, int length, int innerBatchCount, JobHandle dependsOn = default)
            where T : unmanaged, IJobParallelFor
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (innerBatchCount == int.MinValue) throw new ArgumentOutOfRangeException(nameof(innerBatchCount));
            EnsureWritable();
            if (!_native)
            {
                _immediateHandles ??= new List<JobHandle>();
                _immediateHandles.Add(JobScheduler.ScheduleParallelFor(ref job, length, innerBatchCount, dependsOn));
                return;
            }
            var cache = NativeJobCore.GetAutoParallelForCache<T>();
            AddNativeDesc(2, cache.FuncPtr, ref job, dependsOn, length: length, batchSize: innerBatchCount);
        }

        // 入队的事务边界：容器的预留与回收按"先登记尺寸、后分配块、依赖解析失败即回滚"的顺序，
        // 任何一步抛异常都不留下既不属于描述符、也不属于调用方的块。
        private void AddNativeDesc<T>(byte kind, IntPtr func, ref T job, JobHandle dependsOn,
            int length = 0, int batchSize = 0) where T : struct
        {
            if (_count == _items.Length) Array.Resize(ref _items, _items.Length * 2);

            _slab ??= new ContextSlab();
            IntPtr ctx = _slab.Alloc(ref job);
            IntPtr depPtr;
            try
            {
                depPtr = RetainDependency(dependsOn);
            }
            catch
            {
                ContextSlab.ReleaseBlock(ctx);
                throw;
            }

            _items[_count] = new NativeJobCore.NativeJobBatchDesc
            {
                Kind = kind,
                Func = func,
                Context = ctx,
                Cleanup = ContextSlab.CleanupPtr,
                Dependency = depPtr,
                Length = length,
                BatchSize = batchSize
            };
            _count++;
        }

        // 依赖句柄的 retain 先于分配块执行；句柄失效在这里显式抛，不留孤儿块。
        private IntPtr RetainDependency(in JobHandle dependsOn)
        {
            if (!dependsOn.HasNativeHandle && !dependsOn.HasManagedHandle) return IntPtr.Zero;
            if (dependsOn.HasManagedHandle)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
            // 失效的 native 句柄必须由 RetainedNativeDependency 显式拒绝，不能当作无依赖。
            var lease = new NativeJobCore.RetainedNativeDependency(dependsOn._nativeHandle);
            _depLeases ??= new List<NativeJobCore.RetainedNativeDependency>();
            _depLeases.Add(lease);
            return lease.Handle;
        }

        // 发布 / 完成

        /// <summary>发布整批：单次 P/Invoke 提交全部 job（native 侧 defer 窗口 + 统一唤醒）。</summary>
        public JobHandle[] Submit()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
            // 线程契约先于任何幂等返回：封批后的跨线程 Submit 也必须被拒绝，不能返回缓存句柄。
            EnsureOwner();
            if (_abandoned) throw new InvalidOperationException("Batch was rolled back after a failed submit; create a new BatchScope.");
            if (_sealed)
            {
                // 幂等：已提交则直接返回缓存句柄，不重复提交（误用只产生一次副作用）。
                if (_singleHandle != null)
                    throw new InvalidOperationException("BatchScope was submitted with SubmitSingleHandle(); use that handle or CompleteAll().");
                return _handles ?? Array.Empty<JobHandle>();
            }

            if (!_native)
            {
                // 后端在构造期冻结：Add 已立即调度（无延迟发布），Submit 仅收集返回句柄。
                _sealed = true;
                _handles = _immediateHandles?.ToArray() ?? Array.Empty<JobHandle>();
                // 托管后端的 context 计数与描述符表无关：_count 只统计 native 描述符，这里不能改写。
                return _handles;
            }
            _sealed = true;
            var handles = new JobHandle[_count];
            if (_count == 0)
            {
                _handleOut = Array.Empty<IntPtr>();
                _handles = handles;
                return handles;
            }
            _handleOut = new IntPtr[_count];
            int submitted;
            try
            {
                fixed (NativeJobCore.NativeJobBatchDesc* descPtr = _items)
                fixed (IntPtr* outPtr = _handleOut)
                {
                    submitted = NativeJobCore.JobSystem_ScheduleBatch(descPtr, _count, outPtr);
                }
            }
            catch
            {
                // 提交未生效：context 仍归本批所有，就地回滚，避免整块 slab 因为没人归还而永不释放。
                // 同时退回未发布状态：否则后续 Submit 会走幂等分支返回空数组，调用方以为整批已提交。
                ReleaseOwnedContexts(_count);
                _count = 0;
                _abandoned = true;
                throw;
            }
            finally
            {
                // native Schedule 内部已对依赖 Acquire；此处释放 C# 侧 retain（防依赖句柄提前释放）
                ReleaseDependencyLeases();
            }

            if (submitted != _count)
            {
                // 部分/全部拒绝：native 返回的是实际成功提交数。已提交项等待完成后再抛，
                // 未提交项回收 context；整批按失败处理，避免调用方把 default 句柄当成正常作业。
                // 先收敛所有权状态：后续逐项等待/回收即便抛错，Dispose 也不会再次归还已由 native 接管的 context。
                int total = _count;
                var items = _items;
                var handleOut = _handleOut;
                _ownershipTransferred = true;
                _count = 0;
                _abandoned = true;
                _handles = Array.Empty<JobHandle>();
                Exception firstFailure = null;
                int accepted = 0;
                for (int i = 0; i < total; i++)
                {
                    if (handleOut[i] != IntPtr.Zero)
                    {
                        accepted++;
                        try
                        {
                            var acceptedHandle = new JobHandle(new NativeJobHandle(handleOut[i]));
                            acceptedHandle.Complete();
                        }
                        catch (Exception failure) { firstFailure ??= failure; }
                    }
                    else
                    {
                        try { ReleaseOwnedContext(items[i]); }
                        catch (Exception failure) { firstFailure ??= failure; }
                    }
                }
                var partial = new InvalidOperationException(
                    $"BatchScope submission was rejected partially: {accepted}/{total} job(s) accepted.");
                if (firstFailure != null)
                    throw new AggregateException("One or more jobs in the partially submitted batch failed.", firstFailure, partial);
                throw partial;
            }

            // 走到这里才表示 native 接管了 context：此前任何路径仍由 Dispose 回收。
            _ownershipTransferred = true;
            for (int i = 0; i < _count; i++)
            {
                if (_handleOut[i] != IntPtr.Zero)
                {
                    handles[i] = new JobHandle(new NativeJobHandle(_handleOut[i]));
                }
                else
                {
                    // native 未接管该 job（部分失败/非法 descriptor）：此处兜底清理 context，
                    // 否则其所有权丢失 → 永不释放。
                    ReleaseOwnedContext(_items[i]);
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
        public JobHandle SubmitSingleHandle()
        {
            EnsureOwner();
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
            if (!_native)
            {
                if (_singleHandle != null) return _singleHandle.Value;
                _singleHandle = JobHandle.CombineDependencies(Submit());
                return _singleHandle.Value;
            }
            if (_singleHandle != null) return _singleHandle.Value;
            if (_sealed) throw new InvalidOperationException("BatchScope already submitted.");

            _sealed = true;
            if (_count > 0 && NativeJobCore.SupportsScheduleBatchSingle && AllPackable())
            {
                IntPtr handle = IntPtr.Zero;
                bool took;
                fixed (NativeJobCore.NativeJobBatchDesc* descs = _items)
                {
                    try
                    {
                        took = NativeJobCore.TryScheduleBatchSingle(descs, _count, out handle);
                    }
                    catch
                    {
                        ReleaseOwnedContexts(_count);
                        _count = 0;
                        // 与 Submit 的失败语义一致：整批已回滚，后续提交/完成必须显式失败。
                        _abandoned = true;
                        throw;
                    }
                }
                if (took)
                {
                    _ownershipTransferred = true;
                    _handles = null;
                    _singleHandle = new JobHandle(new NativeJobHandle(handle));
                    return _singleHandle.Value;
                }
            }
            _sealed = false;
            _singleHandle = JobHandle.CombineDependencies(Submit());
            return _singleHandle.Value;
        }

        /// <summary>等待整批完成；未提交（未 Submit）时先提交。</summary>
        public void CompleteAll()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
            EnsureOwner();
            if (_singleHandle != null)
            {
                _singleHandle.Value.Complete();
                return;
            }
            if (_abandoned) throw new InvalidOperationException("Batch was rolled back after a failed submit; nothing to complete.");
            JobHandle[] handles = _sealed ? GetSubmittedHandles() : Submit();
            List<Exception>? failures = null;
            foreach (var h in handles)
            {
                // 无条件 Complete：JobHandle.Complete() 本身后端无关，空句柄是 no-op。按 `h._nativeHandle.IsValid`
                // 守卫会漏掉 Managed 回退后端（NativeDll 缺失/ABI 不匹配时 _nativeHandle 恒为空），调用方随后
                // Dispose/读容器就与仍在运行的 worker 竞争（UAF 窗口）。
                try { h.Complete(); }
                catch (Exception failure) { (failures ??= new List<Exception>()).Add(failure); }
            }
            if (failures == null) return;
            if (failures.Count == 1) throw failures[0];
            throw new AggregateException("One or more jobs in the batch failed.", failures);
        }

        private JobHandle[] GetSubmittedHandles()
        {
            return _handles ?? Array.Empty<JobHandle>();
        }

        private void EnsureWritable()
        {
            if (_sealed) throw new InvalidOperationException("BatchScope already ended.");
            if (_disposed) throw new ObjectDisposedException(nameof(BatchScope));
            EnsureOwner();
        }

        // 一个批归创建它的线程独占：跨线程 Add 会同时改写描述符表、slab 游标与依赖租约。
        private void EnsureOwner()
        {
            if (Environment.CurrentManagedThreadId != _ownerThreadId)
                throw new InvalidOperationException(
                    "BatchScope must be used from the thread that created it (Add/Submit/CompleteAll/Dispose).");
        }

        // 单个 context 的回收按描述符登记的 cleanup 类型分派；这是"谁分配谁释放"的唯一判断点。
        private static void ReleaseOwnedContext(in NativeJobCore.NativeJobBatchDesc desc)
        {
            if (desc.Context == IntPtr.Zero) return;
            if (desc.Cleanup == ContextSlab.CleanupPtr) ContextSlab.ReleaseBlock(desc.Context);
            else NativeJobCore.Cleanup(desc.Context);
        }

        private void ReleaseOwnedContexts(int count)
        {
            for (int i = 0; i < count; i++) ReleaseOwnedContext(_items[i]);
            Array.Clear(_items, 0, count);
        }

        private void ReleaseDependencyLeases()
        {
            if (_depLeases == null) return;
            foreach (var lease in _depLeases) lease.Dispose();
            _depLeases.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            bool owner = Environment.CurrentManagedThreadId == _ownerThreadId;
            Exception? firstFailure = _abandoned
                ? new InvalidOperationException("Batch was rolled back after a failed submit; this scope holds no jobs.")
                : null;
            try
            {
                if (!_native && !_sealed && _immediateHandles != null)
                {
                    // 托管后端在 Add 时就已经调度；未 Submit 就被销毁时没有任何人拿到这些句柄，
                    // 必须先等它们结束，否则调用方随后释放容器会与仍在运行的 job 撞上。
                    // Complete() 会协作认领在飞作业（纯自旋在单 worker 机器上会自锁），
                    // 逐个收集异常：一个作业失败不能让其余作业失去等待者。
                    for (int i = 0; i < _immediateHandles.Count; i++)
                    {
                        var handle = _immediateHandles[i];
                        try { handle.Complete(); }
                        catch (Exception failure) { firstFailure ??= failure; }
                    }
                    _immediateHandles.Clear();
                }
            }
            finally
            {
                _slab?.Dispose();
                if (_native && !_ownershipTransferred)
                {
                    // 未提交（或提交失败）即销毁：context 仍归本批所有，必须逐块归还，否则整块 slab 永不释放。
                    ReleaseOwnedContexts(_count);
                    _count = 0;
                    ReleaseDependencyLeases();
                }
                _items = Array.Empty<NativeJobCore.NativeJobBatchDesc>();
                _handles = null;
                _singleHandle = null;
                _immediateHandles = null;
            }

            // 线程契约违反不阻止资源回收：块已经还回，异常留给调用方。
            if (!owner)
                throw new InvalidOperationException(
                    "BatchScope must be disposed from the thread that created it (Add/Submit/CompleteAll/Dispose).");
            if (firstFailure != null) throw firstFailure;
        }
    }
}
