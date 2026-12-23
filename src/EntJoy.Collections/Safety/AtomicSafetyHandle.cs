using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>容器安全句柄。索引和代际各占 32 位，代际的符号位表示只读。</summary>
    public struct AtomicSafetyHandle : IEquatable<AtomicSafetyHandle>
    {
        private readonly int _index;
        private readonly int _version;

        public bool IsReadOnly => _version < 0;
        public int Index => _index;
        public int Version => _version < 0 ? -_version : _version;

        internal AtomicSafetyHandle(int index, int version, bool isReadOnly)
        {
            _index = index;
            _version = isReadOnly ? -version : version;
        }

        public bool Equals(AtomicSafetyHandle other) => _index == other._index && _version == other._version;
        public override bool Equals(object obj) => obj is AtomicSafetyHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_index, _version);
        public static bool operator ==(AtomicSafetyHandle left, AtomicSafetyHandle right) => left.Equals(right);
        public static bool operator !=(AtomicSafetyHandle left, AtomicSafetyHandle right) => !left.Equals(right);
    }

    internal static class SafetyHandleManager
    {
        internal enum SafetyHandleState : byte
        {
            Uncreated = 0,
            Live = 1,
            Released = 2,
        }

        private struct Slot
        {
            public int Generation; // Positive while active, negative after release.
            public int NextFree;
            public nint BufferVersion;
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            public nint Writer;
            public nint LastReader;
            public int Readers;
            public bool Exempt;
#endif
        }

        private static readonly int PageShift = BitOperations.Log2((uint)(Environment.SystemPageSize / Unsafe.SizeOf<Slot>()));
        private static readonly int SlotsPerPage = 1 << PageShift;
        private static readonly object Gate = new();
        private static Slot[][] _pages = Array.Empty<Slot[]>();
        private static int _nextIndex;
        private static int _freeIndex = -1;
        internal static readonly AtomicSafetyHandle DisposedHandle = CreateDisposedHandle();

        private static AtomicSafetyHandle CreateDisposedHandle()
        {
            var handle = Allocate();
            var stale = new AtomicSafetyHandle(handle.Index, handle.Version, isReadOnly: false);
            Release(ref handle);
            return stale;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref Slot FindSlot(int index)
        {
            if ((uint)index >= (uint)Volatile.Read(ref _nextIndex)) return ref Unsafe.NullRef<Slot>();
            return ref Volatile.Read(ref _pages)[index >> PageShift][index & (SlotsPerPage - 1)];
        }

        public static AtomicSafetyHandle Allocate()
        {
            lock (Gate)
            {
                if (_freeIndex >= 0)
                {
                    int index = _freeIndex;
                    ref var slot = ref FindSlot(index);
                    _freeIndex = slot.NextFree;
                    int generation = 1 - slot.Generation;
                    Volatile.Write(ref slot.Generation, generation);
                    return new AtomicSafetyHandle(index, generation, isReadOnly: false);
                }

                int newIndex = _nextIndex;
                if (newIndex == int.MaxValue) throw new InvalidOperationException("Safety handle index space exhausted.");
                int pageIndex = newIndex >> PageShift;
                var pages = _pages;
                if (pageIndex >= pages.Length)
                {
                    int capacity = Math.Max(pageIndex + 1, checked(pages.Length * 2));
                    Array.Resize(ref pages, capacity);
                    Volatile.Write(ref _pages, pages);
                }
                var page = pages[pageIndex] ??= new Slot[SlotsPerPage];
                page[newIndex & (SlotsPerPage - 1)].Generation = 1;
                Volatile.Write(ref _nextIndex, newIndex + 1);
                return new AtomicSafetyHandle(newIndex, 1, isReadOnly: false);
            }
        }

        // Temp registration captures the identity, including its generation.
        internal static AtomicSafetyHandle GetActiveHandle(int index)
        {
            ref var slot = ref FindSlot(index);
            int generation = Unsafe.IsNullRef(ref slot) ? 0 : Volatile.Read(ref slot.Generation);
            return generation > 0 ? new AtomicSafetyHandle(index, generation, isReadOnly: false) : default;
        }

        public static bool Release(ref AtomicSafetyHandle handle)
        {
            if (!Release(handle, checkJobs: true)) return false;
            handle = new AtomicSafetyHandle(-1, 1, isReadOnly: false);
            return true;
        }

        internal static void ReleaseTemp(AtomicSafetyHandle handle) => Release(handle, checkJobs: false);

        private static bool Release(AtomicSafetyHandle handle, bool checkJobs)
        {
            lock (Gate)
            {
                ref var slot = ref FindSlot(handle.Index);
                if (!IsLive(ref slot, handle.Version)) return false;
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                if (checkJobs) CheckMainThreadAccess(ref slot, "disposing it");
#endif
                Volatile.Write(ref slot.Generation, -handle.Version);
                slot.BufferVersion = 0;
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                slot.Writer = 0;
                slot.Readers = 0;
                slot.LastReader = 0;
                slot.Exempt = false;
#endif
#if DEBUG
                DisposeSentinel.Unregister(handle.Index);
#endif
                // A slot at the end of its representable lifetime stays retired.
                if (handle.Version < int.MaxValue)
                {
                    slot.NextFree = _freeIndex;
                    _freeIndex = handle.Index;
                }
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsLive(ref Slot slot, int generation)
            => generation != 0 && !Unsafe.IsNullRef(ref slot) && Volatile.Read(ref slot.Generation) == generation;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SafetyHandleState GetState(AtomicSafetyHandle handle)
        {
            if (handle.Index < 0 || handle.Version == 0) return SafetyHandleState.Uncreated;
            ref var slot = ref FindSlot(handle.Index);
            if (Unsafe.IsNullRef(ref slot)) return SafetyHandleState.Uncreated;
            int generation = Volatile.Read(ref slot.Generation);
            if (generation == 0) return SafetyHandleState.Uncreated;
            return generation == handle.Version ? SafetyHandleState.Live : SafetyHandleState.Released;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsLive(AtomicSafetyHandle handle) => GetState(handle) == SafetyHandleState.Live;

        internal static unsafe void TrackBufferVersion(AtomicSafetyHandle owner, uint* version)
        {
            lock (Gate)
            {
                ref var slot = ref FindSlot(owner.Index);
                if (!IsLive(ref slot, owner.Version)) throw new ObjectDisposedException("NativeList array view");
                slot.BufferVersion = (nint)version;
            }
        }

        internal static unsafe bool IsBufferVersionCurrent(AtomicSafetyHandle owner, uint version)
        {
            lock (Gate)
            {
                ref var slot = ref FindSlot(owner.Index);
                return IsLive(ref slot, owner.Version) && slot.BufferVersion != 0
                    && Volatile.Read(ref *(uint*)slot.BufferVersion) == version;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckReadAndThrow(AtomicSafetyHandle handle, uint bufferVersion = 0)
            => CheckAccess(handle, bufferVersion, write: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckWriteAndThrow(AtomicSafetyHandle handle, uint bufferVersion = 0)
            => CheckAccess(handle, bufferVersion, write: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CheckAccess(AtomicSafetyHandle handle, uint bufferVersion, bool write)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (write && handle.IsReadOnly) throw new InvalidOperationException("Cannot write to a read-only NativeContainer.");
            ref var slot = ref RequireLive(handle);
#endif
            if (bufferVersion != 0 && !IsBufferVersionCurrent(handle, bufferVersion))
                throw new ObjectDisposedException("NativeList array view");
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (slot.Exempt) return;
            nint ctx = JobIdentity.CurrentContext;
            if (ctx == 0)
                CheckMainThreadAccess(ref slot, "accessing it from the main thread");
            else if (write)
            {
                if (Volatile.Read(ref slot.Writer) != ctx) RegisterWrite(handle, ctx);
            }
            else if (Volatile.Read(ref slot.LastReader) != ctx)
                RegisterRead(handle, ctx);
#endif
        }

#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
        private sealed class JobDeclarations
        {
            public readonly HashSet<AtomicSafetyHandle> Writes = new();
            public readonly HashSet<AtomicSafetyHandle> Reads = new();
            public JobDeclarations NextFree;
        }

        private static readonly Dictionary<nint, JobDeclarations> Declarations = new();
        private static JobDeclarations _freeDeclarations;

        private static JobDeclarations GetDeclarations(nint context)
        {
            if (Declarations.TryGetValue(context, out var declarations)) return declarations;
            declarations = _freeDeclarations ?? new JobDeclarations();
            Declarations.Add(context, declarations);
            _freeDeclarations = declarations.NextFree;
            declarations.NextFree = null;
            return declarations;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref Slot RequireLive(AtomicSafetyHandle handle)
        {
            ref var slot = ref FindSlot(handle.Index);
            if (IsLive(ref slot, handle.Version)) return ref slot;
            if (handle.Index == 0 && handle.Version == 0)
                throw new InvalidOperationException("NativeArray 未创建（default 句柄）：请先分配或用 CreateView 绑定后再访问。");
            if (Unsafe.IsNullRef(ref slot)) throw new InvalidOperationException("Invalid handle index.");
            throw new ObjectDisposedException("NativeContainer has been disposed.");
        }

        private static void CheckMainThreadAccess(ref Slot slot, string action)
        {
            if (Volatile.Read(ref slot.Writer) != 0)
                throw new InvalidOperationException($"NativeContainer is being written by an active job; Complete() before {action}.");
            if (Volatile.Read(ref slot.Readers) != 0)
                throw new InvalidOperationException($"NativeContainer is being read by an active job; Complete() before {action}.");
        }

        private static void RegisterRead(AtomicSafetyHandle handle, nint context)
        {
            lock (Gate)
            {
                ref var slot = ref RequireLive(handle);
                var owner = new AtomicSafetyHandle(handle.Index, handle.Version, isReadOnly: false);
                if (GetDeclarations(context).Reads.Add(owner))
                    Volatile.Write(ref slot.Readers, slot.Readers + 1);
                Volatile.Write(ref slot.LastReader, context);
            }
        }

        private static void RegisterWrite(AtomicSafetyHandle handle, nint context)
        {
            lock (Gate)
            {
                ref var slot = ref RequireLive(handle);
                if (slot.Writer == context) return;
                if (slot.Writer != 0)
                    throw new InvalidOperationException(
                        $"NativeContainer already being written by another parallel job (ctx={context} vs {slot.Writer}); schedule it after that job with a dependency, or use separate containers.");
                GetDeclarations(context).Writes.Add(handle);
                Volatile.Write(ref slot.Writer, context);
            }
        }
#endif

        public static void ReleaseJobDeclarations(nint context)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (context == 0) return;
            lock (Gate)
            {
                if (!Declarations.Remove(context, out var declarations)) return;
                foreach (var handle in declarations.Writes)
                {
                    ref var slot = ref FindSlot(handle.Index);
                    if (IsLive(ref slot, handle.Version) && slot.Writer == context)
                        Volatile.Write(ref slot.Writer, 0);
                }
                foreach (var handle in declarations.Reads)
                {
                    ref var slot = ref FindSlot(handle.Index);
                    if (!IsLive(ref slot, handle.Version)) continue;
                    if (slot.LastReader == context) Volatile.Write(ref slot.LastReader, 0);
                    Volatile.Write(ref slot.Readers, slot.Readers - 1);
                }
                declarations.Writes.Clear();
                declarations.Reads.Clear();
                declarations.NextFree = _freeDeclarations;
                _freeDeclarations = declarations;
            }
#endif
        }

        public static void ExemptWriteTracking(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            lock (Gate) RequireLive(handle).Exempt = true;
#endif
        }

        public static AtomicSafetyHandle ToReadOnly(AtomicSafetyHandle handle)
        {
            CheckReadAndThrow(handle);
            return new AtomicSafetyHandle(handle.Index, handle.Version, isReadOnly: true);
        }
    }
}
