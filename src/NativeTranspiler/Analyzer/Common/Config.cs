namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// 硬编码名/字符串字面量集中管理（消除各翻译器里散落的 .Name == "..." 魔数）。
    /// 纯命名常量化：展开后与原字符串逐字相同，行为不变。
    /// 集中维护，改 EntJoy 类型/Job 接口/方法/属性名时只需改此处。
    /// </summary>
    internal static class Config
    {
        // 容器 / 数值类型名
        public const string NativeList = "NativeList";
        public const string NativeArray = "NativeArray";
        public const string NativeReference = "NativeReference";
        public const string NativeHashMap = "NativeHashMap";
        public const string NativeHashSet = "NativeHashSet";
        public const string NativeQueue = "NativeQueue";
        public const string NativeRingQueue = "NativeRingQueue";
        public const string UnsafeList = "UnsafeList";
        public const string Span = "Span";
        // 成员名（判据 = 容器类型已由全名确定，成员按名匹配）
        public const string IsEnabled = "IsEnabled";
        public const string HasFilter = "HasFilter";
        public const string TryGetNextRange = "TryGetNextRange";
        public const string Bits = "Bits";
        public const string Count = "Count";
        public const string Length = "Length";
        public const string Value = "Value";
        public const string Capacity = "Capacity";
        public const string TryGetValue = "TryGetValue";
        public const string ContainsKey = "ContainsKey";
        public const string Contains = "Contains";
        public const string TryPeek = "TryPeek";
        public const string IsEmpty = "IsEmpty";
        public const string IsFull = "IsFull";
        public const string IsCreated = "IsCreated";
        public const string GetUnsafeEntriesPtr = "GetUnsafeEntriesPtr";
        public const string UlongCount = "UlongCount";
        public const string Increment = "Increment";
        public const string Decrement = "Decrement";
        public const string IsNaN = "IsNaN";
        public const string IsInfinity = "IsInfinity";
        public const string ReadOnlySpan = "ReadOnlySpan";
        public const string ReadOnly = "ReadOnly";
        public const string Float2 = "float2";
        public const string Int2 = "int2";
        public const string UInt2 = "uint2";

        // Job 接口名
        public const string IJob = "IJob";
        public const string IJobFor = "IJobFor";
        public const string IJobParallelFor = "IJobParallelFor";
        public const string IJobParallelForBatch = "IJobParallelForBatch";
        public const string IJobChunk = "IJobChunk";
        public const string IJobEntity = "IJobEntity";

        // 方法名
        public const string Execute = "Execute";
        public const string SendEvent = "SendEvent";
        public const string Resize = "Resize";
        public const string Add = "Add";
        public const string Exchange = "Exchange";
        public const string CompareExchange = "CompareExchange";
        public const string Likely = "Likely";
        public const string Unlikely = "Unlikely";
        public const string GetUnsafePtr = "GetUnsafePtr";
        public const string ArrayElementAsRef = "ArrayElementAsRef";
        public const string GetComponentDataNativeArray = "GetComponentDataNativeArray";
        public const string GetComponentDataSpan = "GetComponentDataSpan";
        public const string GetComponentReadOnlyDataSpan = "GetComponentReadOnlyDataSpan";
        public const string GetComponentReadOnlyDataNativeArray = "GetComponentReadOnlyDataNativeArray";
        public static bool IsChunkArrayAccess(string name) => name == GetComponentDataNativeArray
            || name == GetComponentDataSpan || IsReadOnlyChunkArrayAccess(name);
        public static bool IsReadOnlyChunkArrayAccess(string name) => name == GetComponentReadOnlyDataSpan
            || name == GetComponentReadOnlyDataNativeArray;
        public const string GetComponentDataPtr = "GetComponentDataPtr";
        public const string GetSharedComponent = "GetSharedComponent";
        public const string GetEnableBitMapPtr = "GetEnableBitMapPtr";

        // 命名空间名
        public const string NamespaceSystem = "System";
        public const string NamespaceEntJoy = "EntJoy";
        public const string NamespaceEntJoyECS = "EntJoy.ECS";
        public const string NamespaceEntJoyJobSystem = "EntJoy.JobSystem";
        public const string NamespaceEntJoyCollections = "EntJoy.Collections";
        public const string NamespaceEntJoyMathematics = "EntJoy.Mathematics";

        // 类型全名（MetadataName，用于 Compilation.GetTypeByMetadataName）
        public const string TypeWorld = "EntJoy.ECS.World";
        public const string TypeEntityManager = "EntJoy.ECS.EntityManager";
        public const string TypeSystemAPI = "EntJoy.ECS.SystemAPI";
        public const string TypeArchetypeChunk = "EntJoy.ECS.ArchetypeChunk";
        public const string TypeEntity = "EntJoy.ECS.Entity";
        public const string TypeIRelationComponent = "EntJoy.ECS.IRelationComponent";
        public const string TypeRelationshipComponentAttribute = "EntJoy.ECS.RelationshipComponentAttribute";
        public const string TypeChunkEnabledMask = "EntJoy.ECS.ChunkEnabledMask";
        public const string TypeQueryBuilder = "EntJoy.ECS.QueryBuilder";
        public const string TypeChunkJobScheduler = "EntJoy.ECS.ChunkJobScheduler";
        public const string TypeChunkJobData = "EntJoy.ECS.ChunkJobData";

        /// <summary>
        /// 耦合检测名单：生成物里出现这些 ECS 类型的名字即视为泄漏 ECS 依赖（NT030）。
        /// 由类型全名派生，不在检测处另写一遍简单名。
        /// </summary>
        public static readonly string[] EcsCouplingTypeFullNames =
        {
            TypeWorld, TypeQueryBuilder, TypeArchetypeChunk, TypeEntityManager,
            TypeChunkJobScheduler, TypeChunkJobData, TypeChunkEnabledMask,
        };

        /// <summary>把类型全名化简为生成物里实际出现的标识符（命名空间本身保持原样）。</summary>
        public static string CouplingToken(string fullName) =>
            fullName == NamespaceEntJoyECS ? fullName : fullName.Substring(TextScan.FindLastChar(fullName, '.') + 1);

        // Attribute 名
        public const string NativeTranspileAttribute = "NativeTranspileAttribute";
    }
}
