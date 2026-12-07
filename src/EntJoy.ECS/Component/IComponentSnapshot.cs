using System;
using System.IO;

namespace EntJoy.ECS
{
    /// <summary>
    /// 组件快照钩子：拥有原生资源的组件（<see cref="IDisposable"/> / <see cref="ICopyable{T}"/>）
    /// 必须实现它，让快照写入**逻辑状态**而不是宿主指针；恢复时由 <see cref="ReadSnapshot"/>
    /// 重新申请资源，原始字节在跨进程/跨 World 时不可用。
    /// </summary>
    public interface IComponentSnapshot<T> where T : unmanaged
    {
        void WriteSnapshot(BinaryWriter writer);

        void ReadSnapshot(BinaryReader reader);
    }
}
