using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class SnapshotByteFuzzTests
    {
        private static byte[] MutateSnapshot(byte[] valid, Random random, int iteration)
        {
            byte[] mutated = (byte[])valid.Clone();
            switch (iteration % 3)
            {
                case 0:
                    for (int flip = 0, count = 1 + random.Next(4); flip < count; flip++)
                        mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
                    break;
                case 1:
                    Array.Resize(ref mutated, random.Next(mutated.Length));
                    break;
                default:
                    int headerIndex = random.Next(3);
                    int value = headerIndex == 2 && random.Next(2) == 0
                        ? random.Next(0, 128)
                        : random.Next(int.MinValue, int.MaxValue);
                    BinaryPrimitives.WriteInt32LittleEndian(mutated.AsSpan(headerIndex * 4, 4), value);
                    break;
            }
            return mutated;
        }

        [Fact]
        public void NativeListSnapshot_RandomMutationKeepsTargetOnFailureOrValidatesSuccess()
        {
            using var source = new NativeList<int>(8, Allocator.Persistent);
            for (int i = 0; i < 8; i++) source.Add(i * 37 - 13);

            byte[] valid;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    source.WriteSnapshot(writer);
                valid = stream.ToArray();
            }

            Assert.True(valid.Length > 12);
            var random = new Random(0x5A17);
            for (int iteration = 0; iteration < 600; iteration++)
            {
                byte[] mutated = (byte[])valid.Clone();
                switch (iteration % 3)
                {
                    case 0:
                        for (int flip = 0, count = 1 + random.Next(4); flip < count; flip++)
                            mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
                        break;
                    case 1:
                        Array.Resize(ref mutated, random.Next(mutated.Length));
                        break;
                    default:
                        int headerIndex = random.Next(3);
                        int value = headerIndex == 2 && random.Next(2) == 0
                            ? random.Next(0, 128)
                            : random.Next(int.MinValue, int.MaxValue);
                        BinaryPrimitives.WriteInt32LittleEndian(mutated.AsSpan(headerIndex * 4, 4), value);
                        break;
                }

                using var target = new NativeList<int>(1, Allocator.Persistent);
                target.Add(101);
                target.Add(202);
                target.Add(303);
                try
                {
                    using var input = new MemoryStream(mutated, writable: false);
                    using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                    target.ReadSnapshot(reader);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    Assert.Equal(3, target.Length);
                    Assert.Equal(101, target[0]);
                    Assert.Equal(202, target[1]);
                    Assert.Equal(303, target[2]);
                    continue;
                }

                Assert.InRange(target.Length, 0, (mutated.Length - 12) / sizeof(int));
                for (int i = 0; i < target.Length; i++) _ = target[i];
            }
        }

        [Fact]
        public void NativeHashMapSnapshot_RandomMutationKeepsTargetOnFailureOrValidatesSuccess()
        {
            using var source = new NativeHashMap<int, int>(8, Allocator.Persistent);
            for (int i = 0; i < 8; i++) source.TryAdd(i * 17 - 31, i * 101);

            byte[] valid;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    source.WriteSnapshot(writer);
                valid = stream.ToArray();
            }

            Assert.True(valid.Length > 12);
            var random = new Random(0x4A71);
            for (int iteration = 0; iteration < 400; iteration++)
            {
                byte[] mutated = (byte[])valid.Clone();
                switch (iteration % 3)
                {
                    case 0:
                        for (int flip = 0, count = 1 + random.Next(4); flip < count; flip++)
                            mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
                        break;
                    case 1:
                        Array.Resize(ref mutated, random.Next(mutated.Length));
                        break;
                    default:
                        int headerIndex = random.Next(3);
                        int value = headerIndex == 2 && random.Next(2) == 0
                            ? random.Next(0, 64)
                            : random.Next(int.MinValue, int.MaxValue);
                        BinaryPrimitives.WriteInt32LittleEndian(mutated.AsSpan(headerIndex * 4, 4), value);
                        break;
                }

                using var target = new NativeHashMap<int, int>(4, Allocator.Persistent);
                target.TryAdd(-1, -11);
                target.TryAdd(-2, -22);
                try
                {
                    using var input = new MemoryStream(mutated, writable: false);
                    using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                    target.ReadSnapshot(reader);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    Assert.Equal(2, target.Count);
                    Assert.True(target.TryGetValue(-1, out int first) && first == -11);
                    Assert.True(target.TryGetValue(-2, out int second) && second == -22);
                    continue;
                }

                Assert.InRange(target.Count, 0, (mutated.Length - 12) / (2 * sizeof(int)));
            }
        }

        [Fact]
        public void NativeHashSetSnapshot_RandomMutationKeepsTargetOnFailureOrValidatesSuccess()
        {
            using var source = new NativeHashSet<int>(8, Allocator.Persistent);
            for (int i = 0; i < 8; i++) source.Add(i * 17 - 31);
            byte[] valid;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    source.WriteSnapshot(writer);
                valid = stream.ToArray();
            }

            var random = new Random(0x51A7);
            for (int iteration = 0; iteration < 400; iteration++)
            {
                byte[] mutated = MutateSnapshot(valid, random, iteration);
                using var target = new NativeHashSet<int>(4, Allocator.Persistent);
                target.Add(-1);
                target.Add(-2);
                try
                {
                    using var input = new MemoryStream(mutated, writable: false);
                    using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                    target.ReadSnapshot(reader);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    Assert.Equal(2, target.Count);
                    Assert.True(target.Contains(-1) && target.Contains(-2));
                    continue;
                }
                Assert.InRange(target.Count, 0, (mutated.Length - 12) / sizeof(int));
            }
        }

        [Fact]
        public void NativeQueueSnapshot_RandomMutationKeepsTargetOnFailureOrValidatesSuccess()
        {
            using var source = new NativeQueue<int>(8, Allocator.Persistent);
            for (int i = 0; i < 8; i++) source.Enqueue(i * 11 + 3);
            byte[] valid;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    source.WriteSnapshot(writer);
                valid = stream.ToArray();
            }

            var random = new Random(0x2E1D);
            for (int iteration = 0; iteration < 300; iteration++)
            {
                byte[] mutated = MutateSnapshot(valid, random, iteration);
                using var target = new NativeQueue<int>(2, Allocator.Persistent);
                target.Enqueue(101);
                target.Enqueue(202);
                try
                {
                    using var input = new MemoryStream(mutated, writable: false);
                    using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                    target.ReadSnapshot(reader);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    Assert.Equal(2, target.Count);
                    Assert.True(target.TryPeek(out int first) && first == 101);
                    continue;
                }
                Assert.InRange(target.Count, 0, (mutated.Length - 12) / sizeof(int));
            }
        }

        [Fact]
        public void NativeRingQueueSnapshot_RandomMutationKeepsTargetOnFailureOrValidatesSuccess()
        {
            using var source = new NativeRingQueue<int>(8, Allocator.Persistent);
            for (int i = 0; i < 8; i++) source.Enqueue(i * 13 - 5);
            byte[] valid;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    source.WriteSnapshot(writer);
                valid = stream.ToArray();
            }

            var random = new Random(0x3C5F);
            for (int iteration = 0; iteration < 300; iteration++)
            {
                byte[] mutated = MutateSnapshot(valid, random, iteration);
                using var target = new NativeRingQueue<int>(3, Allocator.Persistent);
                target.Enqueue(303);
                target.Enqueue(404);
                try
                {
                    using var input = new MemoryStream(mutated, writable: false);
                    using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
                    target.ReadSnapshot(reader);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    Assert.Equal(2, target.Count);
                    Assert.True(target.TryPeek(out int first) && first == 303);
                    continue;
                }
                Assert.InRange(target.Count, 0, target.Capacity);
            }
        }

    }
}
