using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>非泛型事件流接口：用于 World 统一管理，避免反射调用。</summary>
    internal interface IEventStream : IDisposable
    {
        int ReadCount { get; }
        void NextFrame();
        unsafe int DrainFromBuffer(void* dataPtr, int count, int expectedElementSize, int droppedBeforeDrain = 0);
    }

    /// <summary>
    /// 双缓冲事件流：零结构变更的系统间消息传递。帧 N 的 <c>SendEvent</c> 写 writeBuffer，
    /// 帧 N+1 的 <c>ReadBuffer</c> 从 readBuffer 取，两帧后交换。
    /// </summary>
    public sealed class EventStream<T> : IEventStream, IDisposable where T : unmanaged
    {
        private T[] _writeBuffer;
        private T[] _readBuffer;
        private int _writeCount;   // 本帧已写入数
        private int _readCount;    // 上一帧写入数（swap 后可读）
        private uint _generation;
        private long _overflowCount; // 累计因容量满而丢弃的事件数
        private readonly int _capacity;
        private readonly object _sync = new object();

        public uint Generation => Volatile.Read(ref _generation);
        public int Capacity => _capacity;

        /// <summary>上一帧写入的事件数（NextFrame 后有效，帧末统计 RunWhen 用）。</summary>
        public int ReadCount => Volatile.Read(ref _readCount);

        /// <summary>累计丢弃的事件数（SendEvent/DrainFromBuffer 满时递增，诊断用）。</summary>
        public long OverflowCount => Interlocked.Read(ref _overflowCount);

        public EventStream(int capacity = 1024)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            _capacity = capacity;
            _writeBuffer = new T[capacity];
            _readBuffer = new T[capacity];
        }

        /// <summary>
        /// 生产者：写入当前帧事件（线程安全）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SendEvent(in T evt)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_writeBuffer == null, this);
                if (_writeCount >= _capacity)
                {
                    Interlocked.Increment(ref _overflowCount);
                    return false;
                }
                _writeBuffer[_writeCount++] = evt;
                return true;
            }
        }

        /// <summary>
        /// 消费者：读取上一帧的事件缓冲区（只读 Span）。
        /// 视图有效至下一次 NextFrame。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> ReadBuffer()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_writeBuffer == null, this);
                return _readBuffer.AsSpan(0, _readCount);
            }
        }

        /// <summary>
        /// 帧末：交换缓冲区，将 writeCount 转为 readCount，清零 writeCount。
        /// </summary>
        public void NextFrame()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_writeBuffer == null, this);
                (_writeBuffer, _readBuffer) = (_readBuffer, _writeBuffer);
                _readCount = _writeCount;
                _writeCount = 0;
                _generation++;
            }
        }

        /// <summary>
        /// 从 Native EventBuffer drain 到写入缓冲区。expectedElementSize 与 <c>Unsafe.SizeOf&lt;T&gt;()</c>
        /// 不一致说明原生侧步长与 C# 布局错位（ISPC uniform struct 对齐 vs Sequential），立即失败。
        /// </summary>
        public unsafe int DrainFromBuffer(void* dataPtr, int count, int expectedElementSize)
            => DrainFromBuffer(dataPtr, count, expectedElementSize, droppedBeforeDrain: 0, discardIfDisposed: false);

        unsafe int IEventStream.DrainFromBuffer(void* dataPtr, int count, int expectedElementSize, int droppedBeforeDrain)
            => DrainFromBuffer(dataPtr, count, expectedElementSize, droppedBeforeDrain, discardIfDisposed: true);

        private unsafe int DrainFromBuffer(void* dataPtr, int count, int expectedElementSize, int droppedBeforeDrain, bool discardIfDisposed)
        {
            lock (_sync)
            {
                if (discardIfDisposed && _writeBuffer == null) return 0;
                ObjectDisposedException.ThrowIf(_writeBuffer == null, this);
                if (count <= 0) return 0;
                int realElementSize = Unsafe.SizeOf<T>();
                if (expectedElementSize != realElementSize)
                    throw new InvalidOperationException(
                        $"EventStream<{typeof(T).Name}> element size mismatch: buffer allocated with " +
                        $"{expectedElementSize} bytes, T requires {realElementSize} bytes.");
                int toWrite = Math.Min(count, _capacity - _writeCount);
                if (toWrite > 0)
                {
                    if (dataPtr == null) throw new ArgumentNullException(nameof(dataPtr));
                    new ReadOnlySpan<T>(dataPtr, toWrite).CopyTo(_writeBuffer.AsSpan(_writeCount, toWrite));
                    _writeCount += toWrite;
                }
                long dropped = (long)count - toWrite + droppedBeforeDrain;
                if (dropped > 0) Interlocked.Add(ref _overflowCount, dropped);
                return toWrite;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _writeBuffer = _readBuffer = null;
                _writeCount = 0;
                _readCount = 0;
            }
        }
    }
}
