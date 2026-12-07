using EntJoy.ECS;

using var world = new World("CrossAssemblyQuery");
world.EntityManager.NewEntity(typeof(C0), typeof(C1), typeof(C2));

var selection = QuerySurface.Triple(world);
if (typeof(QuerySelection<C0, C1, C2>).Assembly != typeof(World).Assembly)
    throw new InvalidOperationException("3-arity query surface is not canonical in EntJoy.ECS.");

int seen = 0;
foreach (var chunk in selection)
    seen += chunk.Length;
if (seen != 1)
    throw new InvalidOperationException($"Expected one entity, saw {seen}.");

var sixteen = QuerySurface.Sixteen(world);
foreach (var _ in sixteen) { }
if (typeof(ChunkEnumerable<C0, C1, C2, C3, C4, C5, C6, C7, C8, C9, C10, C11, C12, C13, C14, C15>).Assembly
    != typeof(World).Assembly)
    throw new InvalidOperationException("16-arity chunk query surface is not canonical in EntJoy.ECS.");

Console.WriteLine("PASS QueryCrossAssembly");
