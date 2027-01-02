using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [Collection(nameof(SchedulerLifecycleCollection))]
    public class NativeHandleFuzzTests
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DependencyProbeJob : IJob
        {
            public int Node;
            public int[] State, Visits, Failures, Dependencies;

            public void Execute()
            {
                for (int i = 0; i < Dependencies.Length; i++)
                    if (Volatile.Read(ref State[Dependencies[i]]) == 0)
                        Interlocked.Increment(ref Failures[0]);
                Volatile.Write(ref State[Node], 1);
                Interlocked.Increment(ref Visits[Node]);
            }
        }

        [Fact]
        public void RandomizedLifecycle_PreservesDependenciesAndReleasesAllHandleStates()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            Assert.True(NativeJobCore.TryGetLiveHandleStateCount(out long baseline));

            foreach (int seed in new[] { 1, 17, 97, 1234 })
            {
                var random = new Random(seed);
                const int maxNodes = 96;
                var state = new int[maxNodes];
                var visits = new int[maxNodes];
                var failures = new int[1];
                var live = new List<(NativeJobHandle Handle, int Node)>(maxNodes);
                int nextNode = 0;

                for (int operation = 0; operation < 80; operation++)
                {
                    if (live.Count != 0 && random.Next(100) < 20)
                    {
                        int completed = random.Next(live.Count);
                        var handle = live[completed].Handle;
                        NativeJobScheduler.Complete(ref handle);
                        NativeJobScheduler.Release(handle);
                        live.RemoveAt(completed);
                        continue;
                    }

                    NativeJobHandle? dependency = null;
                    int[] dependencies = Array.Empty<int>();
                    if (live.Count != 0 && random.Next(100) < 60)
                    {
                        int picked = random.Next(live.Count);
                        dependency = live[picked].Handle;
                        dependencies = new[] { live[picked].Node };
                    }

                    int node = nextNode++;
                    var job = new DependencyProbeJob
                    {
                        Node = node, State = state, Visits = visits, Failures = failures, Dependencies = dependencies
                    };
                    var scheduled = NativeJobScheduler.Schedule(ref job, dependency);
                    live.Add((scheduled, node));
                }

                foreach (var entry in live)
                {
                    var handle = entry.Handle;
                    NativeJobScheduler.Complete(ref handle);
                    NativeJobScheduler.Release(handle);
                }
                Assert.Equal(0, failures[0]);
                for (int node = 0; node < nextNode; node++)
                    Assert.Equal(1, visits[node]);
            }

            Assert.True(NativeJobCore.DrainAllCore());
            Assert.True(SpinWait.SpinUntil(() =>
            {
                NativeJobCore.TryGetLiveHandleStateCount(out long remaining);
                return remaining == baseline;
            }, TimeSpan.FromSeconds(5)), "native handle state leaked or could not drain");
        }
    }
}
