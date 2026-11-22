using EntJoy.JobSystem;

namespace EntJoySample.ECS;

public static class Program
{
    public static void Main()
    {
        JobScheduler.Initialize();
        try
        {
            QueryIntervalTraversalDemo.Run();
            QueryIterationSafetyDemo.Run();
            NativeEcsTraversalDemo.Run();
        }
        finally
        {
            JobScheduler.Shutdown();
        }
    }
}
