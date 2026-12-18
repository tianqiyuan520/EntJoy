using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

public struct ReadLink : IRelationComponent { public RelationSlot Target; public int Weight; }
public struct ReadLinkOutput : IComponentData { public int Value; }
public struct DuplicateAliasValue : IComponentData { public int Value; }
public struct DuplicateAliasOutput : IComponentData { public int Value; }

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct DuplicateAliasCpp : IJobEntity
{
    public void Execute(in DuplicateAliasValue first, ref DuplicateAliasValue second, ref DuplicateAliasOutput output)
    {
        second.Value = first.Value + 3;
        output.Value = second.Value;
    }
}

#if ENTJOY_FIXTURE_ISPC
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct DuplicateAliasIspc : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var first = chunk.GetComponentReadOnlyDataSpan<DuplicateAliasValue>();
        var second = chunk.GetComponentDataSpan<DuplicateAliasValue>();
        var output = chunk.GetComponentDataSpan<DuplicateAliasOutput>();
        for (int i = 0; i < chunk.Count; i++)
        {
            second[i].Value = first[i].Value + 5;
            output[i].Value = second[i].Value;
        }
    }
}
#endif

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ReadLinkCpp : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var links = chunk.GetComponentReadOnlyDataSpan<ReadLink>();
        var output = chunk.GetComponentDataSpan<ReadLinkOutput>();
        for (int i = 0; i < chunk.Count; i++) output[i].Value = links[i].Target.TargetId + links[i].Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]
public struct ReadLinkCppSimd : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var links = chunk.GetComponentReadOnlyDataNativeArray<ReadLink>();
        var output = chunk.GetComponentDataSpan<ReadLinkOutput>();
        for (int i = 0; i < chunk.Count; i++) output[i].Value = links[i].Target.TargetId + links[i].Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Disabled)]
public struct ReadLinkCppScalar : IJobEntity
{
    public void Execute(ReadLink link, ref ReadLinkOutput output)
    {
        link.Weight += 5;
        output.Value = link.Target.TargetId + link.Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ReadLinkCppCopy : IJobEntity
{
    public void Execute(ReadLink link, ref ReadLinkOutput output)
    {
        link.Weight += 5;
        output.Value = link.Target.TargetId + link.Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ReadLinkCppIn : IJobEntity
{
    public void Execute(in ReadLink link, ref ReadLinkOutput output)
        { output.Value = link.Target.TargetId + link.Weight; }
}

#if ENTJOY_FIXTURE_ISPC
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct ReadLinkIspc : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var links = chunk.GetComponentReadOnlyDataSpan<ReadLink>();
        var output = chunk.GetComponentDataSpan<ReadLinkOutput>();
        for (int i = 0; i < chunk.Count; i++) output[i].Value = links[i].Target.TargetId + links[i].Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct ReadLinkIspcArray : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var links = chunk.GetComponentReadOnlyDataNativeArray<ReadLink>();
        var output = chunk.GetComponentDataSpan<ReadLinkOutput>();
        for (int i = 0; i < chunk.Count; i++) output[i].Value = links[i].Target.TargetId + links[i].Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct ReadLinkIspcCopy : IJobEntity
{
    public void Execute(ReadLink link, ref ReadLinkOutput output)
    {
        link.Weight += 5;
        output.Value = link.Target.TargetId + link.Weight;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct ReadLinkIspcIn : IJobEntity
{
    public void Execute(in ReadLink link, ref ReadLinkOutput output)
        { output.Value = link.Target.TargetId + link.Weight; }
}
#endif

public static class RelationshipReadFixture
{
    public static void Run()
    {
        int comparisons = 0;
        foreach (int count in new[] { 1, 7, 8, 9, 63, 64, 65, 257, 4097 })
        {
            using var world = new World("RelationshipRead");
            var em = world.EntityManager;
            var target = em.NewEntity(Array.Empty<ComponentType>());
            var entities = new Entity[count];
            for (int i = 0; i < count; i++)
            {
                entities[i] = em.NewEntity(typeof(ReadLink), typeof(ReadLinkOutput));
                em.SetComponent(entities[i], new ReadLink { Target = RelationSlot.From(target), Weight = i * 3 });
            }
            var query = new QueryBuilder().WithAll<ReadLink>().WithAll<ReadLinkOutput>();
            int paths = 5;
#if ENTJOY_FIXTURE_ISPC
            paths = 9;
#endif
            for (int path = 0; path < paths; path++)
            for (int schedule = 0; schedule < 4; schedule++)
            {
                foreach (var entity in entities) em.SetComponent(entity, new ReadLinkOutput { Value = -1 });
                switch (path)
                {
                    case 0:
                    {
                        var job = new ReadLinkCpp();
                        if (schedule == 0) NativeExports.RunImmediate_ReadLinkCpp_8101CBFA1E71D7CD(ref job, query, world);
                        else if (schedule == 1) NativeExports.Schedule_ReadLinkCpp_8101CBFA1E71D7CD(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 1:
                    {
                        var job = new ReadLinkCppSimd();
                        if (schedule == 0) NativeExports.RunImmediate_ReadLinkCppSimd_4ADD88F596C70C58(ref job, query, world);
                        else if (schedule == 1) NativeExports.Schedule_ReadLinkCppSimd_4ADD88F596C70C58(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 2:
                    {
                        var job = new ReadLinkCppScalar();
                        if (schedule == 0) NativeExports.RunImmediate_ReadLinkCppScalar_7C4872A052E6F655(ref job, query, world);
                        else if (schedule == 1) NativeExports.Schedule_ReadLinkCppScalar_7C4872A052E6F655(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 3:
                    {
                        var job = new ReadLinkCppCopy();
                        if (schedule == 0) NativeExports.RunImmediate_ReadLinkCppCopy_86BEC771771A982C(ref job, query, world);
                        else if (schedule == 1) NativeExports.Schedule_ReadLinkCppCopy_86BEC771771A982C(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 4:
                    {
                        var job = new ReadLinkCppIn();
                        if (schedule == 0) NativeExports.RunImmediate_ReadLinkCppIn_BB871EF1815D48C6(ref job, query, world);
                        else if (schedule == 1) NativeExports.Schedule_ReadLinkCppIn_BB871EF1815D48C6(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
#if ENTJOY_FIXTURE_ISPC
                    case 5:
                    {
                        var job = new ReadLinkIspc();
            if (schedule == 0) NativeExports.RunImmediate_ReadLinkIspc_0C878131D98A6E15(ref job, query, world);
            else if (schedule == 1) NativeExports.Schedule_ReadLinkIspc_0C878131D98A6E15(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 6:
                    {
                        var job = new ReadLinkIspcArray();
            if (schedule == 0) NativeExports.RunImmediate_ReadLinkIspcArray_7E52E951AC87AB76(ref job, query, world);
            else if (schedule == 1) NativeExports.Schedule_ReadLinkIspcArray_7E52E951AC87AB76(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 7:
                    {
                        var job = new ReadLinkIspcCopy();
            if (schedule == 0) NativeExports.RunImmediate_ReadLinkIspcCopy_864D0E686EAAC674(ref job, query, world);
            else if (schedule == 1) NativeExports.Schedule_ReadLinkIspcCopy_864D0E686EAAC674(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
                    case 8:
                    {
                        var job = new ReadLinkIspcIn();
            if (schedule == 0) NativeExports.RunImmediate_ReadLinkIspcIn_9EB325F673BF148E(ref job, query, world);
            else if (schedule == 1) NativeExports.Schedule_ReadLinkIspcIn_9EB325F673BF148E(ref job, query, default, world).Complete();
                        else RunRaw(ref job, schedule, world, query);
                        break;
                    }
#endif
                }
                int extra = path == 2 || path == 3 || path == 7 ? 5 : 0;
                for (int i = 0; i < count; i++)
                {
                    var link = em.GetComponentReadOnly<ReadLink>(entities[i]);
                    var output = em.GetComponentReadOnly<ReadLinkOutput>(entities[i]);
                    if (link.Weight != i * 3 || !link.Target.ToEntity().Equals(target) || output.Value != target.Id + i * 3 + extra)
                        throw new InvalidOperationException($"Relationship read: count={count}, path={path}, schedule={schedule}, index={i}, output={output.Value}, weight={link.Weight}");
                    comparisons++;
                }
                if (em.GetRelationsOf<ReadLink>(target).Length != count) throw new InvalidOperationException("Reverse relation index mismatch.");
            }
        }
        RunDuplicateAlias();
#if ENTJOY_FIXTURE_ISPC
        RunDuplicateAliasIspc();
#endif
        Console.WriteLine($"PASS: Relationship readonly native kernels: {comparisons} comparisons");
    }

    private static void RunDuplicateAlias()
    {
        using var world = new World("DuplicateAlias");
        var em = world.EntityManager;
        var entities = new Entity[65];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = em.NewEntity(typeof(DuplicateAliasValue), typeof(DuplicateAliasOutput));
            em.SetComponent(entities[i], new DuplicateAliasValue { Value = i });
        }

        var query = new QueryBuilder().WithAll<DuplicateAliasValue>().WithAll<DuplicateAliasOutput>();
        var job = new DuplicateAliasCpp();
        NativeExports.RunImmediate_DuplicateAliasCpp_4903569A3A692080(ref job, query, world);
        for (int i = 0; i < entities.Length; i++)
        {
            if (em.GetComponentReadOnly<DuplicateAliasValue>(entities[i]).Value != i + 3
                || em.GetComponentReadOnly<DuplicateAliasOutput>(entities[i]).Value != i + 3)
                throw new InvalidOperationException($"Duplicate component column mapping failed at {i}.");
        }
    }

#if ENTJOY_FIXTURE_ISPC
    private static void RunDuplicateAliasIspc()
    {
        using var world = new World("DuplicateAliasIspc");
        var em = world.EntityManager;
        var entities = new Entity[65];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = em.NewEntity(typeof(DuplicateAliasValue), typeof(DuplicateAliasOutput));
            em.SetComponent(entities[i], new DuplicateAliasValue { Value = i });
        }

        var query = new QueryBuilder().WithAll<DuplicateAliasValue>().WithAll<DuplicateAliasOutput>();
        var job = new DuplicateAliasIspc();
            NativeExports.RunImmediate_DuplicateAliasIspc_C7D0666538453A72(ref job, query, world);
        for (int i = 0; i < entities.Length; i++)
        {
            if (em.GetComponentReadOnly<DuplicateAliasValue>(entities[i]).Value != i + 5
                || em.GetComponentReadOnly<DuplicateAliasOutput>(entities[i]).Value != i + 5)
                throw new InvalidOperationException($"ISPC duplicate component column mapping failed at {i}.");
        }
    }
#endif

    private static void RunRaw<T>(ref T job, int path, World world, QueryBuilder query) where T : struct
    {
        int[] required = { ComponentTypeManager.GetComponentType(typeof(ReadLink)).Id, ComponentTypeManager.GetComponentType(typeof(ReadLinkOutput)).Id };
        var handle = path == 2
            ? ChunkJobScheduler.ScheduleEntityRangeRawWithWorkerCapAndRangeSize(ref job, world.EntityManager, query,
                GeneratedExports.ChunkRangeAdapter<T>(), required, 1, 1, world: world)
            : ChunkJobScheduler.ScheduleChunkRangeRaw(ref job, world.EntityManager, query,
                GeneratedExports.ChunkRangeAdapter<T>(), required, world: world);
        NativeJobScheduler.Complete(ref handle);
    }
}
