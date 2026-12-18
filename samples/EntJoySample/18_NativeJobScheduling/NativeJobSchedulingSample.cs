//using System;
//using EntJoy.Collections;
//using EntJoy.ECS;
//using EntJoy.JobSystem;
//using NativeTranspiler;
//using NativeTranspiler.Bindings;

//namespace EntJoySample.NativeJobScheduling
//{
//    public struct SchedPosition : IComponentData { public int Value; }

//    [NativeTranspile]
//    public struct SchedSingleJob : IJob
//    {
//        public NativeArray<int> Output;
//        public int Value;
//        public void Execute() { Output[0] = Value; }
//    }

//    [NativeTranspile]
//    public struct SchedForJob : IJobFor
//    {
//        public NativeArray<int> Output;
//        public int Base;
//        public void Execute(int index) { Output[index] = Base + index; }
//    }

//    [NativeTranspile]
//    public struct SchedParallelJob : IJobParallelFor
//    {
//        public NativeArray<int> Output;
//        public int Factor;
//        public void Execute(int index) { Output[index] = index * Factor; }
//    }

//    [NativeTranspile]
//    public struct SchedBatchJob : IJobParallelForBatch
//    {
//        public NativeArray<int> Output;
//        public void Execute(int startIndex, int count)
//        {
//            for (int i = startIndex; i < startIndex + count; i++) Output[i] = Output[i] + 1;
//        }
//    }

//    [NativeTranspile]
//    public struct SchedChunkJob : IJobChunk
//    {
//        public int Delta;
//        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
//        {
//            var positions = chunk.GetComponentDataSpan<SchedPosition>();
//            for (int i = 0; i < positions.Length; i++) positions[i].Value += Delta;
//        }
//    }

//    [NativeTranspile]
//    public struct SchedShiftJob : IJobEntity
//    {
//        public int Delta;
//        public void Execute(Entity entity, ref SchedPosition position) { position.Value += Delta; }
//    }

//    public static class NativeJobSchedulingSample
//    {
//        private const int ArrayLength = 4;

//        public static void Main()
//        {
//            JobScheduler.Initialize(new JobConfig { Workers = 2 });
//            try
//            {
//                Console.WriteLine($"Scheduler: {(JobScheduler.IsNative ? "native" : "managed")}; transpiled jobs: {NativeJobScheduler.CanUseTranspiledJobs}");
//                RunArrayJobs();
//                RunEcsJobs();
//            }
//            finally { JobScheduler.Shutdown(); }
//        }

//        private static void RunArrayJobs()
//        {
//            using var output = new NativeArray<int>(new int[ArrayLength], Allocator.Persistent);

//            var single = new SchedSingleJob { Output = output, Value = 7 };
//            single.Run();
//            int singleRun = output[0];
//            single.Value = 11;
//            single.Schedule().Complete();
//            Report("IJob", singleRun, output[0], 7, 11);

//            var forJob = new SchedForJob { Output = output, Base = 10 };
//            forJob.Run(ArrayLength);
//            int forRun = Sum(output);
//            forJob.Base = 20;
//            forJob.Schedule(ArrayLength).Complete();
//            Report("IJobFor", forRun, Sum(output), 46, 86);

//            var parallel = new SchedParallelJob { Output = output, Factor = 2 };
//            parallel.Run(ArrayLength);
//            int parallelRun = Sum(output);
//            parallel.Factor = 3;
//            parallel.Schedule(ArrayLength, innerBatchCount: 2).Complete();
//            Report("IJobParallelFor", parallelRun, Sum(output), 12, 18);

//            using var batchOutput = new NativeArray<int>(new int[ArrayLength], Allocator.Persistent);
//            var batch = new SchedBatchJob { Output = batchOutput };
//            batch.Run(ArrayLength);
//            int batchRun = Sum(batchOutput);
//            batch.Schedule(ArrayLength, innerBatchCount: 2).Complete();
//            Report("IJobParallelForBatch", batchRun, Sum(batchOutput), 4, 8);
//        }

//        private static void RunEcsJobs()
//        {
//            using var world = new World("NativeJobScheduling");
//            var entityManager = world.EntityManager;
//            Entity entity = entityManager.NewEntity(typeof(SchedPosition));
//            var query = new QueryBuilder().WithAll<SchedPosition>();
//            int ReadPosition() => entityManager.GetComponent<SchedPosition>(entity).Value;

//            var chunkJob = new SchedChunkJob { Delta = 1 };
//            chunkJob.Run(query, world);
//            int chunkRun = ReadPosition();
//            chunkJob.Delta = 2;
//            chunkJob.Schedule(query, world).Complete();
//            Report("IJobChunk", chunkRun, ReadPosition(), 1, 3);

//            var entityJob = new SchedShiftJob { Delta = 4 };
//            entityJob.Run(query, world);
//            int entityRun = ReadPosition();
//            entityManager.ClearAllChangedBitMasks();
//            var first = new SchedShiftJob { Delta = 5 }.Schedule(query, world);
//            var second = new SchedShiftJob { Delta = 6 }.Schedule(query, world, dependsOn: first);
//            second.Complete();
//            first.Complete();
//            int changed = 0;
//            foreach (var chunk in world.Query<SchedPosition>(query.WithChanged<SchedPosition>())) changed += chunk.Count;
//            if (ReadPosition() != 18 || changed != 1)
//                throw new InvalidOperationException($"IJobEntity: expected value 18 and one changed row; got {ReadPosition()} and {changed}.");
//            Console.WriteLine($"IJobEntity: Run={entityRun}, Schedule={ReadPosition()}, changed rows={changed}");
//        }

//        private static int Sum(NativeArray<int> values)
//        {
//            int sum = 0;
//            for (int i = 0; i < values.Length; i++) sum += values[i];
//            return sum;
//        }

//        private static void Report(string name, int run, int schedule, int expectedRun, int expectedSchedule)
//        {
//            if (run != expectedRun || schedule != expectedSchedule)
//                throw new InvalidOperationException($"{name}: Run={run}, Schedule={schedule}; expected Run={expectedRun}, Schedule={expectedSchedule}.");
//            Console.WriteLine($"{name}: Run={run}, Schedule={schedule}");
//        }
//    }
//}
