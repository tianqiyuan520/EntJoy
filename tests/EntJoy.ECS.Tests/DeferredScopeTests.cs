using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// BeginDeferred 的作用域语义：要么把操作排进命令队列，要么显式拒绝——
    /// 不允许"部分排队、部分立刻执行"（那会让回放顺序与书写顺序相反），
    /// 也不允许回放失败后把命令留到下一个作用域（那会在无关帧结算）。
    /// </summary>
    public class DeferredScopeTests
    {
        [Fact]
        public void ScopeCopies_CanOnlyEndTheirOwnScopeOnce()
        {
            using var world = new World("DeferredCopies");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));
            using (world.BeginDeferred())
            {
                var inner = world.BeginDeferred();
                var copy = inner;
                inner.Dispose();
                em.DestroyEntity(entity);
                copy.Dispose();
                Assert.Equal(1, CountPositions(world));
            }
            Assert.Equal(0, CountPositions(world));
        }

        [Fact]
        public void ClosedScope_CannotEndALaterScope()
        {
            using var world = new World("DeferredLater");
            var old = world.BeginDeferred();
            old.Dispose();

            var entity = world.EntityManager.NewEntity(typeof(Position));
            using (world.BeginDeferred())
            {
                world.EntityManager.DestroyEntity(entity);
                old.Dispose();
                Assert.Equal(1, CountPositions(world));
            }
            Assert.Equal(0, CountPositions(world));
        }

        [Fact]
        public void DisposeWorld_DiscardsPendingScopeAndRejectsNewScopes()
        {
            using var world = new World("DeferredDisposal");
            var entity = world.EntityManager.NewEntity(typeof(Position));
            var scope = world.BeginDeferred();
            world.EntityManager.DestroyEntity(entity);
            world.Dispose();
            scope.Dispose();
            default(DeferredScope).Dispose();
            Assert.Throws<ObjectDisposedException>(() => world.BeginDeferred());
        }

        [Fact]
        public void ScopeWithoutDeferredCommand_RejectsInsteadOfExecutingImmediately()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DeferredReject");
            var em = world.EntityManager;
            var source = em.NewEntity(typeof(Position));
            var target = em.NewEntity(typeof(Position));

            using (world.BeginDeferred())
            {
                var error = Assert.Throws<InvalidOperationException>(
                    () => em.AddRelationship<LifecycleRelation>(source, target));
                Assert.Contains("BeginDeferred", error.Message);
            }

            // 被拒绝的操作没有留下任何副作用。
            Assert.Equal(default, em.GetRelationship<LifecycleRelation>(source));
        }

        [Fact]
        public void RejectedPlayback_DiscardsBatch_SoNextScopeDoesNotReplayIt()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DeferredDiscard");
            var em = world.EntityManager;
            var doomed = em.NewEntity(typeof(Position));

            // 在活跃遍历中结束作用域：回放被拒。
            var enumerator = world.Query<Position>().GetEnumerator();
            try
            {
                Assert.True(enumerator.MoveNext());
                Assert.Throws<InvalidOperationException>(() =>
                {
                    using (world.BeginDeferred()) em.DestroyEntity(doomed);
                });
            }
            finally { enumerator.Dispose(); }

            // 下一个作用域不得重放上一批：被拒的销毁命令已经作废。
            using (world.BeginDeferred()) { }
            Assert.Equal(1, CountPositions(world));
        }

        // 作废一批命令不能打坏 ECB 的备用 type-set 池：World 复用同一个 buffer，跨帧还会继续记录创建命令。
        [Fact]
        public void DiscardPending_KeepsTypeSetPoolUsableForLaterRecording()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DeferredPool");
            var em = world.EntityManager;
            using var ecb = new DeferredCommandBuffer();

            ecb.CreateEntity(typeof(Position));
            ecb.DiscardPending();
            ecb.CreateEntity(typeof(Position));

            ecb.Playback(em);
            Assert.Equal(1, CountPositions(world));
        }

        // 延迟写关系组件而实体没有该列：与 SetComponent<T> 一样显式报错，不再静默丢弃。
        [Fact]
        public void Playback_RelationWriteWithoutColumn_ThrowsInsteadOfDroppingSilently()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DeferredRelationMissingColumn");
            var em = world.EntityManager;
            var source = em.NewEntity(typeof(Position));
            var target = em.NewEntity(typeof(Position));

            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            writer.SetComponent(source, new NonCascadeRef { Target = RelationSlot.From(target) });

            Assert.ThrowsAny<Exception>(() => ecb.PlaybackParallel(em));
        }

        private static int CountPositions(World world)
        {
            int count = 0;
            foreach (var chunk in world.Query<Position>()) count += chunk.Count;
            return count;
        }
    }
}
