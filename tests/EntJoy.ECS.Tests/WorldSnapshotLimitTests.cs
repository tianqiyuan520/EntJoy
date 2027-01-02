using System;
using System.IO;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class WorldSnapshotLimitTests
    {
        [Fact]
        public void Snapshot_ExceedingConfiguredBudgetIsRejectedOnTakeAndRestore()
        {
            int previous = WorldSnapshotLimits.MaxBytes;
            using var source = new World("SnapshotBudgetSource");
            var manager = source.EntityManager;
            var entity = manager.NewEntity(typeof(ByteFlags));
            manager.Set(entity, new ByteFlags { Enabled = true, Tag = 7 });
            try
            {
                WorldSnapshot snapshot = source.TakeSnapshot();
                Assert.True(snapshot.SizeBytes > 0);
                Assert.True(snapshot.DataBytes > 0);

                WorldSnapshotLimits.MaxBytes = (int)snapshot.SizeBytes - 1;
                Assert.Throws<InvalidOperationException>(() => source.TakeSnapshot());

                using var target = new World("SnapshotBudgetTarget");
                Assert.Throws<InvalidDataException>(() => target.Restore(snapshot));

                WorldSnapshotLimits.MaxBytes = previous;
                target.Restore(snapshot);
                Assert.Equal(7, target.EntityManager.GetComponent<ByteFlags>(entity).Tag);
            }
            finally
            {
                WorldSnapshotLimits.MaxBytes = previous;
            }
        }

        [Fact]
        public void SnapshotLimits_DefaultIsPositiveAndNegativeIsClamped()
        {
            int previous = WorldSnapshotLimits.MaxBytes;
            try
            {
                WorldSnapshotLimits.MaxBytes = -1;
                Assert.Equal(0, WorldSnapshotLimits.MaxBytes);
                WorldSnapshotLimits.MaxBytes = WorldSnapshotLimits.DefaultMaxBytes;
                Assert.Equal(256 * 1024 * 1024, WorldSnapshotLimits.MaxBytes);
            }
            finally
            {
                WorldSnapshotLimits.MaxBytes = previous;
            }
        }
    }
}
