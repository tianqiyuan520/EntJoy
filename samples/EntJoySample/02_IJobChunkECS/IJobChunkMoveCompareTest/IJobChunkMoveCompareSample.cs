// 停用：与 03_NativeTranspiler/AutoSIMDTest 定义同名 job/组件（生成器以简单名为键），整份注释保留备查
// using EntJoy.ECS.JobSystem;
// using EntJoy.ECS;
// using EntJoy.Collections;
// using EntJoy.Mathematics;
// using System.Diagnostics;
// using System.Threading;
// using EntJoy.JobSystem;
// 
// namespace EntJoySample.IJobChunkMoveCompareTest
// {
//     public struct MovePosition : IComponentData
//     {
//         public float2 Value;
//     }
// 
//     public struct MoveVelocity : IComponentData
//     {
//         public float2 Value;
//     }
// 
//     public struct MoveJobChunkCSharp : IJobChunk
//     {
//         public float DeltaTime;
// 
//         [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             Span<MovePosition> positions = chunk.GetComponentDataSpan<MovePosition>();
//             Span<MoveVelocity> velocities = chunk.GetComponentDataSpan<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Cpp)]
//     public struct MoveJobChunkCpp : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(AutoSIMD = NativeTranspiler.AutoSIMD.Enabled)]
//     public struct MoveJobChunkCppFast : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Ispc)]
//     public struct MoveJobChunkIspc : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     public struct MoveJobEntityCSharp : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             position.Value += velocity.Value * DeltaTime;
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Cpp)]
//     public struct MoveJobEntityCpp : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             position.Value += velocity.Value * DeltaTime;
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Ispc, MathLib = NativeTranspiler.IspcMathLib.fast)]
//     public struct MoveJobEntityIspc : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             position.Value += velocity.Value * DeltaTime;
//         }
//     }
// 
//     /// <summary>stencil 读另一列的 `[i+1]`：C# 基准，用来验证 ISPC 摊平后逐元素一致。</summary>
//     public struct StencilJobChunkCSharp : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             Span<MovePosition> positions = chunk.GetComponentDataSpan<MovePosition>();
//             Span<MoveVelocity> velocities = chunk.GetComponentDataSpan<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length - 1; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index + 1].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Ispc, MathLib = NativeTranspiler.IspcMathLib.fast)]
//     public struct StencilJobChunkIspc : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length - 1; index++)
//             {
//                 MovePosition position = positions[index];
//                 position.Value += velocities[index + 1].Value * DeltaTime;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     public struct HeavyJobChunkCSharp : IJobChunk
//     {
//         public float DeltaTime;
// 
//         [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             Span<MovePosition> positions = chunk.GetComponentDataSpan<MovePosition>();
//             Span<MoveVelocity> velocities = chunk.GetComponentDataSpan<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 MoveVelocity velocity = velocities[index];
// 
//                 float px = position.Value.x;
//                 float py = position.Value.y;
//                 float vx = velocity.Value.x;
//                 float vy = velocity.Value.y;
//                 float accX = px * 0.001f + vx * 0.01f;
//                 float accY = py * 0.001f + vy * 0.01f;
// 
//                 for (int iteration = 0; iteration < 16; iteration++)
//                 {
//                     float phaseX = accX + iteration * 0.03125f;
//                     float phaseY = accY - iteration * 0.0625f;
//                     float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                     float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                     accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                     accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//                 }
// 
//                 position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//                 position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Cpp, CppMathLib = NativeTranspiler.CppMathLib.@default)]
//     public struct HeavyJobChunkCpp : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 MoveVelocity velocity = velocities[index];
// 
//                 float px = position.Value.x;
//                 float py = position.Value.y;
//                 float vx = velocity.Value.x;
//                 float vy = velocity.Value.y;
//                 float accX = px * 0.001f + vx * 0.01f;
//                 float accY = py * 0.001f + vy * 0.01f;
// 
//                 for (int iteration = 0; iteration < 16; iteration++)
//                 {
//                     float phaseX = accX + iteration * 0.03125f;
//                     float phaseY = accY - iteration * 0.0625f;
//                     float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                     float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                     accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                     accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//                 }
// 
//                 position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//                 position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(AutoSIMD = NativeTranspiler.AutoSIMD.Enabled)]
//     public struct HeavyJobChunkCppFast : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 MoveVelocity velocity = velocities[index];
// 
//                 float px = position.Value.x;
//                 float py = position.Value.y;
//                 float vx = velocity.Value.x;
//                 float vy = velocity.Value.y;
//                 float accX = px * 0.001f + vx * 0.01f;
//                 float accY = py * 0.001f + vy * 0.01f;
// 
//                 for (int iteration = 0; iteration < 16; iteration++)
//                 {
//                     float phaseX = accX + iteration * 0.03125f;
//                     float phaseY = accY - iteration * 0.0625f;
//                     float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                     float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                     accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                     accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//                 }
// 
//                 position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//                 position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Ispc, MathLib = NativeTranspiler.IspcMathLib.fast)]
//     public struct HeavyJobChunkIspc : IJobChunk
//     {
//         public float DeltaTime;
// 
//         public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//         {
//             NativeArray<MovePosition> positions = chunk.GetComponentDataNativeArray<MovePosition>();
//             NativeArray<MoveVelocity> velocities = chunk.GetComponentDataNativeArray<MoveVelocity>();
// 
//             for (int index = 0; index < positions.Length; index++)
//             {
//                 MovePosition position = positions[index];
//                 MoveVelocity velocity = velocities[index];
// 
//                 float px = position.Value.x;
//                 float py = position.Value.y;
//                 float vx = velocity.Value.x;
//                 float vy = velocity.Value.y;
//                 float accX = px * 0.001f + vx * 0.01f;
//                 float accY = py * 0.001f + vy * 0.01f;
// 
//                 for (int iteration = 0; iteration < 16; iteration++)
//                 {
//                     float phaseX = accX + iteration * 0.03125f;
//                     float phaseY = accY - iteration * 0.0625f;
//                     float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                     float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                     accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                     accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//                 }
// 
//                 position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//                 position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//                 positions[index] = position;
//             }
//         }
//     }
// 
//     public struct HeavyJobEntityCSharp : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             float px = position.Value.x;
//             float py = position.Value.y;
//             float vx = velocity.Value.x;
//             float vy = velocity.Value.y;
//             float accX = px * 0.001f + vx * 0.01f;
//             float accY = py * 0.001f + vy * 0.01f;
// 
//             for (int iteration = 0; iteration < 16; iteration++)
//             {
//                 float phaseX = accX + iteration * 0.03125f;
//                 float phaseY = accY - iteration * 0.0625f;
//                 float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                 float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                 accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                 accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//             }
// 
//             position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//             position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Cpp, CppMathLib = NativeTranspiler.CppMathLib.@default)]
//     public struct HeavyJobEntityCpp : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             float px = position.Value.x;
//             float py = position.Value.y;
//             float vx = velocity.Value.x;
//             float vy = velocity.Value.y;
//             float accX = px * 0.001f + vx * 0.01f;
//             float accY = py * 0.001f + vy * 0.01f;
// 
//             for (int iteration = 0; iteration < 16; iteration++)
//             {
//                 float phaseX = accX + iteration * 0.03125f;
//                 float phaseY = accY - iteration * 0.0625f;
//                 float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                 float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                 accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                 accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//             }
// 
//             position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//             position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//         }
//     }
// 
//     [NativeTranspiler.NativeTranspile(Target = NativeTranspiler.BackendTarget.Ispc, MathLib = NativeTranspiler.IspcMathLib.fast)]
//     public struct HeavyJobEntityIspc : IJobEntity
//     {
//         public float DeltaTime;
// 
//         public void Execute(ref MovePosition position, in MoveVelocity velocity)
//         {
//             float px = position.Value.x;
//             float py = position.Value.y;
//             float vx = velocity.Value.x;
//             float vy = velocity.Value.y;
//             float accX = px * 0.001f + vx * 0.01f;
//             float accY = py * 0.001f + vy * 0.01f;
// 
//             for (int iteration = 0; iteration < 16; iteration++)
//             {
//                 float phaseX = accX + iteration * 0.03125f;
//                 float phaseY = accY - iteration * 0.0625f;
//                 float wave = MathF.Sin(phaseX) + MathF.Cos(phaseY);
//                 float radius = MathF.Sqrt(accX * accX + accY * accY + 1.0f);
//                 accX = accX * 0.985f + wave * 0.015f + radius * 0.0002f + vx * 0.0001f;
//                 accY = accY * 0.982f - wave * 0.012f + radius * 0.0003f + vy * 0.0001f;
//             }
// 
//             position.Value.x = px + vx * DeltaTime + accX * 0.001f;
//             position.Value.y = py + vy * DeltaTime + accY * 0.001f;
//         }
//     }
// 
//     public sealed unsafe class IJobChunkMoveCompareSample : IDisposable
//     {
//         private const int EntityCount = 1_000_000;
//         private static readonly int WarmupFrames = ReadPositiveEnvironmentInt("ENTJOY_BENCH_WARMUP", 5);
//         private static readonly int MeasureFrames = ReadPositiveEnvironmentInt("ENTJOY_BENCH_FRAMES", 100);
//         private static readonly int SleepWarmupFrames = ReadPositiveEnvironmentInt("ENTJOY_BENCH_WARMUP", 5);
//         private static readonly int SleepMeasureFrames = ReadPositiveEnvironmentInt("ENTJOY_BENCH_FRAMES", 100);
//         private const int FrameSleepMilliseconds = 16;
//         // 0 means use the scheduler's global worker set. Unity's normal DOTS
//         // ScheduleParallel path is governed by JobsUtility.JobWorkerCount rather
//         // than imposing a different hard worker cap on each job.
//         private const int SleepWorkerCap = 0;
//         private const int HeavyIterations = 16;
//         private const float DeltaTime = 1.0f / 60.0f;
//         private const float Epsilon = 0.001f;
//         private const float HeavyEpsilon = 0.001f;
// 
//         private readonly QueryBuilder _query = new QueryBuilder().WithAll<MovePosition, MoveVelocity>();
//         private readonly World _csharpWorld;
//         private readonly World _cppWorld;
//         private readonly World _cppFastWorld;
//         private readonly World _ispcWorld;
//         private readonly World _entityCsharpWorld;
//         private readonly World _entityCppWorld;
//         private readonly World _entityIspcWorld;
//         private readonly World _sleepChunkCsharpWorld;
//         private readonly World _sleepChunkCppWorld;
//         private readonly World _sleepChunkIspcWorld;
//         private readonly World _sleepEntityCsharpWorld;
//         private readonly World _sleepEntityCppWorld;
//         private readonly World _sleepEntityIspcWorld;
// 
//         private static int ReadPositiveEnvironmentInt(string name, int fallback)
//         {
//             return int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0
//                 ? value
//                 : fallback;
//         }
// 
//         public IJobChunkMoveCompareSample()
//         {
//             Console.WriteLine($"Preparing {EntityCount:N0} entities...");
// 
//             _csharpWorld = new World("IJobChunkMoveCompare_CSharp");
//             CreateEntities(_csharpWorld);
// 
//             _cppWorld = new World("IJobChunkMoveCompare_Cpp");
//             CreateEntities(_cppWorld);
// 
//             _cppFastWorld = new World("IJobChunkMoveCompare_CppFast");
//             CreateEntities(_cppFastWorld);
// 
//             _ispcWorld = new World("IJobChunkMoveCompare_Ispc");
//             CreateEntities(_ispcWorld);
// 
//             _entityCsharpWorld = new World("IJobEntityMoveCompare_CSharp");
//             CreateEntities(_entityCsharpWorld);
// 
//             _entityCppWorld = new World("IJobEntityMoveCompare_Cpp");
//             CreateEntities(_entityCppWorld);
// 
//             _entityIspcWorld = new World("IJobEntityMoveCompare_Ispc");
//             CreateEntities(_entityIspcWorld);
// 
//             _sleepChunkCsharpWorld = new World("IJobChunkMoveCompare_Sleep_CSharp");
//             CreateEntities(_sleepChunkCsharpWorld);
// 
//             _sleepChunkCppWorld = new World("IJobChunkMoveCompare_Sleep_Cpp");
//             CreateEntities(_sleepChunkCppWorld);
// 
//             _sleepChunkIspcWorld = new World("IJobChunkMoveCompare_Sleep_Ispc");
//             CreateEntities(_sleepChunkIspcWorld);
// 
//             _sleepEntityCsharpWorld = new World("IJobEntityMoveCompare_Sleep_CSharp");
//             CreateEntities(_sleepEntityCsharpWorld);
// 
//             _sleepEntityCppWorld = new World("IJobEntityMoveCompare_Sleep_Cpp");
//             CreateEntities(_sleepEntityCppWorld);
// 
//             _sleepEntityIspcWorld = new World("IJobEntityMoveCompare_Sleep_Ispc");
//             CreateEntities(_sleepEntityIspcWorld);
//         }
// 
//         public void Run()
//         {
//             NativeJobScheduler.PrewakeWorkersOnce();
// 
//             VerifyStencilFlatten();
// 
// 
//             Console.WriteLine();
//             Console.WriteLine("=== IJobChunk 100w 轻量移动对比 ===");
//             Console.WriteLine($"实体数: {EntityCount:N0}, Warmup: {WarmupFrames}, Measure: {MeasureFrames}, dt={DeltaTime:F6}");
//             Console.WriteLine($"统计: 每臂独立预热后同进程内连续测量，取 p50（中位数）；avg/p95 仅作分布参考");
//             Console.WriteLine(DescribeNativeBuildConfig());
//             Console.WriteLine();
// 
//             var lightCases = new (string Label, Action Run)[]
//             {
//                 ("C# IJobChunk", () => { World.DefaultWorld = _csharpWorld; new MoveJobChunkCSharp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ IJobChunk", () => { World.DefaultWorld = _cppWorld; new MoveJobChunkCpp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ Fast IJobChunk", () => { World.DefaultWorld = _cppFastWorld; new MoveJobChunkCppFast { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("ISPC IJobChunk", () => { World.DefaultWorld = _ispcWorld; new MoveJobChunkIspc { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C# IJobEntity", () => { World.DefaultWorld = _entityCsharpWorld; new MoveJobEntityCSharp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ IJobEntity", () => { World.DefaultWorld = _entityCppWorld; new MoveJobEntityCpp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("ISPC IJobEntity", () => { World.DefaultWorld = _entityIspcWorld; new MoveJobEntityIspc { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//             };
//             double[] light = RunInterleavedBenchmark(lightCases, WarmupFrames, MeasureFrames, 0);
//             double csharpAverage = light[0], cppAverage = light[1], cppFastAverage = light[2], ispcAverage = light[3];
//             double entityCsharpAverage = light[4], entityCppAverage = light[5], entityIspcAverage = light[6];
//             VerifyResults("Light Verify", Epsilon);
//             VerifyExpectedPositions("Light Expected", _csharpWorld, WarmupFrames + MeasureFrames, Epsilon);
// 
//             Console.WriteLine();
//             Console.WriteLine($"C# IJobChunk       : {csharpAverage:F3} ms/frame");
//             Console.WriteLine($"C++ IJobChunk      : {cppAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Fast IJobChunk : {cppFastAverage:F3} ms/frame");
//             Console.WriteLine($"ISPC IJobChunk     : {ispcAverage:F3} ms/frame");
//             Console.WriteLine($"C# IJobEntity      : {entityCsharpAverage:F3} ms/frame");
//             Console.WriteLine($"C++ IJobEntity     : {entityCppAverage:F3} ms/frame");
//             Console.WriteLine($"ISPC IJobEntity    : {entityIspcAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Speedup        : {csharpAverage / cppAverage:F2}x");
//             Console.WriteLine($"C++ Fast Speedup   : {csharpAverage / cppFastAverage:F2}x");
//             Console.WriteLine($"ISPC Speedup       : {csharpAverage / ispcAverage:F2}x");
//             Console.WriteLine($"C++ Entity Speedup : {entityCsharpAverage / entityCppAverage:F2}x");
//             Console.WriteLine($"ISPC Entity Speedup: {entityCsharpAverage / entityIspcAverage:F2}x");
// 
//             Console.WriteLine();
//             Console.WriteLine("=== IJobChunk 100w Heavy 计算对比 ===");
//             Console.WriteLine($"实体数: {EntityCount:N0}, Warmup: {WarmupFrames}, Measure: {MeasureFrames}, dt={DeltaTime:F6}, iterations={HeavyIterations}");
//             Console.WriteLine($"统计: 每臂独立预热后同进程内连续测量，取 p50（中位数）；avg/p95 仅作分布参考");
//             Console.WriteLine();
// 
//             var heavyCases = new (string Label, Action Run)[]
//             {
//                 ("C# Heavy IJobChunk", () => { World.DefaultWorld = _csharpWorld; new HeavyJobChunkCSharp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ Heavy IJobChunk", () => { World.DefaultWorld = _cppWorld; new HeavyJobChunkCpp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ Fast Heavy IJobChunk", () => { World.DefaultWorld = _cppFastWorld; new HeavyJobChunkCppFast { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("ISPC Heavy IJobChunk", () => { World.DefaultWorld = _ispcWorld; new HeavyJobChunkIspc { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C# Heavy IJobEntity", () => { World.DefaultWorld = _entityCsharpWorld; new HeavyJobEntityCSharp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("C++ Heavy IJobEntity", () => { World.DefaultWorld = _entityCppWorld; new HeavyJobEntityCpp { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//                 ("ISPC Heavy IJobEntity", () => { World.DefaultWorld = _entityIspcWorld; new HeavyJobEntityIspc { DeltaTime = DeltaTime }.Schedule(_query).Complete(); }),
//             };
//             double[] heavy = RunInterleavedBenchmark(heavyCases, WarmupFrames, MeasureFrames, 0);
//             double csharpHeavyAverage = heavy[0], cppHeavyAverage = heavy[1], cppFastHeavyAverage = heavy[2], ispcHeavyAverage = heavy[3];
//             double entityCsharpHeavyAverage = heavy[4], entityCppHeavyAverage = heavy[5], entityIspcHeavyAverage = heavy[6];
//             VerifyResults("Heavy Verify", HeavyEpsilon);
// 
//             Console.WriteLine();
//             Console.WriteLine($"C# Heavy IJobChunk      : {csharpHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Heavy IJobChunk     : {cppHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Fast Heavy IJobChunk: {cppFastHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"ISPC Heavy IJobChunk    : {ispcHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"C# Heavy IJobEntity     : {entityCsharpHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Heavy IJobEntity    : {entityCppHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"ISPC Heavy IJobEntity   : {entityIspcHeavyAverage:F3} ms/frame");
//             Console.WriteLine($"C++ Heavy Speedup       : {csharpHeavyAverage / cppHeavyAverage:F2}x");
//             Console.WriteLine($"C++ Fast Heavy Speedup  : {csharpHeavyAverage / cppFastHeavyAverage:F2}x");
//             Console.WriteLine($"ISPC Heavy Speedup      : {csharpHeavyAverage / ispcHeavyAverage:F2}x");
//             Console.WriteLine($"C++ Entity Heavy Speedup: {entityCsharpHeavyAverage / entityCppHeavyAverage:F2}x");
//             Console.WriteLine($"ISPC Entity Heavy Spd   : {entityCsharpHeavyAverage / entityIspcHeavyAverage:F2}x");
// 
//             NativeJobScheduler.ResetStats();
// 
//             Console.WriteLine();
//             Console.WriteLine("=== 单 worker 内核吞吐对比 ===");
//             Console.WriteLine($"实体数: {EntityCount:N0}, Warmup: {WarmupFrames}, Measure: {MeasureFrames}, WorkerCap=1");
//             Console.WriteLine("说明: 单线程执行，去掉唤醒与窃取竞争；同一进程内交替测量，取 p50。");
//             Console.WriteLine();
// 
//             var kernelCases = new (string Label, Action Run)[]
//             {
//                 ("1w C++ IJobChunk", () => { World.DefaultWorld = _cppWorld; new MoveJobChunkCpp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, 1).Complete(); }),
//                 ("1w C++ AutoSIMD IJobChunk", () => { World.DefaultWorld = _cppFastWorld; new MoveJobChunkCppFast { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, 1).Complete(); }),
//                 ("1w ISPC IJobChunk", () => { World.DefaultWorld = _ispcWorld; new MoveJobChunkIspc { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, 1).Complete(); }),
//                 ("1w C# IJobChunk", () => { World.DefaultWorld = _csharpWorld; new MoveJobChunkCSharp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, 1).Complete(); }),
//             };
//             RunInterleavedBenchmark(kernelCases, WarmupFrames, MeasureFrames, 0);
//             NativeJobScheduler.ResetStats();
// 
//             Console.WriteLine();
//             Console.WriteLine("=== IJobChunk 100w Sleep 帧间隔移动对比 ===");
//             Console.WriteLine($"实体数: {EntityCount:N0}, Warmup: {SleepWarmupFrames}, Measure: {SleepMeasureFrames}, dt={DeltaTime:F6}, Sleep={FrameSleepMilliseconds}ms, WorkerCount={NativeJobScheduler.JobWorkerCount}, PerJobWorkerCap=default");
//             Console.WriteLine("说明: 每次 Schedule().Complete() 后 Thread.Sleep(16ms)，只统计 Job 耗时，不统计 Sleep。");
//             Console.WriteLine();
// 
//             var sleepCases = new (string Label, Action Run)[]
//             {
//                 ("Sleep C# IJobChunk", () => { World.DefaultWorld = _sleepChunkCsharpWorld; new MoveJobChunkCSharp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//                 ("Sleep C++ IJobChunk", () => { World.DefaultWorld = _sleepChunkCppWorld; new MoveJobChunkCpp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//                 ("Sleep ISPC IJobChunk", () => { World.DefaultWorld = _sleepChunkIspcWorld; new MoveJobChunkIspc { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//                 ("Sleep C# IJobEntity", () => { World.DefaultWorld = _sleepEntityCsharpWorld; new MoveJobEntityCSharp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//                 ("Sleep C++ IJobEntity", () => { World.DefaultWorld = _sleepEntityCppWorld; new MoveJobEntityCpp { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//                 ("Sleep ISPC IJobEntity", () => { World.DefaultWorld = _sleepEntityIspcWorld; new MoveJobEntityIspc { DeltaTime = DeltaTime }.ScheduleWithWorkerCap(_query, SleepWorkerCap).Complete(); }),
//             };
//             double[] sleep = RunInterleavedBenchmark(sleepCases, SleepWarmupFrames, SleepMeasureFrames, FrameSleepMilliseconds);
//             double sleepChunkCsharpAverage = sleep[0], sleepChunkCppAverage = sleep[1], sleepChunkIspcAverage = sleep[2];
//             double sleepEntityCsharpAverage = sleep[3], sleepEntityCppAverage = sleep[4], sleepEntityIspcAverage = sleep[5];
//             VerifySleepResults("Sleep Verify", Epsilon);
//             VerifyExpectedPositions("Sleep Expected", _sleepChunkCsharpWorld, SleepWarmupFrames + SleepMeasureFrames, Epsilon);
// 
//             Console.WriteLine();
//             Console.WriteLine($"Sleep C# IJobChunk   : {sleepChunkCsharpAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep C++ IJobChunk  : {sleepChunkCppAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep ISPC IJobChunk : {sleepChunkIspcAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep C# IJobEntity  : {sleepEntityCsharpAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep C++ IJobEntity : {sleepEntityCppAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep ISPC IJobEntity: {sleepEntityIspcAverage:F3} ms/frame");
//             Console.WriteLine($"Sleep C++ Chunk Spd  : {sleepChunkCsharpAverage / sleepChunkCppAverage:F2}x");
//             Console.WriteLine($"Sleep ISPC Chunk Spd : {sleepChunkCsharpAverage / sleepChunkIspcAverage:F2}x");
//             Console.WriteLine($"Sleep C++ Entity Spd : {sleepEntityCsharpAverage / sleepEntityCppAverage:F2}x");
//             Console.WriteLine($"Sleep ISPC Entity Spd: {sleepEntityCsharpAverage / sleepEntityIspcAverage:F2}x");
//             NativeJobScheduler.ResetStats();
//         }
// 
//         /// <summary>
//         /// stencil 摊平的逐元素验证：ISPC 读另一列 `[i+1]` 的写法必须与 C# 基准逐元素一致。
//         /// </summary>
//         private void VerifyStencilFlatten()
//         {
//             const int stencilEntityCount = 100_000;
//             Console.WriteLine();
//             Console.WriteLine($"=== stencil 摊平验证（读另一列 [i+1]）实体数: {stencilEntityCount:N0} ===");
//             var csharpWorld = new World("StencilVerify_CSharp");
//             var ispcWorld = new World("StencilVerify_Ispc");
//             try
//             {
//                 CreateEntities(csharpWorld, stencilEntityCount);
//                 CreateEntities(ispcWorld, stencilEntityCount);
// 
//                 World.DefaultWorld = csharpWorld;
//                 new StencilJobChunkCSharp { DeltaTime = DeltaTime }.Schedule(_query).Complete();
//                 World.DefaultWorld = ispcWorld;
//                 new StencilJobChunkIspc { DeltaTime = DeltaTime }.Schedule(_query).Complete();
// 
//                 var baseline = GetPositionChunks(csharpWorld);
//                 var actual = GetPositionChunks(ispcWorld);
//                 int mismatches = 0;
//                 float maxDiff = 0;
//                 for (int chunkIndex = 0; chunkIndex < System.Math.Min(baseline.Length, actual.Length); chunkIndex++)
//                 {
//                     int count = System.Math.Min(baseline[chunkIndex].Count, actual[chunkIndex].Count);
//                     for (int localIndex = 0; localIndex < count; localIndex++)
//                     {
//                         float2 expected = baseline[chunkIndex].Positions[localIndex].Value;
//                         float2 got = actual[chunkIndex].Positions[localIndex].Value;
//                         float diff = MathF.Max(MathF.Abs(expected.x - got.x), MathF.Abs(expected.y - got.y));
//                         if (diff > maxDiff) maxDiff = diff;
//                         if (diff > Epsilon) mismatches++;
//                     }
//                 }
//                 Console.WriteLine(mismatches == 0 && baseline.Length == actual.Length
//                     ? $"Stencil Verify: OK, entities={stencilEntityCount:N0}, MaxDiff={maxDiff:E4}"
//                     : $"Stencil Verify: ERROR, mismatches={mismatches:N0}, MaxDiff={maxDiff:E4}, chunks={baseline.Length}/{actual.Length}");
//             }
//             finally
//             {
//                 csharpWorld.Dispose();
//                 ispcWorld.Dispose();
//             }
//             NativeJobScheduler.ResetStats();
//         }
// 
//         /// <summary>UseISPC_MT chunk 作业的最小复现：连续 Schedule/Complete，逐帧打印进度。</summary>
//         private double RunCSharp()
//         {
//             World.DefaultWorld = _csharpWorld;
//             var job = new MoveJobChunkCSharp { DeltaTime = DeltaTime };
//             return RunBenchmark("C# IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunCpp()
//         {
//             World.DefaultWorld = _cppWorld;
//             var job = new MoveJobChunkCpp { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunCppFast()
//         {
//             World.DefaultWorld = _cppFastWorld;
//             var job = new MoveJobChunkCppFast { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ Fast IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunIspc()
//         {
//             World.DefaultWorld = _ispcWorld;
//             var job = new MoveJobChunkIspc { DeltaTime = DeltaTime };
//             return RunBenchmark("ISPC IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunEntityCSharp()
//         {
//             World.DefaultWorld = _entityCsharpWorld;
//             var job = new MoveJobEntityCSharp { DeltaTime = DeltaTime };
//             return RunBenchmark("C# IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunEntityCpp()
//         {
//             World.DefaultWorld = _entityCppWorld;
//             var job = new MoveJobEntityCpp { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunEntityIspc()
//         {
//             World.DefaultWorld = _entityIspcWorld;
//             var job = new MoveJobEntityIspc { DeltaTime = DeltaTime };
//             return RunBenchmark("ISPC IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
// 
//         private double RunHeavyCSharp()
//         {
//             World.DefaultWorld = _csharpWorld;
//             var job = new HeavyJobChunkCSharp { DeltaTime = DeltaTime };
//             return RunBenchmark("C# Heavy IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyCpp()
//         {
//             World.DefaultWorld = _cppWorld;
//             var job = new HeavyJobChunkCpp { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ Heavy IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyCppFast()
//         {
//             World.DefaultWorld = _cppFastWorld;
//             var job = new HeavyJobChunkCppFast { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ Fast Heavy IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyIspc()
//         {
//             World.DefaultWorld = _ispcWorld;
//             var job = new HeavyJobChunkIspc { DeltaTime = DeltaTime };
//             return RunBenchmark("ISPC Heavy IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyEntityCSharp()
//         {
//             World.DefaultWorld = _entityCsharpWorld;
//             var job = new HeavyJobEntityCSharp { DeltaTime = DeltaTime };
//             return RunBenchmark("C# Heavy IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyEntityCpp()
//         {
//             World.DefaultWorld = _entityCppWorld;
//             var job = new HeavyJobEntityCpp { DeltaTime = DeltaTime };
//             return RunBenchmark("C++ Heavy IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunHeavyEntityIspc()
//         {
//             World.DefaultWorld = _entityIspcWorld;
//             var job = new HeavyJobEntityIspc { DeltaTime = DeltaTime };
//             return RunBenchmark("ISPC Heavy IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
// 
//         private double RunSleepChunkCSharp()
//         {
//             World.DefaultWorld = _sleepChunkCsharpWorld;
//             var job = new MoveJobChunkCSharp { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep C# IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunSleepChunkCpp()
//         {
//             World.DefaultWorld = _sleepChunkCppWorld;
//             var job = new MoveJobChunkCpp { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep C++ IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunSleepChunkIspc()
//         {
//             World.DefaultWorld = _sleepChunkIspcWorld;
//             var job = new MoveJobChunkIspc { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep ISPC IJobChunk", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunSleepEntityCSharp()
//         {
//             World.DefaultWorld = _sleepEntityCsharpWorld;
//             var job = new MoveJobEntityCSharp { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep C# IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunSleepEntityCpp()
//         {
//             World.DefaultWorld = _sleepEntityCppWorld;
//             var job = new MoveJobEntityCpp { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep C++ IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private double RunSleepEntityIspc()
//         {
//             World.DefaultWorld = _sleepEntityIspcWorld;
//             var job = new MoveJobEntityIspc { DeltaTime = DeltaTime };
//             return RunSleepBenchmark("Sleep ISPC IJobEntity", () => job.Schedule(_query).Complete());
//         }
// 
//         private static double[] RunInterleavedBenchmark(
//             (string Label, Action Run)[] cases,
//             int warmupFrames,
//             int measureFrames,
//             int sleepMilliseconds)
//         {
//             var averages = new double[cases.Length];
//             bool timingDiagnostics = sleepMilliseconds > 0;
// 
//             for (int index = 0; index < cases.Length; index++)
//             {
//                 NativeJobSystemStats diagnosticStats = default;
//                 for (int frame = 0; frame < warmupFrames; frame++)
//                 {
//                     bool diagnosticFrame = timingDiagnostics && frame == warmupFrames - 1;
//                     if (diagnosticFrame)
//                     {
//                         NativeJobScheduler.ResetStats();
//                         NativeJobScheduler.SetTimingDiagnosticsEnabled(true);
//                         NativeJobScheduler.TraceClear();
//                         NativeJobScheduler.TraceSetEnabled(true);
//                     }
//                     try
//                     {
//                         cases[index].Run();
//                     }
//                     finally
//                     {
//                         if (diagnosticFrame)
//                         {
//                             NativeJobScheduler.TraceSetEnabled(false);
//                             NativeJobScheduler.SetTimingDiagnosticsEnabled(false);
//                         }
//                     }
//                     if (diagnosticFrame)
//                     {
//                         PrintTraceSummary(cases[index].Label);
//                         diagnosticStats = NativeJobScheduler.GetStats();
//                     }
//                     if (sleepMilliseconds > 0) Thread.Sleep(sleepMilliseconds);
//                 }
// 
//                 // Keep the benchmark path free from per-range cycle/core timing.
//                 // Unity likewise keeps detailed profiler capture separate from the
//                 // normal player timing being compared.
//                 if (sleepMilliseconds > 0)
//                 {
//                     NativeJobScheduler.SetTimingDiagnosticsEnabled(false);
//                     NativeJobScheduler.TraceSetEnabled(false);
//                     NativeJobScheduler.ResetStats();
//                 }
//                 double measuredTotal = 0;
//                 var samples = new double[measureFrames];
//                 for (int frame = 0; frame < measureFrames; frame++)
//                 {
//                     long start = Stopwatch.GetTimestamp();
//                     cases[index].Run();
//                     long end = Stopwatch.GetTimestamp();
//                     double elapsed = (end - start) * 1000.0 / Stopwatch.Frequency;
//                     samples[frame] = elapsed;
//                     measuredTotal += elapsed;
//                     if (sleepMilliseconds > 0) Thread.Sleep(sleepMilliseconds);
//                 }
// 
//                 double[] sorted = (double[])samples.Clone();
//                 Array.Sort(sorted);
//                 // 主指标取配对中位数：均值会被偶发的调度抖动单方面拉高，同一进程内交替运行仍不可比。
//                 averages[index] = Percentile(sorted, 0.50);
//                 if (sleepMilliseconds > 0)
//                 {
//                     Console.WriteLine($"{cases[index].Label,-26}: p50={averages[index]:F3} ms, p95={Percentile(sorted, 0.95):F3} ms, avg={measuredTotal / measureFrames:F3} ms");
// 
//                     NativeJobSystemStats cleanStats = NativeJobScheduler.GetStats();
//                     Console.WriteLine($"  ── Timing ──────────────────────────────");
//                     Console.WriteLine($"     samples={cleanStats.TimingSampleCount}  " +
//                         $"batch[P50/P95/P99/Max]={cleanStats.BatchTotalP50Ns / 1000.0:F3}/{cleanStats.BatchTotalP95Ns / 1000.0:F3}/{cleanStats.BatchTotalP99Ns / 1000.0:F3}/{cleanStats.BatchTotalMaxNs / 1000.0:F3} us");
// 
//                     // Detailed numbers come from the final warmup frame and are
//                     // intentionally separate from the clean measured samples.
//                     NativeJobSystemStats stats = diagnosticStats;
//                     string backend = "Native";
//                     Console.WriteLine($"  ── Config ──────────────────────────────");
//                     Console.WriteLine($"     backend={backend,-7} batches={stats.PublishedJobs}  " +
//                         $"participants={stats.FrameTasksSubmitted}/{stats.ActiveWorkersPeak}  " +
//                         $"workerTarget={stats.WorkerTargetTotal}  " +
//                         $"native={stats.NativeBatches}");
//                     Console.WriteLine($"  ── Work ────────────────────────────────");
//                     Console.WriteLine($"     tiles={stats.TotalTilesPublished}  " +
//                         $"local={stats.LocalTiles}  stolen={stats.StolenTiles}  " +
//                         $"assist={stats.AssistTiles}  stealAttempts={stats.StealAttempts}  " +
//                         $"workerClaims={stats.WorkerClaimedTokens}  mainClaims={stats.MainClaimedTokens}");
//                     Console.WriteLine($"  ── Latency Breakdown ────────────────────");
//                     Console.WriteLine($"     submitFirstWorker  = {stats.SubmitToFirstWorkerEwmaNs / 1000.0:F3} us");
//                     Console.WriteLine($"     workerStartSpread  = {stats.WorkerStartSpreadEwmaNs / 1000.0:F3} us" +
//                         $"  (P50/P95/Max={stats.WorkerStartSpreadP50Ns / 1000.0:F3}/{stats.WorkerStartSpreadP95Ns / 1000.0:F3}/{stats.WorkerStartSpreadMaxNs / 1000.0:F3})");
//                     Console.WriteLine($"     executeSpan       = {stats.ExecutionSpanP50Ns / 1000.0:F3} us" +
//                         $"  (P50/P95/Max={stats.ExecutionSpanP50Ns / 1000.0:F3}/{stats.ExecutionSpanP95Ns / 1000.0:F3}/{stats.ExecutionSpanMaxNs / 1000.0:F3})");
//                     Console.WriteLine($"     maxRange          = {stats.MaxRangeP50Ns / 1000.0:F3} us" +
//                         $"  (P50/P95/Max={stats.MaxRangeP50Ns / 1000.0:F3}/{stats.MaxRangeP95Ns / 1000.0:F3}/{stats.MaxRangeMaxNs / 1000.0:F3})");
//                     Console.WriteLine($"     completeWakeReturn= {stats.CompleteWakeToReturnEwmaNs / 1000.0:F3} us");
//                     Console.WriteLine($"     lastTileTopology  = {stats.LastTileToTopologyDoneEwmaNs / 1000.0:F3} us");
//                     Console.WriteLine($"     assistTilePct    = {stats.AssistExecPctEwma}%  " +
//                         $"waitFallbacks={stats.WaitFallbacks}");
//                     Console.WriteLine($"  ── Slowest Range ────────────────────────");
//                     Console.WriteLine($"     batch#{stats.SlowBatchId}  " +
//                         $"total={stats.SlowBatchTotalNs / 1000.0:F3} us  " +
//                         $"submitFirst={stats.SlowSubmitToFirstWorkerNs / 1000.0:F3} us");
//                     Console.WriteLine($"     spread={stats.SlowWorkerStartSpreadNs / 1000.0:F3} us  " +
//                         $"executeSpan={stats.SlowExecutionSpanNs / 1000.0:F3} us  " +
//                         $"maxRange={stats.SlowMaxRangeNs / 1000.0:F3} us");
//                     bool threadCpuTimeValid = stats.SlowRangeThreadCpuNs > 0 &&
//                         stats.SlowRangeThreadCpuNs <= stats.SlowMaxRangeNs;
//                     string slowRangeCpuUs = threadCpuTimeValid
//                         ? $"{stats.SlowRangeThreadCpuNs / 1000.0:F3}" : "N/A(tick-granularity)";
//                     string slowRangeOffCpuUs = threadCpuTimeValid
//                         ? $"{(stats.SlowMaxRangeNs - stats.SlowRangeThreadCpuNs) / 1000.0:F3}"
//                         : "N/A";
//                     double slowRangeCycleRatio = stats.SlowBatchAverageRangeThreadCycles > 0
//                         ? (double)stats.SlowRangeThreadCycles / stats.SlowBatchAverageRangeThreadCycles
//                         : 0.0;
//                     double scheduledCyclesPerWallNs = stats.SlowMaxRangeNs > 0
//                         ? (double)stats.SlowRangeThreadCycles / stats.SlowMaxRangeNs
//                         : 0.0;
//                     Console.WriteLine($"     tile#{stats.SlowRangeIndex}  worker={stats.SlowRangeWorker}  " +
//                         $"wall={stats.SlowMaxRangeNs / 1000.0:F3} us  " +
//                         $"cpu={slowRangeCpuUs} us  offCpu={slowRangeOffCpuUs} us");
//                     Console.WriteLine($"     cycles={stats.SlowRangeThreadCycles}  " +
//                         $"avg={stats.SlowBatchAverageRangeThreadCycles}  " +
//                         $"min={stats.SlowBatchMinRangeThreadCycles}  " +
//                         $"ratioVsAvg={slowRangeCycleRatio:F2}x  cyclesPerNs={scheduledCyclesPerWallNs:F2}");
//                     Console.WriteLine($"     core={stats.SlowRangeStartLogicalCore}->{stats.SlowRangeEndLogicalCore}" +
//                         $"  phys={stats.SlowRangeStartPhysicalCore}->{stats.SlowRangeEndPhysicalCore}" +
//                         $"  coreMigrations={stats.SlowCoreMigrations}  assistTiles={stats.SlowAssistTiles}");
//                 }
//                 else
//                 {
//                     Console.WriteLine($"{cases[index].Label,-26}: p50={averages[index]:F3} ms, p95={Percentile(sorted, 0.95):F3} ms, avg={measuredTotal / measureFrames:F3} ms");
//                 }
//             }
//             if (timingDiagnostics)
//             {
//                 NativeJobScheduler.TraceSetEnabled(false);
//                 NativeJobScheduler.SetTimingDiagnosticsEnabled(false);
//             }
//             return averages;
//         }
// 
//         private static void PrintTraceSummary(string label)
//         {
//             var events = new NativeTraceEvent[65_536];
//             int count = NativeJobScheduler.TraceReadAll(events, events.Length);
//             ulong dropped = NativeJobScheduler.TraceDroppedEvents();
//             ulong batchId = 0;
//             ulong publishNs = 0;
//             ulong completeEnterNs = 0;
//             ulong firstExecuteNs = ulong.MaxValue;
//             ulong lastExecuteNs = 0;
//             ulong finalizeNs = 0;
//             ulong handleCompleteNs = 0;
//             int claims = 0;
//             int mainClaims = 0;
//             var workerClaims = new Dictionary<int, int>();
//             var workerFirstExecute = new Dictionary<int, ulong>();
//             var workerCores = new Dictionary<int, HashSet<int>>();
//             var begins = new Dictionary<int, NativeTraceEvent>();
//             var durations = new List<(double Us, int Range, int Worker, int StartCore, int EndCore)>();
// 
//             for (int i = 0; i < count; ++i)
//             {
//                 ref readonly NativeTraceEvent traceEvent = ref events[i];
//                 if (traceEvent.EventType == NativeTraceEventType.Publish && traceEvent.BatchId != 0)
//                 {
//                     batchId = traceEvent.BatchId;
//                     publishNs = traceEvent.TimestampNs;
//                     break;
//                 }
//             }
// 
//             for (int i = 0; i < count && batchId != 0; ++i)
//             {
//                 NativeTraceEvent traceEvent = events[i];
//                 if (traceEvent.BatchId != batchId) continue;
//                 switch (traceEvent.EventType)
//                 {
//                     case NativeTraceEventType.CompleteEnter:
//                         completeEnterNs = traceEvent.TimestampNs;
//                         break;
//                     case NativeTraceEventType.Claim:
//                         ++claims;
//                         if (traceEvent.WorkerIndex < 0) ++mainClaims;
//                         else workerClaims[traceEvent.WorkerIndex] =
//                             workerClaims.GetValueOrDefault(traceEvent.WorkerIndex) + 1;
//                         break;
//                     case NativeTraceEventType.ExecuteBegin:
//                         begins[traceEvent.TileIndex] = traceEvent;
//                         if (!workerCores.TryGetValue(traceEvent.WorkerIndex, out HashSet<int>? beginCores))
//                         {
//                             beginCores = new HashSet<int>();
//                             workerCores[traceEvent.WorkerIndex] = beginCores;
//                         }
//                         if (traceEvent.ProcessorIndex >= 0)
//                             beginCores.Add(traceEvent.ProcessorIndex);
//                         firstExecuteNs = Math.Min(firstExecuteNs, traceEvent.TimestampNs);
//                         if (traceEvent.WorkerIndex >= 0 &&
//                             (!workerFirstExecute.TryGetValue(traceEvent.WorkerIndex, out ulong workerFirst) ||
//                                 traceEvent.TimestampNs < workerFirst))
//                         {
//                             workerFirstExecute[traceEvent.WorkerIndex] = traceEvent.TimestampNs;
//                         }
//                         break;
//                     case NativeTraceEventType.ExecuteEnd:
//                         lastExecuteNs = Math.Max(lastExecuteNs, traceEvent.TimestampNs);
//                         if (!workerCores.TryGetValue(traceEvent.WorkerIndex, out HashSet<int>? endCores))
//                         {
//                             endCores = new HashSet<int>();
//                             workerCores[traceEvent.WorkerIndex] = endCores;
//                         }
//                         if (traceEvent.ProcessorIndex >= 0)
//                             endCores.Add(traceEvent.ProcessorIndex);
//                         if (begins.TryGetValue(traceEvent.TileIndex, out NativeTraceEvent begin) &&
//                             traceEvent.TimestampNs >= begin.TimestampNs)
//                         {
//                             durations.Add(((traceEvent.TimestampNs - begin.TimestampNs) / 1000.0,
//                                 traceEvent.TileIndex, begin.WorkerIndex,
//                                 begin.ProcessorIndex, traceEvent.ProcessorIndex));
//                         }
//                         break;
//                     case NativeTraceEventType.FinalizeBegin:
//                         finalizeNs = traceEvent.TimestampNs;
//                         break;
//                     case NativeTraceEventType.HandleComplete:
//                         handleCompleteNs = traceEvent.TimestampNs;
//                         break;
//                 }
//             }
// 
//             durations.Sort(static (left, right) => left.Us.CompareTo(right.Us));
//             double rangeMinUs = durations.Count > 0 ? durations[0].Us : -1;
//             double rangeAvgUs = durations.Count > 0 ? durations.Sum(item => item.Us) / durations.Count : -1;
//             double rangeP95Us = durations.Count > 0 ?
//                 durations[(int)Math.Ceiling((durations.Count - 1) * 0.95)].Us : -1;
//             double rangeMaxUs = durations.Count > 0 ? durations[^1].Us : -1;
//             int slowRange = durations.Count > 0 ? durations[^1].Range : -1;
//             int slowWorker = durations.Count > 0 ? durations[^1].Worker : -1;
//             int slowStartCore = durations.Count > 0 ? durations[^1].StartCore : -1;
//             int slowEndCore = durations.Count > 0 ? durations[^1].EndCore : -1;
//             int coreMigrations = durations.Count(item =>
//                 item.StartCore >= 0 && item.EndCore >= 0 && item.StartCore != item.EndCore);
//             string workerCoreMap = string.Join(';', workerCores
//                 .OrderBy(item => item.Key)
//                 .Select(item => $"{(item.Key < 0 ? "M" : item.Key)}:{string.Join("/", item.Value.OrderBy(core => core))}"));
//             int workerMinClaims = workerClaims.Count > 0 ? workerClaims.Values.Min() : 0;
//             int workerMaxClaims = workerClaims.Count > 0 ? workerClaims.Values.Max() : 0;
//             double completeEnterUs = publishNs > 0 && completeEnterNs >= publishNs ?
//                 (completeEnterNs - publishNs) / 1000.0 : -1;
//             double firstExecuteUs = publishNs > 0 && firstExecuteNs != ulong.MaxValue && firstExecuteNs >= publishNs ?
//                 (firstExecuteNs - publishNs) / 1000.0 : -1;
//             double workerStartSpreadUs = workerFirstExecute.Count > 1 ?
//                 (workerFirstExecute.Values.Max() - workerFirstExecute.Values.Min()) / 1000.0 : 0;
//             double executeSpanUs = firstExecuteNs != ulong.MaxValue && lastExecuteNs >= firstExecuteNs ?
//                 (lastExecuteNs - firstExecuteNs) / 1000.0 : -1;
//             double finalizeGapUs = lastExecuteNs > 0 && finalizeNs >= lastExecuteNs ?
//                 (finalizeNs - lastExecuteNs) / 1000.0 : -1;
//             double completeGapUs = finalizeNs > 0 && handleCompleteNs >= finalizeNs ?
//                 (handleCompleteNs - finalizeNs) / 1000.0 : -1;
//             bool complete = batchId != 0 && publishNs > 0 && completeEnterNs > 0 &&
//                 claims > 0 && durations.Count == claims && finalizeNs > 0 && handleCompleteNs > 0;
// 
//             Console.WriteLine(
//                 $"  ── Trace ────────────────────────────────");
//             Console.WriteLine(
//                 $"     case={label}  batch={batchId}  events={count}  claims={claims}  " +
//                 $"workers={workerClaims.Count}  mainAssist={mainClaims}  " +
//                 $"result={(complete && dropped == 0 ? "OK" : "INCOMPLETE")}");
//             Console.WriteLine(
//                 $"     completeEnter={completeEnterUs:F3} us  firstExecute={firstExecuteUs:F3} us  " +
//                 $"startSpread={workerStartSpreadUs:F3} us  executeSpan={executeSpanUs:F3} us");
//             Console.WriteLine(
//                 $"     range[min/avg/P95/max]={rangeMinUs:F3}/{rangeAvgUs:F3}/{rangeP95Us:F3}/{rangeMaxUs:F3} us  " +
//                 $"slowTile={slowRange}  slowWorker={slowWorker}");
//             Console.WriteLine(
//                 $"     slowTileCore={slowStartCore}->{slowEndCore}  " +
//                 $"coreMigrations={coreMigrations}  " +
//                 $"finalizeGap={finalizeGapUs:F3} us  completeGap={completeGapUs:F3} us");
//             Console.WriteLine(
//                 $"     workerCoreMap={workerCoreMap}");
//             NativeJobScheduler.TraceClear();
//         }
// 
//         /// <summary>
//         /// 读数头部要能说清这批数字是哪个原生构建跑出来的：ISPC 目标取自生成器写下的编译命令行，
//         /// SIMD 级别取自 CMake 缓存。两处都找不到时打印查过的路径，不做猜测。
//         /// </summary>
//         private static string DescribeNativeBuildConfig()
//         {
//             string generatedDir = null;
//             for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
//             {
//                 string candidate = Path.Combine(dir.FullName, "samples", "EntJoySample", "NativeTranspiler_Generated");
//                 if (Directory.Exists(candidate))
//                 {
//                     generatedDir = candidate;
//                     break;
//                 }
//             }
//             if (generatedDir == null)
//                 return $"构建: 未找到 samples/EntJoySample/NativeTranspiler_Generated（从 {AppContext.BaseDirectory} 向上查找）";
// 
//             string ispcTarget = "未记录";
//             string cmakeLists = Path.Combine(generatedDir, "CMakeLists.txt");
//             if (File.Exists(cmakeLists))
//             {
//                 var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(cmakeLists), @"--target=([\w-]+)");
//                 if (match.Success) ispcTarget = match.Groups[1].Value;
//             }
// 
//             string simdLevel = "未记录";
//             string precision = "未记录";
//             string cache = Path.Combine(generatedDir, "build", "CMakeCache.txt");
//             if (File.Exists(cache))
//             {
//                 foreach (string line in File.ReadLines(cache))
//                 {
//                     if (line.StartsWith("NATIVE_SIMD_LEVEL:", StringComparison.Ordinal))
//                         simdLevel = line.Substring(line.IndexOf('=') + 1);
//                     else if (line.StartsWith("NATIVE_SIMD_MATH_PRECISION:", StringComparison.Ordinal))
//                         precision = line.Substring(line.IndexOf('=') + 1);
//                 }
//             }
//             return $"构建: ispc --target={ispcTarget}, NATIVE_SIMD_LEVEL={simdLevel}, NATIVE_SIMD_MATH_PRECISION={precision}, workers={NativeJobScheduler.JobWorkerCount}, cores={Environment.ProcessorCount}";
//         }
// 
//         private static double Percentile(double[] sorted, double percentile)
//         {
//             if (sorted.Length == 0) return 0;
//             double position = (sorted.Length - 1) * percentile;
//             int lower = (int)Math.Floor(position);
//             int upper = (int)Math.Ceiling(position);
//             if (lower == upper) return sorted[lower];
//             double weight = position - lower;
//             return sorted[lower] * (1.0 - weight) + sorted[upper] * weight;
//         }
// 
//         private static double RunBenchmark(string label, Action scheduleAndComplete)
//         {
//             for (int frame = 0; frame < WarmupFrames; frame++)
//             {
//                 scheduleAndComplete();
//             }
// 
//             double totalMilliseconds = 0;
//             for (int frame = 0; frame < MeasureFrames; frame++)
//             {
//                 long start = Stopwatch.GetTimestamp();
//                 scheduleAndComplete();
//                 long end = Stopwatch.GetTimestamp();
//                 double elapsed = (end - start) * 1000.0 / Stopwatch.Frequency;
//                 totalMilliseconds += elapsed;
//             }
// 
//             double average = totalMilliseconds / MeasureFrames;
//             Console.WriteLine($"{label,-14}: avg={average:F3} ms");
//             return average;
//         }
// 
//         private static double RunSleepBenchmark(string label, Action scheduleAndComplete)
//         {
//             for (int frame = 0; frame < SleepWarmupFrames; frame++)
//             {
//                 scheduleAndComplete();
//                 Thread.Sleep(FrameSleepMilliseconds);
//             }
// 
//             double totalMilliseconds = 0;
//             for (int frame = 0; frame < SleepMeasureFrames; frame++)
//             {
//                 long start = Stopwatch.GetTimestamp();
//                 scheduleAndComplete();
//                 long end = Stopwatch.GetTimestamp();
//                 double elapsed = (end - start) * 1000.0 / Stopwatch.Frequency;
//                 totalMilliseconds += elapsed;
//                 Thread.Sleep(FrameSleepMilliseconds);
//             }
// 
//             double average = totalMilliseconds / SleepMeasureFrames;
//             Console.WriteLine($"{label,-22}: avg={average:F3} ms");
//             return average;
//         }
// 
//         private void VerifyResults(string label, float epsilon)
//         {
//             var targets = new[]
//             {
//                 ("C++", _cppWorld),
//                 ("C++ Fast", _cppFastWorld),
//                 ("ISPC", _ispcWorld),
//                 ("C# Entity", _entityCsharpWorld),
//                 ("C++ Entity", _entityCppWorld),
//                 ("ISPC Entity", _entityIspcWorld),
//             };
// 
//             VerifyPositionWorlds(label, epsilon, _csharpWorld, targets);
//         }
// 
//         private void VerifySleepResults(string label, float epsilon)
//         {
//             var targets = new[]
//             {
//                 ("C++ Chunk", _sleepChunkCppWorld),
//                 ("ISPC Chunk", _sleepChunkIspcWorld),
//                 ("C# Entity", _sleepEntityCsharpWorld),
//                 ("C++ Entity", _sleepEntityCppWorld),
//                 ("ISPC Entity", _sleepEntityIspcWorld),
//             };
// 
//             VerifyPositionWorlds(label, epsilon, _sleepChunkCsharpWorld, targets);
//         }
// 
//         private void VerifyPositionWorlds(string label, float epsilon, World baselineWorld, (string Label, World World)[] targetWorlds)
//         {
//             var csharpChunks = GetPositionChunks(baselineWorld);
//             var targets = targetWorlds
//                 .Select(target => (target.Label, Chunks: GetPositionChunks(target.World)))
//                 .ToArray();
//             // 覆盖度断言：任一臂若少处理实体（漏块、块内提前退出），位置比对会与总数一起暴露。
//             int baselineTotal = 0;
//             foreach (var chunk in csharpChunks) baselineTotal += chunk.Count;
//             var totalCounts = new int[targets.Length];
//             for (int targetIndex = 0; targetIndex < targets.Length; targetIndex++)
//             {
//                 foreach (var chunk in targets[targetIndex].Chunks) totalCounts[targetIndex] += chunk.Count;
//             }
//             bool countsMatch = baselineTotal == EntityCount;
//             for (int targetIndex = 0; targetIndex < targets.Length; targetIndex++)
//             {
//                 if (totalCounts[targetIndex] != baselineTotal) countsMatch = false;
//             }
// 
//             float[] maxDiffs = new float[targets.Length];
//             int[] mismatchCounts = new int[targets.Length];
// 
//             for (int chunkIndex = 0; chunkIndex < csharpChunks.Length; chunkIndex++)
//             {
//                 var csharpChunk = csharpChunks[chunkIndex];
//                 int entityOffset = 0;
//                 for (int previousChunk = 0; previousChunk < chunkIndex; previousChunk++)
//                 {
//                     entityOffset += csharpChunks[previousChunk].Count;
//                 }
// 
//                 for (int targetIndex = 0; targetIndex < targets.Length; targetIndex++)
//                 {
//                     var target = targets[targetIndex];
//                     if (chunkIndex >= target.Chunks.Length)
//                     {
//                         mismatchCounts[targetIndex] += csharpChunk.Count;
//                         continue;
//                     }
// 
//                     var targetChunk = target.Chunks[chunkIndex];
//                     int count = Math.Min(csharpChunk.Count, targetChunk.Count);
// 
//                     for (int localIndex = 0; localIndex < count; localIndex++)
//                     {
//                         int entityIndex = entityOffset + localIndex;
//                         float2 csharp = csharpChunk.Positions[localIndex].Value;
//                         float2 actual = targetChunk.Positions[localIndex].Value;
//                         float diff = MathF.Max(MathF.Abs(csharp.x - actual.x), MathF.Abs(csharp.y - actual.y));
// 
//                         if (diff > epsilon)
//                         {
//                             mismatchCounts[targetIndex]++;
//                             if (mismatchCounts[targetIndex] <= 3)
//                             {
//                                 Console.WriteLine($"{target.Item1} mismatch entity {entityIndex}: C#=({csharp.x:F4},{csharp.y:F4}) {target.Item1}=({actual.x:F4},{actual.y:F4}) diff={diff:E4}");
//                             }
//                         }
// 
//                         if (diff > maxDiffs[targetIndex]) maxDiffs[targetIndex] = diff;
//                     }
// 
//                     if (targetChunk.Count != csharpChunk.Count)
//                     {
//                         mismatchCounts[targetIndex] += Math.Abs(targetChunk.Count - csharpChunk.Count);
//                     }
//                 }
//             }
// 
//             bool passed = countsMatch && mismatchCounts.All(count => count == 0);
//             string countsSummary = $"baseline={baselineTotal:N0}, targets=[{string.Join(", ", targets.Select((target, index) => $"{target.Label}={totalCounts[index]:N0}"))}]";
//             Console.WriteLine(passed
//                 ? $"{label,-13}: OK, {FormatVerifySummary(targets, maxDiffs)}, epsilon={epsilon:E4}, entities={countsSummary}"
//                 : $"{label,-13}: ERROR, {FormatMismatchSummary(targets, mismatchCounts)}, {FormatVerifySummary(targets, maxDiffs)}, epsilon={epsilon:E4}, entities={countsSummary}");
//         }
// 
//         private static string FormatVerifySummary((string Label, PositionChunkView[] Chunks)[] targets, float[] maxDiffs)
//         {
//             return string.Join(", ", targets.Select((target, index) => $"{target.Label}MaxDiff={maxDiffs[index]:E4}"));
//         }
// 
//         private static string FormatMismatchSummary((string Label, PositionChunkView[] Chunks)[] targets, int[] mismatchCounts)
//         {
//             return string.Join(", ", targets.Select((target, index) => $"{target.Label}Mismatch={mismatchCounts[index]:N0}"));
//         }
// 
//         private void VerifyExpectedPositions(string label, World world, int frameCount, float epsilon)
//         {
//             float expectedEpsilon = MathF.Max(epsilon, 0.01f);
//             var chunks = GetPositionChunks(world);
//             int entityIndex = 0;
//             int mismatchCount = 0;
//             float maxDiff = 0;
// 
//             foreach (var chunk in chunks)
//             {
//                 for (int localIndex = 0; localIndex < chunk.Count; localIndex++, entityIndex++)
//                 {
//                     float2 expected = CreateInitialPosition(entityIndex);
//                     float2 frameDelta = CreateInitialVelocity(entityIndex) * DeltaTime;
//                     for (int frame = 0; frame < frameCount; frame++) expected += frameDelta;
//                     float2 actual = chunk.Positions[localIndex].Value;
//                     float diff = MathF.Max(MathF.Abs(expected.x - actual.x), MathF.Abs(expected.y - actual.y));
//                     if (diff > maxDiff) maxDiff = diff;
//                     if (diff > expectedEpsilon) mismatchCount++;
//                 }
//             }
// 
//             bool passed = entityIndex == EntityCount && mismatchCount == 0;
//             Console.WriteLine(passed
//                 ? $"{label,-13}: OK, entities={entityIndex:N0}, MaxDiff={maxDiff:E4}, epsilon={expectedEpsilon:E4}"
//                 : $"{label,-13}: ERROR, entities={entityIndex:N0}, mismatches={mismatchCount:N0}, MaxDiff={maxDiff:E4}");
//         }
// 
//         private static void CreateEntities(World world) => CreateEntities(world, EntityCount);
// 
//         private static void CreateEntities(World world, int count)
//         {
//             var entityManager = world.EntityManager;
//             for (int index = 0; index < count; index++)
//             {
//                 var entity = entityManager.NewEntity(typeof(MovePosition), typeof(MoveVelocity));
//                 entityManager.Set(entity, new MovePosition { Value = CreateInitialPosition(index) });
//                 entityManager.Set(entity, new MoveVelocity { Value = CreateInitialVelocity(index) });
//             }
//         }
// 
//         private static float2 CreateInitialPosition(int index)
//         {
//             float x = index % 1920;
//             float y = index % 1080;
//             return new float2(x, y);
//         }
// 
//         private static float2 CreateInitialVelocity(int index)
//         {
//             float x = ((index * 17) % 201 - 100) * 0.25f;
//             float y = ((index * 31) % 201 - 100) * 0.25f;
//             return new float2(x, y);
//         }
// 
//         private PositionChunkView[] GetPositionChunks(World world)
//         {
//             var chunks = new List<PositionChunkView>();
//             var entityManager = world.EntityManager;
//             for (int archetypeIndex = 0; archetypeIndex < entityManager.ArchetypeCount; archetypeIndex++)
//             {
//                 var archetype = entityManager.Archetypes[archetypeIndex];
//                 if (archetype == null || !archetype.IsMatch(_query))
//                 {
//                     continue;
//                 }
// 
//                 foreach (var chunk in archetype.ChunkSpan)
//                 {
//                     if (chunk.EntityCount == 0)
//                     {
//                         continue;
//                     }
// 
//                     int positionTypeIndex = archetype.GetComponentTypeIndex<MovePosition>();
//                     chunks.Add(new PositionChunkView((MovePosition*)chunk.GetComponentArrayPointer(positionTypeIndex), chunk.EntityCount));
//                 }
//             }
// 
//             return chunks.ToArray();
//         }
// 
//         private readonly struct PositionChunkView
//         {
//             public readonly MovePosition* Positions;
//             public readonly int Count;
// 
//             public PositionChunkView(MovePosition* positions, int count)
//             {
//                 Positions = positions;
//                 Count = count;
//             }
//         }
// 
//         public void Dispose()
//         {
//             _sleepEntityIspcWorld.Dispose();
//             _sleepEntityCppWorld.Dispose();
//             _sleepEntityCsharpWorld.Dispose();
//             _sleepChunkIspcWorld.Dispose();
//             _sleepChunkCppWorld.Dispose();
//             _sleepChunkCsharpWorld.Dispose();
//             _entityIspcWorld.Dispose();
//             _entityCppWorld.Dispose();
//             _entityCsharpWorld.Dispose();
//             _ispcWorld.Dispose();
//             _cppFastWorld.Dispose();
//             _cppWorld.Dispose();
//             _csharpWorld.Dispose();
//         }
//     }
// 
// }
