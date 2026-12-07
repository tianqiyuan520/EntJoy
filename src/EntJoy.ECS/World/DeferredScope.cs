using System;
using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>
    /// 延迟结构变更的作用域：<c>using (world.BeginDeferred()) { ... }</c>。
    /// 作用域内的结构变更进队列，Dispose 时由最外层作用域统一回放。
    /// </summary>
    public readonly struct DeferredScope : IDisposable
    {
        private readonly Lease _lease;

        internal DeferredScope(World world) => _lease = new Lease(world);

        public void Dispose() => _lease?.Dispose();

        private sealed class Lease(World world)
        {
            private World _world = world;

            public void Dispose() => Interlocked.Exchange(ref _world, null)?.EndDeferred();
        }
    }
}
