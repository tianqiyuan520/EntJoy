// 停用：从唯一入口 05_Algorithms/GridSearch 不可达
// using EntJoy.ECS;

// namespace EntJoySample.ECS;

// public static class QueryIntervalTraversalDemo
// {
//     public static void Run()
//     {
//         using var world = new World("QueryIntervalTraversalDemo");
//         var entityManager = world.EntityManager;
//         const int entityCount = 8;
//         var entities = entityManager.CreateEntities(
//             entityCount,
//             typeof(Position), typeof(Velocity), typeof(ActiveComponent));

//         for (int i = 0; i < entities.Length; i++)
//         {
//             entityManager.Set(entities[i], new Position { X = i });
//             entityManager.Set(entities[i], new Velocity { X = 1 });
//             entityManager.SetComponentEnabled<ActiveComponent>(entities[i], (i & 1) == 0);
//         }

        // 无过滤查询按连续区间访问组件列。
//         int visited = 0;
//         foreach (var range in world.Query<Position, Velocity>())
//         {
//             var positions = range.Span<Position>();
//             var velocities = range.ReadOnlySpan<Velocity>();
//             for (int i = 0; i < range.Count; i++)
//             {
//                 positions[i].X += velocities[i].X;
//                 visited++;
//             }
//         }

        // 启用过滤只返回启用位连续命中的区间。
//         int enabledVisited = 0;
//         foreach (var range in world.Query<Position, Velocity>().WithEnabled<ActiveComponent>())
//         {
//             var positions = range.Span<Position>();
//             var velocities = range.ReadOnlySpan<Velocity>();
//             for (int i = 0; i < range.Count; i++)
//             {
//                 positions[i].X += velocities[i].X;
//                 enabledVisited++;
//             }
//         }

//         float finalPositionSum = 0;
//         foreach (var range in world.Query<Position>())
//             foreach (ref readonly var position in range.ReadOnlySpan<Position>())
//                 finalPositionSum += position.X;

//         if (visited != entityCount || enabledVisited != entityCount / 2 || finalPositionSum != 40)
//             throw new InvalidOperationException("Query interval traversal produced an unexpected result.");

//         Console.WriteLine($"Query ranges: visited={visited}, enabled={enabledVisited}, position sum={finalPositionSum}.");
//     }
// }
