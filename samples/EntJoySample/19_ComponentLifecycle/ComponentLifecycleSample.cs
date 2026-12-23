//using System;
//using System.IO;
//using EntJoy.ECS;

//namespace EntJoySample.ComponentLifecycle
//{
//    // 模拟资源字段；真实项目可替换为自己的原生文本或容器句柄。
//    public struct OwnedToken : IDisposable, ICopyable<OwnedToken>, IComponentSnapshot<OwnedToken>
//    {
//        public int Handle;
//        public static int Copies;
//        public static int Disposals;

//        public void OnCopy(in OwnedToken src, ref OwnedToken dst)
//        {
//            Copies++;
//            dst.Handle = src.Handle;
//        }

//        public void Dispose()
//        {
//            if (Handle != 0) Disposals++;
//            Handle = 0;
//        }

//        public void WriteSnapshot(BinaryWriter writer) => writer.Write(Handle);
//        public void ReadSnapshot(BinaryReader reader) => Handle = reader.ReadInt32();
//    }

//    [ECSComponentLifecycle]
//    public partial struct GuardState : IComponentData
//    {
//        public int Rank;
//        public OwnedToken Token;
//    }

//    internal static class ComponentLifecycleSample
//    {
//        public static void Main()
//        {
//            using var world = new World("Component lifecycle");
//            var em = world.EntityManager;
//            Entity entity = em.NewEntity(typeof(GuardState));
//            em.Set(entity, new GuardState { Rank = 3, Token = new OwnedToken { Handle = 17 } });

//            OwnedToken.Copies = 0;
//            OwnedToken.Disposals = 0;

//            Entity clone = world.CloneEntities(new[] { entity })[0];
//            GuardState copied = em.GetComponent<GuardState>(clone);
//            if (copied.Rank != 3 || copied.Token.Handle != 17 || OwnedToken.Copies != 1)
//                throw new InvalidOperationException("Generated OnCopy hook failed.");
//            Console.WriteLine($"Copy: Rank={copied.Rank} Token={copied.Token.Handle} copies={OwnedToken.Copies}");

//            var snapshot = world.TakeSnapshot();
//            using (var restored = new World("Component lifecycle restored"))
//            {
//                restored.Restore(snapshot);
//                GuardState restoredState = restored.EntityManager.GetComponent<GuardState>(entity);
//                if (restoredState.Rank != 3 || restoredState.Token.Handle != 17)
//                    throw new InvalidOperationException("Generated snapshot hook failed.");
//                Console.WriteLine($"Snapshot: Rank={restoredState.Rank} Token={restoredState.Token.Handle}");
//            }

//            int disposedBefore = OwnedToken.Disposals;
//            em.DestroyEntity(entity);
//            em.DestroyEntity(clone);
//            int disposed = OwnedToken.Disposals - disposedBefore;
//            if (disposed != 2)
//                throw new InvalidOperationException("Generated Dispose hook did not dispose both resources.");
//            Console.WriteLine($"Dispose: disposals={disposed}");
//            Console.WriteLine("PASS: [ECSComponentLifecycle] generated Dispose, Copy and Snapshot");
//        }
//    }
//}
