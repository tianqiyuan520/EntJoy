// 停用：与 03_NativeTranspiler/AutoSIMDTest 定义同名 job/组件（生成器以简单名为键），整份注释保留备查
// using EntJoy.JobSystem;
// 
// namespace EntJoySample.IJobChunkMoveCompareTest
// {
//     public static class Program
//     {
//         public static void Main()
//         {
//             JobScheduler.Initialize();
// 
//             using var sample = new IJobChunkMoveCompareSample();
//             sample.Run();
// 
//             // 显式在主线程关停：`AppDomain.ProcessExit` 回调跑在非主线程上，原生侧会拒绝
//             // （防 worker 自 join 死锁）⇒ `[JOBPHYS]` 等 Shutdown 期诊断永不打印、原生资源不释放。
//             // 放在所有测量之后，不影响任何读数。
//             JobScheduler.Shutdown();
//         }
//     }
// }
