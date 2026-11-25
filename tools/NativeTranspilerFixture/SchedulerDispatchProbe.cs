using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile]
public struct DispatchSerialJob : IJob
{
    public NativeArray<int> Proof;
    public void Execute() { Proof[0] += 1; }
}

[NativeTranspile]
public struct DispatchParallelJob : IJobParallelFor
{
    public NativeArray<int> Proof;
    public int JobIndex;
    public void Execute(int index) { if (index == 0) Proof[JobIndex] += 1; }
}

[NativeTranspile]
public unsafe struct DispatchRawParallelJob : IJobParallelFor
{
    public int* Proof;
    public int JobIndex;
    public void Execute(int index) { if (index == 0) Proof[JobIndex] += 1; }
}

[NativeTranspile]
public struct DispatchStampJob : IJobParallelFor
{
    public NativeArray<int> Stamp;
    public int JobIndex, Elements, Epoch;
    public void Execute(int index) { Stamp[JobIndex * Elements + index] = Epoch; }
}

[NativeTranspile]
public unsafe struct DispatchVisitJob : IJobParallelFor
{
    public NativeArray<int> Visits;
    public void Execute(int index)
    {
        int* ptr = (int*)Visits.GetUnsafePtr();
        System.Threading.Interlocked.Increment(ref ptr[index]);
    }
}

// Mirrors Unity BattleBenchDispatchFloor: the timer covers submission and completion;
// per-job counters and full-traversal checks are read outside the timed interval.
public static class SchedulerDispatchProbe
{
    public static unsafe void Run(string path, int warmup = 20)
    {
        var csv = new StringBuilder("probe,arm,metric,value\n");
        var iterations = new StringBuilder("arm,rep,ms\n");
        var proof = new NativeArray<int>(1024);
        var stamp = new NativeArray<int>(2 * 1024 * 1024);
        var handles = new JobHandle[1024];
        int epoch = 0;
        try
        {
            Measure("empty_serial_ijob", 1, 1, 0,
                [MethodImpl(MethodImplOptions.AggressiveOptimization)] () => new DispatchSerialJob { Proof = proof }.Schedule().Complete());
            foreach (int jobs in new[] { 1, 100, 1000 })
                Parallel($"empty_parallelfor_{jobs}", jobs, 1, 1);
            Parallel("empty_parallelfor_1000_pointer", 1000, 1, 1, useRawPointer: true);
            Parallel("empty_parallelfor_1000_pointer_batchscope", 1000, 1, 1,
                useBatchScope: true, useRawPointer: true);
            foreach (int jobs in new[] { 1, 100, 1000 })
                foreach (int batch in new[] { 1, 64, 1024 })
                    Parallel($"empty_parallelfor_jobs{jobs}_e1024_batch{batch}", jobs, 1024, batch);
            foreach (int batch in new[] { 1, 64, 1024 })
                Parallel($"empty_parallelfor_batch_sweep_batch{batch}", 1, 1000000, batch);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, csv.ToString());
            File.WriteAllText(Path.ChangeExtension(path, ".iters.csv"), iterations.ToString());
        }
        finally { proof.Dispose(); stamp.Dispose(); }

        void Parallel(string arm, int jobs, int elements, int batch,
            bool useBatchScope = false, bool useRawPointer = false)
        {
            epoch++;
            int[]? proofBefore = useRawPointer ? new int[jobs] : null;
            if (proofBefore != null)
                for (int j = 0; j < jobs; j++) proofBefore[j] = proof[j];
            if (useRawPointer)
            {
                int* proofPtr = (int*)proof.GetUnsafePtr();
                if (useBatchScope)
                {
                    using var scope = new BatchScope();
                    for (int j = 0; j < jobs; j++)
                    {
                        var job = new DispatchRawParallelJob { Proof = proofPtr, JobIndex = j };
                        scope.AddParallelFor(ref job, elements, batch);
                    }
                    JobHandle.CombineDependencies(scope.Submit()).Complete();
                }
                else
                {
                    for (int j = 0; j < jobs; j++)
                        handles[j] = new DispatchRawParallelJob { Proof = proofPtr, JobIndex = j }.Schedule(elements, batch);
                    JobHandle.CombineDependencies(handles).Complete();
                }
            }
            else if (useBatchScope)
            {
                using var scope = new BatchScope();
                for (int j = 0; j < jobs; j++)
                {
                    var job = new DispatchStampJob { Stamp = stamp, JobIndex = j, Elements = elements, Epoch = epoch };
                    scope.AddParallelFor(ref job, elements, batch);
                }
                JobHandle.CombineDependencies(scope.Submit()).Complete();
            }
            else
            {
                for (int j = 0; j < jobs; j++)
                    handles[j] = new DispatchStampJob { Stamp = stamp, JobIndex = j, Elements = elements, Epoch = epoch }.Schedule(elements, batch);
                JobHandle.CombineDependencies(handles).Complete();
            }
            if (proofBefore != null)
            {
                for (int j = 0; j < jobs; j++)
                    if (proof[j] != proofBefore[j] + 1)
                        throw new InvalidOperationException($"Execution proof failed: {arm} index={j}");
            }
            else
            {
                for (int i = 0; i < jobs * elements; i++)
                    if (stamp[i] != epoch) throw new InvalidOperationException($"Traversal proof failed: {arm} index={i}");
            }
            // Match the ahead-of-time compiled Unity host: the submission loop
            // must use optimized code throughout the timed repetitions.
            Measure(arm, jobs, elements, batch, [MethodImpl(MethodImplOptions.AggressiveOptimization)] () => {
                if (useRawPointer)
                {
                    int* proofPtr = (int*)proof.GetUnsafePtr();
                    if (useBatchScope)
                    {
                        using var scope = new BatchScope();
                        for (int j = 0; j < jobs; j++)
                        {
                            var job = new DispatchRawParallelJob { Proof = proofPtr, JobIndex = j };
                            scope.AddParallelFor(ref job, elements, batch);
                        }
                        JobHandle.CombineDependencies(scope.Submit()).Complete();
                    }
                    else
                    {
                        for (int j = 0; j < jobs; j++)
                            handles[j] = new DispatchRawParallelJob { Proof = proofPtr, JobIndex = j }.Schedule(elements, batch);
                        JobHandle.CombineDependencies(handles).Complete();
                    }
                }
                else
                {
                    for (int j = 0; j < jobs; j++)
                        handles[j] = new DispatchParallelJob { Proof = proof, JobIndex = j }.Schedule(elements, batch);
                    JobHandle.CombineDependencies(handles).Complete();
                }
            });
        }

        void Measure(string arm, int jobs, int elements, int batch, Action body)
        {
            int reps = (int)Math.Min(100, Math.Max(1, 80000000L / ((long)jobs * elements)));
            for (int i = 0; i < warmup; i++) body();
            var values = new double[reps];
            for (int i = 0; i < reps; i++)
            {
                long before = Sum();
                long start = Stopwatch.GetTimestamp();
                body();
                values[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (Sum() - before != jobs) throw new InvalidOperationException($"Execution proof failed: {arm}");
                iterations.Append(arm).Append(',').Append(i).Append(',').Append(values[i].ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
            }
            Array.Sort(values);
            double median = (values[(reps - 1) / 2] + values[reps / 2]) * 0.5;
            Row("median_ms", median); Row("min_ms", values[0]); Row("mean_ms", values.Average());
            Row("us_per_job", median * 1000 / jobs); Row("jobs", jobs); Row("elems_per_job", elements);
            Row("batch", batch); Row("reps", reps); Row("proof_fail_reps", 0);
            Console.WriteLine($"[JOBSYSTEM] {arm} median_ms={median:F6} jobs={jobs} proof=OK");

            long Sum() { long count = 0; for (int j = 0; j < jobs; j++) count += proof[j]; return count; }
            void Row(string metric, double value) => csv.Append("M4DISP,").Append(arm).Append(',').Append(metric).Append(',')
                .Append(value.ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
        }
    }
}
