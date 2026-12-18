namespace EntJoy.ECS
{
    /// <summary>保存组件值字节、布局标识及 World 字符串表的快照。</summary>
    public sealed class WorldSnapshot
    {
        internal readonly byte[] Data;
        internal readonly string[] Strings;

        internal WorldSnapshot(byte[] data, string[] strings = null)
        {
            Data = data;
            Strings = strings;
        }
    }
}
