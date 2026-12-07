using System;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// C++ 侧 EventBuffer 的 POD 描述（与 __EntJoyEventBuffer 一一对应）。
    /// 由调度上下文持有，作业完成时将数据提交给所属 World 的事件流。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct EventBufferHeader
    {
        public IntPtr dataPtr;     // T* 数据数组
        public IntPtr countPtr;    // int* 原子计数
        public int capacity;       // 最大容量
        public int elementSize;    // sizeof(T)
    }
}
