using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        /// <summary>
        /// 实体 Id 回收栈（非托管 LIFO，最近销毁的 Id 优先复用），创建与销毁路径零托管分配。
        /// </summary>
        private unsafe Entity* _recycleStack;
        private int _recycleCount;
        private int _recycleCapacity;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void PushRecycled(Entity entity)
        {
            // 满容才走扩容：把分配/搬运隔离到不进内联的慢路径，热路径只剩比较加一次写。
            if (_recycleCount == _recycleCapacity) GrowRecycleStack(checked(_recycleCount + 1));
            _recycleStack[_recycleCount++] = entity;
        }

        private void ClearRecycled() => _recycleCount = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private unsafe void GrowRecycleStack(int needed)
        {
            // 容量够就直接返回：预留路径（关系删除前一次性预留）不改动已分配块。
            if (needed <= _recycleCapacity) return;
            long maxCapacity = Math.Min(int.MaxValue, nint.MaxValue / sizeof(Entity));
            if (needed > maxCapacity) throw new OverflowException("Entity recycle stack exceeds addressable capacity.");
            int newCapacity = (int)Math.Min(maxCapacity, Math.Max(needed, (long)_recycleCapacity * 2));
            long byteCapacity = (long)newCapacity * sizeof(Entity);
            var next = (Entity*)Marshal.AllocHGlobal((nint)byteCapacity);
            if (_recycleStack != null)
            {
                Buffer.MemoryCopy(_recycleStack, next, byteCapacity, (long)_recycleCount * sizeof(Entity));
                Marshal.FreeHGlobal((nint)_recycleStack);
            }
            _recycleStack = next;
            _recycleCapacity = newCapacity;
        }

        private void FreeRecycleStack()
        {
            if (_recycleStack == null) return;
            System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)_recycleStack);
            _recycleStack = null;
            _recycleCapacity = 0;
            _recycleCount = 0;
        }
    }
}
