using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 原生容器快照解码的分配上限。分配前先按剩余字节与上限校验，避免损坏头触发超大分配。
    /// 上限为进程级设置；宿主可在导入可信的大快照前调高，之后恢复默认。
    /// </summary>
    public static class NativeSnapshotLimits
    {
        public const long DefaultMaxAllocationBytes = 256L * 1024 * 1024;

        private static long s_maxAllocationBytes = DefaultMaxAllocationBytes;

        public static long MaxAllocationBytes
        {
            get => Volatile.Read(ref s_maxAllocationBytes);
            set => Volatile.Write(ref s_maxAllocationBytes, value < 0 ? 0 : value);
        }
    }
}
