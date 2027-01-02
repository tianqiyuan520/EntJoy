using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>
    /// World 快照的总大小预算。生成与恢复都会检查 <see cref="WorldSnapshot.SizeBytes"/>；
    /// 恢复外部来源前可按需调低。进程级设置，默认 256 MiB。
    /// </summary>
    public static class WorldSnapshotLimits
    {
        public const int DefaultMaxBytes = 256 * 1024 * 1024;

        private static int s_maxBytes = DefaultMaxBytes;

        public static int MaxBytes
        {
            get => Volatile.Read(ref s_maxBytes);
            set => Volatile.Write(ref s_maxBytes, value < 0 ? 0 : value);
        }
    }
}
