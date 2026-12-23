namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>
    /// ECS 源生成器内的硬编码名/字符串常量集中管理（对照 NativeTranspiler 的 Config）：
    /// 独立程序集无法复用 NativeTranspiler.Analyzer.Common.Config，故本工程自持一份。
    /// </summary>
    internal static class Config
    {
        /// <summary>IJobEntity 接口名（语义匹配 + 语法谓词 Contains 均使用）。</summary>
        public const string IJobEntity = "IJobEntity";

        /// <summary>IJobChunk 接口名（[NativeTranspile] 时同样由本生成器产出扩展方法）。</summary>
        public const string IJobChunk = "IJobChunk";

        /// <summary>Job 执行方法名。</summary>
        public const string Execute = "Execute";

        /// <summary>IJobEntity 声明所在命名空间（src/EntJoy.ECS/IJobEntity.cs，与 IJobChunk 同 `EntJoy.ECS`），防同名接口误判。</summary>
        public const string NamespaceEntJoy = "EntJoy";
        public const string NamespaceEntJoyECS = "EntJoy.ECS";

        // QueryTuple 内/外生成器（N 元组查询）

        /// <summary>查询方法名（world.Query&lt;T0..Tn&gt;()）。</summary>
        public const string QueryMethod = "Query";

        /// <summary>Chunk 级查询方法名（world.QueryChunks&lt;T0..Tn&gt;()）。</summary>
        public const string QueryChunksMethod = "QueryChunks";

        /// <summary>QueryBuilder.WithAll&lt;T0..Tn&gt;() 方法名。</summary>
        public const string WithAllMethod = "WithAll";

        /// <summary>EntJoy 类型/特性全名。判据一律比全名，不在各处拼 Name + 命名空间。</summary>
        public const string EntityFullName = "EntJoy.ECS.Entity";
        public const string RelationSlotFullName = "EntJoy.ECS.RelationSlot";
        public const string RelationshipComponentAttributeFullName = "EntJoy.ECS.RelationshipComponentAttribute";
        public const string IComponentDataFullName = "EntJoy.ECS.IComponentData";
        public const string MultiRelationSecondSlot = "Slot1";
        public const string NativeTranspileAttributeFullName = "NativeTranspiler.NativeTranspileAttribute";
        public const string ECSComponentAttributeFullName = "EntJoy.ECS.ECSComponentAttribute";
        public const string ECSComponentLifecycleAttributeFullName = "EntJoy.ECS.ECSComponentLifecycleAttribute";
        public const string ICopyableFullName = "EntJoy.ECS.ICopyable";
        public const string ISystemFullName = "EntJoy.ECS.ISystem";
        public const string DisableAutoCreationFullName = "EntJoy.ECS.DisableAutoCreationAttribute";
        public const string ReactiveAttributeFullName = "EntJoy.ECS.ReactiveAttribute";
        public const string IJobEntityFullName = "EntJoy.ECS.IJobEntity";
        public const string IJobChunkFullName = "EntJoy.ECS.IJobChunk";
        public const string ReadOnlySpanFullName = "System.ReadOnlySpan<T>";
        public const string QuerySelectionMetadataName = "EntJoy.ECS.QuerySelection`1";
        public const string EntityManagerFullName = "EntJoy.ECS.EntityManager";
        public const string EntityQueryFullName = "EntJoy.ECS.EntityQuery";
        /// <summary>ECS 库内直接预生成的多组件与异质 Query 批次最高元数；更高元数由消费方调用点生成扩展。</summary>
        public const int MaxInlineBatchTupleArity = 16;
        /// <summary>World 类型全名（语义匹配目标：只处理 World 上的 Query 调用）。</summary>
        public const string WorldFullName = "EntJoy.ECS.World";

        /// <summary>QueryBuilder 类型全名（语义匹配目标：WithAll N 元组扩展方法的接收者）。</summary>
        public const string QueryBuilderFullName = "EntJoy.ECS.QueryBuilder";

        /// <summary>最小元组数量：2 元组库内已有，生成器只处理 N ≥ 3。</summary>
        public const int MinTupleArity = 3;

        /// <summary>库内为 QueryBuilder 直接生成实例方法的最大元数；更高元数退化为 ref 扩展方法。</summary>
        public const int MaxInlineQueryBuilderArity = 16;

        // ECSComponentSourceGenerator（[ECSComponent] 补接口）

        /// <summary>ECSComponent 特性类名（语义匹配；用户写 [ECSComponent]，AttributeClass.Name 恒为完整类名）。</summary>
        public const string ECSComponentAttribute = "ECSComponentAttribute";

        // SystemRegistrationSourceGenerator（自动收集 ISystem）

        /// <summary>ISystem 接口名（System 自动收集的语义匹配目标）。</summary>
        public const string ISystem = "ISystem";

        /// <summary>DisableAutoCreation 特性类名（带此特性的 System 跳过自动收集）。</summary>
        public const string DisableAutoCreation = "DisableAutoCreationAttribute";

        // ReactiveSystemSourceGenerator（[Reactive] Observer 订阅）

        /// <summary>Reactive 特性类名（语义匹配）。</summary>
        public const string ReactiveAttribute = "ReactiveAttribute";

        /// <summary>ReadOnlySpan 类型名（Execute 参数推导组件类型的载体）。</summary>
        public const string ReadOnlySpan = "ReadOnlySpan";

        // DisposableRegistrationSourceGenerator（自动收集 IDisposable 组件）

        /// <summary>IDisposable 接口名（持有原生资源组件的销毁钩子）。</summary>
        public const string IDisposable = "IDisposable";

        /// <summary>ICopyable 接口名（复制组件值时的钩子，如 SharedBlob 的 refcount++）。</summary>
        public const string ICopyable = "ICopyable";

        /// <summary>System 命名空间（IDisposable 所在，防同名接口误判）。</summary>
        public const string NamespaceSystem = "System";

        /// <summary>IComponentData 接口名（ECS 普通组件标记）。</summary>
        public const string IComponentData = "IComponentData";
        public const string IComponentSnapshot = "IComponentSnapshot";
    }
}
