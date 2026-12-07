using System;
using System.Collections.Generic;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 生成的 C++ 适配器按类型 id 取 required 列指针后直接解引用；匹配原型缺列时原生侧是空指针崩溃。
    /// 调度前必须在校验点拒绝，这里锁定「缺列抛 ArgumentException、齐列不抛」。
    /// </summary>
    public class ChunkJobRequiredColumnTests
    {
        [Fact]
        public void RequiredColumnMissing_ThrowsInsteadOfPassingNullToNative()
        {
            TestBackend.EnsureInitialized();

            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var world = new World("ReqCol" + Guid.NewGuid().ToString("N"));
                World.DefaultWorld = world;
                var em = world.EntityManager;

                for (int i = 0; i < 4; i++)
                    em.NewEntity(new ComponentType[] { typeof(Position), typeof(Velocity) });
                for (int i = 0; i < 4; i++)
                    em.NewEntity(new ComponentType[] { typeof(Position) });

                var chunks = new List<Chunk>();
                for (int a = 0; a < em.ArchetypeCount; a++)
                {
                    var archetype = em.Archetypes[a];
                    if (archetype == null) continue;
                    foreach (var chunk in archetype.ChunkSpan)
                        if (chunk.EntityCount > 0) chunks.Add(chunk);
                }
                Assert.Equal(2, chunks.Count);

                var both = new[]
                {
                    ComponentTypeManager.GetComponentType(typeof(Position)).Id,
                    ComponentTypeManager.GetComponentType(typeof(Velocity)).Id
                };

                var ex = Assert.Throws<ArgumentException>(() => ChunkJobScheduler.ValidateRequiredColumns(chunks.ToArray(), both));
                Assert.Contains("Velocity", ex.Message);

                var onlyPosition = new[] { ComponentTypeManager.GetComponentType(typeof(Position)).Id };
                ChunkJobScheduler.ValidateRequiredColumns(chunks.ToArray(), onlyPosition);
            }
            finally
            {
                Archetype.ChunkCapacityOverride = savedCapacity;
            }
        }
    }
}
