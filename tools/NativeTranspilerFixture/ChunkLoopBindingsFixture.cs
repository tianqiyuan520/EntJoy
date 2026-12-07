using System.Reflection;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

public struct ChunkLoopValue : IComponentData
{
    public int Id, Limit, Count;
    public float Value;
}

public struct ChunkLoopTag : IComponentData { }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkPostIncrementJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkLoopValue>();
        for (int i = 0; i < values.Length; i++)
            values[i].Count++;
    }
}

[NativeTranspile]
public struct ScalarChunkReturnJob : IJobChunk
{
    public NativeArray<int> Steps;
    public int StepIndex;

    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        var first = values[0];
        StepIndex++;
        first.Count += Steps[StepIndex % Steps.Length];
        StepIndex--;
        values[0] = first;
        if (values.Length > 0) return;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopJob : IJobChunk
{
    public int Mode, Iterations;

    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (Mode == 0)
            {
                var delta = value.Limit > 2 ? 0.5f : 0.25f;
                for (int k = 0; k < 3; k++) value.Value += delta;
            }
            else if (Mode == 1)
            {
                for (int k = 0; k < Iterations; k += 2)
                {
                    if ((k & 3) == 0) continue;
                    value.Count += k;
                    if (k > value.Id % 7) break;
                }
            }
            else if (Mode == 2)
            {
                var end = value.Limit;
                for (int k = 0; k < end; k++)
                {
                    if ((k & 1) == 0) continue;
                    value.Value += k + 0.5f;
                    end--;
                    if (k > value.Id % 4) break;
                }
            }
            else if (Mode == 3)
            {
                for (int y = 0; y < 2; y++)
                    for (int x = 1; x <= value.Limit; x += 2)
                    {
                        if (x == 3) continue;
                        value.Count += x + y;
                        if (x > 7) break;
                    }
                { var x = 0.5f; value.Value += x; }
            }
            else if (Mode == 4)
            {
                for (int k = value.Limit; k >= 0; k -= 2)
                {
                    value.Count += k;
                    if (k == 2) break;
                }
            }
            else
            {
                for (int k = 0; k < chunk.Count; k++)
                {
                    if (k == value.Limit) break;
                    value.Count++;
                }
            }
            if (Mode == 2)
            {
                if ((value.Id & 1) == 0) values[index] = value;
            }
            else values[index] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            for (int k = 0; k < 3; k++)
            {
                if (value.Id % 11 == 5) return;
                value.Count++;
            }
            values[index] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopSnapshotJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            value.Value += 10;
            var snapshot = values[index].Value;
            for (int k = 0; k < 3; k++) value.Count++;
            value.Value = snapshot;
            values[index] = value;
        }
    }
}

public static unsafe class ChunkLoopBindingsFixture
{
    // 取「只收 Chunk」的那个内部构造：ArchetypeChunk 另有一个带 QueryReadState 的重载。
    private static readonly ConstructorInfo ViewConstructor = typeof(ArchetypeChunk)
        .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(c => c.GetParameters().Length == 1);

    public static void Run()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkLoopBindings");
            var types = new ComponentType[] { typeof(ChunkLoopValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            var query = new QueryBuilder().WithAll<ChunkLoopValue>();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
            for (int scenario = 0; scenario < 8; scenario++)
            {
                Fill(world);
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    // 真实 Chunk 的托管视图直接调用原始 C# Execute，绕过原生绑定。
                    var view = (ArchetypeChunk)ViewConstructor.Invoke(new object[] { chunk });
                    if (scenario < 6) new ChunkLoopJob { Mode = scenario, Iterations = 12 }.Execute(view, default);
                    else if (scenario == 6) new ChunkLoopReturnJob().Execute(view, default);
                    else new ChunkLoopSnapshotJob().Execute(view, default);
                }
                var expected = Read(world);
                for (int path = 0; path < 4; path++)
                {
                    Fill(world);
                    if (scenario < 6)
                    {
                        var job = new ChunkLoopJob { Mode = scenario, Iterations = 12 };
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopJob_F01A619737E3BC3A(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopJob_F01A619737E3BC3A(ref job, query, default, world).Complete();
                        else RunRaw(ref job, path, world, query, required);
                    }
                    else if (scenario == 6)
                    {
                        var job = new ChunkLoopReturnJob();
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopReturnJob_336C878115307878(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopReturnJob_336C878115307878(ref job, query, default, world).Complete();
                        else RunRaw(ref job, path, world, query, required);
                    }
                    else
                    {
                        var job = new ChunkLoopSnapshotJob();
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopSnapshotJob_3B702621364280FA(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopSnapshotJob_3B702621364280FA(ref job, query, default, world).Complete();
                        else RunRaw(ref job, path, world, query, required);
                    }
                    var actual = Read(world);
                    for (int i = 0; i < length; i++)
                    {
                        if (actual[i].Count != expected[i].Count || actual[i].Value != expected[i].Value)
                            throw new InvalidOperationException($"Chunk loop N={length}, scenario={scenario}, path={path}, index={i}: {actual[i].Count}/{expected[i].Count}, {actual[i].Value}/{expected[i].Value}");
                        comparisons++;
                    }
                }
            }
        }
        CheckScalarRangeReturn();
        CheckBatchColumnChangeMark();
        Console.WriteLine($"PASS: Chunk loop bindings: {comparisons} native/managed-source comparisons");
    }

    private static void CheckBatchColumnChangeMark()
    {
        using var world = new World("ChunkBatchColumnChangeMark");
        var manager = world.EntityManager;
        for (int i = 0; i < 65; i++) manager.NewEntity(typeof(ChunkLoopValue));
        Fill(world);
        var query = new QueryBuilder().WithAll<ChunkLoopValue>();
        var changed = world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<ChunkLoopValue>().WithChanged<ChunkLoopValue>());
        var job = new ChunkPostIncrementJob();
        manager.ClearAllChangedBitMasks();
        NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkPostIncrementJob_0966D74EDC69B557(ref job, query, world);
        CheckBatchResult(1);
        manager.ClearAllChangedBitMasks();
        NativeTranspiler.Bindings.NativeExports.Schedule_ChunkPostIncrementJob_0966D74EDC69B557(ref job, query, default, world).Complete();
        CheckBatchResult(2);
        var batchAdapter = GeneratedExports.EntityBatchAdapter<ChunkPostIncrementJob>();
        int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
        manager.ClearAllChangedBitMasks();
        ChunkJobScheduler.RunChunkImmediate(ref job, manager, query, batchAdapter, required, world);
        CheckBatchResult(3);
        manager.ClearAllChangedBitMasks();
        var handle = ChunkJobScheduler.ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize(
            ref job, manager, query, batchAdapter, required, 1, 1, world: world);
        NativeJobScheduler.Complete(ref handle);
        CheckBatchResult(4);

        void CheckBatchResult(int expected)
        {
            foreach (var value in Read(world))
                if (value.Count != expected)
                    throw new InvalidOperationException($"Batch index {value.Id} incremented to {value.Count}, expected {expected}.");
            int count = changed.CalculateEntityCount();
            if (count != 65)
                throw new InvalidOperationException($"Batch increment to {expected} marked {count} of 65 entities.");
        }
    }

    private static void CheckScalarRangeReturn()
    {
        using var world = new World("ScalarChunkRangeReturn");
        var manager = world.EntityManager;
        manager.NewEntity(typeof(ChunkLoopValue));
        manager.NewEntity(typeof(ChunkLoopValue), typeof(ChunkLoopTag));
        manager.ClearAllChangedBitMasks();
        var query = new QueryBuilder().WithAll<ChunkLoopValue>();
        using var steps = new NativeArray<int>(new[] { -10, 1 }, Allocator.Persistent);
        var job = new ScalarChunkReturnJob { Steps = steps };
        int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
        NativeTranspiler.Bindings.NativeExports.Schedule_ScalarChunkReturnJob_7AB82DE3F9EEF2A2(ref job, query, default, world).Complete();
        Check(1);
        manager.ClearAllChangedBitMasks();
        ChunkJobScheduler.RunChunkRangeImmediate(ref job, manager, query,
            GeneratedExports.ChunkRangeAdapter<ScalarChunkReturnJob>(), required, world);
        Check(2);
        manager.ClearAllChangedBitMasks();
        RunRaw(ref job, 2, world, query, required);
        Check(3);

        void Check(int expected)
        {
            if (Read(world).Count(value => value.Count == expected) != 2)
                throw new InvalidOperationException($"Scalar chunk return or field bindings failed on invocation {expected}.");
            var changed = world.GetOrCreateEntityQuery(new QueryBuilder().WithChanged<ChunkLoopValue>());
            if (changed.CalculateEntityCount() != 2)
                throw new InvalidOperationException("Scalar adapter did not mark the columns written in both chunks.");
        }
    }

    private static void RunRaw<T>(ref T job, int path, World world, QueryBuilder query, int[] required) where T : struct, IJobChunk
    {
        var handle = path == 2
            ? ChunkJobScheduler.ScheduleChunkRawWithWorkerCap(ref job, world.EntityManager, query,
                GeneratedExports.ChunkAdapter<T>(), required, 1, world: world)
            : ChunkJobScheduler.ScheduleChunkRangeRaw(ref job, world.EntityManager, query,
                GeneratedExports.ChunkRangeAdapter<T>(), required, world: world);
        NativeJobScheduler.Complete(ref handle);
    }

    private static void Fill(World world)
    {
        int id = 0;
        foreach (var archetype in world.EntityManager.GetAllArchetypes())
        foreach (var chunk in archetype.GetChunks())
        {
            var values = (ChunkLoopValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLoopValue>());
            for (int i = 0; i < chunk.EntityCount; i++, id++)
                values[i] = new ChunkLoopValue { Id = id, Limit = id % 9, Value = id % 13 * 0.25f };
        }
    }

    private static ChunkLoopValue[] Read(World world)
    {
        var result = new List<ChunkLoopValue>();
        foreach (var archetype in world.EntityManager.GetAllArchetypes())
        foreach (var chunk in archetype.GetChunks())
        {
            var values = (ChunkLoopValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLoopValue>());
            for (int i = 0; i < chunk.EntityCount; i++) result.Add(values[i]);
        }
        return result.ToArray();
    }
}
