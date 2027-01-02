using System;
using EntJoy.ECS;
using EntJoy.JobSystem;

namespace EntJoy.Tools.InspectorE2E;

[ECSComponent]
public partial struct InspectorProbe
{
    public int Value;
}

[Read(typeof(InspectorProbe))]
public struct InspectorReadSystem : ISystem
{
}

[Write(typeof(InspectorProbe))]
[OrderAfter(typeof(InspectorReadSystem))]
public struct InspectorWriteSystem : ISystem
{
}

internal struct InspectorProbeJob : IJob
{
    public void Execute() => System.Threading.Thread.SpinWait(2000);
}

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], out int port))
            throw new ArgumentException("Usage: InspectorE2E <port>");
        using var world = new World("inspector-e2e");
        var em = world.EntityManager;
        Entity alpha = em.NewEntity(typeof(InspectorProbe));
        em.Set(alpha, new InspectorProbe { Value = 10 });
        Entity beta = em.NewEntity(typeof(InspectorProbe));
        em.Set(beta, new InspectorProbe { Value = 20 });
        var systems = new SystemRunner(world);
        systems.RegisterSystem<InspectorReadSystem>();
        systems.RegisterSystem<InspectorWriteSystem>();
        JobProfiler.Enabled = true;
        var probeJob = new InspectorProbeJob();
        JobScheduler.Schedule(ref probeJob).Complete();
        using var server = new WorldDebugServer(port);
        Console.WriteLine("READY");
        Console.WriteLine("INSPECTOR_TOKEN " + server.AccessToken);
        Console.Out.Flush();

        string? command;
        while ((command = Console.ReadLine()) != null)
        {
            switch (command.Trim())
            {
                case "INITIAL":
                    server.Publish(world, systems);
                    break;
                case "MUTATE1":
                    em.Set(alpha, new InspectorProbe { Value = 30 });
                    em.DestroyEntity(beta);
                    Entity gamma = em.NewEntity(typeof(InspectorProbe));
                    em.Set(gamma, new InspectorProbe { Value = 30 });
                    server.Publish(world, systems);
                    break;
                case "MUTATE2":
                    em.Set(alpha, new InspectorProbe { Value = 40 });
                    server.Publish(world, systems);
                    break;
                case "QUIT":
                    return;
                default:
                    continue;
            }
            Console.WriteLine("PUBLISHED");
            Console.Out.Flush();
        }
    }
}
