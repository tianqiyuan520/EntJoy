using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// lambda / 局部函数参数与 Execute 参数同名时，作用域内的引用必须解析到内层参数。
    /// 生成器按名字替换标识符：若不在 lambda 体内停用替换，内层 <c>v</c> 会被换成 chunk 列访问，
    /// 读到的是组件数据而不是调用方传入的值——静默算错，无任何提示。
    /// </summary>
    public struct ShadowedLambdaParameterJob : IJobEntity
    {
        public void Execute(ref Position position)
        {
            System.Func<float, float> twice = v => v * 2f;
            position.Y = twice(3f);   // 内层 v 必须是 3f，与 position.X 无关
        }
    }

    public struct ShadowedLocalFunctionParameterJob : IJobEntity
    {
        public void Execute(ref Position position)
        {
            float Twice(float v) => v * 2f;
            position.Y = Twice(3f);
        }
    }

    public class ShadowedParameterScopeTests
    {
        [Fact]
        public void LambdaParameter_ShadowingExecuteParameter_UsesInnerValue()
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("ShadowedLambda");
            var em = world.EntityManager;
            var e = em.NewEntity(typeof(Position));
            em.Set(e, new Position { X = 1234f, Y = 0f });

            new ShadowedLambdaParameterJob().Run(new QueryBuilder().WithAll<Position>(), world);

            Assert.Equal(6f, em.GetComponent<Position>(e).Y);
        }

        [Fact]
        public void LocalFunctionParameter_ShadowingExecuteParameter_UsesInnerValue()
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("ShadowedLocalFunction");
            var em = world.EntityManager;
            var e = em.NewEntity(typeof(Position));
            em.Set(e, new Position { X = 1234f, Y = 0f });

            new ShadowedLocalFunctionParameterJob().Run(new QueryBuilder().WithAll<Position>(), world);

            Assert.Equal(6f, em.GetComponent<Position>(e).Y);
        }
    }
}
