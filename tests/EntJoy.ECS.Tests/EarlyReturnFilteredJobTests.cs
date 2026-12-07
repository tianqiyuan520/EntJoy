using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct EarlyReturnJob : IJobEntity
    {
        public int SkipBelow;

        public void Execute(ref Position position)
        {
            if (position.X < SkipBelow) return;   // 生成器把它改写成 continue：
            position.Y += 1;
        }
    }

    /// <summary>
    /// 过滤路径下，内联 body 里的 <c>return;</c> 会被改写成 <c>continue;</c>。
    /// 位推进必须发生在 body 之前，否则 continue 跳过清位，同一实体被反复处理（死循环）。
    /// </summary>
    public class EarlyReturnFilteredJobTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FilteredPath_EarlyReturn_TerminatesAndVisitsEachEntityOnce(bool schedule)
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("EarlyReturnJob");
            var em = world.EntityManager;
            const int Count = 200;
            var entities = new Entity[Count];
            for (int i = 0; i < Count; i++)
            {
                entities[i] = em.NewEntity(typeof(Position), typeof(Velocity));
                em.Set(entities[i], new Position { X = i, Y = 0 });
                em.Set(entities[i], new Velocity { X = 0, Y = 0 });
            }

            var query = new QueryBuilder().WithAll<Position, Velocity>();
            var job = new EarlyReturnJob { SkipBelow = 100 };

            // 无修复时会无限循环；用超时把它变成失败而不是挂住测试进程。
            var task = System.Threading.Tasks.Task.Run(() =>
            {
                if (schedule) job.Schedule(query, world).Complete(); else job.Run(query, world);
            });
            Assert.True(task.Wait(System.TimeSpan.FromSeconds(10)), "job 未在 10 秒内结束（疑似位未推进导致死循环）");

            // 只断言世界状态：job 是结构体，计数写在副本上不可见。
            for (int i = 0; i < Count; i++)
            {
                float expected = i < 100 ? 0f : 1f;
                Assert.Equal(expected, em.GetComponentReadOnly<Position>(entities[i]).Y);
            }
        }
    }
}
