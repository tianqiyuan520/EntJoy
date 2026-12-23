// 停用：从唯一入口 05_Algorithms/GridSearch 不可达
// using EntJoy.ECS;

// namespace EntJoySample.ECS
// {
//     public struct Position : IComponentData
//     {
//         public float X;
//         public float Y;
//     }

//     public struct Velocity : IComponentData
//     {
//         public float X;
//         public float Y;
//     }

//     public struct Health : IComponentData
//     {
//         public float Current;
//         public float Max;
//     }

    /// <summary>碰撞事件（Event Channel 测试用，blittable）。</summary>
//     public struct CollisionEvent
//     {
//         public Entity A;
//         public Entity B;
//         public float Force;
//     }

    /// <summary>伤害事件（Event Channel 测试用，blittable）。</summary>
//     public struct DamageEvent
//     {
//         public Entity Target;
//         public int Amount;
//     }

    /// <summary>可启用组件，用于测试 EnabledComponent 过滤。</summary>
//     public struct ActiveComponent : IComponentData, IEnableableComponent
//     {
//         public bool IsActive;
//     }

    /// <summary>关系组件：父子关系，列值 = RelationSlot（target + version），8B。</summary>
//     public struct ChildOf : IRelationComponent { public RelationSlot Target; }

    // [ECSComponent] 标记组件：不写 : IComponentData，由源生成器自动补齐接口

//     [ECSComponent]
//     public partial struct GenPosition
//     {
//         public float X;
//         public float Y;
//     }

//     [ECSComponent]
//     public partial struct GenVelocity
//     {
//         public float X;
//         public float Y;
//     }

// }
