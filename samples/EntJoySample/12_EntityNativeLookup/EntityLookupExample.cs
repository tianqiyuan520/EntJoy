using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace EntJoySample.NativeLookup;

public struct LookupHealth : IComponentData { public int Points; }

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ReadEntitySlot : IJobParallelFor
{
    public NativeEntityLookup Lookup;
    public Entity Entity;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        if ((uint)Entity.Id >= (uint)Lookup.Length)
        {
            Output[index] = -1;
            return;
        }

        // Locate 按实体 ID 读取位置，版本匹配时才能使用槽位。
        var location = Lookup.Locate[Entity.Id];
        Output[index] = location.Version == Entity.Version ? location.SlotInChunk : -1;
    }
}

internal static class EntityLookupExample
{
    // 启用这个入口可以查看实体位置查询以及带版本校验的组件指针查询。
    // public static void Main()
    // {
    //     JobScheduler.Initialize(new JobConfig { Workers = 2 });
    //     try { Run(); }
    //     finally { JobScheduler.Shutdown(); }
    // }

    private static unsafe void Run()
    {
        using var world = new World("Entity lookup");
        var manager = world.EntityManager;
        var entity = manager.NewEntity(typeof(LookupHealth));
        manager.Set(entity, new LookupHealth { Points = 27 });

        // 查询视图借用 World 的位置表，在结构变动前用完。
        var lookup = manager.CreateNativeEntityLookup();
        if (!lookup.TryGet(entity.Id, out _, out int slot, out int version) || version != entity.Version)
            throw new InvalidOperationException("Entity location is missing or stale.");

        var archetype = manager.GetEntityInfoRef(entity.Id).Archetype;
        var health = manager.CreateNativeLookup<LookupHealth>(archetype);
        if (!health.TryResolveValidated(entity.Id, entity.Version, out var component) || component->Points != 27)
            throw new InvalidOperationException("Expected the health component in the selected archetype.");

        using var result = new NativeArray<int>(1);
        new ReadEntitySlot { Lookup = lookup, Entity = entity, Output = result }.Schedule(1).Complete();
        if (result[0] != slot) throw new InvalidOperationException("Host and job locations disagree.");

        manager.DestroyEntity(entity);
        var replacement = manager.NewEntity(typeof(LookupHealth));
        lookup = manager.CreateNativeEntityLookup();
        if (replacement.Id != entity.Id || !lookup.TryGet(entity.Id, out _, out _, out version) || version == entity.Version)
            throw new InvalidOperationException("A recycled ID must get a new version.");
        Console.WriteLine($"Lookup: slot={slot}, health=27, stale version rejected after ID reuse");
    }
}
