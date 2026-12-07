using System;
using System.Threading.Tasks;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class SafetyHandleExemptReuseTests
    {
        [Fact]
        public void RecycledHandleTracksJobsEvenWhenItsPredecessorWasExempt()
        {
            var exempt = SafetyHandleManager.Allocate();
            int index = exempt.Index;
            SafetyHandleManager.ExemptWriteTracking(exempt);
            SafetyHandleManager.Release(ref exempt);

            var handle = SafetyHandleManager.Allocate();
            Assert.Equal(index, handle.Index);
            nint previous = JobIdentity.CurrentContext;
            try
            {
                JobIdentity.SetCurrentContext(-1);
                SafetyHandleManager.CheckWriteAndThrow(handle);
                JobIdentity.SetCurrentContext(0);
                Assert.Throws<InvalidOperationException>(() => SafetyHandleManager.CheckReadAndThrow(handle));
            }
            finally
            {
                JobIdentity.SetCurrentContext(previous);
                SafetyHandleManager.ReleaseJobDeclarations(-1);
                SafetyHandleManager.Release(ref handle);
            }
        }

        [Fact]
        public void CleanupForAnOldGenerationLeavesTheNewOwnersReadersIntact()
        {
            var old = SafetyHandleManager.Allocate();
            var current = default(AtomicSafetyHandle);
            nint previous = JobIdentity.CurrentContext;
            try
            {
                JobIdentity.SetCurrentContext(-1);
                SafetyHandleManager.CheckReadAndThrow(old);
                SafetyHandleManager.ReleaseTemp(old);
                current = SafetyHandleManager.Allocate();
                Assert.Equal(old.Index, current.Index);

                JobIdentity.SetCurrentContext(-2);
                SafetyHandleManager.CheckReadAndThrow(current);
                SafetyHandleManager.ReleaseJobDeclarations(-1);
                JobIdentity.SetCurrentContext(0);

                Assert.Throws<InvalidOperationException>(() => SafetyHandleManager.CheckWriteAndThrow(current));
                Assert.False(SafetyHandleManager.Release(ref old));
                Assert.True(SafetyHandleManager.IsLive(current));
            }
            finally
            {
                JobIdentity.SetCurrentContext(previous);
                SafetyHandleManager.ReleaseJobDeclarations(-1);
                SafetyHandleManager.ReleaseJobDeclarations(-2);
                SafetyHandleManager.Release(ref current);
                SafetyHandleManager.Release(ref old);
            }
        }

        [Fact]
        public void ConcurrentReleaseOfCopiedHandleGrantsOwnershipOnce()
        {
            var handle = SafetyHandleManager.Allocate();
            var copy = handle;
            bool released = false;
            bool copyReleased = false;
            Parallel.Invoke(
                () => released = SafetyHandleManager.Release(ref handle),
                () => copyReleased = SafetyHandleManager.Release(ref copy));
            Assert.NotEqual(released, copyReleased);
        }

        [Fact]
        public void PoolGrowsPastTheFormerHandleLimit()
        {
            const int formerLimit = 1 << 20;
            var handles = new AtomicSafetyHandle[formerLimit + 1];
            int allocated = 0;
            try
            {
                for (; allocated < handles.Length; allocated++)
                    handles[allocated] = SafetyHandleManager.Allocate();
                Assert.True(handles[^1].Index >= formerLimit);
                Assert.True(SafetyHandleManager.IsLive(handles[0]));
                Assert.True(SafetyHandleManager.IsLive(handles[^1]));
            }
            finally
            {
                for (int i = 0; i < allocated; i++)
                    SafetyHandleManager.Release(ref handles[i]);
            }
        }
    }
}
