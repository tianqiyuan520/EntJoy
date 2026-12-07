using System;
using System.Threading;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    // ─── #11 RunWhen 接线 ───
    [Order(0)]
    public struct EventEmitterSystem : ISystem
    {
        public void OnUpdate() => World.DefaultWorld.SendEvent(new TestDamageEvent());
    }

    [RunWhen(typeof(TestDamageEvent))]
    [Order(1)]
    public struct DamageReactSystem : ISystem
    {
        public static int Ran;
        public void OnUpdate() => Ran++;
    }

    // ─── #5 ScheduleGraph 传递顺序（First→Middle→Last，First/Last 写同一组件）───
    [OrderBefore(typeof(MiddleOrderSystem))]
    [Write(typeof(Position))]
    public struct FirstOrderSystem : ISystem { public void OnUpdate() { } }

    [OrderBefore(typeof(LastOrderSystem))]
    public struct MiddleOrderSystem : ISystem { public void OnUpdate() { } }

    [Write(typeof(Position))]
    public struct LastOrderSystem : ISystem { public void OnUpdate() { } }

    // ─── #10 嵌套 WithEnabled：外层位图不被内层覆盖 ───
    public struct EnableA : IComponentData, IEnableableComponent { }
    public struct EnableB : IComponentData, IEnableableComponent { }

    public class BugRegressionTests
    {
        private struct EmitChunkEvent : IJobChunk
        {
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
                => SystemAPI.SendEvent(37);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ChunkJobEvents_UseTheExplicitWorld(bool runImmediately)
        {
            TestBackend.EnsureInitialized();
            var previous = World.DefaultWorld;
            using var other = new World("OtherWorld");
            using var target = new World("JobWorld");
            World.DefaultWorld = other;
            try
            {
                target.EntityManager.NewEntity(typeof(Position));
                var job = new EmitChunkEvent();
                var query = new QueryBuilder().WithAll<Position>();
                if (runImmediately) job.Run(query, world: target);
                else job.Schedule(query, world: target).Complete();

                target.NextFrameEvents();
                other.NextFrameEvents();
                Assert.Equal(new[] { 37 }, target.GetEventStream<int>().ReadBuffer().ToArray());
                Assert.Equal(0, other.GetEventStream<int>().ReadCount);
                Assert.Same(other, World.DefaultWorld);
            }
            finally { World.DefaultWorld = previous; }
        }

        // #11：SendEvent 后 RunWhen 系统应被触发（一帧事件延迟，DOTS 事件语义）
        [Fact]
        public void RunWhen_SystemRunsAfterEventSent()
        {
            var world = new World("RW");
            var runner = new SystemRunner(world);
            runner.RegisterSystem<EventEmitterSystem>();
            runner.RegisterSystem<DamageReactSystem>();

            DamageReactSystem.Ran = 0;
            runner.Update();  // 帧 1：发事件，RunWhen 检查上一帧计数=0 → 跳过
            Assert.Equal(0, DamageReactSystem.Ran);

            runner.Update();  // 帧 2：上一帧事件计数=1 → 运行
            Assert.Equal(1, DamageReactSystem.Ran);

            world.Dispose();
        }

        // #3：事件容量溢出可观测（返回 false + OverflowCount）
        [Fact]
        public void EventStream_Overflow_IsObservable()
        {
            var world = new World("EV");
            world.RegisterEvent<TestDamageEvent>();
            var stream = world.GetEventStream<TestDamageEvent>();

            int sent = 0, dropped = 0;
            for (int i = 0; i < stream.Capacity + 100; i++)
            {
                if (world.SendEvent(new TestDamageEvent())) sent++;
                else dropped++;
            }

            Assert.Equal(stream.Capacity, sent);
            Assert.Equal(100, dropped);
            Assert.Equal(100, stream.OverflowCount);

            world.Dispose();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public unsafe void EventStream_DisposedWithWorldRejectsFurtherAccess(int capacity)
        {
            using var standalone = new EventStream<int>(capacity);
            using var world = new World("DisposedEvents");
            var owned = world.GetEventStream<int>();
            Assert.True(owned.SendEvent(10));
            world.NextFrameEvents();
            Assert.Equal(10, owned.ReadBuffer()[0]);
            standalone.Dispose();
            world.Dispose();
            foreach (var stream in new[] { standalone, owned })
            {
                Assert.Throws<ObjectDisposedException>(() => stream.SendEvent(11));
                Assert.Throws<ObjectDisposedException>(() => { _ = stream.ReadBuffer(); });
                Assert.Throws<ObjectDisposedException>(stream.NextFrame);
                Assert.Throws<ObjectDisposedException>(() => stream.DrainFromBuffer(null, 0, sizeof(int)));
                Assert.Equal(0, stream.ReadCount);
            }
        }

        [Fact]
        public unsafe void NativeEventDrain_DiscardsWritesToAClosedStream()
        {
            using var world = new World("ClosedNativeEventStream");
            world.RegisterEvent<int>();
            world.GetEventStream<int>().Dispose();
            int evt = 37;

            Assert.Equal(0, world.GetEventStream(typeof(int)).DrainFromBuffer(&evt, 1, sizeof(int)));
        }

        [Fact]
        public unsafe void NativeEventDrain_ReportsDropsFromBothBuffers()
        {
            using var stream = new EventStream<int>(1);
            int[] values = { 37, 42 };
            fixed (int* data = values)
                Assert.Equal(1, ((IEventStream)stream).DrainFromBuffer(data, values.Length, sizeof(int), droppedBeforeDrain: 2));

            Assert.Equal(3, stream.OverflowCount);
            stream.NextFrame();
            Assert.Equal(37, stream.ReadBuffer()[0]);
        }

        // #4：ECB 多线程并发写不丢失
        [Fact]
        public void ECB_ConcurrentWrites_NoLoss()
        {
            var ecb = new DeferredCommandBuffer();
            const int threadCount = 8, perThread = 400;

            var threads = new Thread[threadCount];
            for (int t = 0; t < threadCount; t++)
            {
                threads[t] = new Thread(() =>
                {
                    for (int i = 0; i < perThread; i++)
                        ecb.DestroyEntity(new Entity { Id = i, Version = 0 });
                });
                threads[t].Start();
            }
            foreach (var t in threads) t.Join();

            Assert.Equal(threadCount * perThread, ecb.DestroyedEntityCount);
            // `CommandCount` 数的是**命令**，而连续的 destroy 合并成一个连续段 = 一条命令（P0-4b）
            // ⇒ 本用例里只写 destroy、中间无其它命令，故恰好 1 条。
            Assert.Equal(1, ecb.CommandCount);
            ecb.Dispose();
        }

        // #4b：批量销毁记录与逐条销毁等价，且只写一条范围命令
        [Fact]
        public void ECB_DestroyEntitiesRange_MatchesPerEntity()
        {
            const int count = 500;
            using var rangeWorld = new World("range");
            var rangeManager = rangeWorld.EntityManager;
            var rangeEntities = new Entity[count];
            for (int i = 0; i < count; i++) rangeEntities[i] = rangeManager.NewEntity(typeof(Position));

            var rangeEcb = new DeferredCommandBuffer();
            rangeEcb.DestroyEntities(rangeEntities.AsSpan());
            Assert.Equal(count, rangeEcb.DestroyedEntityCount);
            Assert.Equal(1, rangeEcb.CommandCount);
            rangeEcb.Playback(rangeManager);
            Assert.Equal(0, rangeEcb.DestroyedEntityCount);
            Assert.Equal(0, rangeManager.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>()).CalculateEntityCount());
            rangeEcb.Dispose();

            using var loopWorld = new World("loop");
            var loopManager = loopWorld.EntityManager;
            var loopEntities = new Entity[count];
            for (int i = 0; i < count; i++) loopEntities[i] = loopManager.NewEntity(typeof(Position));

            var loopEcb = new DeferredCommandBuffer();
            for (int i = 0; i < count; i++) loopEcb.DestroyEntity(loopEntities[i]);
            Assert.Equal(count, loopEcb.DestroyedEntityCount);
            loopEcb.Playback(loopManager);
            Assert.Equal(0, loopManager.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>()).CalculateEntityCount());
            loopEcb.Dispose();
        }

        // #5：合法传递顺序（First→Middle→Last）不应被误判循环
        [Fact]
        public void ScheduleGraph_TransitiveOrder_NoFalseCycle()
        {
            var graph = new ScheduleGraph();
            graph.RegisterSystem<FirstOrderSystem>();
            graph.RegisterSystem<MiddleOrderSystem>();
            graph.RegisterSystem<LastOrderSystem>();

            var layers = graph.GetLayers();
            Assert.NotEmpty(layers);  // 不抛 cyclic dependency 即通过
        }

        // #13：稀疏高 ID 快照恢复到新 World 不越界崩溃
        [Fact]
        public void Restore_SparseHighId_DoesNotCrash()
        {
            var worldA = new World("A");
            var emA = worldA.EntityManager;
            var first = emA.NewEntity(typeof(Position));
            for (int i = 0; i < 2000; i++)
            {
                var tmp = emA.NewEntity(typeof(Position));
                emA.DestroyEntity(tmp);
            }
            var live = emA.NewEntity(typeof(Position));
            var snapshot = worldA.TakeSnapshot();

            var worldB = new World("B");
            worldB.Restore(snapshot);

            // 恢复后高 ID 活实体可读（修复前 entities 只翻倍扩容 → 越界抛异常）
            _ = worldB.EntityManager.GetComponent<Position>(live);
            _ = worldB.EntityManager.GetComponent<Position>(first);

            worldA.Dispose();
            worldB.Dispose();
        }

        // #12：Restore 后关系反向索引重建，级联删除仍生效
        [Fact]
        public void Restore_RebuildsCascadeIndex()
        {
            var worldA = new World("RelA");
            var emA = worldA.EntityManager;
            var parent = emA.NewEntity(typeof(Position));
            var child = emA.NewEntity(typeof(Position));
            emA.AddRelationship<CascadeChildOf>(child, parent);

            var snapshot = worldA.TakeSnapshot();
            worldA.Dispose();

            var worldB = new World("RelB");
            worldB.Restore(snapshot);

            // 反向索引重建后，销毁 parent 应级联销毁 child（依赖 target→sources 索引）
            worldB.EntityManager.DestroyEntity(parent);
            Assert.Null(worldB.EntityManager.GetEntityInfoRef(child.Id).Archetype);

            worldB.Dispose();
        }

        // #10：嵌套 WithEnabled 查询，外层组合位图不应被内层覆盖
        [Fact]
        public void NestedWithEnabledQueries_OuterMaskNotCorrupted()
        {
            var world = new World("Nest");
            var em = world.EntityManager;
            var e1 = em.NewEntity(typeof(Position), typeof(EnableA), typeof(EnableB));
            em.NewEntity(typeof(Position), typeof(EnableA), typeof(EnableB));
            em.SetComponentEnabled<EnableB>(e1, false);  // e1 的 EnableB 禁用

            int outerCount = 0;
            foreach (var a in world.Query<Position>().WithEnabled<EnableA>())
            {
                outerCount += a.Count;
                foreach (var b in world.Query<Position>().WithEnabled<EnableB>())
                {
                    // 内层只匹配 EnableB 启用的实体
                }
            }

            // 外层 EnableA 两个实体都启用，应遍历 2 个（修复前外层位图被内层 EnableB 覆盖 → 只遍历 1 个）
            Assert.Equal(2, outerCount);

            world.Dispose();
        }

        // #14：查询迭代期间结构变更应抛异常，而非静默读死槽/重复处理
        [Fact]
        public void QueryIteration_StructuralChange_Throws()
        {
            using var world = new World("Iter");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity));
            var e2 = em.NewEntity(typeof(Position), typeof(Velocity));

            Assert.Throws<InvalidOperationException>(() =>
            {
                foreach (var r in world.Query<Position, Velocity>())
                {
                    em.DestroyEntity(e2);  // 迭代中 swap-pop 结构变更
                }
            });
        }

        [Fact]
        public void BeginDeferred_DefersStructuralChangeUntilScopeEnds()
        {
            using var world = new World("DeferredScope");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity));
            var doomed = em.NewEntity(typeof(Position), typeof(Velocity));

            using (world.BeginDeferred())
            {
                em.DestroyEntity(doomed);
                int inside = 0;
                foreach (var chunk in world.Query<Position, Velocity>()) inside += chunk.Count;
                Assert.Equal(2, inside);   // 作用域内变更未生效
            }

            int after = 0;
            foreach (var chunk in world.Query<Position, Velocity>()) after += chunk.Count;
            Assert.Equal(1, after);        // 离开作用域后已回放
        }

        [Fact]
        public void BeginDeferred_CreateEntityThrowsWithGuidance()
        {
            using var world = new World("DeferredCreate");
            var em = world.EntityManager;

            using (world.BeginDeferred())
            {
                var error = Assert.Throws<InvalidOperationException>(
                    () => em.NewEntity(typeof(Position), typeof(Velocity)));
                Assert.Contains("DeferredCommandBuffer", error.Message);
            }
        }
    }
}
