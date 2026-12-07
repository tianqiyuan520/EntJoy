#pragma once

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <exception>
#include <functional>
#include <memory>
#include <mutex>
#include <utility>
#include <vector>
#include "RangeTaskPool.h"

// Forward declarations for chunk/entity batch data
struct ChunkJobData;
struct EntityBatchData;

// Android/Web 的 libc++ 声明了特性宏 __cpp_lib_hardware_interference_size
// 却不提供 std::hardware_destructive_interference_size 符号（已知缺陷），
// 必须按平台排除，否则 using 语句在编译期直接报错。
#if defined(__cpp_lib_hardware_interference_size) && !defined(__ANDROID__) && !defined(__EMSCRIPTEN__)
using std::hardware_destructive_interference_size;
#else
constexpr size_t hardware_destructive_interference_size = 64;
#endif

namespace JobSystem {

    enum class ChunkScheduleMode : int {
        PublishNoAssist = 0,
        PublishAssist = 1,
        DeferTinyOnly = 2,
        ImmediateNative = 3,
        DeferredPublish = 4,
        DeferredPublishNoAssist = 5,
    };

    // EntityBatchData 是 IJobChunk 与 IJobEntity 共用的执行 ABI。
    // 语义 job kind 显式化，调度策略无需从回调表示中猜测。
    enum class EcsJobKind : int {
        Chunk = 0,
        Entity = 1,
    };

    // 无锁 continuation 链节点（前向声明；完整定义在 JobSystem.cpp）。
    struct ContinuationNode;

    // 对齐到缓存行，避免伪共享
    struct alignas(hardware_destructive_interference_size) HandleState {
        std::atomic<uint32_t> refCount{ 1 };
        std::atomic<bool> completed{ false };
        std::atomic<bool> backendRetired{ true };
        std::atomic<uint64_t> diagnosticBatchId{ 0 };

        // 延续任务：单 continuation 走无锁 CAS 快路径（堆节点），多 continuation（罕见）退化到 mtx + vector。
        // C# HandleStateView 仅读前 8 字节（refCount/completed），此布局不破坏托管侧 ABI。
        std::atomic<ContinuationNode*> continuationSlot{ nullptr };
        std::atomic<bool> hasExtraContinuations{ false };
        // 发布句柄前固定；就绪直通任务只在 Injector 执行，无需等待方扫描 worker deque。
        bool directWithoutDependency{ false };
        struct ColdState
        {
            std::vector<std::function<void()>> continuations;
            std::mutex mtx;
            std::condition_variable completedCv;
            std::mutex exceptionMutex;
            std::exception_ptr batchExceptionPtr;
        };
        std::atomic<ColdState*> cold{ nullptr };

        ColdState* FindCold() const noexcept { return cold.load(std::memory_order_acquire); }
        ColdState& GetCold()
        {
            if (auto* existing = FindCold()) return *existing;
            auto candidate = std::make_unique<ColdState>();
            ColdState* expected = nullptr;
            if (cold.compare_exchange_strong(expected, candidate.get(),
                    std::memory_order_acq_rel, std::memory_order_acquire)) return *candidate.release();
            return *expected;
        }
        void NotifyBlockedWaiters() noexcept
        {
            if (auto* data = FindCold()) data->completedCv.notify_all();
        }

        // Cold exception storage is published before this release flag.
        // The C# completion view reads the unchanged refCount/completed prefix.
        std::atomic<bool> hasException{ false };

        // 依赖：单依赖走 `dependency`（热路径），合并走 `dependencies`；均持有引用（AcquireState/RecycleState），防 handle 丢弃后悬垂。
        // 【约束】依赖图必须无环（循环依赖会使 Complete() 永不返回）；运行时不做环检测，调用方必须保证无环。
        HandleState* dependency{ nullptr };
        std::vector<HandleState*> dependencies;

        // 内联块：state 与负载同一次分配，回收时整块归还。
        bool ownsBlock{ false };
        uint32_t blockBytes{ 0 };
        // 内联块的原始起点（池只保证 16 字节对齐，状态需 64）。
        void* blockBase{ nullptr };

        ~HandleState() { delete cold.load(std::memory_order_relaxed); }

        explicit HandleState(bool initialCompleted = false) noexcept
            : completed(initialCompleted) {
        }
    };

    class JobHandle {
    public:
        JobHandle() noexcept = default;
        explicit JobHandle(HandleState* state, bool addRef = false) noexcept;
        JobHandle(const JobHandle& other) noexcept;
        JobHandle(JobHandle&& other) noexcept;
        JobHandle& operator=(const JobHandle& other) noexcept;
        JobHandle& operator=(JobHandle&& other) noexcept;
        ~JobHandle();

        void Complete() const;
        bool IsCompleted() const noexcept;
        HandleState* State() const noexcept;
        HandleState* ReleaseOwnership() noexcept { return std::exchange(_state, nullptr); }

        static void Acquire(HandleState* state) noexcept;
        static void Release(HandleState* state) noexcept;

        static JobHandle CombineDependencies(const std::vector<JobHandle>& handles);

    private:
        HandleState* _state{ nullptr };
    };

    // ---------- Internal helpers ----------
    void RecycleState(HandleState* state) noexcept;
    HandleState* CreateState(bool completed = false);
    // 内联创建：state 与负载同一块，回收时整块归还。
    HandleState* CreateStateInlinePooled(size_t payloadBytes, void** outPayload);
    void AcquireState(HandleState* state) noexcept;
    void ReleaseState(HandleState* state) noexcept;
    void RecordStateException(HandleState* state, std::exception_ptr exception) noexcept;
    std::exception_ptr TakeStateException(HandleState* state) noexcept;
    void CompleteState(HandleState* state);
    // 异步边界失败/回滚助手：记录异常并发布完成，不让异常逃出 worker 或 continuation 回调。
    inline void CompleteStateAfterException(
        HandleState* state, std::exception_ptr exception) noexcept
    {
        if (!state) return;
        RecordStateException(state, std::move(exception));
        try
        {
            CompleteState(state);
        }
        catch (...)
        {
            // 即使分配/加锁失败逃出该冷路径，也保持 state 可观察/终态。
            RecordStateException(state, std::current_exception());
            state->completed.store(true, std::memory_order_release);
            state->NotifyBlockedWaiters();
        }
    }
    // 关停竞态的提交取消：任务未提交、未执行。跑 cleanup、记完成、交还在飞引用，不记 job 异常
    //（记了会让 Complete() 把「后端已停」当 job 失败抛给调用线程）。
    inline bool CancelSubmittedState(
        HandleState* state, void (*failureCleanup)(void*), void* failureContext) noexcept
    {
        if (failureCleanup)
        {
            try { failureCleanup(failureContext); } catch (...) {}
        }
        if (state)
        {
            try { CompleteState(state); } catch (...) {}
            ReleaseState(state);
        }
        return false;
    }
    void AddContinuationOrRunNow(HandleState* state, std::function<void()> continuation);
    int CurrentWorkerCount();

    // C# 注册"当前 batch"回调。每次 job 执行窗口入口调 cb(batchId)、
    // 出口 cb(0)，C# 异常按此绑定到具体 batch。
    void RegisterCurrentBatchIdCallback(void (*cb)(uint64_t)) noexcept;

    struct JobSystemStatsSnapshot {
        uint64_t completeWaitLoops;
        uint64_t assistAttempts;
        uint64_t assistExecuted;
        uint64_t frameTasksSubmitted;
        uint64_t frameTasksCompleted;
        uint64_t workerExecutedRanges;
        uint64_t mainExecutedRanges;
        uint64_t stealCount;
        uint64_t parkWakeCount;
        uint64_t deferredRuns;
        uint64_t publishedJobs;
        uint64_t prewakeCount;
        uint64_t hotSpinHits;
        uint64_t waitFallbacks;
        uint64_t notifiedWorkers;
        uint64_t workerClaimedTokens;
        uint64_t mainClaimedTokens;
        uint64_t coldBatches;
        uint64_t activeWorkersPeak;
        uint64_t wakeLatencyEwmaNs;
        uint64_t scheduleModePublishNoAssist;
        uint64_t scheduleModePublishAssist;
        uint64_t scheduleModeDeferTinyOnly;
        uint64_t scheduleModeImmediateNative;
        uint64_t scheduleModeDeferredPublish;
        uint64_t scheduleModeDeferredPublishNoAssist;
        int frameQueueDepthPeak;
        // ABI = 3（`JobSystem_GetAbiVersion`）：旧二进制在加载期被拒绝，而不是按错位偏移静默读错。
        // 本结构体必须与 C# / Unity 侧 port 同序同步。
        uint64_t publishToCompletionEwmaNs;       // GetStatsSnapshot 载入并参与打印
        uint64_t perRangeExecEwmaNs;
        uint64_t assistExecPctEwma;
        uint64_t completionOverheadUs;

        // Tile/partition statistics. These are appended for ABI compatibility.
        uint64_t workerTargetTotal;
        uint64_t totalTilesPublished;
        uint64_t localTiles;
        uint64_t stolenTiles;
        uint64_t assistTiles;
        uint64_t stealAttempts;
        uint64_t stealSuccesses;
        uint64_t permitsReleased;
        uint64_t victimScans;
        uint64_t stealEmptyExits;
        uint64_t batchStorageCreated;
        uint64_t batchStorageReused;
        uint64_t batchStorageReturned;
        uint64_t batchStorageDropped;
        uint64_t submitToFirstWorkerEwmaNs;
        uint64_t workerStartSpreadEwmaNs;
        uint64_t lastTileToTopologyDoneEwmaNs;
        uint64_t completeWakeToReturnEwmaNs;
        uint64_t nativeBatches;
        uint64_t invalidBackendSelections;

        // Exact per-batch timing distribution, reset by ResetStatsSnapshot().
        // Fields are appended to preserve the existing native/managed ABI prefix.
        uint64_t timingSampleCount;
        uint64_t timingSamplesDropped;
        uint64_t batchTotalP50Ns;
        uint64_t batchTotalP95Ns;
        uint64_t batchTotalP99Ns;
        uint64_t batchTotalMaxNs;
        uint64_t submitToFirstWorkerP50Ns;
        uint64_t submitToFirstWorkerP95Ns;
        uint64_t submitToFirstWorkerP99Ns;
        uint64_t submitToFirstWorkerMaxNs;
        uint64_t workerStartSpreadP50Ns;
        uint64_t workerStartSpreadP95Ns;
        uint64_t workerStartSpreadP99Ns;
        uint64_t workerStartSpreadMaxNs;
        uint64_t executionSpanP50Ns;
        uint64_t executionSpanP95Ns;
        uint64_t executionSpanP99Ns;
        uint64_t executionSpanMaxNs;
        uint64_t maxRangeP50Ns;
        uint64_t maxRangeP95Ns;
        uint64_t maxRangeP99Ns;
        uint64_t maxRangeMaxNs;
        uint64_t slowBatchId;
        uint64_t slowBatchTotalNs;
        uint64_t slowSubmitToFirstWorkerNs;
        uint64_t slowWorkerStartSpreadNs;
        uint64_t slowExecutionSpanNs;
        uint64_t slowMaxRangeNs;
        uint64_t slowCoreMigrations;
        uint64_t slowAssistTiles;
        uint64_t slowRangeThreadCpuNs;
        uint64_t slowRangeThreadCycles;
        uint64_t slowBatchMinRangeThreadCycles;
        uint64_t slowBatchAverageRangeThreadCycles;
        int32_t slowRangeIndex;
        int32_t slowRangeWorker;
        int32_t slowRangeStartLogicalCore;
        int32_t slowRangeEndLogicalCore;
        int32_t slowRangeStartPhysicalCore;
        int32_t slowRangeEndPhysicalCore;
    };

    void GetStatsSnapshot(JobSystemStatsSnapshot* stats) noexcept;
    void ResetStatsSnapshot() noexcept;
    // 热重载用：等所有已提交批跑完并物理退役，但不关 worker。
    // 语义 = ResetStatsSnapshot 读统计前用的同一段（ConsumeLongBatchBarriers + WaitForBackendBatches）。
    // ⚠ 与 Scheduler::Shutdown() 的区别：Shutdown 是终态（停 worker），DrainAll 之后系统仍可继续派发。
    void DrainAll() noexcept;
    void SetTimingDiagnosticsEnabled(bool enabled) noexcept;
    void UpdateUnsignedEwma(std::atomic<uint64_t>& target, uint64_t sample) noexcept;

    class Scheduler {
    public:
        static bool Initialize(int numThreads = 0);
        static void Shutdown();
        static void PrewakeWorkers();
        static void ConfigureTilesPerWorker(int tilesPerWorker);
        static void ConfigureGuided(int enabled, int k, int floor);

        static JobHandle Schedule(
            void (*func)(void*), void* context,
            void (*cleanup)(void*) = nullptr,
            const JobHandle& dependency = {});

        // `claimGeom` = 调用点在调度时声明的认领几何
        //   0 = Auto（默认；走批表/F6，最终 Adjacent）、1 = Spread（每 worker 独占连续段 + 空手尾部窃取）、
        //   2 = Adjacent（共享游标发相邻窗口）。数值与 C# 的 `EntJoy.JobSystem.ClaimPolicy` 一致。
        //   优先级：批表第四字段（显式声明）> 本参数 > F6 学习 > 不切片。缺省 0 ⇒ 逐位不变。
        static JobHandle ScheduleParallelForBatch(
            void (*func)(void*, int, int), void* context,
            int length, int batchSize,
            void (*cleanup)(void*) = nullptr,
            const JobHandle& dependency = {},
            uint32_t claimGeom = 0u, bool indexedRanges = false);

        static JobHandle ScheduleParallelFor(
            void (*func)(void*, int), void* context,
            int length, int batchSize = 0,
            void (*cleanup)(void*) = nullptr,
            const JobHandle& dependency = {});

        static JobHandle ScheduleFor(
            void (*func)(void*, int), void* context,
            int length,
            void (*cleanup)(void*) = nullptr,
            const JobHandle& dependency = {});

        // func 签名为: void callback(void* context, const ChunkJobData* chunkData)
        static JobHandle ScheduleChunks(
            void (*func)(void*, const struct ChunkJobData*), void* context,
            void (*cleanup)(void*) = nullptr,
            const struct ChunkJobData* chunks = nullptr,
            int chunkCount = 0,
            const JobHandle& dependency = {},
            ChunkScheduleMode mode = ChunkScheduleMode::PublishAssist,
            int workerCap = 0,
            int rangeSize = 0,
            uint32_t unitGeneration = 0);

        static JobHandle ScheduleChunkRanges(
            void (*func)(void*, const struct ChunkJobData*, int, int), void* context,
            void (*cleanup)(void*) = nullptr,
            const struct ChunkJobData* chunks = nullptr,
            int chunkCount = 0,
            const JobHandle& dependency = {},
            ChunkScheduleMode mode = ChunkScheduleMode::PublishAssist,
            int workerCap = 0,
            int rangeSize = 0,
            uint32_t unitGeneration = 0);

        static JobHandle ScheduleEntityBatches(
            void (*func)(void*, const struct EntityBatchData*, int, int), void* context,
            void (*cleanup)(void*) = nullptr,
            const struct EntityBatchData* batches = nullptr,
            int batchCount = 0,
            const JobHandle& dependency = {},
            ChunkScheduleMode mode = ChunkScheduleMode::PublishAssist,
            int workerCap = 0,
            int rangeSize = 0,
            EcsJobKind jobKind = EcsJobKind::Entity,
            uint32_t unitGeneration = 0);
    };

} // namespace JobSystem
