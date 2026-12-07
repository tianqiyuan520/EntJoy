// 停用：从唯一入口 05_Algorithms/GridSearch 不可达
// using System;
// using EntJoy.ECS;

// namespace EntJoySample.ECS
// {
//     [Read(typeof(Position))]
//     [Read(typeof(Velocity))]
//     [Write(typeof(Position))]
//     [Order(0)]
//     public struct MovementSystem : ISystem
//     {
//         public void OnUpdate()
//         {
//             foreach (var chunk in World.DefaultWorld.Query<Position, Velocity>())
//             {
//                 var positions = chunk.Span<Position>();
//                 var velocities = chunk.ReadOnlySpan<Velocity>();
//                 for (int i = 0; i < chunk.Count; i++)
//                 {
//                     positions[i].X += velocities[i].X * 0.016f;
//                     positions[i].Y += velocities[i].Y * 0.016f;
//                 }
//             }
//         }
//     }

//     [Read(typeof(Health))]
//     [Write(typeof(Health))]
//     [Order(1)]
//     public struct DamageSystem : ISystem
//     {
//         public void OnUpdate()
//         {
//             foreach (var chunk in World.DefaultWorld.Query<Position, Health>())
//             {
//                 var health = chunk.Span<Health>();
//                 for (int i = 0; i < chunk.Count; i++)
//                 {
//                     health[i].Current -= 0.1f;
//                     if (health[i].Current < 0) health[i].Current = 0;
//                 }
//             }
//         }
//     }

//     [Read(typeof(Health))]
//     [Write(typeof(Health))]
//     [RunWhen(typeof(DamageEvent))]
//     [OrderAfter(typeof(DamageSystem))]
//     [Order(2)]
//     public struct RegenSystem : ISystem
//     {
//         public void OnUpdate()
//         {
//             Console.WriteLine("  [RegenSystem] Regen triggered by DamageEvent");
//             foreach (var chunk in World.DefaultWorld.Query<Position, Health>())
//             {
//                 var health = chunk.Span<Health>();
//                 for (int i = 0; i < chunk.Count; i++)
//                 {
//                     health[i].Current += 5f;
//                     if (health[i].Current > 100f) health[i].Current = 100f;
//                 }
//             }
//         }
//     }

//     public static class ScheduleGraphDemo
//     {
//         public static void Run()
//         {
//             Console.WriteLine("=== Schedule Graph Demo ===\n");
//             var world = new World("ScheduleGraphDemo");
//             World.DefaultWorld = world;

//             var types = new ComponentType[] { typeof(Position), typeof(Velocity), typeof(Health) };
//             world.CreateEntities(1000, types);

//             var runner = new SystemRunner(world);
            // 一行注册本程序集所有 ISystem（替代逐个 RegisterSystem<T>()，由 SystemRegistrationSourceGenerator 生成）
//             SystemRegistry.RegisterAll(runner);

//             runner.PrintSchedule();

//             for (int frame = 0; frame < 5; frame++)
//             {
//                 Console.WriteLine($"--- Frame {runner.CurrentFrame + 1} ---");
//                 if (frame == 2)
//                 {
//                     Console.WriteLine("  [Event] DamageEvent fired");
//                     runner.EventCounter.Increment<DamageEvent>();
//                 }
//                 runner.Update();
//                 Console.WriteLine($"  Frame {runner.CurrentFrame} done\n");
//             }

//             world.Dispose();
//             Console.WriteLine("=== Demo End ===\n");
//         }
//     }
// }
