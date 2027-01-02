namespace EntJoy.ECS
{
    /// <summary>
    /// 一块 Chunk 内存的寿命租约。Chunk 是值类型，副本之间共享同一个租约对象：
    /// 块被回收时只把租约置为失效，所有副本的后续访问都会被拒，而仍在使用的块不会受牵连。
    /// </summary>
    internal sealed class ChunkBlockLease
    {
        internal bool Alive = true;
        internal long StructuralVersion;
    }
}
