// 停用：从唯一入口 05_Algorithms/GridSearch 不可达
// using EntJoy.Collections;
// using EntJoy.ECS;
// using EntJoy.ECS.JobSystem;
// using NativeTranspiler;

// namespace EntJoySample.ECS;

// public static class NativeEcsTraversalDemo
// {
//     private struct Increment : IEntityQueryForEach<Position>
//     {
//         public void Execute(ref Position position) => position.X++;
//     }

    // NativeTranspiler 将组件列循环编译为 C++。
//     [NativeTranspile(Target = BackendTarget.Cpp)]
//     public struct IncrementPosition : IJobChunk
//     {
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<Position> positions = chunk.GetComponentDataNativeArray<Position>();
//             for (int i = 0; i < positions.Length; i++)
//             {
//                 var position = positions[i];
//                 position.X++;
//                 positions[i] = position;
//             }
//         }
//     }

//     public static void Run()
//     {
//         using var world = new World("NativeEcsTraversalDemo");
//         const int count = 128;
//         world.EntityManager.CreateEntities(count, typeof(Position));

        // 托管代码也可按 Chunk 取列，将列访问的检查放在内层循环外。
//         foreach (var chunk in world.Query<Position>())
//         {
//             var positions = chunk.Span<Position>();
//             for (int i = 0; i < positions.Length; i++) positions[i].X++;
//         }
//         CheckPositions(world, count, expectedX: 1);

        // 回调直接处理组件引用，适合逐实体更新。
//         var increment = new Increment();
//         world.Query<Position>().ForEach(ref increment);
//         CheckPositions(world, count, expectedX: 2);

//         var query = new QueryBuilder().WithAll<Position>();
//         new IncrementPosition().Run(query, world);
//         CheckPositions(world, count, expectedX: 3);

        // Schedule 提交给 JobSystem，读取结果前等待完成。
//         new IncrementPosition().Schedule(query, world).Complete();
//         CheckPositions(world, count, expectedX: 4);

//         Console.WriteLine($"ECS traversal: Chunk, callback, native Run and native Schedule passed ({count} entities).");
//     }

//     private static void CheckPositions(World world, int count, float expectedX)
//     {
//         int visited = 0;
//         foreach (var chunk in world.Query<Position>())
//         {
//             foreach (ref readonly var position in chunk.ReadOnlySpan<Position>())
//             {
//                 if (position.X != expectedX)
//                     throw new InvalidOperationException($"Unexpected Position.X in row {visited}; expected {expectedX}.");
//                 visited++;
//             }
//         }
//         if (visited != count) throw new InvalidOperationException($"Visited {visited} entities; expected {count}.");
//     }
// }
