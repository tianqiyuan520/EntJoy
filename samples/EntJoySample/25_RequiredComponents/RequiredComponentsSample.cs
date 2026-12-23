//using System;
//using EntJoy.ECS;

//namespace EntJoySample.RequiredComponentsSample
//{
//    public struct Position : IComponentData
//    {
//        public int X;
//        public int Y;
//    }

//    public struct Renderable : IComponentData
//    {
//        public int Mesh;
//    }

//    [RequireComponent(typeof(Position), typeof(Renderable))]
//    public struct Unit : IComponentData
//    {
//        public int Team;
//    }

//    internal static class RequiredComponentsSample
//    {
//        public static void Main()
//        {
//            using var world = new World("required components");
//            var em = world.EntityManager;
//            Entity auto = em.NewEntity(typeof(Unit));
//            var autoPosition = em.GetComponent<Position>(auto);
//            var autoRenderable = em.GetComponent<Renderable>(auto);
//            Console.WriteLine($"Auto: Position=({autoPosition.X},{autoPosition.Y}) Renderable={autoRenderable.Mesh}");

//            Entity explicitValues = world.Spawn()
//                .With(new Position { X = 10, Y = 20 })
//                .With(new Renderable())
//                .With(new Unit { Team = 3 })
//                .Build();
//            var explicitPosition = em.GetComponent<Position>(explicitValues);
//            Console.WriteLine($"Explicit: Position=({explicitPosition.X},{explicitPosition.Y}) Team={em.GetComponent<Unit>(explicitValues).Team}");

//            Entity runtime = em.NewEntity(Array.Empty<Type>());
//            em.AddComponent(runtime, new Position { X = 7, Y = 9 });
//            em.AddComponent(runtime, new Unit { Team = 2 });
//            var runtimePosition = em.GetComponent<Position>(runtime);
//            Console.WriteLine($"RuntimeAdd: Position=({runtimePosition.X},{runtimePosition.Y}) Renderable={em.GetComponent<Renderable>(runtime).Mesh} Team={em.GetComponent<Unit>(runtime).Team}");
//        }
//    }
//}
