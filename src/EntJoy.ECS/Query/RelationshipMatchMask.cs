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
            // 四路比较的前提：单槽关系且槽宽恰为 RelationSlot（槽连续排列、可整段读），
            // 且未被子句收窄（candidates == validMask，保证扫全字与扫候选位等价）。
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
                    // 每 lane 一位：CompareEqual 命中时整 lane 全 1，取符号位即得 4 位掩码。
                    uint laneMask = Vector256.ExtractMostSignificantBits(Avx2.CompareEqual(values, targets)) & 0xF;
                    matches |= (ulong)laneMask << bit;
                }
                for (; bit < validBits; bit++)
                {
                    if (Unsafe.ReadUnaligned<RelationSlot>(relationBaseBytes + bit * sizeof(RelationSlot)).Matches(target))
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
                    if (!Unsafe.ReadUnaligned<RelationSlot>(slots + slot).Matches(target)) continue;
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
