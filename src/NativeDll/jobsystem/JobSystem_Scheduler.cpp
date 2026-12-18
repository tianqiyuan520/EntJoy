#include "JobSystemInternal.h"
#include "JobSystemConfig.h"
#include "ChaseLevScheduler.h"
#include "ThreadAffinity.h"
#include "JobDebuggerGUI.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#if defined(_WIN32)
#include <windows.h>
#include <timeapi.h>
#if defined(_MSC_VER)
#pragma comment(lib, "winmm.lib")
#endif
#endif

namespace JobSystem
{

    static JobHandle MakeCompletedAfterCleanup(void (*cleanup)(void*), void* context,
        std::exception_ptr failure = std::exception_ptr())
    {
        auto* state = CreateState(true);
        if (cleanup)
        {
            try { cleanup(context); }
            catch (...) { RecordStateException(state, std::current_exception()); }
        }
        if (failure) RecordStateException(state, std::move(failure));
        return JobHandle(state);
    }

    // 空内核仍返回一个合法句柄，其 Complete() 报错。先构造错误，再接管上下文。
    static JobHandle MakeFailedAfterCleanup(void (*cleanup)(void*), void* context)
    {
        auto failure = std::make_exception_ptr(std::runtime_error("JobSystem: null kernel function pointer"));
        auto handle = MakeCompletedAfterCleanup(cleanup, context, std::move(failure));
        static std::atomic<int> s_reported{0};
        if (s_reported.fetch_add(1, std::memory_order_relaxed) == 0)
            std::fprintf(stderr, "[JobSystem] null kernel function pointer: job not executed\n");
        JobSystem::RecordJobFailureNoexcept("null kernel function pointer: job not executed");
        return handle;
    }

    // ============================================================
    // Schedule helpers
    // ============================================================
    // 认领几何的优先级：
    //   ① 调用点声明（表项第四字段，`kClaimGeomSpread|Adjacent`）—— 显式，最高优先；
    //   ② F6 按 job 学习（仅 General 路；判据 = JCC 学到的每元素成本 + 迟滞）。
    // 两者都缺省时 ⇒ 恒为"不切片"。
    // ⚠ 切片机制本身（InitSliceCursors / BatchState::sliceCount 等）必须保留：F6 在用它。
    static bool ResolveClaimSliced(const BatchState* batch, bool allowAdaptive) noexcept
    {
        const uint32_t decl = (batch != nullptr) ? batch->claimGeomOverride : kClaimGeomAuto;
        if (decl == kClaimGeomSpread) return true;
        if (decl == kClaimGeomAdjacent) return false;
        if (!allowAdaptive) return false;   // chunk/entity 路：不切片
        return g_claimAdaptiveEnabled
            ? g_jobCostCache.ClaimSlicedWanted(batch != nullptr ? batch->funcHash : 0u, /*fallback=*/false)
            : false;
    }
    namespace {
        struct TileLayoutKey
        {
            const void* unitsPtr = nullptr;
            int itemCount = 0;
            int workerCount = 0;
            TileKind kind = TileKind::ChunkCallbacks;
            uint32_t unitGeneration = 0;
            bool operator==(const TileLayoutKey&) const = default;
        };
        struct TileLayoutEntry
        {
            TileLayoutKey key;
            int64_t totalEntities = 0;
            std::vector<uint32_t> bounds[2];
        };
        struct TileLayoutCache
        {
            std::mutex mtx;
            std::array<TileLayoutEntry, 16> entries;
            size_t next = 0;

            TileLayoutEntry* Find(const TileLayoutKey& key)
            {
                for (auto& entry : entries)
                    if (entry.key == key) return &entry;
                return nullptr;
            }
        };
        TileLayoutCache g_tileLayoutCache;

        int64_t LoadEcsTileBounds(const TileLayoutKey& key, double cost, std::vector<uint32_t>& bounds)
        {
            auto& cache = g_tileLayoutCache;
            const bool cacheable = key.unitGeneration != 0;
            int64_t totalEntities = 0;
            bool totalKnown = false;
            const auto refine = [&] {
                return cost * ResolveEcsEntityTileTarget(totalEntities, key.workerCount) >
                    static_cast<double>(kLongBatchBarrierNs);
            };
            if (cacheable)
            {
                std::lock_guard lock(cache.mtx);
                if (auto* entry = cache.Find(key))
                {
                    totalEntities = entry->totalEntities;
                    totalKnown = true;
                    const auto& cachedBounds = entry->bounds[refine()];
                    if (!cachedBounds.empty())
                    {
                        bounds = cachedBounds;
                        return totalEntities;
                    }
                }
            }

            const auto build = [&](const auto* units)
            {
                if (!totalKnown)
                    for (int i = 0; i < key.itemCount; ++i) totalEntities += units[i].entityCount;

                const bool refined = refine();
                const int target = ResolveEcsEntityTileTarget(totalEntities, key.workerCount, refined ? 64 : 16);
                bounds.clear();
                bounds.push_back(0);
                int64_t accumulated = 0;
                for (int i = 0; i < key.itemCount; ++i)
                {
                    accumulated += units[i].entityCount;
                    if (accumulated >= target || i + 1 == key.itemCount)
                    {
                        bounds.push_back(static_cast<uint32_t>(i + 1));
                        accumulated = 0;
                    }
                }
                return refined;
            };
            const bool refined = key.kind == TileKind::EntityBatchRange
                ? build(static_cast<const EntityBatchData*>(key.unitsPtr))
                : build(static_cast<const ChunkJobData*>(key.unitsPtr));

            if (cacheable)
            {
                std::lock_guard lock(cache.mtx);
                if (auto* entry = cache.Find(key))
                    entry->bounds[refined] = bounds;
                else
                {
                    auto& slot = cache.entries[cache.next];
                    slot.bounds[refined] = bounds;
                    slot.bounds[!refined].clear();
                    slot.key = key;
                    slot.totalEntities = totalEntities;
                    cache.next = (cache.next + 1) % cache.entries.size();
                }
            }
            return totalEntities;
        }
    }
    template <typename WorkBuilder>
    JobHandle ScheduleWithDependency(const JobHandle& dep, WorkBuilder&& builder)
    {
        auto* state = CreateState(false);
        AssignStateDiagnosticId(state);
        auto* ds = dep.State();
        if (!ds || ds->completed.load(std::memory_order_acquire))
        {
            try
            {
                builder(state);
            }
            catch (...)
            {
                CompleteStateAfterException(state, std::current_exception());
            }
            return JobHandle(state);
        }
        AcquireState(state);
        RetainDependency(state, ds);
        try
        {
            AddContinuationOrRunNow(ds, [state, b = std::forward<WorkBuilder>(builder)]() mutable {
                try
                {
                    b(state);
                }
                catch (...)
                {
                    CompleteStateAfterException(state, std::current_exception());
                }
                // Balance the continuation's in-flight reference even when
                // the builder or submission path fails.
                ReleaseState(state);
            });
        }
        catch (...)
        {
            CompleteStateAfterException(state, std::current_exception());
            ReleaseState(state); // continuation reference acquired above
        }
        return JobHandle(state);
    }

    // 通用异步单任务提交：IJob（一次调用）与 IJobFor（串行 for）走同一套提交协议。
    // 调用线程只提交；执行、清理与完成都在 worker 侧。
    template <typename Invoke>
    static JobHandle SubmitSerialAsync(void* context, void (*cleanup)(void*), const JobHandle& dependency, Invoke&& invoke)
    {
        return ScheduleWithDependency(dependency, [context, cleanup, invoke](HandleState* state) {
            const uint64_t id = state->diagnosticBatchId.load(std::memory_order_acquire);
            if (StatsEnabled())
                g_publishedJobs.fetch_add(1, std::memory_order_relaxed);
            RecordPublishedJob(id, 1);
            AcquireState(state);
            try
            {
                SubmitBackendAsync([context, cleanup, state, invoke]() {
                    const uint64_t id = state->diagnosticBatchId.load(std::memory_order_acquire);
                    DebugBeginExec(id, 1, 1, false);
                    const uint64_t previousBatchId = g_currentBatchId;
                    if (id != 0) SetCurrentBatchId(id);
                    try
                    {
                        invoke();
                    }
                    catch (...)
                    {
                        RecordStateException(state, std::current_exception());
                    }
                    if (id != 0) SetCurrentBatchId(previousBatchId);
                    DebugEndExec();
                    try
                    {
                        if (cleanup) cleanup(context);
                    }
                    catch (...)
                    {
                        RecordStateException(state, std::current_exception());
                    }
                    try { CompleteState(state); } catch (...) { RecordStateException(state, std::current_exception()); }
                }, state, cleanup, context);
            }
            catch (...)
            {
                RecordStateException(state, std::current_exception());
                try { if (cleanup) cleanup(context); }
                catch (...) { RecordStateException(state, std::current_exception()); }
                try { CompleteState(state); } catch (...) { RecordStateException(state, std::current_exception()); }
                ReleaseState(state);
            }
        });
    }


    // ============================================================
    // Scheduler
    // ============================================================
    // Windows 工作线程的 NORMAL 优先级相对于进程优先级类计算。
    static bool ResolveWorkerAffinityEnabled() noexcept
    {
        // 默认关闭 CPU 亲和性：worker 交 OS 自由调度（避免 SMT 双线程死绑共享执行单元）。
        return JobSystemConfig::GetBool(JobSystemConfig::Key::WorkerAffinity);
    }

    bool Scheduler::Initialize(int numThreads)
    {
        std::lock_guard<std::mutex> lifecycleLock(g_schedulerMutex);
        JobSystemConfig::FreezeStartup();
        RefreshStartupConfig();
        g_shuttingDown.store(false, std::memory_order_release);
        g_mainThreadId = std::this_thread::get_id();
        // E1 忙比诊断：清计数并记起点（`ENTJOY_DIAG_E1=1` 时才真的做，否则空操作）。
        E1::Reset();
#if defined(_WIN32)
        // 进程使用 Normal 优先级，工作线程使用该类的正常基础优先级。
        ::SetPriorityClass(::GetCurrentProcess(), NORMAL_PRIORITY_CLASS);
#endif
            int resolved;
            int envWorkers = std::max(0, JobSystemConfig::GetInt(JobSystemConfig::Key::JobWorkers));
            // 默认 worker 数 = 逻辑核心-1；SMT 竞争由自适应亲和消化，无需限制 ≤ 物理核心。
            // ENTJOY_JOB_WORKERS>0 显式覆盖。
            resolved = numThreads > 0 ? numThreads :
                (envWorkers > 0 ? envWorkers :
                    std::max(1, static_cast<int>(
                        std::thread::hardware_concurrency()) - 1));
            // 诊断数组 kMaxTrackedWorkers=64：超出会导致 GetWorkerSnapshots/DumpState
            // 及 affinity 位运算越界，此处钳制。
            resolved = std::min(resolved, kMaxTrackedWorkers);
            if (auto scheduler = LoadChaseLevScheduler(); scheduler && scheduler->IsRunning()) return true;
            g_numThreads.store(resolved, std::memory_order_relaxed);
            // 物理核数在此刷新（冷路径一次；"小 job 不超订物理核"的上限判定要用它）。
            RefreshPhysicalCoreCount();
            g_workerAffinityEnabled.store(
                ResolveWorkerAffinityEnabled(), std::memory_order_relaxed);

            // 主线程 assist 默认开启（Complete() 等待期参与认领）；ENTJOY_MAIN_ASSIST=0 或
            // JobSystem_SetMainThreadAssist(0) 退回纯 worker 模式。

            // 主线程钉到逻辑核 0，避免被共享 L1/L2 的 worker 抢占。
            if (g_workerAffinityEnabled.load(std::memory_order_relaxed))
                BindCurrentThreadToLogicalProcessor(0);

            if (!g_chaseLevSchedulerInstance)
                g_chaseLevSchedulerInstance = std::make_unique<ChaseLevScheduler>();
            auto* scheduler = g_chaseLevSchedulerInstance.get();
            if (!scheduler->Start(
                static_cast<uint32_t>(resolved),
                &ChaseLevExecuteTile,
                &ChaseLevTaskDone,
                g_workerAffinityEnabled.load(std::memory_order_relaxed)))
            {
                // worker 创建失败：回滚，避免「无 worker 但仍认为 Native 可用」。
                g_shuttingDown.store(true, std::memory_order_release);
                return false;
            }
            g_chaseLevSchedulerRaw.store(scheduler, std::memory_order_release);

#if defined(_WIN32)
            // 只在真正创建一代 scheduler 后增加计时器分辨率引用，避免重复 Initialize 泄漏引用。
            ::timeBeginPeriod(1);
#endif

            // 调试窗口由显式 API 启动
            JobDebuggerGUI::TryLaunch();
            return true;
    }

// 诊断摘要：只在调用方显式请求时输出；Shutdown 不再自动打印。
void Scheduler::ReportSummary()
{
        const bool physCapEnabled = JobSystemConfig::GetBool(JobSystemConfig::Key::PhysCapSmallJob);
        std::printf("[JOBPHYS] physicalCores=%d workerThreads=%d smalljobPhysCap=%s cappedJobs=%llu\n",
            g_physicalCores.load(std::memory_order_relaxed),
            g_numThreads.load(std::memory_order_relaxed),
            physCapEnabled ? "ON(default)" : "OFF(=0)",
            (unsigned long long)g_physCapApplied.load(std::memory_order_relaxed));
        // 代次校验的生效证据（每次 Shutdown 一行）：
        //   staleSettleDropped = 结算时"令牌代次 != storage 当前代次"被拒的次数；
        //   pendingTasksWrap   = `pendingTasks.fetch_sub(1)` 打在 0 上的次数。
        // 两者都应恒为 0；非 0 即证明"批已回收而令牌仍在飞"确实发生。
        std::printf("[JOBGEN] staleSettleDropped=%llu pendingTasksWrap=%llu\n",
            (unsigned long long)g_staleSettleDropped.load(std::memory_order_relaxed),
            (unsigned long long)g_pendingTasksWrap.load(std::memory_order_relaxed));
        // ⚠ `wakePoll=ON`（默认）时旧的广播守卫整段不执行 ⇒ 该计数恒为 0，
        //   真正的跳过数见下方的 `[JOBWAKEPOLL]`（"skipped=0" 不代表跳过守卫从不触发）。
        // 认领几何学习（`ENTJOY_CLAIM_ADAPT`，默认开）的生效证据：
        //   判据：nosample 若吃掉绝大多数有效调用 ⇒ 学习事实上是死的；flips==0 ⇒ 自适应从未动过。
        {
            const bool adaptEnabled = JobSystemConfig::GetBool(JobSystemConfig::Key::ClaimAdapt);
            std::printf("[JOBF6] claimAdapt=%s nokey=%llu nosample=%llu sliced=%llu interleaved=%llu flips=%llu\n",
                adaptEnabled ? "ON(default)" : "OFF(=0)",
                (unsigned long long)g_claimGeomNoKey.load(std::memory_order_relaxed),
                (unsigned long long)g_claimGeomNoSample.load(std::memory_order_relaxed),
                (unsigned long long)g_claimGeomSliced.load(std::memory_order_relaxed),
                (unsigned long long)g_claimGeomInterleaved.load(std::memory_order_relaxed),
                (unsigned long long)g_claimGeomFlips.load(std::memory_order_relaxed));
        }
        // 每-job 分母：把"这个 pass 每步被调用几次、每次多少元素"打出来（与宿主的 [M-19] ms 按 key 对照）
        JobPerKeyDump();
        // 认领几何生效证据（声明值分桶）：`ClaimPolicy`/批表第 4 字段/F6 这条轴的计数
        //（"调用点传几何 ⇒ 静默降级到托管回调"靠这里才能证明修好了）。
        std::printf("[JOBGEOM] declared spread=%llu adjacent=%llu auto=%llu\n",
            (unsigned long long)g_claimGeomDeclSpread.load(std::memory_order_relaxed),
            (unsigned long long)g_claimGeomDeclAdjacent.load(std::memory_order_relaxed),
            (unsigned long long)g_claimGeomDeclAuto.load(std::memory_order_relaxed));
        // 等宽边界推导和批内快照的使用次数与覆盖范围。
        std::printf("[JOBF2F4] uniformTiles=%s applied=%llu | tileFastPath=%s applied=%llu"
                    " (uniformAll=%s)\n",
            g_uniformTilesEnabled ? "ON" : "OFF",
            (unsigned long long)g_uniformTilesApplied.load(std::memory_order_relaxed),
            g_tileFastPath ? "ON" : "OFF",
            (unsigned long long)g_tileFastApplied.load(std::memory_order_relaxed),
            g_uniformAllTiles ? "ON" : "OFF");
        std::printf("[JOBWAKE] notify_all skipped=%llu\n",
            (unsigned long long)g_notifySkipped.load(std::memory_order_relaxed));
        std::fflush(stdout);
        // `ENTJOY_WAKE_POLL` 的生效证据（否则"开关没打开"会被读成"改动无效"）：
        // skips = 提交侧一个字节都没写的次数；wakes = 真的 bump+notify_all 的次数。
        {
            // 计数走 thread_local 累加（热路径不写全局原子）⇒ 打印前先合并当前线程的尾巴。
            WakePollFlushCurrentThread();
            std::printf("[JOBWAKEPOLL] wakePoll=%s skips=%llu wakes=%llu parkWake=%llu"
                        " | work skips=%llu wakes=%llu | batch skips=%llu wakes=%llu\n",
                WakePollEnabled() ? "ON" : "OFF",
                (unsigned long long)g_wakePollSkips.load(std::memory_order_relaxed),
                (unsigned long long)g_wakePollWakes.load(std::memory_order_relaxed),
                (unsigned long long)g_parkWakeCount.load(std::memory_order_relaxed),
                (unsigned long long)g_wakePollSkipsWork.load(std::memory_order_relaxed),
                (unsigned long long)g_wakePollWakesWork.load(std::memory_order_relaxed),
                (unsigned long long)g_wakePollSkipsBatch.load(std::memory_order_relaxed),
                (unsigned long long)g_wakePollWakesBatch.load(std::memory_order_relaxed));
            std::fflush(stdout);
        }
}

    void Scheduler::Shutdown()
    {
        // A callback may run on a worker or an assisting caller. Neither can
        // tear down the scheduler while its current job is still executing.
        if (ChaseLevScheduler_IsWorkerThread() || IsExecutingJob())
        {
            std::fprintf(stderr,
                "[JobSystem] Shutdown() called from an executing job or worker — rejected.\n");
            return;
        }

        std::lock_guard<std::mutex> lifecycleLock(g_schedulerMutex);
        // 先关掉 ImGui 调试面板并等它退出，再拆 worker/状态：面板线程是 detach 的，且在关停期仍会读
        // JobSystem 状态 ⇒ 先停面板可保证"窗口线程不会比 JobSystem 活得更久"（也让关停后可重新 Launch）。
        // 无 ImGui 构建下该调用是空实现，不影响 CI/测试路径。
        JobDebuggerGUI::Shutdown();
        // Shutdown 幂等；停止/重置期间保持 gate，防止 Initialize 与 teardown 并发发布新一代。
        g_shuttingDown.store(true, std::memory_order_release);
        // 关停前的 worker 池大小快照：下面马上要把它清零（给关停期读者看"无池"），
        // 但末尾的 [JOBPHYS] 诊断行要用它 —— 否则那个字段恒为 0。
        g_numThreads.store(0, std::memory_order_relaxed);
        if (auto* scheduler = g_chaseLevSchedulerRaw.exchange(nullptr, std::memory_order_acq_rel))
        {
            scheduler->Stop();
            // 释放 Stop 排空出的未退役 batch（cleanup + ReleaseBatch + ReleaseState），
            // 消除 shutdown 未完成 job 的 context 泄漏。
            for (auto* batch : scheduler->drainedBatches)
                ForceFinalizeBatch(batch);
        }
        ConsumeLongBatchBarriers();
        // 先把 main 线程缓存的 batch storage 交还共享池再清空；worker 已 join，其 thread_local 缓存已交还。
        FlushBatchStorageCacheToSharedPool();
        ClearBatchStoragePool();
        // 批上下文池同理：主线程缓存交还共享池后清空。
        FlushBatchContextCacheToSharedPool();
        ClearBatchContextPool();
        // BackendAsyncContext 池同理（worker 已 join，其 TLS 缓存已交还共享池）。
        FlushAsyncContextCacheToSharedPool();
        ClearAsyncContextPool();
        // 诊断收尾：`ENTJOY_DIAG_NATIVE_PHASE=1` 时打印 Complete 分段（未设该变量时为空操作）。
        DiagPhase::Dump();
        // E1 收尾：`ENTJOY_DIAG_E1=1` 时打印 worker 忙比 / 窗口抖动（未设该变量时为空操作）。
        E1::Dump();
        // 诊断收尾：`ENTJOY_DIAG_NATIVE_SCHED=1` 时打印 Schedule 分段（未设该变量时为空操作）。
        SchedPhase::Dump();
        // 小 job 物理核封顶策略的可观测性（每次 Shutdown 一行）。
        // ⚠ `workerThreads` 必须用关停前快照：本函数上方已把 `g_numThreads` 清零，
        //   直接读该字段会恒为 0（诊断撒谎 ⇒ 结论无效）。
        // 先交还 main 缓存中的 state 再清空；worker 已 join 交还，故清空覆盖全部 state。
        FlushStateCacheToSharedPool();
        { std::lock_guard<std::mutex> lock(g_statePoolMutex); for (auto* s : g_statePool) delete s; g_statePool.clear(); }
#if defined(_WIN32)
        // 与 Initialize 的 timeBeginPeriod(1) 配对，避免多次 Init/Shutdown 累积系统计时器分辨率引用。
        ::timeEndPeriod(1);
#endif
    }

    void Scheduler::PrewakeWorkers()
    {
        // Chase-Lev worker 常驻 spin/futex，无需显式唤醒 → 本导出为 no-op。
    }

    void Scheduler::ConfigureTilesPerWorker(int tilesPerWorker)
    {
        // 并行 for 默认粒度（batchSize=0 时用）。Initialize 期调用，经 job 提交的 release/acquire 对 worker 可见。
        // `ENTJOY_TILES_PER_WORKER=<n>` 时优先于入参。
        static const int envTpw = JobSystemConfig::GetInt(JobSystemConfig::Key::TilesPerWorker);
        const int effective = (envTpw > 0) ? envTpw : tilesPerWorker;
        g_configuredTilesPerWorker.store(std::max(1, effective), std::memory_order_relaxed);
    }

    void Scheduler::ConfigureGuided(int enabled, int k, int floor)
    {
        // guided（chunk ∝ 剩余工作量）开关+参数；Initialize 期调用，经 job 提交的 release/acquire 对 worker 可见。
        g_guidedEnabled.store(enabled != 0 ? 1 : 0, std::memory_order_relaxed);
        g_guidedK.store(std::clamp(k, 1, 64), std::memory_order_relaxed);   // 上限 64：再大只会让 denom 溢出而不改变布局
        g_guidedFloor.store(std::max(1, floor), std::memory_order_relaxed);
    }

    // ---------- IJob ----------
    // Schedule 一律异步提交（对齐 Unity JobSystem 语义：调用线程只提交，不执行）。
    // 需要同步执行请用 Run()。
    JobHandle Scheduler::Schedule(void (*func)(void*), void* context, void (*cleanup)(void*), const JobHandle& dependency)
    {
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        if (!func)
            return MakeFailedAfterCleanup(cleanup, context);
        return SubmitSerialAsync(context, cleanup, dependency, [func, context]() { func(context); });
    }

    // ---------- IJobFor ----------
    // Schedule 一律异步提交（对齐 Unity JobSystem 语义）。
    // IJobFor 语义是串行 for，由单个 worker 执行。
    JobHandle Scheduler::ScheduleFor(void (*func)(void*, int), void* context, int length, void (*cleanup)(void*), const JobHandle& dependency)
    {
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        if (!func)
            return MakeFailedAfterCleanup(cleanup, context);
        if (length <= 0)
            return MakeCompletedAfterCleanup(cleanup, context);
        return SubmitSerialAsync(context, cleanup, dependency, [func, context, length]()
        {
            for (int i = 0; i < length; i++) func(context, i);
        });

    }
    JobHandle Scheduler::ScheduleForBatch(void (*func)(void*, int, int), void* context, int length, void (*cleanup)(void*), const JobHandle& dependency)
    {
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        if (!func)
            return MakeFailedAfterCleanup(cleanup, context);
        if (length <= 0)
            return MakeCompletedAfterCleanup(cleanup, context);
        return SubmitSerialAsync(context, cleanup, dependency, [func, context, length]()
        {
            func(context, 0, length);
        });
    }
    // ---------- IJobParallelForBatch ----------
    // ============================================================
    // 原生 Schedule 分段诊断（`ENTJOY_DIAG_NATIVE_SCHED=1`）
    //
    // 按段累加纳秒与次数，`Scheduler::Shutdown` 时打印一次（不新增导出、不改协议）；
    // 未启用时每段只有一次静态 bool 读，热路径零成本。
    //
    // 自带插桩税校准：每 entry 额外做一次相邻 Now()/Now() 对。读数是 `steady_clock::now()`
    //（Windows 下 QueryPerformanceCounter，~24 ns），每 entry 16 次调用在 1 µs 量级上不可忽略；
    // 净账（raw − 16×calib）才是各段真实占比。
    // ============================================================
    namespace SchedPhase
    {
        std::atomic<uint64_t> g_sumNs[Count];
        std::atomic<uint64_t> g_calls[Count];
        std::atomic<uint64_t> g_entries;
        std::atomic<uint64_t> g_submitEntries;

        bool Enabled()
        {
            static const bool enabled = JobSystemConfig::GetBool(JobSystemConfig::Key::DiagNativeSched);
            return enabled;
        }

        void Dump()
        {
            if (!Enabled()) return;
            static const char* kNames[Count] = {
                "resolve(jcc+chunksize)",
                "ctx(acquire+fields)",
                "storage(Acquire)",
                "state(CreateState)",
                "state(field stores)",
                "tile fill+batch tail",
                "submit.ds+branch",
                "submit.acct(inside)",
                "submit.tokens(inside)",
                "submit.notify(inside)",
                "submit.other(outer)",
                "calib(1x Now())" };
            const uint64_t entries = g_entries.load(std::memory_order_relaxed);
            const uint64_t submitEntries = g_submitEntries.load(std::memory_order_relaxed);
            const uint64_t calibCalls = g_calls[Calib].load(std::memory_order_relaxed);
            const uint64_t calibNs = calibCalls ? g_sumNs[Calib].load(std::memory_order_relaxed) / calibCalls : 0;
            uint64_t sumAll = 0;
            for (int i = 0; i < SubmitOther; ++i) sumAll += g_sumNs[i].load(std::memory_order_relaxed);
            const double sumUs = sumAll / 1000.0;
            const double perUs = entries ? sumUs / (double)entries : 0.0;
            const double taxUs = (16.0 * static_cast<double>(calibNs)) / 1000.0;
            std::printf("[NPSCHED] ScheduleParallelForBatch: entries=%llu submit=%llu net=%.3f us/entry | 1xNow()=%.1f ns -> tax(16 calls)=%.3f us/entry\n",
                (unsigned long long)entries, (unsigned long long)submitEntries,
                perUs - taxUs, static_cast<double>(calibNs), taxUs);
            for (int i = 0; i < Count; ++i)
            {
                const uint64_t ns = g_sumNs[i].load(std::memory_order_relaxed);
                const uint64_t n = g_calls[i].load(std::memory_order_relaxed);
                std::printf("[NPSCHED]   %-24s calls=%llu total=%.1f us mean=%.3f us\n",
                    kNames[i], (unsigned long long)n, ns / 1000.0, n ? (ns / 1000.0) / (double)n : 0.0);
            }
            // SubmitOther 是包住 submit.acct/tokens/notify 的外层段（那三段在调用链内部自记），
            // 单独报余量；不计入上方 net 合计。
            const uint64_t otherNs = g_sumNs[SubmitOther].load(std::memory_order_relaxed)
                - g_sumNs[SubmitAcct].load(std::memory_order_relaxed)
                - g_sumNs[SubmitTokens].load(std::memory_order_relaxed)
                - g_sumNs[SubmitNotify].load(std::memory_order_relaxed);
            std::printf("[NPSCHED]   submit.other residual mean=%.3f us (negative=non-Schedule callers also entered acct/tokens/notify)\n",
                entries ? (static_cast<double>(otherNs) / 1000.0) / (double)entries : 0.0);
            // State 池命中分布：判定是否常态走 new HandleState（若如此则修池是确定收益）。
            const uint64_t hit = g_statePoolHit.load(std::memory_order_relaxed);
            const uint64_t refill = g_statePoolRefill.load(std::memory_order_relaxed);
            const uint64_t brandNew = g_statePoolNew.load(std::memory_order_relaxed);
            const uint64_t total = hit + refill + brandNew;
            std::printf("[NPSCHED] CreateState: total=%llu | tls-hit=%llu(%.1f%%) pool-refill=%llu(%.1f%%) new=%llu(%.1f%%)\n",
                (unsigned long long)total,
                (unsigned long long)hit, total ? 100.0 * (double)hit / (double)total : 0.0,
                (unsigned long long)refill, total ? 100.0 * (double)refill / (double)total : 0.0,
                (unsigned long long)brandNew, total ? 100.0 * (double)brandNew / (double)total : 0.0);
            const uint64_t recycled = g_stateRecycled.load(std::memory_order_relaxed);
            const uint64_t recycledOnWorker = g_stateRecycledOnWorker.load(std::memory_order_relaxed);
            std::printf("[NPSCHED] RecycleState: total=%llu (create=%llu, gap=%lld) | on-worker=%llu(%.1f%%) | sizeof(HandleState)=%llu B\n",
                (unsigned long long)recycled, (unsigned long long)total,
                (long long)total - (long long)recycled,
                (unsigned long long)recycledOnWorker,
                recycled ? 100.0 * (double)recycledOnWorker / (double)recycled : 0.0,
                (unsigned long long)sizeof(HandleState));
            std::printf("[NPSCHED] State thread slots (create | recycle):");
            for (size_t i = 0; i < kStateThreadSlots; ++i)
                std::printf(" [%zu]%llu|%llu", i,
                    (unsigned long long)g_stateCreateByThread[i].load(std::memory_order_relaxed),
                    (unsigned long long)g_stateRecycleByThread[i].load(std::memory_order_relaxed));
            std::printf("\n");
            std::fflush(stdout);
        }
    }

    static void PublishBatch(BatchState* batch, const JobHandle& dependency, uint64_t* dependencyReadAt = nullptr)
    {
        auto* dep = dependency.State();
        if (dependencyReadAt) *dependencyReadAt = MonotonicNowNs();
        if (!dep || dep->completed.load(std::memory_order_acquire))
        {
            try { SubmitBatch(batch); }
            catch (...) { AbortUnsubmittedBatch(batch, std::current_exception()); }
            return;
        }

        auto* state = batch->handle;
        AcquireState(state);
        RetainDependency(state, dep);
        try
        {
            AddContinuationOrRunNow(dep, [state, batch] {
                try { SubmitBatch(batch); }
                catch (...) { AbortUnsubmittedBatch(batch, std::current_exception()); }
                ReleaseState(state);
            });
        }
        catch (...)
        {
            AbortUnsubmittedBatch(batch, std::current_exception());
            ReleaseState(state);
        }
    }

    static JobHandle ScheduleGeneralBatch(const GeneralBatchContext& job, int length, int cs,
        bool jccFine, bool guided, const JobHandle& dependency, uint32_t tableClaim, uint32_t tableSpan,
        uint32_t declareGeom, uint64_t* spMarks)
    {
        const int rc = CeilDiv(length, cs);
        const uint32_t targetWorkers = static_cast<uint32_t>(
            ResolveWorkerTarget(0, rc));
        const int guidedK = g_guidedK.load(std::memory_order_relaxed);
        const int guidedFloor = g_guidedFloor.load(std::memory_order_relaxed);
        const int tileCount = guided
            ? GuidedTileCount(length, static_cast<int>(targetWorkers),
                guidedK, guidedFloor)
            : rc;
        const bool spDiag = spMarks != nullptr;
        if (spDiag) spMarks[2] = MonotonicNowNs();
        BatchStorage* storage = nullptr;
        HandleState* state = nullptr;
        try
        {
            // 等宽区间按编号推导边界；GeneralRange 不需要下一 tile 的数据预取。
            const bool thinTiles = !guided && static_cast<uint32_t>(cs) <= kClaimSpanThinElems;
            const bool uniformTiles = g_uniformTilesEnabled && (thinTiles || (g_uniformAllTiles && !guided));
            // 等宽时不申请 tile 缓冲（只要 batch 对象）⇒ 消掉 O(tileCount) 物化与 tile 数组流量。
            storage = AcquireBatchStorage(uniformTiles ? 0u : static_cast<uint32_t>(tileCount));
            if (spDiag) spMarks[3] = MonotonicNowNs();
            auto* batch = &storage->batch;
            auto* bc = &storage->general;
            *bc = job;
            state = CreateState(false); batch->handle = state;
            if (spDiag) spMarks[4] = MonotonicNowNs();
            batch->context = bc; batch->cleanup = &CleanupGeneralContext;
            batch->executeTile = &GeneralExecuteTile;
            // 诊断开关按批快照，区间内仍逐 tile 调用一次内核。
            batch->tileFast = g_tileFastPath && !guided && (thinTiles || g_uniformAllTiles);
            // 本批是否真的拿到"每批快照"快路径（`ENTJOY_TILE_FASTPATH` 的生效证据）。
            if (batch->tileFast) g_tileFastApplied.fetch_add(1, std::memory_order_relaxed);
            batch->claimCapOverride = tableClaim;   // 按 job 的认领上限（0 = 不覆盖）
            batch->claimSpanOverride = tableSpan;   // 按调用点声明的元素跨度（0 = 不声明）
            batch->claimGeomOverride = declareGeom;   // 调用点声明的认领几何（0 = Auto）
            if (job.batchFunc)
            {
                if (declareGeom == kClaimGeomSpread)
                    g_claimGeomDeclSpread.fetch_add(1, std::memory_order_relaxed);
                else if (declareGeom == kClaimGeomAdjacent)
                    g_claimGeomDeclAdjacent.fetch_add(1, std::memory_order_relaxed);
                else
                    g_claimGeomDeclAuto.fetch_add(1, std::memory_order_relaxed);
            }
            // 认领几何按 job 定（判据 = JCC 学到的每元素成本 + 迟滞，见 JobCostCache.h）。
            //   `funcHash == 0`（表/强制档，或 JCC 关）⇒ 无样本 ⇒ 回退全局 env。
            batch->funcHash = job.funcHash;
            // 每-job 分母：索引在提交线程解析一次写进批（worker 只按索引累加 ⇒ 无碰撞混行）。
            // 键必须用 `JobFuncKey`（批表/jobkeys.txt 同一键空间），不是 `funcHash`
            // （后者在"表 + CLAIM_ADAPT=0"时有意为 0 ⇒ 用它会正好让本仪器在对齐档里失效）。
            int unkeyedReason = -1;
            const auto kernel = job.indexFunc
                ? reinterpret_cast<void (*)() noexcept>(job.indexFunc)
                : reinterpret_cast<void (*)() noexcept>(job.batchFunc);
            batch->perKeyIndex = JobPerKeyResolve(kernel, unkeyedReason);
            bc->perKeyIndex = batch->perKeyIndex;   // worker 侧从 context 读（不做哈希查找）
            if (batch->perKeyIndex >= 0)
            {
                const uint32_t pi = static_cast<uint32_t>(batch->perKeyIndex);
                g_perKeyBatches[pi].fetch_add(1, std::memory_order_relaxed);
                g_perKeyElems[pi].fetch_add(static_cast<uint64_t>(length), std::memory_order_relaxed);
                g_perKeyTiles[pi].fetch_add(static_cast<uint64_t>(tileCount), std::memory_order_relaxed);
                // 逐键归因薄批来源：该门已证明等价于"length 够短"，故这一列读出的是短调度分布
                //（配 `tiles` 可反查每批平均 cs）。
                if (thinTiles) g_perKeyThin[pi].fetch_add(1, std::memory_order_relaxed);
            }
            else if (unkeyedReason >= 0)
            {
                // 未归因：按原因 + 长度量级记账，使"未归因的薄批"可被指名（而不是只看见一个总数）。
                g_unkeyedBatches[unkeyedReason].fetch_add(1, std::memory_order_relaxed);
                g_unkeyedLenBucket[unkeyedReason][Log2Bucket(static_cast<uint64_t>(length < 0 ? 0 : length))]
                    .fetch_add(1, std::memory_order_relaxed);
                if (thinTiles) g_unkeyedThin[unkeyedReason].fetch_add(1, std::memory_order_relaxed);
            }
            batch->jccFine = jccFine;
            batch->totalElements = static_cast<uint32_t>(length);
            batch->tileCount = static_cast<uint32_t>(tileCount);
            batch->nextTile.store(0, std::memory_order_relaxed);
            batch->tilesRemaining.store(batch->tileCount, std::memory_order_relaxed);
            if (spDiag) spMarks[5] = MonotonicNowNs();
            if (uniformTiles)
            {
                // 不物化 —— worker 侧按 tileIndex 算术推导（JobSystem_Tiles.cpp 的 TryExecuteOneTile）。
                batch->uniformTileSize = static_cast<uint32_t>(cs);
                // 本批使用等宽边界推导，不分配 tileBuffer。
                g_uniformTilesApplied.fetch_add(1, std::memory_order_relaxed);
                batch->tiles = nullptr;
            }
            else if (guided)
            {
                BuildGuidedTiles(storage->tileBuffer, length,
                    static_cast<int>(targetWorkers),
                    guidedK, guidedFloor);
                batch->tiles = storage->tileBuffer;
                // 逐块认领，避免一个 worker 一次拿走多个大块。
                batch->claimCapOverride = 1;
            }
            else
            {
                for (uint32_t i = 0; i < batch->tileCount; ++i)
                {
                    const uint32_t first = i * static_cast<uint32_t>(cs);
                    storage->tileBuffer[i] = {
                        first,
                        std::min(static_cast<uint32_t>(cs),
                            static_cast<uint32_t>(length) - first),
                        TileKind::GeneralRange };
                }
                batch->tiles = storage->tileBuffer;
            }
            // 唤醒多少个工作者 = 由预估工作量决定，再按物理核封顶（小 job）；tile 布局保持不变。
            batch->workerCount = static_cast<uint32_t>(
                ApplyPhysCoreCapForSmallJob(ResolveWorkerTarget(0, rc), length));
            // 切片认领的段游标必须在 publish 之前初始化（发布后 worker 会立刻执行）。
            InitSliceCursors(batch, ResolveClaimSliced(batch, true));
            JccDiagNoteWorkers(batch->workerCount);
            batch->diagnosticId = g_nextDiagnosticBatchId.fetch_add(1, std::memory_order_relaxed) + 1;

            PushTraceEvent(TraceEventType::Publish, batch->diagnosticId, -1, 0, 0);
            if (spDiag) spMarks[6] = MonotonicNowNs();

            PublishBatch(batch, dependency, spDiag ? &spMarks[7] : nullptr);
            if (spDiag)
            {
                const uint64_t tEnd = MonotonicNowNs();
                const uint64_t c0 = MonotonicNowNs();
                const uint64_t c1 = MonotonicNowNs();
                SchedPhase::Add(SchedPhase::Resolve, spMarks[1] - spMarks[0]);
                SchedPhase::Add(SchedPhase::Ctx, spMarks[2] - spMarks[1]);
                SchedPhase::Add(SchedPhase::Storage, spMarks[3] - spMarks[2]);
                SchedPhase::Add(SchedPhase::StateCreate, spMarks[4] - spMarks[3]);
                SchedPhase::Add(SchedPhase::StateFields, spMarks[5] - spMarks[4]);
                SchedPhase::Add(SchedPhase::Tile, spMarks[6] - spMarks[5]);
                SchedPhase::Add(SchedPhase::SubmitDs, spMarks[7] - spMarks[6]);
                // SubmitAcct / SubmitPush 由 SubmitBatch 内部自记（嵌套在本段内）；
                // 本段余量（依赖分支尾部、句柄构造、异常门控）记入 SubmitOther。
                SchedPhase::Add(SchedPhase::SubmitOther, tEnd - spMarks[7]);
                SchedPhase::Add(SchedPhase::Calib, c1 - c0);
                SchedPhase::g_entries.fetch_add(1, std::memory_order_relaxed);
            }
            return JobHandle(state);
        }
        catch (...)
        {
            // 发布前失败只回滚内部状态，原始上下文仍归调用方。
            if (storage)
            {
                auto* batch = &storage->batch;
                if (batch->handle)
                {
                    batch->context = nullptr;
                    batch->cleanup = nullptr;
                    AbortUnsubmittedBatch(batch, std::current_exception());
                }
                else
                    ReleaseBatchStorage(storage);
            }
            if (state)
                ReleaseState(state);
            throw;
        }
    }

    // ---------- IJobParallelFor ----------
    // Schedule 一律异步提交（对齐 IJob/IJobFor）。
    JobHandle Scheduler::ScheduleParallelFor(void (*func)(void*, int), void* context, int length, int batchSize, void (*cleanup)(void*), const JobHandle& dependency)
    {
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        ConsumeLongBatchBarriers();
        if (!func)
            return MakeFailedAfterCleanup(cleanup, context);
        if (length <= 0)
            return MakeCompletedAfterCleanup(cleanup, context);
        // JobCostCache：hash 在 ResolveChunkSize 前计算（自适应分支需要）；FastPath 不学成本，batch 路径退役时学。
        // `ENTJOY_FORCE_INNER_BATCH`（默认关）：强制显式内批并跳过 JCC（funcHash=0）。
        const bool forceInner = (g_forceInnerBatch > 0) && (batchSize <= 0);
        const uint32_t funcHash = (g_jobCostCacheEnabled.load(std::memory_order_relaxed) && !forceInner)
            ? HashFuncPtr(reinterpret_cast<void (*)() noexcept>(func)) : 0;
        bool jccFine = false;
        int cs = forceInner ? static_cast<int>(g_forceInnerBatch)
                            : ResolveChunkSize(length, batchSize, funcHash, &jccFine);
        GeneralBatchContext job{ func, nullptr, context, cleanup };
        job.funcHash = funcHash;
        const bool guided = g_guidedEnabled.load(std::memory_order_relaxed) != 0;
        return ScheduleGeneralBatch(job, length, cs, jccFine, guided, dependency, 0, 0, kClaimGeomAuto, nullptr);
    }

    // Schedule 一律异步提交。
    JobHandle Scheduler::ScheduleParallelForBatch
    (void (*func)(void*, int, int), void* context, int length, int batchSize, void (*cleanup)(void*), const JobHandle& dependency,
     uint32_t claimGeomApi, bool indexedRanges)
    {

        const bool spDiag = SchedPhase::Enabled();
        uint64_t spMarks[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
        if (spDiag) spMarks[0] = MonotonicNowNs();
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        ConsumeLongBatchBarriers();
        if (!func)
            return MakeFailedAfterCleanup(cleanup, context);
        if (length <= 0)
            return MakeCompletedAfterCleanup(cleanup, context);
        // batchSize<0 = 强制异步；INT_MIN 没有可表示的 int 绝对值，直接拒绝该输入。
        if (batchSize == (std::numeric_limits<int>::min)())
            return MakeCompletedAfterCleanup(cleanup, context);
        int reqBatch = batchSize < 0 ? -batchSize : batchSize;
        // `ENTJOY_JOB_BATCH_TABLE`（默认关）：按 funcHash 逐 job 给内批，命中优先于全局强制（见 JobSystemInternal.h）。
        const bool autoBatch = (reqBatch <= 0);
        const bool tableOn = autoBatch && (g_jobBatchTableCount > 0);
        // 表键 = 内核在其所属模块内的 RVA（跨进程稳定；指针值本身受 ASLR 影响，故不用 HashFuncPtr）。
        // dump 制表（表为空）时也要算 ⇒ 把 dump 旗标并进 needKey。默认档（表空 + dump 关）不算。
        const bool needKey = autoBatch && (tableOn || g_jobBatchTableDump);
        // 按 job 名登记的批表槽位在静态构造期已由托管侧绑定成 key（见 `BindJobBatchName`）⇒
        // 这里只需在首次真正查表时打一行对账（纯诊断，不再解析任何东西）。也因此表在派发路径上只读：
        // 没有"首次派发时其它线程读到半成品 key"的竞态。
        if (needKey) ReportJobBatchNames();
        const uint32_t tableKey = needKey
            ? JobFuncKey(reinterpret_cast<void (*)() noexcept>(func)) : 0u;
        const uint32_t tableBatch = tableOn ? LookupJobBatch(tableKey) : 0u;
        // 表项第三字段 = 按 job 的认领上限覆盖（0 = 不覆盖）。
        const uint32_t tableClaim = tableOn ? LookupJobClaim(tableKey) : 0u;
        // 表项第三字段的 `e<N>` 形态 = 该调用点声明的元素跨度（0 = 未声明）。
        const uint32_t tableSpan = tableOn ? LookupJobSpan(tableKey) : 0u;
        // 表项第四字段 = 该调用点声明的认领几何（0 = Auto ⇒ 全局 env / F6 学习）。
        const uint32_t tableGeom = tableOn ? LookupJobGeom(tableKey) : 0u;
        // 代码里的调用点声明（C# `Schedule(..., ClaimPolicy)` → 新导出）。
        //   优先级：批表（诊断覆盖）> API 声明 > F6 学习 > 全局 env > Adjacent。
        const uint32_t declareGeom = (tableGeom != kClaimGeomAuto) ? tableGeom : claimGeomApi;
        const uint32_t forced = (tableBatch > 0)
            ? tableBatch : (autoBatch ? g_forceInnerBatch : 0u);
        // 学习键（`jccEnabled && reqBatch<=0 && forced==0`）。
        // F6：内批被表/强制档钉住时也保留学习键 —— 内批仍由表决定（`cs = forced`），
        //   学习键只喂"每元素成本"EWMA 与由它派生的认领几何，不参与 batch 选择。
        const bool jccEnabled = g_jobCostCacheEnabled.load(std::memory_order_relaxed);
        const uint32_t funcHash = (!jccEnabled || !autoBatch) ? 0u
            : ((forced == 0)
                ? HashFuncPtr(reinterpret_cast<void (*)() noexcept>(func))
                : (g_claimAdaptiveEnabled
                    ? (tableKey != 0 ? tableKey
                                     : JobFuncKey(reinterpret_cast<void (*)() noexcept>(func)))
                    : 0u));
        bool jccFine = false;
        int cs = std::max(1, reqBatch > 0 ? reqBatch
                          : (forced > 0 ? static_cast<int>(forced)
                                        : ResolveChunkSize(length, 0, funcHash, &jccFine)));
        if (g_jobBatchTableDump)
            NoteJobBatchTableHash(tableKey, length, CeilDiv(length, cs), forced, tableGeom, tableSpan);
        if (spDiag) spMarks[1] = MonotonicNowNs();


        GeneralBatchContext job{ nullptr, func, context, cleanup };
        job.funcHash = funcHash;
        job.indexedRanges = indexedRanges;
        // 批量回调能观察 first/count。显式指定批大小时，每次回调保留原始边界。
        const bool guided = (autoBatch || indexedRanges) && g_guidedEnabled.load(std::memory_order_relaxed) != 0;
        return ScheduleGeneralBatch(job, length, cs, jccFine, guided, dependency,
            tableClaim, tableSpan, declareGeom, spDiag ? spMarks : nullptr);
    }

    // ---------- ScheduleChunkBatchCore ----------
    static JobHandle ScheduleChunkBatchCore(
        void (*func)(void*, const ChunkJobData*), void (*rangeFunc)(void*, const ChunkJobData*, int, int),
        void (*entityRangeFunc)(void*, const EntityBatchData*, int, int),
        void* context, void (*cleanup)(void*),
        const ChunkJobData* chunks, const EntityBatchData* batches,
        int itemCount, const JobHandle& dependency,
        ChunkScheduleMode mode, int workerCap, int rangeSize, EcsJobKind jobKind,
        uint32_t unitGeneration)
    {
        if (g_shuttingDown.load(std::memory_order_acquire))
            return MakeCompletedAfterCleanup(cleanup, context);
        ConsumeLongBatchBarriers();
        if (!func && !rangeFunc && !entityRangeFunc)
            return MakeFailedAfterCleanup(cleanup, context);
        if (itemCount <= 0)
            return MakeCompletedAfterCleanup(cleanup, context);
        // 依赖未完成时不得 inline —— 小任务也走异步提交（由依赖完成触发）。
        const bool depOk = !dependency.State() || dependency.IsCompleted();

        // ImmediateNative：Run 直执语义——主线程同步执行，零 worker 唤醒。
        if (depOk && mode == ChunkScheduleMode::ImmediateNative)
        {
            auto* st = CreateState(true);
            const uint64_t diagId = AssignStateDiagnosticId(st);
            if (StatsEnabled())
                g_publishedJobs.fetch_add(1, std::memory_order_relaxed);
            RecordPublishedJob(diagId, 1);
            if (func) RunSyncJob(st, [&]() { for (int i = 0; i < itemCount; i++) func(context, &chunks[i]); });
            else if (rangeFunc) RunSyncJob(st, [&]() { rangeFunc(context, chunks, 0, itemCount); });
            else if (entityRangeFunc) RunSyncJob(st, [&]() { entityRangeFunc(context, batches, 0, itemCount); });
            if (cleanup)
            {
                try
                {
                    cleanup(context);
                }
                catch (...)
                {
                    RecordStateException(st, std::current_exception());
                }
            }
            return JobHandle(st);
        }

        ChunkBatchContext* cc = AcquireChunkBatchContext();
        *cc = ChunkBatchContext{ func, rangeFunc, entityRangeFunc, context, cleanup, chunks, batches };
        BatchStorage* storage = nullptr;
        HandleState* state = nullptr;
        try
        {

        const TileKind tileKind = func
            ? TileKind::ChunkCallbacks
            : (rangeFunc ? TileKind::ChunkRange : TileKind::EntityBatchRange);
        const int range = rangeSize > 0 ? rangeSize :
            ResolveEcsBatchRangeSize(itemCount, ResolveWorkerTarget(workerCap, itemCount));
        const int targetWorkers = ResolveWorkerTarget(workerCap, CeilDiv(itemCount, range));
        const auto kernel = func ? reinterpret_cast<void (*)() noexcept>(func)
            : (rangeFunc ? reinterpret_cast<void (*)() noexcept>(rangeFunc)
                         : reinterpret_cast<void (*)() noexcept>(entityRangeFunc));
        const uint32_t funcHash = g_jobCostCacheEnabled.load(std::memory_order_relaxed)
            ? HashFuncPtr(kernel) : 0u;
        const void* units = tileKind == TileKind::EntityBatchRange
            ? static_cast<const void*>(batches) : static_cast<const void*>(chunks);
        const TileLayoutKey key{ units, itemCount, targetWorkers, tileKind, unitGeneration };
        const double cost = funcHash != 0 ? g_jobCostCache.GetCoarseCost(funcHash) : 0.0;
        static thread_local std::vector<uint32_t> tileBounds;
        const int64_t totalEntities = LoadEcsTileBounds(key, cost, tileBounds);
        const auto tileCount = static_cast<uint32_t>(tileBounds.size() - 1);

        storage = AcquireBatchStorage(tileCount);
        auto* batch = &storage->batch;
        state = CreateState(false); batch->handle = state;
        batch->context = cc; batch->cleanup = &CleanupChunkContext;
        batch->diagnosticId = g_nextDiagnosticBatchId.fetch_add(1, std::memory_order_relaxed) + 1;
        batch->funcHash = funcHash;
        batch->totalElements = totalEntities > 0 && totalEntities <= static_cast<int64_t>((std::numeric_limits<uint32_t>::max)())
            ? static_cast<uint32_t>(totalEntities) : 0u;

        {
            auto* tiles = storage->tileBuffer;
            for (uint32_t i = 0; i < tileCount; ++i)
            {
                tiles[i].kind = tileKind;
                tiles[i].firstItem = tileBounds[i];
                tiles[i].itemCount = tileBounds[i + 1] - tileBounds[i];
            }
            batch->executeTile = &ChunkExecuteTile;
            batch->tiles = tiles;
            batch->tileCount = tileCount;
            batch->nextTile.store(0, std::memory_order_relaxed);
            batch->tilesRemaining.store(tileCount, std::memory_order_relaxed);
            batch->workerCount = static_cast<uint32_t>(targetWorkers);
            // 切片认领的段游标必须在 publish 之前初始化。
            // ⚠ chunk/entity 路的 tile 是实体均衡的（非等宽）⇒ 不参与 F6 的按-job 几何学习，
            //   仍沿用全局 env 的回退值。
            InitSliceCursors(batch, ResolveClaimSliced(batch, false));
            JccDiagNoteWorkers(batch->workerCount);
        }

        PushTraceEvent(TraceEventType::Publish, batch->diagnosticId, -1, 0, 0);

        PublishBatch(batch, dependency);
        return JobHandle(state);
        }
        catch (...)
        {
            // RAII 兜底：构造阶段异常只释放 native wrapper/storage/state；原始 context
            // 原始 context 由 C ABI 入口或直接 C++ 调用方清理。
            if (storage)
            {
                auto* batch = &storage->batch;
                if (batch->handle)
                {
                    batch->context = nullptr;
                    batch->cleanup = nullptr;
                    AbortUnsubmittedBatch(batch, std::current_exception());
                }
                else
                    ReleaseBatchStorage(storage);
            }
            if (state)
                ReleaseState(state);
            DestroyChunkContextWithoutCleanup(cc);
            throw;
        }
    }

    JobHandle Scheduler::ScheduleChunks(void (*f)(void*, const ChunkJobData*), void* ctx, void (*cl)(void*),
        const ChunkJobData* chunks, int cc, const JobHandle& dep, ChunkScheduleMode mode, int wc, int rs, uint32_t unitGeneration)
    { return ScheduleChunkBatchCore(f, nullptr, nullptr, ctx, cl, chunks, nullptr, cc, dep, mode, wc, rs, EcsJobKind::Chunk, unitGeneration); }

    JobHandle Scheduler::ScheduleChunkRanges(void (*f)(void*, const ChunkJobData*, int, int), void* ctx, void (*cl)(void*),
        const ChunkJobData* chunks, int cc, const JobHandle& dep, ChunkScheduleMode mode, int wc, int rs, uint32_t unitGeneration)
    { return ScheduleChunkBatchCore(nullptr, f, nullptr, ctx, cl, chunks, nullptr, cc, dep, mode, wc, rs, EcsJobKind::Chunk, unitGeneration); }

    JobHandle Scheduler::ScheduleEntityBatches(void (*f)(void*, const EntityBatchData*, int, int), void* ctx, void (*cl)(void*),
        const EntityBatchData* batches, int bc, const JobHandle& dep, ChunkScheduleMode mode, int wc, int rs, EcsJobKind jobKind, uint32_t unitGeneration)
    { return ScheduleChunkBatchCore(nullptr, nullptr, f, ctx, cl, nullptr, batches, bc, dep, mode, wc, rs, jobKind, unitGeneration); }


} // namespace JobSystem
