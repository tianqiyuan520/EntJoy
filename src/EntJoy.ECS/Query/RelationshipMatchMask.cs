using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace EntJoy.ECS
{
    internal static unsafe class RelationshipMatchMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong Compute(EntityManager manager, Chunk chunk, nint relationshipBase,
            int wordStart, int validBits, ulong candidates, ComponentType type, RelationSlot target)
        {
            if (validBits <= 0) return 0;

            ulong validMask = validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1;
            candidates &= validMask;
            if (candidates == 0) return 0;
            if (type.IsMultiRelation && type.MultiRelationMaxSlots == 0)
            {
                ulong matches = candidates;
                while (candidates != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(candidates);
                    if (!manager.MatchesRelationshipListTarget(chunk, wordStart + bit, type.Id, target))
                        matches &= ~(1UL << bit);
                    candidates &= candidates - 1;
                }
                return matches;
            }

            byte* relationBaseBytes = (byte*)relationshipBase + wordStart * type.Size;
            if (Math.Max(1, type.MultiRelationMaxSlots) == 1 && type.Size == sizeof(RelationSlot)
                && Avx2.IsSupported && candidates == validMask)
            {
                ulong packedTarget = ((ulong)(uint)target.TargetVersion << 32) | (uint)target.TargetId;
                var targets = Vector256.Create(unchecked((long)packedTarget));
                ulong matches = 0;
                int bit = 0;
                for (; bit + 4 <= validBits; bit += 4)
                {
                    var values = Unsafe.ReadUnaligned<Vector256<long>>(
                        ref Unsafe.AsRef<byte>(relationBaseBytes + bit * sizeof(RelationSlot)));
                    uint byteMask = (uint)Avx2.MoveMask(Avx2.CompareEqual(values, targets).AsByte());
                    uint laneMask = (byteMask & 1)
                        | ((byteMask >> 7) & 2)
                        | ((byteMask >> 14) & 4)
                        | ((byteMask >> 21) & 8);
                    matches |= (ulong)laneMask << bit;
                }
                for (; bit < validBits; bit++)
                {
                    if (((RelationSlot*)(relationBaseBytes + bit * sizeof(RelationSlot)))->Matches(target))
                        matches |= 1UL << bit;
                }
                return matches;
            }

            int slotCount = Math.Max(1, type.MultiRelationMaxSlots);
            ulong result = candidates;
            while (candidates != 0)
            {
                int bit = BitOperations.TrailingZeroCount(candidates);
                var slots = (RelationSlot*)(relationBaseBytes + bit * type.Size);
                bool found = false;
                for (int slot = 0; slot < slotCount; slot++)
                {
                    if (!slots[slot].Matches(target)) continue;
                    found = true;
                    break;
                }
                if (!found) result &= ~(1UL << bit);
                candidates &= candidates - 1;
            }
            return result;
        }
    }
}
