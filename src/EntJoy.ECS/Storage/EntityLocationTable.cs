using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS
{
    internal sealed unsafe class EntityLocationTable : IDisposable
    {
        // Fit power-of-two tables in a system page so both lookup implementations can use shifts.
        private static readonly int RowShift = BitOperations.Log2((uint)(Environment.SystemPageSize / sizeof(EntityLocateB)));
        private static readonly int DirectoryShift = BitOperations.Log2((uint)(Environment.SystemPageSize / sizeof(nint)));
        private static readonly int RootShift = BitOperations.Log2((uint)(int.MaxValue - 1) >> RowShift)
            / DirectoryShift * DirectoryShift;
        private static readonly int RowsPerPage = 1 << RowShift;
        private static readonly int EntriesPerDirectory = 1 << DirectoryShift;

        private readonly ConcurrentDictionary<int, Page> _pages = new();
        private nint _root;

        internal int Length { get; private set; }
        internal int PageCount => _pages.Count;
        internal NativeEntityLocations Locations => new()
        {
            Root = (nint*)Volatile.Read(ref _root),
            RowShift = RowShift,
            DirectoryShift = DirectoryShift,
            RootShift = RootShift
        };

        private sealed class Page
        {
            public readonly EntityIndexInWorld[] Entities = new EntityIndexInWorld[RowsPerPage];
            public readonly EntityLocateB* Locations = NativeLocateStorage.AllocateLocate(RowsPerPage);
        }

        // Structural writers are serialized by EntityManager. Existing lookups can keep reading published pages.
        internal void Ensure(int id)
        {
            int length = checked(id + 1);
            int pageIndex = id >> RowShift;
            if (!_pages.ContainsKey(pageIndex))
            {
                var page = new Page();
                try
                {
                    if (_root == 0) Volatile.Write(ref _root, (nint)AllocateDirectory());
                    var directory = (nint*)_root;
                    for (int shift = RootShift; shift > 0; shift -= DirectoryShift)
                    {
                        int entry = (pageIndex >> shift) & (EntriesPerDirectory - 1);
                        if (directory[entry] == 0)
                            Volatile.Write(ref directory[entry], (nint)AllocateDirectory());
                        directory = (nint*)directory[entry];
                    }
                    if (!_pages.TryAdd(pageIndex, page))
                        throw new InvalidOperationException("Entity location pages must be added by a single structural writer.");
                    Volatile.Write(ref directory[pageIndex & (EntriesPerDirectory - 1)], (nint)page.Locations);
                }
                catch
                {
                    NativeLocateStorage.Free(page.Locations);
                    throw;
                }
            }
            if (length > Length) Length = length;
        }

        private static nint* AllocateDirectory() => (nint*)NativeMemory.AllocZeroed((nuint)Environment.SystemPageSize);

        internal bool Contains(int id)
            => (uint)id < (uint)Length && _pages.ContainsKey(id >> RowShift);

        internal ref EntityIndexInWorld GetInfo(int id)
            => ref GetEntry(id, out _);

        internal ref EntityIndexInWorld GetEntry(int id, out EntityLocateB* location)
        {
            if ((uint)id < (uint)Length && _pages.TryGetValue(id >> RowShift, out var page))
            {
                int row = id & (RowsPerPage - 1);
                location = page.Locations + row;
                return ref page.Entities[row];
            }
            throw new IndexOutOfRangeException($"Entity index {id} has no allocated location.");
        }

        internal EntityLocateB GetLocation(int id)
            => _pages[id >> RowShift].Locations[id & (RowsPerPage - 1)];

        internal void SetLocation(int id, in EntityLocateB location)
            => _pages[id >> RowShift].Locations[id & (RowsPerPage - 1)] = location;

        internal void CollectIssuedVersions(Dictionary<int, uint> versions)
        {
            foreach (var page in _pages)
            {
                int first = page.Key << RowShift;
                int count = Math.Min(RowsPerPage, Length - first);
                var entries = page.Value.Entities;
                for (int row = 0; row < count; row++)
                {
                    ref var entry = ref entries[row];
                    if (entry.Archetype == null && entry.Address != -1) continue;
                    int id = first + row;
                    uint version = unchecked((uint)entry.Version);
                    if (!versions.TryGetValue(id, out uint highest) || version > highest)
                        versions[id] = version;
                }
            }
        }

        public void Dispose()
        {
            foreach (var page in _pages.Values) NativeLocateStorage.Free(page.Locations);
            _pages.Clear();
            FreeDirectory((nint*)_root, RootShift);
            _root = 0;
            Length = 0;
        }

        private static void FreeDirectory(nint* directory, int shift)
        {
            if (directory == null) return;
            if (shift > 0)
                for (int i = 0; i < EntriesPerDirectory; i++)
                    FreeDirectory((nint*)directory[i], shift - DirectoryShift);
            NativeMemory.Free(directory);
        }
    }
}
