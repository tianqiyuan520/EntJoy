using System;

namespace EntJoy.ECS
{
    public partial class World
    {
        /// <summary>批量创建并写入普通组件 T 的对应值；其余组件使用 additionalTypes 的默认值。</summary>
        public Entity[] SpawnBatch<T>(ReadOnlySpan<T> values, params ComponentType[] additionalTypes) where T : struct
            => EntityManager.SpawnBatch(values, additionalTypes);
    }
}
