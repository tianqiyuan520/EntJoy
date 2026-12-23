//using System.IO;
//using EntJoy.ECS;

//namespace EntJoySample.ECS;

//public struct CheckpointTeam : ISharedComponentData { public int Number; }
//public struct CheckpointActive : IComponentData, IEnableableComponent { public int Ticks; }
//public struct CheckpointOwner : IRelationComponent { public RelationSlot Target; }

//public struct CheckpointScore : IComponentData, IComponentSnapshot<CheckpointScore>
//{
//    public int Points;

//    public readonly void WriteSnapshot(BinaryWriter writer) => writer.Write(Points);
//    public void ReadSnapshot(BinaryReader reader) => Points = reader.ReadInt32();
//}

//internal static class SnapshotRuntimeExample
//{
//    private static void Main()
//    {
//        // 在首次使用组件前注册自定义快照读写。
//        ComponentTypeManager.RegisterSnapshot<CheckpointScore>();
//        using var source = new World("Before checkpoint");
//        var manager = source.EntityManager;
//        var owner = manager.NewEntity(Array.Empty<Type>());
//        var unit = manager.NewEntity(typeof(CheckpointTeam), typeof(CheckpointActive), typeof(CheckpointScore));
//        manager.SetSharedComponent(unit, new CheckpointTeam { Number = 2 });
//        manager.SetComponentEnabled<CheckpointActive>(unit, false);
//        manager.Set(unit, new CheckpointScore { Points = 42 });
//        manager.AddRelationship<CheckpointOwner>(unit, owner);

//        var snapshot = source.TakeSnapshot();
//        using var restored = new World("After checkpoint");
//        restored.Restore(snapshot);
//        var entities = restored.EntityManager;
//        int score = entities.GetComponent<CheckpointScore>(unit).Points;
//        if (score != 42 || entities.GetSharedComponent<CheckpointTeam>(unit).Number != 2 ||
//            entities.IsComponentEnabled<CheckpointActive>(unit) ||
//            !entities.TryGetRelationship<CheckpointOwner>(unit, out var target) || !target.Equals(owner))
//            throw new InvalidOperationException("Snapshot state did not round-trip.");

//        // 把关系两端一起克隆后，克隆实体应指向克隆出来的 owner。
//        var clones = entities.CloneEntities(new[] { owner, unit });
//        if (!entities.TryGetRelationship<CheckpointOwner>(clones[1], out target) || !target.Equals(clones[0]))
//            throw new InvalidOperationException("Expected the clone to reference its cloned owner.");
//        Console.WriteLine($"Snapshot: score={score}, team and enabled state restored; clone relationship remapped");
//    }
//}
