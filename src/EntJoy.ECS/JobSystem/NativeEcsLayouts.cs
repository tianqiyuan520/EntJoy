using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace EntJoy.ECS.JobSystem
{
    internal static unsafe class NativeEcsLayouts
    {
        private const ulong Basis = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;
        private const int SchedulerLayoutCount = 5;

        private static readonly (string Name, ulong Fingerprint)[] Layouts =
        {
            Describe<EntityFilterData>(), Describe<ChunkJobData>(), Describe<ChunkData>(),
            Describe<EntityBatchData>(), Describe<EntityLocateB>(), Describe<ChunkContextHeader>(),
            Describe<EventBufferHeader>(), Describe<NativeEntityLocations>(),
            Describe<NativeEntityLookup>(), Describe<NativeComponentLookup<int>>()
        };

        internal static void Validate(nint export, string module, bool generated)
        {
            var fingerprint = (delegate* unmanaged[Cdecl]<int, ulong>)export;
            int count = generated ? Layouts.Length : SchedulerLayoutCount;
            for (int i = 0; i < count; i++)
            {
                var managed = Layouts[i];
                ulong native = fingerprint(i);
                if (native != managed.Fingerprint)
                    throw new InvalidOperationException(
                        $"{module}: {managed.Name} layout mismatch (native 0x{native:X16}, managed 0x{managed.Fingerprint:X16}).");
            }
        }

        private static (string, ulong) Describe<T>() where T : unmanaged
        {
            int alignment = ManagedValueLayout.AlignmentOf<T>();
            ulong hash = Mix(Mix(Basis, (ulong)sizeof(T)), (ulong)alignment);
            foreach (var field in typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                ulong entry = Basis;
                foreach (char character in field.Name) entry = Mix(entry, character);
                entry = Mix(entry, (ulong)Marshal.OffsetOf<T>(field.Name));
                int width = field.FieldType.IsPointer ? IntPtr.Size : Marshal.SizeOf(field.FieldType);
                hash = unchecked(hash + Mix(entry, (ulong)width));
            }
            return (typeof(T).Name, hash);
        }

        private static ulong Mix(ulong hash, ulong value) => unchecked((hash ^ value) * Prime);
    }
}
