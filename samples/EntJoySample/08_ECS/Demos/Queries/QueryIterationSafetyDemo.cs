// 停用：从唯一入口 05_Algorithms/GridSearch 不可达
// using EntJoy.ECS;

// namespace EntJoySample.ECS;

// public struct IterationTag : IComponentData { }

// public static class QueryIterationSafetyDemo
// {
//     public static void Run()
//     {
//         using var world = new World("QueryIterationSafetyDemo");
//         var entityManager = world.EntityManager;
//         var entities = entityManager.CreateEntities(2, typeof(Position));

        // 遍历期间直接改变原型会被拒绝，避免使当前迭代失效。
//         bool rejected = false;
//         foreach (var _ in world.Query<Position>())
//         {
//             try
//             {
//                 entityManager.AddComponent(entities[0], default(IterationTag));
//             }
//             catch (InvalidOperationException)
//             {
//                 rejected = true;
//             }
//             break;
//         }

//         if (!rejected) throw new InvalidOperationException("Expected structural mutation to be rejected.");

        // 延迟作用域在查询结束后回放结构变更。
//         int visited = 0;
//         using (world.BeginDeferred())
//         {
//             foreach (var chunk in world.Query<Position>())
//             {
//                 for (int i = 0; i < chunk.Count; i++)
//                     entityManager.AddComponent(entities[visited++], default(IterationTag));
//             }
//         }

//         int tagged = 0;
//         foreach (var chunk in world.Query<Position, IterationTag>()) tagged += chunk.Count;
//         if (visited != entities.Length || tagged != entities.Length)
//             throw new InvalidOperationException("Deferred structural changes were not applied after iteration.");

//         Console.WriteLine($"Query safety: immediate mutation rejected, {tagged} deferred changes applied after traversal.");
//     }
// }
