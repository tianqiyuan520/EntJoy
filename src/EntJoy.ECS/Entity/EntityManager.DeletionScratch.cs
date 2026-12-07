using System;
using System.Collections.Generic;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 候选目标节点：TypeStart/TypeCount 指向 RemovedTypes 的区间，Next 串同一 source 的下一个候选。
        private struct LayoutChoice
        {
            public Archetype Target;
            public int TypeStart, TypeCount, Next;
        }

        // 销毁路径的复用暂存：这些容器每次销毁都会用到，容量只增不减，进入时清空。
        // 关系图删除是结构操作，稳态不应产生托管分配。
        private sealed class DeletionScratch
        {
            public readonly HashSet<int> Visited = new();
            public readonly List<Entity> Order = new();
            public readonly Stack<(Entity Entity, bool Exit)> Pending = new();
            public readonly List<(Entity Source, Entity Target, int TypeId)> Incoming = new();
            public readonly List<DeletionUnlink> Unlinks = new();
            public readonly Dictionary<Entity, int> SourcePlans = new();
            public readonly List<(Entity Source, Entity Target, int TypeId)> Multi = new();
            public readonly Dictionary<(Entity Source, int TypeId), HashSet<Entity>> BulkLists = new();
            public readonly List<RelationNotification> Notifications = new();
            public readonly Dictionary<(Archetype, nint), DeletionDestination> Destinations = new();
            public readonly HashSet<Archetype> Affected = new();
            public readonly HashSet<nint> ReservedChunks = new();
            // 每个 source 原型的候选目标：字典只存链表头下标，链表节点与"被移除类型"都在 arena 里。
            public readonly Dictionary<Archetype, int> LayoutHeads = new();
            public readonly List<LayoutChoice> LayoutChoices = new();
            public readonly List<int> RemovedTypes = new();
            public readonly List<ComponentType> TypeFilter = new();
            public readonly List<DeletionEdge> EdgeArena = new();
            public readonly List<List<RelationNotification>> DestroyedLists = new();

            public void Begin()
            {
                Visited.Clear();
                Order.Clear();
                Pending.Clear();
                Incoming.Clear();
                Unlinks.Clear();
                SourcePlans.Clear();
                Multi.Clear();
                BulkLists.Clear();
                Notifications.Clear();
                Destinations.Clear();
                Affected.Clear();
                ReservedChunks.Clear();
                LayoutHeads.Clear();
                LayoutChoices.Clear();
                RemovedTypes.Clear();
                TypeFilter.Clear();
                EdgeArena.Clear();
            }
        }

        // 单实体销毁的通知暂存：与批量删除的 scratch 分开，避免两条路径互相清空。
        private readonly List<RelationNotification> _destroyNotificationsBuffer = new();

        private readonly DeletionScratch _deletionScratch = new();
    }
}
