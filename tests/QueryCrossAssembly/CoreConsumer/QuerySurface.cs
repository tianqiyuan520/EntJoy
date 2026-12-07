using EntJoy.ECS;

public struct C0 : IComponentData { public int Value; }
public struct C1 : IComponentData { public int Value; }
public struct C2 : IComponentData { public int Value; }
public struct C3 : IComponentData { public int Value; }
public struct C4 : IComponentData { public int Value; }
public struct C5 : IComponentData { public int Value; }
public struct C6 : IComponentData { public int Value; }
public struct C7 : IComponentData { public int Value; }
public struct C8 : IComponentData { public int Value; }
public struct C9 : IComponentData { public int Value; }
public struct C10 : IComponentData { public int Value; }
public struct C11 : IComponentData { public int Value; }
public struct C12 : IComponentData { public int Value; }
public struct C13 : IComponentData { public int Value; }
public struct C14 : IComponentData { public int Value; }
public struct C15 : IComponentData { public int Value; }

public static class QuerySurface
{
    public static QuerySelection<C0, C1, C2> Triple(World world)
        => world.Query<C0, C1, C2>();

    public static ChunkEnumerable<C0, C1, C2, C3, C4, C5, C6, C7, C8, C9, C10, C11, C12, C13, C14, C15>
        Sixteen(World world)
        => world.QueryChunks<C0, C1, C2, C3, C4, C5, C6, C7, C8, C9, C10, C11, C12, C13, C14, C15>();
}
