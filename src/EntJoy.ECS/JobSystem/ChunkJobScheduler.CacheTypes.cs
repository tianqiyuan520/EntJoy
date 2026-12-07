using EntJoy.JobSystem;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        internal sealed class WorldScheduleCaches
        {
            public readonly Dictionary<ScheduleCacheKey, RawChunkScheduleCache> Raw = new();
            public readonly Dictionary<ScheduleCacheKey, RawChunkScheduleCache> Managed = new();
            public readonly Dictionary<ScheduleCacheKey, EntityBatchScheduleCache> Batches = new();
            private QueryBorrowToken? _structure;

            public void Refresh(QueryBorrowVersion version)
            {
                if (_structure is { Invalidated: false }) return;
                Clear();
                _structure = version.Borrow();
            }

            public void Clear()
            {
                Retire(Raw);
                Retire(Managed);
                Retire(Batches);
            }

            private static void Retire<TCache>(Dictionary<ScheduleCacheKey, TCache> entries)
                where TCache : ScheduleCacheLifetime
            {
                foreach (var entry in entries.Values) entry.Dispose();
                entries.Clear();
            }
        }

        internal readonly struct ScheduleCacheKey : IEquatable<ScheduleCacheKey>
        {
            private readonly QueryKey _query;
            private readonly int[] _requiredTypes;
            private readonly int _hash;

            public ScheduleCacheKey(QueryBuilder query, int[] requiredTypes, bool snapshot = false)
            {
                _query = new QueryKey(query, snapshot);
                _requiredTypes = snapshot && requiredTypes is { Length: > 0 }
                    ? (int[])requiredTypes.Clone() : requiredTypes;
                var hash = new HashCode();
                hash.Add(_query);
                foreach (int typeId in _requiredTypes.AsSpan()) hash.Add(typeId);
                _hash = hash.ToHashCode();
            }

            public bool Equals(ScheduleCacheKey other)
                => _query.Equals(other._query) && _requiredTypes.AsSpan().SequenceEqual(other._requiredTypes);

            public override bool Equals(object obj)
                => obj is ScheduleCacheKey other && Equals(other);

            public override int GetHashCode() => _hash;
        }

        internal abstract class ScheduleCacheLifetime : IDisposable
        {
            private static long s_nextLayoutId;
            public uint LayoutId { get; private set; }
            public readonly int PayloadCount;
            protected void* Payload { get; init; }
            private readonly object _gate = new();
            private int _leaseCount;
            private bool _retired;
            private bool _disposed;

            protected ScheduleCacheLifetime(int payloadCount) => PayloadCount = payloadCount;

            internal void EnableNativeLayoutCache()
            {
                // The native cache keys allocations, while structural versions belong to a world.
                // Zero disables caching after the 32-bit ABI runs out of unique IDs.
                long layoutId = Interlocked.Increment(ref s_nextLayoutId);
                LayoutId = (ulong)layoutId <= uint.MaxValue ? (uint)layoutId : 0;
            }

            ~ScheduleCacheLifetime() => Dispose();

            public IDisposable RetainLease(bool synchronous = false)
            {
                var lease = synchronous ? null : new CacheLease(this);
                lock (_gate)
                {
                    if (_disposed || Payload == null) throw new ObjectDisposedException(GetType().Name);
                    _leaseCount++;
                }
                return lease;
            }

            public void Dispose()
            {
                GC.SuppressFinalize(this);
                lock (_gate)
                {
                    _retired = true;
                    TryDisposeNowLocked();
                }
            }

            internal void ReleaseLease()
            {
                lock (_gate)
                {
                    _leaseCount--;
                    TryDisposeNowLocked();
                }
            }

            private void TryDisposeNowLocked()
            {
                if (!_retired || _leaseCount != 0 || _disposed) return;
                _disposed = true;
                Marshal.FreeHGlobal((IntPtr)Payload);
            }

            private sealed class CacheLease : IDisposable
            {
                private ScheduleCacheLifetime _owner;

                public CacheLease(ScheduleCacheLifetime owner) => _owner = owner;

                public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
            }
        }

        internal sealed class RawChunkScheduleCache : ScheduleCacheLifetime
        {
            public ChunkJobData* ChunksPtr => (ChunkJobData*)Payload;
            public int ChunkCount => PayloadCount;
            public readonly Archetype[] MatchingArchetypes;
            public readonly Chunk[]? ManagedChunkArray;

            public RawChunkScheduleCache(ReadOnlySpan<Chunk> chunks, QueryBuilder query,
                ReadOnlySpan<int> required, Archetype[] matchingArchetypes) : base(chunks.Length)
            {
                MatchingArchetypes = matchingArchetypes;
                Payload = BuildNativePayload(chunks, query, required);
            }

            public RawChunkScheduleCache(Chunk[] chunks, Archetype[] matchingArchetypes) : base(chunks.Length)
            {
                MatchingArchetypes = matchingArchetypes;
                ManagedChunkArray = chunks;
                Payload = BuildManagedPayload(chunks);
            }
        }

        internal sealed class EntityBatchScheduleCache : ScheduleCacheLifetime
        {
            public EntityBatchData* BatchesPtr => (EntityBatchData*)Payload;
            public int BatchCount => PayloadCount;

            public EntityBatchScheduleCache(ReadOnlySpan<Chunk> chunks, QueryBuilder query,
                ReadOnlySpan<int> required) : base(chunks.Length)
            {
                Payload = BuildEntityBatchPayload(chunks, query, required);
            }
        }
    }
}
