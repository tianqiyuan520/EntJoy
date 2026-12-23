//using System;
//using EntJoy.ECS;

//public struct FA : IComponentData { public int Value; }
//public struct FB : IComponentData { public int Value; }
//public struct FC : IComponentData { public int Value; }
//public struct FD : IComponentData { public int Value; }
//public struct FE : IComponentData { public int Value; }
//public struct FF : IComponentData { public int Value; }
//public struct FMaterial : ISharedComponentData { public int Value; }
//public struct FEnabled : IComponentData, IEnableableComponent { public int Value; }
//public struct FRel : IRelationComponent, IComponentData { public RelationSlot Target; }

//// 三种实体级过滤在 2..6 组件下的命中数：同一批实体、同一组过滤值，只有组件数在变。
//internal static class ArityFilterTest
//{
//    private const int Entities = 1000;
//    private const int Half = Entities / 2;

//    private static int s_failures;

//    private static void Main()
//    {
//        for (int n = 2; n <= 6; n++) Check(n);
//        Console.WriteLine(s_failures == 0 ? "ARITY_FILTER all-ok" : $"ARITY_FILTER failures={s_failures}");
//        Environment.ExitCode = s_failures == 0 ? 0 : 1;
//    }

//    private static void Check(int n)
//    {
//        using var world = new World($"arity-filter-{n}", threadSafe: false);
//        var em = world.EntityManager;
//        var target = em.NewEntity(typeof(FA));
//        var other = em.NewEntity(typeof(FA));
//        var full = FullTypes(n);
//        var material = new FMaterial { Value = 1 };

//        for (int i = 0; i < Entities; i++)
//        {
//            var e = em.NewEntity(full);
//            em.Set(e, new FB { Value = 1 });
//            if (n >= 3) em.Set(e, new FC { Value = 2 });
//            if (n >= 4) em.Set(e, new FD { Value = 3 });
//            if (n >= 5) em.Set(e, new FE { Value = 4 });
//            if (n >= 6) em.Set(e, new FF { Value = 5 });
//            em.SetSharedComponent(e, new FMaterial { Value = i < Half ? 1 : 2 });
//            em.SetComponentEnabled<FEnabled>(e, i < Half);
//            em.AddRelationship<FRel>(e, i < Half ? target : other);
//        }

//        Report($"n={n} shared", CountShared(world, n, material), Half);
//        Report($"n={n} enabled", CountEnabled(world, n), Half);
//        Report($"n={n} relationship", CountRelation(world, n, target), Half);
//        Report($"n={n} chained", CountChained(world, n, material, target), Half);
//        if (n >= 3) Report($"n={n} builder-none-required", CountBuilderNoneRequired(world, n), 0);
//    }

//    // 复用 builder 表达集合条件：把查询自带的 FC 列排除掉，命中数必须是 0。
//    private static int CountBuilderNoneRequired(World world, int n)
//    {
//        var builder = new QueryBuilder().WithNone<FC>();
//        switch (n)
//        {
//            case 3: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC>(builder)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 4: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD>(builder)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 5: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE>(builder)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            default: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE, FF>(builder)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//        }
//    }

//    // 三个过滤串起来：链式调用必须能组合，且组合后结果仍按三个条件同时成立收敛。
//    private static int CountChained(World world, int n, FMaterial material, Entity target)
//    {
//        switch (n)
//        {
//            case 2: { int c = 0; foreach (var chunk in world.Query<FA, FB>().WithShared(material).WithEnabled<FEnabled>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 3: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC>().WithShared(material).WithEnabled<FEnabled>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 4: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD>().WithShared(material).WithEnabled<FEnabled>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 5: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE>().WithShared(material).WithEnabled<FEnabled>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            default: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE, FF>().WithShared(material).WithEnabled<FEnabled>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//        }
//    }

//    private static Type[] FullTypes(int n)
//    {
//        var all = new[] { typeof(FA), typeof(FB), typeof(FC), typeof(FD), typeof(FE), typeof(FF) };
//        var full = new Type[n + 3];
//        Array.Copy(all, full, n);
//        full[n] = typeof(FMaterial);
//        full[n + 1] = typeof(FEnabled);
//        full[n + 2] = typeof(FRel);
//        return full;
//    }

//    private static void Report(string name, int actual, int expected)
//    {
//        bool ok = actual == expected;
//        if (!ok) s_failures++;
//        Console.WriteLine($"ARITY_FILTER {name} expected={expected} actual={actual} ok={ok}");
//    }

//    private static int CountShared(World world, int n, FMaterial material)
//    {
//        switch (n)
//        {
//            case 2: { int c = 0; foreach (var chunk in world.Query<FA, FB>().WithShared(material)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 3: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC>().WithShared(material)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 4: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD>().WithShared(material)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 5: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE>().WithShared(material)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            default: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE, FF>().WithShared(material)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//        }
//    }

//    private static int CountEnabled(World world, int n)
//    {
//        switch (n)
//        {
//            case 2: { int c = 0; foreach (var chunk in world.Query<FA, FB>().WithEnabled<FEnabled>()) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 3: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC>().WithEnabled<FEnabled>()) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 4: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD>().WithEnabled<FEnabled>()) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 5: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE>().WithEnabled<FEnabled>()) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            default: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE, FF>().WithEnabled<FEnabled>()) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//        }
//    }

//    private static int CountRelation(World world, int n, Entity target)
//    {
//        switch (n)
//        {
//            case 2: { int c = 0; foreach (var chunk in world.Query<FA, FB>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 3: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 4: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            case 5: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//            default: { int c = 0; foreach (var chunk in world.Query<FA, FB, FC, FD, FE, FF>().WithRelationship<FRel>(target)) c += chunk.ReadOnlySpan<FA>().Length; return c; }
//        }
//    }
//}
