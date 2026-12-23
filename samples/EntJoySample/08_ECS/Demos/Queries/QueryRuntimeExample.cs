//using EntJoy.ECS;

//namespace EntJoySample.ECS;

//public struct QueryPosition : IComponentData { public int X; }
//public struct Exported : IComponentData { }
//public readonly record struct PositionExported(int X);

//internal static class QueryRuntimeExample
//{
//    private static void Main()
//    {
//        using var world = new World("Change tracking and deferred writes");
//        var manager = world.EntityManager;
//        var entity = manager.NewEntity(typeof(QueryPosition));
//        manager.ClearAllChangedBitMasks();
//        int since = checked((int)manager.ChangeVersion);
//        manager.Set(entity, new QueryPosition { X = 7 });

//        var changed = new QueryBuilder().WithChanged<QueryPosition>().ChangedSince(since);
//        int exported = 0;
//        // 遍历期间记录结构修改，离开作用域后统一应用。
//        using (world.BeginDeferred())
//        {
//            foreach (var chunk in world.Query<QueryPosition>(changed))
//            {
//                foreach (var position in chunk.ReadOnlySpan<QueryPosition>())
//                {
//                    if (!world.SendEvent(new PositionExported(position.X)))
//                        throw new InvalidOperationException("The event stream is full.");
//                    exported++;
//                }
//                manager.AddComponent(entity, default(Exported));
//            }
//        }

//        int tagged = 0;
//        foreach (var chunk in world.Query<Exported>()) tagged += chunk.Count;
//        // 切换事件帧后读取刚发布的事件。
//        world.NextFrameEvents();
//        var events = world.GetEventStream<PositionExported>().ReadBuffer();
//        if (exported != 1 || tagged != exported || events.Length != exported || events[0].X != 7)
//            throw new InvalidOperationException("Expected a changed row and its deferred tag.");
//        Console.WriteLine($"Query: exported {exported} changed row; tag applied and event delivered");
//    }
//}
