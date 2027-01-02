namespace EntJoy.ECS
{
    /// <summary>保存组件值字节、布局标识及 World 字符串表的快照。</summary>
    public sealed class WorldSnapshot
    {
        internal readonly byte[] Data;
        internal readonly string[] Strings;

        /// <summary>负载字节数（组件/关系数据，不含字符串表）。</summary>
        public int DataBytes => Data?.Length ?? 0;

        /// <summary>负载与字符串表的估算总占用，用于对照 <see cref="WorldSnapshotLimits.MaxBytes"/>。</summary>
        public long SizeBytes
        {
            get
            {
                long size = DataBytes;
                if (Strings != null)
                    foreach (string value in Strings)
                        size += value == null ? 0 : 2L * value.Length + 24;
                return size;
            }
        }

        internal WorldSnapshot(byte[] data, string[] strings = null)
        {
            Data = data;
            Strings = strings;
        }
    }
}
