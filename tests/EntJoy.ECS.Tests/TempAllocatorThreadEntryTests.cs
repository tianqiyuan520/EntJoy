using System.Collections;
using System.Reflection;
using System.Threading;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class TempAllocatorThreadEntryTests
    {
        [Fact]
        public void ResetRemovesEntriesOwnedByExitedThreads()
        {
            var worker = new Thread(() => TempAllocator.Alloc(32, -1));
            worker.Start();
            worker.Join();

            TempAllocator.Reset();

            var entriesField = typeof(TempAllocator).GetField("s_entries", BindingFlags.NonPublic | BindingFlags.Static)!;
            var entries = (IList)entriesField.GetValue(null)!;
            foreach (var entry in entries)
            {
                var ownerField = entry!.GetType().GetField("Owner", BindingFlags.Public | BindingFlags.Instance)!;
                Assert.NotSame(worker, ownerField.GetValue(entry));
            }
        }
    }
}
