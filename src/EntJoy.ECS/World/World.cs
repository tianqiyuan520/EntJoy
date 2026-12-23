using EntJoy.Collections;
using EntJoy.JobSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace EntJoy.ECS
{
    public partial class World : IDisposable
    {
        private static readonly object _defaultLock = new();
        [ThreadStatic] private static World _defaultWorld;   // 每线程独立：双 SystemRunner 并行不互踩
        // 进程内所有存活 World：TempAllocator.Reset 释放的是全进程 Temp，
        // 只等"调用线程的默认 World"会让别的 World 的在飞 job 写到已释放内存。
        private static readonly List<WeakReference<World>> _liveWorlds = new();
        private static readonly List<World> s_jobDrainWorlds = new();
        public static World DefaultWorld
        {
            get => _defaultWorld;
            set => _defaultWorld = value;
        }

        public string Name { get; private set; }
        public long CurrentFrame { get; set; }
        public StringTable Strings => _entityManager.Strings;
        public EntityManager _entityManager;
        public ref EntityManager EntityManager => ref _entityManager;

        private DeferredCommandBuffer _deferredBuffer;
        private bool _playingDeferred;

        /// <summary>
        /// 开启延迟作用域：作用域内的结构变更写入命令队列，离开作用域时统一回放。
        /// 用 <c>using</c> 保证 Dispose 一定执行；嵌套时只有最外层回放。
        /// </summary>
        public DeferredScope BeginDeferred()
        {
            _entityManager.CheckDisposed();
            if (_playingDeferred) throw new InvalidOperationException("Cannot begin a deferred scope during playback.");
            var scope = new DeferredScope(this);
            _deferredBuffer ??= new DeferredCommandBuffer();
            _entityManager.EnterDeferred(_deferredBuffer);
            return scope;
        }

        internal void EndDeferred()
        {
            if (!_entityManager.ExitDeferred()) return;
            var buffer = _deferredBuffer;
            if (buffer.CommandCount == 0) return;
            _playingDeferred = true;
            try
            {
                buffer.Playback(_entityManager);
            }
            catch
            {
                // 回放被拒或中途失败：把尚未回放的命令整批丢弃，不能留到下一个作用域在无关帧结算。
                // 已经生效的命令不会回滚（ECB 不是事务），这是丢弃的边界。
                buffer.DiscardPending();
                throw;
            }
            finally { _playingDeferred = false; }
        }

        private volatile bool _disposed;

        private static void RegisterLiveWorld(World world)
        {
            lock (_defaultLock)
            {
                _liveWorlds.RemoveAll(w => !w.TryGetTarget(out _));
                _liveWorlds.Add(new WeakReference<World>(world));
            }
        }

        private static void UnregisterLiveWorld(World world)
        {
            lock (_defaultLock)
            {
                for (int i = _liveWorlds.Count - 1; i >= 0; i--)
                {
                    if (!_liveWorlds[i].TryGetTarget(out var target) || ReferenceEquals(target, world))
                        _liveWorlds.RemoveAt(i);
                }
            }
        }

        /// <summary>完成全部存活 World 的在飞 job（TempAllocator 释放前调用）。</summary>
        private static ExceptionDispatchInfo? CompleteAllLiveWorldsJobs()
        {
            // TempAllocator 串行执行回收。快照在等待期间持有 World，完成后清空并复用。
            var snapshot = s_jobDrainWorlds;
            try
            {
                lock (_defaultLock)
                {
                    _liveWorlds.RemoveAll(w => !w.TryGetTarget(out _));
                    foreach (var reference in _liveWorlds)
                        if (reference.TryGetTarget(out var world)) snapshot.Add(world);
                }
                ExceptionDispatchInfo? firstFailure = null;
                List<Exception>? failures = null;
                // A job in a later World can submit work into a World already visited.
                bool pending;
                do
                {
                    foreach (var world in snapshot)
                    {
                        var failure = world._entityManager.DrainActiveJobs();
                        if (failure == null) continue;
                        if (firstFailure == null) firstFailure = failure;
                        else (failures ??= new List<Exception> { firstFailure.SourceException }).Add(failure.SourceException);
                    }

                    pending = false;
                    foreach (var world in snapshot)
                        pending |= !world._entityManager.JobTrackingIsIdle;
                } while (pending);
                return failures == null ? firstFailure : ExceptionDispatchInfo.Capture(new AggregateException(failures));
            }
            finally { snapshot.Clear(); }
        }

        // Event Channel
        private readonly object _eventStreamsGate = new();
        private volatile ConcurrentDictionary<Type, IEventStream>? _eventStreams;

        static World()
        {
            TempAllocator.DrainJobsBeforeReset = CompleteAllLiveWorldsJobs;
            TempAllocator.OnAfterReset ??= NativeJobScheduler.FlushRecordedExceptions;
        }

        public World(string worldName = "Default", bool threadSafe = true)
        {
            Name = worldName;
            _entityManager = new EntityManager(threadSafe);
            RegisterLiveWorld(this);

            DefaultWorld ??= this;
        }

        public EntityQuery CreateEntityQuery(QueryBuilder builder) => new EntityQuery(this, builder);

        /// <summary>获取（或创建）共享查询：相同规则返回同一实例，跨调用复用匹配集合。
        /// 刷新是惰性的（访问时做版本检查），实例由 World 持有并在 Dispose 时释放。</summary>
        public EntityQuery GetOrCreateEntityQuery(QueryBuilder builder)
            => _entityManager.GetOrCreateEntityQuery(builder);

        /// <summary>当前注册的共享查询数量（诊断用）。</summary>
        public int QueryCacheCount => _entityManager.QueryCacheCount;

        /// <summary>批量创建：一次原型查找、一次等待在飞 Job、一次返回。</summary>
        public Entity[] CreateEntities(int count, params ComponentType[] types)
            => _entityManager.CreateEntities(count, types);

        /// <summary>生成内存分析报告（原生分配/释放/泄漏、Chunk 数、碎片率、slab 占用）。</summary>
        public MemoryReport GetMemoryReport(float thinThresholdPercent = 30f)
            => _entityManager.GetMemoryReport(thinThresholdPercent);

        /// <summary>从 Prefab 模板实体复制创建实例（对齐 Unity Instantiate）。</summary>
        public Entity[] SpawnFrom(Entity prefabEntity, int count)
            => _entityManager.SpawnFrom(prefabEntity, count);

        /// <summary>复制指定实体集合，并重映射集合内部的关系 Target。</summary>
        public Entity[] CloneEntities(ReadOnlySpan<Entity> sources) => _entityManager.CloneEntities(sources);

        /// <summary>打印单个实体的所有组件字段值（用组件元数据，非反射）。</summary>
        public string DumpEntity(Entity entity) => _entityManager.DumpEntity(entity);

        /// <summary>打印指定组件签名 Archetype 的所有实体。</summary>
        public string DumpArchetype(params ComponentType[] types) => _entityManager.DumpArchetype(types);

        /// <summary>打印所有 Archetype 概览。</summary>
        public string DumpWorld() => _entityManager.DumpWorld();

        /// <summary>等待已登记作业后保存支持的组件值及布局标识。</summary>
        public WorldSnapshot TakeSnapshot() => _entityManager.TakeSnapshot();

        /// <summary>在临时状态装载并校验完整快照，再切换当前存储。</summary>
        public void Restore(WorldSnapshot snapshot)
        {
            _entityManager.Restore(snapshot);
        }

        /// <summary>实体级查询选择器（双组件），支持链式附加过滤条件（WithRelationship/WithEnabled）。</summary>
        /// <example>
        /// <code>
        /// foreach (var r in world.Query&lt;Position, Velocity&gt;().WithRelationship&lt;ChildOf&gt;(parent))
        /// {
        /// ref var pos = ref r.Comp0; // Position
        /// }
        /// </code>
        /// </example>
        public QuerySelection<T0, T1> Query<T0, T1>() where T0 : struct where T1 : struct
            => new QuerySelection<T0, T1>(_entityManager, new QueryBuilder().WithAll<T0, T1>());

        /// <summary>实体级查询（复用已构建的 <see cref="QueryBuilder"/>，避免热路径分配）。</summary>
        public QuerySelection<T0, T1> Query<T0, T1>(QueryBuilder builder) where T0 : struct where T1 : struct
            => new QuerySelection<T0, T1>(_entityManager, builder.WithAll<T0, T1>());

        /// <summary>单组件查询选择器，支持链式附加过滤条件。</summary>
        /// <example>
        /// <code>
        /// foreach (var result in world.Query&lt;Position&gt;().WithEnabled&lt;ActiveComponent&gt;())
        /// {
        /// // 只处理启用 ActiveComponent 的实体
        /// }
        /// </code>
        /// </example>
        public QuerySelection<T0> Query<T0>() where T0 : struct
            => new QuerySelection<T0>(_entityManager, new QueryBuilder().WithAll<T0>());

        /// <summary>单组件查询（复用已构建的 <see cref="QueryBuilder"/>，避免热路径分配）。</summary>
        public QuerySelection<T0> Query<T0>(QueryBuilder builder) where T0 : struct
            => new QuerySelection<T0>(_entityManager, builder.WithAll<T0>());

        /// <summary>Chunk 级查询：一元组件。</summary>
        public ChunkEnumerable<T0> QueryChunks<T0>() where T0 : struct
        {
            var builder = new QueryBuilder().WithAll<T0>();
            return new ChunkEnumerable<T0>(_entityManager.GetArchetypeQuery(builder), builder);
        }

        /// <summary>复用已解析查询的一元 Chunk 级遍历。</summary>
        public ChunkEnumerable<T0> QueryChunks<T0>(EntityQuery query) where T0 : struct
            => new ChunkEnumerable<T0>(query, query.CaptureRules());

        /// <summary>Chunk 级查询（chunk 遍历面，等价原 SystemAPI.QueryChunks）。</summary>
        public ChunkEnumerable<T0, T1> QueryChunks<T0, T1>() where T0 : struct where T1 : struct
        {
            var builder = new QueryBuilder().WithAll<T0, T1>();
            return new ChunkEnumerable<T0, T1>(_entityManager.GetArchetypeQuery(builder), builder);
        }

        /// <summary>
        /// 复用已解析查询的 Chunk 级遍历：每帧少付一次查询解析（QueryKey + 缓存锁 + 字典）。
        /// <paramref name="query"/> 必须由同一组 <c>WithAll&lt;T0, T1&gt;</c> 规则解析而来。
        /// </summary>
        public ChunkEnumerable<T0, T1> QueryChunks<T0, T1>(EntityQuery query) where T0 : struct where T1 : struct
            => new ChunkEnumerable<T0, T1>(query, query.CaptureRules());

        // Event Channel API

        /// <summary>
        /// 注册事件类型。World 初始化时调用，每种事件类型调用一次。
        /// </summary>
        public void RegisterEvent<T>() where T : unmanaged
            => GetEventStream<T>();

        /// <summary>生产者：发送事件（零结构变更，写入双缓冲）。返回 false 表示事件流已满、事件被丢弃，
        /// 累计丢弃数见 <see cref="EventStream{T}.OverflowCount"/>。</summary>
        public bool SendEvent<T>(in T evt) where T : unmanaged
            => GetEventStream<T>().SendEvent(evt);

        /// <summary>
        /// 消费者：获取事件流，调用 ReadBuffer() 读取上一帧的所有事件。
        /// </summary>
        public EventStream<T> GetEventStream<T>() where T : unmanaged
        {
            if (_disposed) throw new ObjectDisposedException(nameof(World));
            if (_eventStreams?.TryGetValue(typeof(T), out var obj) == true) return (EventStream<T>)obj;
            lock (_eventStreamsGate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(World));
                var streams = _eventStreams ??= new ConcurrentDictionary<Type, IEventStream>();
                return (EventStream<T>)streams.GetOrAdd(typeof(T), static _ => new EventStream<T>());
            }
        }

        /// <summary>非泛型版本：通过 Type 获取事件流（供 drain 路径使用）。</summary>
        internal IEventStream? GetEventStream(Type eventType)
        {
            if (_eventStreams?.TryGetValue(eventType, out var stream) == true)
                return stream;
            return null;
        }

        /// <summary>
        /// 帧末：交换所有事件流的双缓冲区（SystemRunner.Update 调用）。
        /// </summary>
        public void NextFrameEvents()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(World));
            var streams = _eventStreams;
            if (streams == null) return;
            foreach (var kv in streams)
                kv.Value.NextFrame();
        }

        /// <summary>把上一帧各事件流的 ReadCount 累加进计数器（SystemRunner 帧末调用，供 RunWhen 门控）。</summary>
        internal void RefreshEventCounter(EventCounter counter)
        {
            var streams = _eventStreams;
            if (streams == null) return;
            foreach (var kv in streams)
                counter.Add(kv.Key, kv.Value.ReadCount);
        }

        /// <summary>在交换帧缓冲之前，等待此 World 的在飞作业完成和事件投递。</summary>
        public void CompletePendingNativeEvents()
        {
            _entityManager.CompleteActiveJobs();
        }


        // Observer 门面（注册表在 EntityManager，见 EntityManager.Observer.cs）

        /// <summary>注册组件生命周期 observer，回调在主线程执行；同一结构变更内自动按类型合并成一次批量回调。</summary>
        public ObserverHandle AddObserver<TComponent>(ObserverEvents events, ObserverCallback<TComponent> callback)
            where TComponent : unmanaged
            => _entityManager.AddObserver(events, callback);

        public ObserverHandle AddManagedSharedObserver<TComponent>(ObserverEvents events,
            ManagedSharedObserverCallback<TComponent> callback)
            where TComponent : ISharedComponentData
            => _entityManager.AddManagedSharedObserver(events, callback);

        public void RemoveObserver<TComponent>(ObserverHandle handle)
            => _entityManager.RemoveObserver<TComponent>(handle);

        /// <summary>清空某组件类型的所有 observer。</summary>
        public void ClearObservers<TComponent>()
            => _entityManager.ClearObservers<TComponent>();

        public void Dispose()
        {
            if (_disposed) return;
            if (_playingDeferred) throw new InvalidOperationException("Cannot dispose a World during deferred playback.");
            try { _entityManager.Dispose(); }
            finally
            {
                if (_entityManager.IsDisposed) ReleaseWorldResources();
            }
        }

        private void ReleaseWorldResources()
        {
            _disposed = true;
            _deferredBuffer?.Dispose();
            _deferredBuffer = null;
            UnregisterLiveWorld(this);
            if (ReferenceEquals(DefaultWorld, this))
                DefaultWorld = null;
            lock (_eventStreamsGate)
            {
                var streams = _eventStreams;
                _eventStreams = null;
                if (streams == null) return;
                foreach (var kv in streams)
                    kv.Value.Dispose();
            }
        }


    }
}
