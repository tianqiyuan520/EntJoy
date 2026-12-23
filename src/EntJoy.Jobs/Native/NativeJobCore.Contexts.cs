using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {

        // 上下文内存池
        internal static unsafe class ContextPool
        {
            private const int BucketShift = 6;
            private const int MaxBucket = 64;
            private struct Bucket { public IntPtr Head; public int Count; public int Gate; }
            private static readonly Bucket[] _buckets = new Bucket[MaxBucket];
            private static readonly object ManagedTrackingGate = new();
            private static readonly HashSet<IntPtr> ManagedAllocations = new();
            private static int _managedAllocationCount;

            private static IntPtr TrackManaged(IntPtr ptr)
            {
                lock (ManagedTrackingGate)
                {
                    ManagedAllocations.Add(ptr);
                    Volatile.Write(ref _managedAllocationCount, ManagedAllocations.Count);
                }
                return ptr;
            }

            private static bool UntrackManaged(IntPtr ptr)
            {
                if (Volatile.Read(ref _managedAllocationCount) == 0) return false;
                lock (ManagedTrackingGate)
                {
                    if (!ManagedAllocations.Remove(ptr)) return false;
                    Volatile.Write(ref _managedAllocationCount, ManagedAllocations.Count);
                    return true;
                }
            }

            private static void Enter(ref int gate)
            {
                var spin = new SpinWait();
                while (Interlocked.CompareExchange(ref gate, 1, 0) != 0) spin.SpinOnce();
            }

            private static int GetBucketIndex(int size)
            {
                return size > 0 && size <= (MaxBucket << BucketShift)
                    ? (size - 1) >> BucketShift : -1;
            }

            private static int GetBucketAllocSize(int idx)
            {
                return (idx + 1) << BucketShift;
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public static IntPtr Rent(int size) => Rent(size, out _);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public static IntPtr Rent(int size, out bool nativeAllocated)
            {
                nativeAllocated = false;
                if (NativeDllHandle != IntPtr.Zero && _jobSystem_RentJobContext != null)
                {
                    IntPtr ptr = _jobSystem_RentJobContext(size);
                    if (ptr == IntPtr.Zero) throw new OutOfMemoryException();
                    nativeAllocated = true;
                    return ptr;
                }
                int idx = GetBucketIndex(size);
                if (idx < 0) return TrackManaged(Marshal.AllocHGlobal(size));
                ref var bucket = ref _buckets[idx];
                Enter(ref bucket.Gate);
                try
                {
                    if (bucket.Head != IntPtr.Zero)
                    {
                        IntPtr ptr = bucket.Head;
                        bucket.Head = *(IntPtr*)ptr;
                        bucket.Count--;
                        return TrackManaged(ptr);
                    }
                }
                finally { Volatile.Write(ref bucket.Gate, 0); }
                return TrackManaged(Marshal.AllocHGlobal(GetBucketAllocSize(idx)));
            }

            public static void Return(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                if (UntrackManaged(ptr)) { ReturnManagedCore(ptr, size); return; }
                ReturnNative(ptr, size);
            }

            public static void ReturnNative(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                // 原模块未卸载时函数指针仍有效；卸载后宁可不释放也不能用错误分配器释放。
                if (_jobSystem_ReturnJobContext != null) _jobSystem_ReturnJobContext(ptr, size);
            }

            public static void ReturnManaged(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                UntrackManaged(ptr);
                ReturnManagedCore(ptr, size);
            }

            private static void ReturnManagedCore(IntPtr ptr, int size)
            {
                int idx = GetBucketIndex(size);
                if (idx < 0) { Marshal.FreeHGlobal(ptr); return; }
                ref var bucket = ref _buckets[idx];
                const int MaxPerBucket = 256;
                Enter(ref bucket.Gate);
                try
                {
                    if (bucket.Count < MaxPerBucket)
                    {
                        *(IntPtr*)ptr = bucket.Head;
                        bucket.Head = ptr;
                        bucket.Count++;
                        return;
                    }
                }
                finally { Volatile.Write(ref bucket.Gate, 0); }
                Marshal.FreeHGlobal(ptr);
            }
        }

        // 辅助方法

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool JobHasManagedReferences<T>() where T : struct
            => RuntimeHelpers.IsReferenceOrContainsReferences<T>();

        // 含托管引用的作业必须装箱才能跨原生执行存活；装箱体按 T 复用，
        // 否则每次 Schedule 都新分配一个（稳态分配契约要求零）。
        private interface IManagedJobBox
        {
            void ReturnToPool();
        }

        private sealed class ManagedJobBox<T> : IManagedJobBox where T : struct
        {
            public T Job;

            public ManagedJobBox(T job)
            {
                Job = job;
            }

            public void ReturnToPool() => ManagedJobBoxPool<T>.Return(this);
        }

        private static class ManagedJobBoxPool<T> where T : struct
        {
            private static readonly object Gate = new();
            private static readonly Stack<ManagedJobBox<T>> Free = new();

            public static ManagedJobBox<T> Rent(ref T job)
            {
                ManagedJobBox<T> box = null;
                lock (Gate) { if (Free.Count > 0) box = Free.Pop(); }
                if (box == null) box = new ManagedJobBox<T>(job);
                else box.Job = job;
                return box;
            }

            public static void Return(ManagedJobBox<T> box)
            {
                box.Job = default;      // 断开引用：池不能长期持有用户对象
                lock (Gate) { Free.Push(box); }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe static ref T GetJob<T>(IntPtr ctx, bool managedContext) where T : struct
        {
            if (managedContext)
            {
                return ref GetManagedJob<T>(ctx);
            }

            return ref Unsafe.AsRef<T>((void*)ctx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref T GetManagedJob<T>(IntPtr ctx) where T : struct
        {
            var handle = GCHandle.FromIntPtr(ctx);
            var box = (ManagedJobBox<T>)handle.Target;
            return ref box.Job;
        }

        internal static IntPtr AllocManagedContext<T>(ref T job) where T : struct
        {
            var handle = GCHandle.Alloc(ManagedJobBoxPool<T>.Rent(ref job), GCHandleType.Normal);
            return GCHandle.ToIntPtr(handle);
        }

        internal static void ManagedCleanup(IntPtr ctx)
        {
            if (ctx == IntPtr.Zero) return;
            // job 完整结束点（RunBatchCleanup 只认领一次，在所有 tile 之后）：
            // 释放本 ctx 的写声明与读声明。两者都必须在 job 完成点释放：
            // 主线程访问不再被拦截（契约见 Runtime-Contracts）。
            SafetyHandleManager.ReleaseJobDeclarations(ctx);
            var handle = GCHandle.FromIntPtr(ctx);
            if (handle.IsAllocated)
            {
                // 先归还装箱体再释放 GCHandle：Free 之后 Target 不可再访问。
                if (handle.Target is IManagedJobBox pooled) pooled.ReturnToPool();
                handle.Free();
            }
        }

        internal unsafe static IntPtr AllocContext<T>(ref T job) where T : struct
        {
            int size = Unsafe.SizeOf<T>();
            int alignment = ValueAlignment<T>.Bytes;
            int totalSize = checked(size + sizeof(TypedContextHeader) + UnsafeUtility.AlignmentPadding(alignment));
            long t0 = CSharpPhaseDiag.Sampling("ctx.alloc") ? CSharpPhaseDiag.Now() : 0;
            byte* raw = (byte*)ContextPool.Rent(totalSize);
            var jobPtr = (byte*)UnsafeUtility.AlignAddress((nuint)(raw + sizeof(TypedContextHeader)), alignment);
            *((TypedContextHeader*)jobPtr - 1) = new TypedContextHeader
            {
                AllocationSize = totalSize,
                PayloadOffset = (int)(jobPtr - raw)
            };
            Unsafe.CopyBlockUnaligned(ref *jobPtr, ref Unsafe.As<T, byte>(ref job), (uint)size);
            if (t0 != 0) CSharpPhaseDiag.Add("ctx.alloc", CSharpPhaseDiag.Us(t0, CSharpPhaseDiag.Now()));
            return (IntPtr)jobPtr;
        }

        /// <summary>
        /// 按生成代码的逐字段布局租一块 ctx（供原生 adapter 直调）。
        /// 使用原生 copied-context 的长度前缀，由 <see cref="PooledJobContextCleanupPtr"/> 归还。
        /// 调用方随后用生成代码的 `JobFieldWriter&lt;T&gt;` 把字段写进返回指针（布局与 C++ adapter 的偏移一致）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe static IntPtr RentMarshalledContext(int contextSize)
        {
            if (contextSize <= 0) return IntPtr.Zero;
            int totalSize = checked(contextSize + ContextHeaderSize);
            IntPtr dataPtr = ContextPool.Rent(totalSize, out bool nativeAllocated);
            *(int*)dataPtr = contextSize;
            *(int*)((byte*)dataPtr + sizeof(int)) =
                nativeAllocated ? MarshalledContextNativeTag : MarshalledContextManagedTag;
            if (!nativeAllocated)
                Volatile.Write(ref s_managedContextsEverAllocated, 1);
            return (IntPtr)((byte*)dataPtr + ContextHeaderSize);
        }

        internal unsafe static void Cleanup(IntPtr dataPtr)
        {
            if (dataPtr == IntPtr.Zero) return;
            // job 完整结束点（RunBatchCleanup 只认领一次，在所有 tile 之后）：
            // 释放本 ctx 的写声明与读声明（理由同 ManagedCleanup：按 tile 释放会提前清空兄弟 tile 的读者计数）。
            SafetyHandleManager.ReleaseJobDeclarations(dataPtr);
            var header = *((TypedContextHeader*)dataPtr - 1);
            ContextPool.Return(dataPtr - header.PayloadOffset, header.AllocationSize);
        }
    }
}
