#include "ChaseLevScheduler.h"
#include "JobSystemConfig.h"
#include "CpuPause.h"
#include "JobProfiler.h"
#include "ThreadAffinity.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <new>
#include <stdexcept>
#include <thread>

#if defined(_WIN32)
#if defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__)
#include <intrin.h>
#endif
#include <windows.h>
#if !defined(_MSC_VER)
#include <pthread.h>  // MinGW: pthread_gethandle 把 pthread_t 转成 Win32 HANDLE
#endif
#endif

namespace JobSystem
{
    static thread_local bool tl_isChaseLevStopOwner = false;
    // ============================================================
    // 全局 RangeTask 池定义
    // ============================================================
    RangeTaskPool ChaseLevScheduler::s_taskPool_;

    // ────────────────────────────────────────────────────────────
    // 认领点探针（观测开关 `ENTJOY_CLAIM_STAT=1`，默认关 ⇒ 逐位不变、零时间戳开销）
    //
    // 为什么这么量：我们的 tile 认领是 `fetch_add`（没有 CAS 失败可数），"争用"唯一的表现形式
    // 就是共享游标所在 cacheline 的跨核弹跳 ⇒ 只能直接测 fetch_add 的往返周期。
    // 三个认领点（General 共享游标 1 个 + 切片路自有/窃取游标 2 个）各自计时，累加到 per-thread
    // 本地量，每个令牌结束时 flush 一次（不把探针自身变成新的原子热路径）。
    // ────────────────────────────────────────────────────────────
    static thread_local uint64_t tl_claimProbeN = 0;
    static thread_local uint64_t tl_claimProbeCycles = 0;
    static thread_local uint64_t tl_claimProbeMax = 0;

    static inline uint64_t ClaimProbeNow() noexcept
    {
#if defined(_WIN32) && (defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__))
        return static_cast<uint64_t>(__rdtsc());
#else
        return 0;
#endif
    }

    static inline void ClaimProbeFlush() noexcept
    {
        if (tl_claimProbeN == 0) return;
        g_claimProbeN.fetch_add(tl_claimProbeN, std::memory_order_relaxed);
        g_claimProbeCycles.fetch_add(tl_claimProbeCycles, std::memory_order_relaxed);
        uint64_t cur = g_claimProbeMax.load(std::memory_order_relaxed);
        while (tl_claimProbeMax > cur &&
               !g_claimProbeMax.compare_exchange_weak(cur, tl_claimProbeMax, std::memory_order_relaxed))
        { /* retry with refreshed cur */ }
        tl_claimProbeN = 0; tl_claimProbeCycles = 0; tl_claimProbeMax = 0;
    }

    // 计时块：`const bool on = g_claimStatEnabled.load(relaxed);` 在令牌起点取一次。
    static inline uint64_t ClaimProbeBegin(bool on) noexcept { return on ? ClaimProbeNow() : 0; }
    static inline void ClaimProbeEnd(bool on, uint64_t t0) noexcept
    {
        if (!on) return;
        const uint64_t d = ClaimProbeNow() - t0;
        tl_claimProbeCycles += d; ++tl_claimProbeN;
        if (d > tl_claimProbeMax) tl_claimProbeMax = d;
    }

    // `ENTJOY_SPIN_NEEDS_WORK`（默认开；`=0` 关闭）：大自旋窗只在"注入器里有可认领的活"时给。
    // `ENTJOY_JOB_PIN`：worker 线程亲和性（诊断，默认不钉）。取值：
    //   `core` —— worker i 钉到第 i 个**物理核**的代表逻辑 CPU；
    //   `even` —— worker i 钉到逻辑 CPU `2*i+1`（同胞相邻布局下等价于每物理核一个；逻辑 0 留给提交线程）；
    //   `low`  —— worker i 钉到逻辑 CPU `1+i`（与 `bindThreads_` 的旧语义相同）。
    // 目的：区分"8 个 worker 是否真的占满 8 个物理核"。SMT 兄弟共享执行端口与 L1/L2，
    // 两个 worker 落到同一物理核 ≈ 该核吞吐减半，而逻辑 CPU 编号不等于核编号。
    enum class WorkerPinMode { None, Core, Even, Low };

    static WorkerPinMode WorkerPinModeFromEnv() noexcept
    {
        static const WorkerPinMode mode = [] {
            const char* v = JobSystemConfig::GetRaw(JobSystemConfig::Key::JobPin);
            if (v == nullptr) return WorkerPinMode::None;
            if (v[0] == 'c') return WorkerPinMode::Core;
            if (v[0] == 'e') return WorkerPinMode::Even;
            if (v[0] == 'l') return WorkerPinMode::Low;
            return WorkerPinMode::None;
        }();
        return mode;
    }

    static bool TopoDumpEnabled() noexcept
    {
        static const bool enabled = JobSystemConfig::GetBool(JobSystemConfig::Key::JobTopoDump);
        return enabled;
    }

    // 注入器满时提交者允许的最大退避轮数。超过就交回调用方同步执行（SubmitBatch 的 directTokens 兜底）：
    // 队列满说明消费者不足，而消费者可能正卡在同一条提交路径上，无界等待会把提交者互相锁死。
    // 上限足够大，正常饱和先在队列里消化；它只把"等待不存在的消费者"变成有界等待。
    static constexpr uint64_t kPushBackoffLimit = static_cast<uint64_t>(1) << 20;

    // 把 worker i 钉到一个逻辑 CPU；返回实际使用的逻辑号（钉不上返回 -1）。
    static int PinWorker(uint32_t workerIndex) noexcept
    {
        const WorkerPinMode mode = WorkerPinModeFromEnv();
        if (mode == WorkerPinMode::None) return -1;
        uint32_t target = 0;
        if (mode == WorkerPinMode::Low)
        {
            target = workerIndex + 1u;
        }
        else if (mode == WorkerPinMode::Even)
        {
            // 从 1 起：逻辑 CPU 0 留给提交线程（`low`/`core` 也这么留），
            // 否则 worker 0 与提交线程同核，这个模式会低估可达并行度。
            target = workerIndex * 2u + 1u;
        }
        else
        {
            static const std::vector<uint32_t> reps = PhysicalCoreRepresentatives();
            if (reps.empty()) return -1;
            if (workerIndex >= reps.size()) return -1;  // worker 多于物理核：多余的不钉
            target = reps[workerIndex];
        }
        return BindCurrentThreadToLogicalProcessor(target) ? static_cast<int>(target) : -1;
    }

    static bool SpinNeedsWorkEnabled() noexcept
    {
        static const bool enabled = JobSystemConfig::GetBool(JobSystemConfig::Key::SpinNeedsWork);
        return enabled;
    }

    // ── `ENTJOY_WAKE_POLL`：提交侧唤醒决策（token 必须已经入注入器）────────────────────
    // 全协议见 JobSystemInternal.h 的 `WakePollEnabled()` 注释块；此处只放实现与不变量。
    //
    // ⚠ 两个入口必须分开判（need 的口径不同）：
    //   · `SubmitWork`（小 job）：一次派发只需 1 个 worker 就能推进（该路径的 RangeTask
    //     `batch==nullptr` ⇒ 由一个 worker 跑 `RunWorkTask`，语义上不可能并行）。
    //   · `SubmitBatch`（真并行趟）：一次派发要 `need` 个 worker 才跑得动 —— `need` 取
    //     `tokenCount`（= min(workerCap, workerCount_, tileCount)，本函数的局部量），
    //     而不是 `batch->workerCount`（那只是上限）。理由：一趟只有 k 个 tile 时，唤醒超过 k 个
    //     worker 是纯浪费；`tokenCount` 就是这一趟真正会发布的令牌数，也是它真正需要的并行度。
    //
    // 不变量（三条，缺一不可）：
    //   I1 提交侧的顺序是 push → fence → 读 idle → 读 sleepers（读序不可交换，见下）。
    //   I2 停靠侧的顺序是 登记 sleepers → fence → 最后一次读注入器/deque → futex wait。
    //   I3 搜索区登记进出必须配平（粘性登记：只在停靠协议入口与退出主循环两处减）。
    //
    // 诊断计数：thread_local 累加 + 每 1024 次合并，读数前 flush。不得改成每条派发一次全局
    // 原子 RMW —— 那等于把唤醒决策刚消掉的共享行流量换个名字加回来（做法与认领探针一致）。
    static thread_local uint64_t tl_wakePollSkips = 0, tl_wakePollWakes = 0;
    static thread_local uint64_t tl_wakePollSkipsWork = 0, tl_wakePollWakesWork = 0;
    static thread_local uint64_t tl_wakePollSkipsBatch = 0, tl_wakePollWakesBatch = 0;
    static thread_local uint32_t tl_wakePollPending = 0;

    // 把当前线程的累加值合并进全局计数。调用点：本线程每 1024 次派发、worker 退出主循环、
    // 以及读取侧（`JobSystem_GetWakePollCounters` / `[JOBWAKEPOLL]` 打印）之前各一次。
    void WakePollFlushCurrentThread() noexcept
    {
        if (tl_wakePollPending == 0) return;
        tl_wakePollPending = 0;
        if (tl_wakePollSkips)
        {
            g_wakePollSkips.fetch_add(tl_wakePollSkips, std::memory_order_relaxed);
            tl_wakePollSkips = 0;
        }
        if (tl_wakePollWakes)
        {
            g_wakePollWakes.fetch_add(tl_wakePollWakes, std::memory_order_relaxed);
            tl_wakePollWakes = 0;
        }
        if (tl_wakePollSkipsWork)
        {
            g_wakePollSkipsWork.fetch_add(tl_wakePollSkipsWork, std::memory_order_relaxed);
            tl_wakePollSkipsWork = 0;
        }
        if (tl_wakePollWakesWork)
        {
            g_wakePollWakesWork.fetch_add(tl_wakePollWakesWork, std::memory_order_relaxed);
            tl_wakePollWakesWork = 0;
        }
        if (tl_wakePollSkipsBatch)
        {
            g_wakePollSkipsBatch.fetch_add(tl_wakePollSkipsBatch, std::memory_order_relaxed);
            tl_wakePollSkipsBatch = 0;
        }
        if (tl_wakePollWakesBatch)
        {
            g_wakePollWakesBatch.fetch_add(tl_wakePollWakesBatch, std::memory_order_relaxed);
            tl_wakePollWakesBatch = 0;
        }
    }

    static inline void WakePollAccount(bool woke, bool isBatch) noexcept
    {
        if (woke) { ++tl_wakePollWakes; if (isBatch) ++tl_wakePollWakesBatch; else ++tl_wakePollWakesWork; }
        else { ++tl_wakePollSkips; if (isBatch) ++tl_wakePollSkipsBatch; else ++tl_wakePollSkipsWork; }
        if (++tl_wakePollPending >= 1024) WakePollFlushCurrentThread();
    }

    static bool WakePollDecideAfterPush(ChaseLevScheduler& sched, int needWorkers, bool isBatch) noexcept
    {
        std::atomic_thread_fence(std::memory_order_seq_cst);   // PushFence
        const uint32_t registered = static_cast<uint32_t>(
            sched.wakeIdlePollers.load(std::memory_order_seq_cst));
        const int sleepers = sched.parkedWorkers.load(std::memory_order_seq_cst);
        if (sleepers <= 0)
        {
            // 无人停靠 ⇒ 其余 worker 正在"主循环/执行体"里，它们回到搜索区时必然读注入器。
            WakePollAccount(/*woke=*/false, isBatch);
            return false;
        }
        // work 不进入本地 deque；队列已空时，它已被执行者领取，无需再通知。
        if (!isBatch && sched.injector_.IsEmpty())
        {
            WakePollAccount(/*woke=*/false, isBatch);
            return false;
        }
        const auto demand = static_cast<uint32_t>(std::max(1, needWorkers));
        const auto idle = registered > 0 ? sched.SearchingWorkers(demand) : 0u;
        if (idle >= demand || (!isBatch && sched.injector_.IsEmpty()))
        {
            WakePollAccount(/*woke=*/false, isBatch);
            return false;
        }
        const uint32_t needed = demand - idle;
        const bool woke = sched.WakeWorkers(needed);
        WakePollAccount(woke, isBatch);
        return woke;
    }

    // ============================================================
    // 构造 / 析构
    // ============================================================

    ChaseLevScheduler::ChaseLevScheduler() = default;

    ChaseLevScheduler::~ChaseLevScheduler() { Stop(); }

    uint32_t ChaseLevScheduler::SpinBusyCap() noexcept
    {
        static const uint32_t cap = static_cast<uint32_t>(JobSystemConfig::GetInt(JobSystemConfig::Key::SpinBusy));
        return cap;
    }

    // ============================================================
    // 自旋 pause
    // ============================================================
    // CpuPause() defined in CpuPause.h (unity build safe)

    // ============================================================
    // ExecuteAndRelease — 执行一个 RangeTask 并释放回池
    // ============================================================

    // 通用 work 任务（batch==nullptr）：workFn → workCleanup → Release；异常就地吞掉（调用方 work 内已自处置）。
    static void RunWorkTask(RangeTask* task) noexcept
    {
        if (!task) return;
        HandleState* state = task->workState;
        const uint64_t previousBatchId = g_currentBatchId;
        if (state)
        {
            const uint64_t id = state->diagnosticBatchId.load(std::memory_order_acquire);
            DebugBeginExec(id, 1, 1, false);
            if (id) SetCurrentBatchId(id);
        }
        try
        {
            if (task->workFn) task->workFn(task->workCtx);
        }
        catch (...)
        {
            if (state) RecordStateException(state, std::current_exception());
        }
        if (state) { SetCurrentBatchId(previousBatchId); DebugEndExec(); }
        if (task->workCleanup)
        {
            try
            {
                task->workCleanup(task->workCtx);
            }
            catch (...)
            {
                if (state) RecordStateException(state, std::current_exception());
            }
        }
        if (state)
        {
            try { CompleteState(state); } catch (...) { RecordStateException(state, std::current_exception()); }
            ReleaseState(state);
        }
        else ChaseLevScheduler::s_taskPool_.Release(task);
        ChaseLevScheduler::pendingWorkTasks.fetch_sub(1, std::memory_order_acq_rel);
    }

    void ChaseLevScheduler::ExecuteAndRelease(RangeTask* task, uint32_t workerIndex, TileAccount account) noexcept
    {
        if (!task) return;
        if (!task->batch)
        {
            RunWorkTask(task);   // 无 batch 的通用 work（完成链由调用方负责）
            return;
        }
        if (task->firstTile == kClaimTokenMarker)
        {
            auto* batch = task->batch;
            const uint32_t generation = task->batchGen;
            s_taskPool_.Release(task);
            ExecuteClaimToken(batch, workerIndex, generation, account); // may retire the descriptor's storage
            return;
        }
        if (task->tileCount == 0)
        {
            s_taskPool_.Release(task);   // 空区间任务：释放回池
            return;
        }

        BatchState* batch = task->batch;
        const uint32_t firstTile = task->firstTile;
        const uint32_t tileCount = task->tileCount;
        const uint32_t batchGen = task->batchGen;
        s_taskPool_.Release(task); // Batch retirement can reuse a borrowed descriptor.
        const uint32_t end = std::min(firstTile + tileCount, batch->tileCount);

        // 调试面板
        DebugBeginExec(batch->diagnosticId, batch->tileCount, batch->workerCount, false);
        const uint64_t previousBatchId = g_currentBatchId;
        SetCurrentBatchId(batch->diagnosticId);
        E1::Begin();
        if (workerIndex < kMaxTrackedWorkers)
            workerCurrentBatch[workerIndex].store(batch->diagnosticId, std::memory_order_relaxed);

        // 执行 tile 范围
        for (uint32_t t = firstTile; t < end; ++t)
            executor_(batch, t);

        if (workerIndex < kMaxTrackedWorkers)
            workerCurrentBatch[workerIndex].store(0, std::memory_order_relaxed);
        E1::End(workerIndex);
        SetCurrentBatchId(previousBatchId);
        DebugEndExec();

        // 诊断计数
        if (workerIndex < kMaxTrackedWorkers)
            RecordStatCount(tasksExecuted[workerIndex], 1);

        // tile 计数按执行者口径（local/stolen/assist）
        switch (account)
        {
        case TileAccount::Local:  RecordStatCount(g_localTiles, tileCount); break;
        case TileAccount::Stolen: RecordStatCount(g_stolenTiles, tileCount); break;
        case TileAccount::Assist: RecordStatCount(g_assistTiles, tileCount); break;
        }

        // 任务完成：pendingTasks--（可能触发退役）；携带本令牌的代次做迟到校验
        if (taskDone_)
        {
            activeTasks.fetch_sub(1, std::memory_order_acq_rel);
            taskDone_(batch, batchGen);
            RecordStatCount(totalTasksDone, 1);
        }
    }

    // ============================================================
    // StealAndExecute — 从 Injector 或 worker deque 窃取一个任务并执行。
    // scanAllWorkers=false 供 worker 调用（跳过自己），true 供主线程 assist 调用（扫全部）。
    // ============================================================

    bool ChaseLevScheduler::StealAndExecute(uint32_t stealStart, uint32_t accountIndex,
        bool scanAllWorkers, bool scanDeques) noexcept
    {
        // 1. 从 Injector 窃取（FIFO，1 CAS）
        RangeTask* task = nullptr;
        if (injector_.Pop(task))
        {
            WakeForQueuedWork();
            if (task->batch == nullptr)
            {
                RunWorkTask(task);   // 通用 work：直接执行（内部 Release）
                return true;
            }
            ExecuteAndRelease(task, accountIndex, TileAccount::Assist);   // 内部按 Assist 口径记 tile
            // 主线程 assist 计数
            RecordStatCount(g_mainExecutedRanges, 1);
            RecordStatCount(g_assistExecuted, 1);
            return true;
        }

        if (!scanDeques) return false;

        // 2. 从其他 worker deque 窃取（FIFO，1 CAS per victim）
        RecordStatCount(g_stealAttempts, 1);
        for (uint32_t offset = scanAllWorkers ? 0u : 1u; offset < workerCount_; ++offset)
        {
            const uint32_t victimIdx = (stealStart + offset) % workerCount_;
            SparseTileDeque* victimDeque = workers_[victimIdx]->deque.get();
            // 空 deque 提前跳过：StealTop 必然失败，仍会白做 4 次 CAS 尝试。
            // 空判读的是本就被 StealTop 读取的同一对 atomic，语义不变；
            // 被跳过的 CAS 只可能命中此刻并发出现的元素，那种情况 owner 会自行取走。
            if (victimDeque->IsEmpty())
                continue;
            // 计数放在空判之后：扫描数只统计"真正发起窃取"的受害者，不再被空转刷高。
            g_victimScans.fetch_add(1, std::memory_order_relaxed);
            TileTask tileTask;
            if (victimDeque->StealTop(tileTask))
            {
                RecordStatCount(g_stealSuccesses, 1);
                g_stealCount.fetch_add(1, std::memory_order_relaxed);
                if (accountIndex < kMaxTrackedWorkers)
                    dequeStolen[accountIndex].fetch_add(1, std::memory_order_relaxed);

                // 从 deque 窃取的是 TileTask，需要转换为 RangeTask 处理
                if (tileTask.batch && tileTask.tileCount > 0)
                {
                    // workerCap 令牌：主线程 assist 认领循环执行，内部已 taskDone
                    if (tileTask.firstTile == kClaimTokenMarker)
                    {
                        ExecuteClaimToken(tileTask.batch, accountIndex, tileTask.batchGen,
                            TileAccount::Assist);
                        return true;
                    }
                    // 记录 worker 进入批次时间（供 timing 诊断）
                    ChaseLevRecordWorkerEntry(tileTask.batch);

                    // 创建临时 RangeTask 执行（不走池，因为是从 deque 窃取的）；
                    // 结算用的是 tileTask.batchGen（本地 tempTask 不参与结算）。
                    RangeTask tempTask;
                    tempTask.batch = tileTask.batch;
                    tempTask.firstTile = tileTask.firstTile;
                    tempTask.tileCount = tileTask.tileCount;

                    DebugBeginExec(tileTask.batch->diagnosticId, tileTask.batch->tileCount,
                                   tileTask.batch->workerCount, false);
                    const uint64_t previousBatchId = g_currentBatchId;
                    SetCurrentBatchId(tileTask.batch->diagnosticId);
                    E1::Begin();
                    if (accountIndex < kMaxTrackedWorkers)
                        workerCurrentBatch[accountIndex].store(
                            tileTask.batch->diagnosticId, std::memory_order_relaxed);

                    const uint32_t end = std::min(tempTask.firstTile + tempTask.tileCount,
                                                  tempTask.batch->tileCount);
                    for (uint32_t t = tempTask.firstTile; t < end; ++t)
                        executor_(tempTask.batch, t);

                    if (accountIndex < kMaxTrackedWorkers)
                        workerCurrentBatch[accountIndex].store(0, std::memory_order_relaxed);
                    E1::End(accountIndex);
                    SetCurrentBatchId(previousBatchId);
                    DebugEndExec();

                    if (accountIndex < kMaxTrackedWorkers)
                        RecordStatCount(tasksExecuted[accountIndex], 1);

                    // 主线程 assist 计数
                    RecordStatCount(g_mainExecutedRanges, 1);
                    RecordStatCount(g_assistExecuted, 1);
                    RecordStatCount(g_assistTiles, tileTask.tileCount);
                    tileTask.batch->batchAssistTiles.fetch_add(
                        tileTask.tileCount, std::memory_order_relaxed);

                    // 从 deque 窃取的任务也需要 taskDone（pendingTasks--）
                    if (taskDone_)
                    {
                        activeTasks.fetch_sub(1, std::memory_order_acq_rel);
                        taskDone_(tileTask.batch, tileTask.batchGen);
                        RecordStatCount(totalTasksDone, 1);
                    }
                }
                return true;
            }
        }

        return false;
    }

    // ============================================================
    // Start — 创建持久 worker 线程 + deque
    // ============================================================

    bool ChaseLevScheduler::Start(uint32_t workerCount, TileExecutor executor,
        TaskDoneFn taskDone, bool bindThreads)
    {
        if (workerCount == 0 || workerCount > kMaxTrackedWorkers || !executor) return false;
        std::lock_guard<std::mutex> lock(lifecycleMutex_);
        if (stopping_) return false;
        if (running_) return workers_.size() == workerCount;
        if (!workers_.empty()) return false;

        // 上一代若有残留 work 任务，其 workCtx/state 已随 Shutdown 释放；重启会执行到已释放内存。
        // 用精确计数 fail-closed：拒绝启动（上层回退），而不是带病运行。
        if (pendingWorkTasks.load(std::memory_order_acquire) != 0)
            return false;
        quit_.store(false, std::memory_order_relaxed);
        closed_.store(false, std::memory_order_seq_cst);
        bindThreads_ = bindThreads;
        workerCount_ = workerCount;
        executor_ = executor;
        taskDone_ = taskDone;
        for (auto& b : workerCurrentBatch)
            b.store(0, std::memory_order_relaxed);
        totalTasksPushed.store(0, std::memory_order_relaxed);
        totalTasksDone.store(0, std::memory_order_relaxed);
        activeTasks.store(0, std::memory_order_relaxed);
        for (int i = 0; i < kMaxTrackedWorkers; ++i)
        {
            dequePushed[i].store(0, std::memory_order_relaxed);
            dequePopped[i].store(0, std::memory_order_relaxed);
            dequeStolen[i].store(0, std::memory_order_relaxed);
            tasksExecuted[i].store(0, std::memory_order_relaxed);
            searchingWorkers_[i].store(false, std::memory_order_relaxed);
        }

        wakeEpoch.store(0, std::memory_order_relaxed);
        // 搜索区登记计数归零。正常退出时由 WorkerLoop 的两个出口配平（停靠协议入口 / quit 分支），
        // 这里是防御性的 —— 一个残留的 >0 会让提交侧永久跳过广播。
        wakeIdlePollers.store(0, std::memory_order_relaxed);
        parkedWorkers.store(0, std::memory_order_relaxed);
        pendingWakes_.store(0, std::memory_order_relaxed);

        try
        {
            if (TopoDumpEnabled())
            {
                const std::vector<uint32_t> reps = PhysicalCoreRepresentatives();
                std::fprintf(stderr, "[TOPOLOGY] logicalCpus=%u physicalCores=%u workers=%u pin=%d\n",
                             static_cast<unsigned>(std::thread::hardware_concurrency()),
                             static_cast<unsigned>(reps.size()),
                             static_cast<unsigned>(workerCount),
                             static_cast<int>(WorkerPinModeFromEnv()));
                for (size_t k = 0; k < reps.size(); ++k)
                    std::fprintf(stderr, "[TOPOLOGY] core%u rep=%u\n",
                                 static_cast<unsigned>(k), static_cast<unsigned>(reps[k]));
            }
            workers_.reserve(workerCount);
            for (uint32_t i = 0; i < workerCount; ++i)
            {
                auto ctx = std::make_unique<WorkerContext>();
                ctx->deque = std::make_unique<SparseTileDeque>(kDequeCapacity);
                workers_.push_back(std::move(ctx));
            }

            for (uint32_t i = 0; i < workerCount; ++i)
            {
                auto* raw = workers_[i].get();
                raw->thread = std::thread([this, i, raw]() { WorkerLoop(i, *raw); });
            }        }
        catch (...)
        {
            // 异常回滚：此时已持有 lifecycleMutex_，不能调 Stop()（会二次加锁死锁）。
            // 直接置 quit + 唤醒 + join 已创建的线程 + clear。
            quit_.store(true, std::memory_order_release);
            WakePending();
            for (auto& ctx : workers_)
            {
                if (ctx->thread.joinable())
                    ctx->thread.join();
            }
            workers_.clear();
            throw;
        }

        running_.store(true, std::memory_order_release);
        assistGate_.store(0, std::memory_order_release);
        return true;
    }

    // ============================================================
    // Stop — 通知 quit，唤醒所有 worker，join
    // ============================================================

    void ChaseLevScheduler::Stop() noexcept
    {
        if (ChaseLevScheduler_IsWorkerThread()) return;
        std::unique_lock<std::mutex> lock(lifecycleMutex_);
        if (stopping_)
        {
            if (tl_isChaseLevStopOwner) return;
            lifecycleCv_.wait(lock, [this] { return !stopping_; });
            return;
        }
        if (workers_.empty()) { running_.store(false); closed_.store(true, std::memory_order_seq_cst); return; }
        stopping_ = true;
        tl_isChaseLevStopOwner = true;
        assistGate_.fetch_or(kAssistClosed, std::memory_order_acq_rel);
        running_.store(false);
        closed_.store(true, std::memory_order_seq_cst);
        lock.unlock();

        quit_.store(true, std::memory_order_release);

        // 强制通知全部等待者，退出不依赖其他提交线程完成通知。
        WakePending();

        for (auto& ctx : workers_)
        {
            if (ctx->thread.joinable())
                ctx->thread.join();
        }

        // 等已进入的提交把入队做完，再排空：closed 之后的新提交不会入队。
        // closed_ 与 publishers_ 是 Dekker 配对：两侧都 seq_cst，否则 StoreLoad 重排会让
        // 关窗读成 0 而漏过仍在入队的发布者（任务滞留、句柄永不完成）。
        std::atomic_thread_fence(std::memory_order_seq_cst);
        while (publishers_.load(std::memory_order_seq_cst) != 0)
            std::this_thread::yield();

        // 已登记的 assist 可以完成当前调用，队列在其退出前保持存活。
        drainedBatches.clear();
        DrainRemaining();
        uint32_t assists = assistGate_.load(std::memory_order_acquire);
        while (assists != kAssistClosed)
        {
            assistGate_.wait(assists, std::memory_order_acquire);
            assists = assistGate_.load(std::memory_order_acquire);
        }
        // 处理已经进入的执行者在首次排空期间发布的尾部任务；再收一次窗，排空后仍可能有迟到发布者。
        DrainRemaining();
        std::atomic_thread_fence(std::memory_order_seq_cst);
        while (publishers_.load(std::memory_order_seq_cst) != 0)
            std::this_thread::yield();
        DrainRemaining();
        workers_.clear();
        lock.lock();
        stopping_ = false;
        tl_isChaseLevStopOwner = false;
        lifecycleCv_.notify_all();
    }

    // 排空 Injector 与各 worker deque 的残留 task（仅 Stop 内 join 后调用）。
    void ChaseLevScheduler::DrainRemaining() noexcept
    {
        // 排空过程中碰到的批：排空后仍未退役的那些交给 Shutdown 的 ForceFinalizeBatch 收尾。
        std::vector<BatchState*> touched;

        // 1. Injector 残留（RangeTask：tile 令牌或通用 work）
        RangeTask* task = nullptr;
        while (injector_.Pop(task))
        {
            if (!task) continue;
            if (task->batch == nullptr)
            {
                // Shutdown 默认 Drain：通用异步任务必须执行 work（不只 cleanup），
                // 否则 state 永不 Complete，调用方在 shutdown 后永久等待。
                RunWorkTask(task);
                continue; // RunWorkTask 已将 task 归还池
            }
            // Drain 阶段直接执行残余 token/range，让 pendingTasks/tilesRemaining 正常收敛；
            // 只有无法执行的异常任务才交 Scheduler::ForceFinalizeBatch。
            BatchState* drained = task->batch;
            BatchStorage* storage = drained->storage;
            const uint32_t generation = storage->generation.load(std::memory_order_acquire);
            ExecuteAndRelease(task, kMaxTrackedWorkers);
            // 执行最后一个任务会归还并重置 BatchStorage；只有代次没变才仍是同一代批。
            if (storage->generation.load(std::memory_order_acquire) == generation &&
                drained->tilesRemaining.load(std::memory_order_acquire) != 0)
                touched.push_back(drained);
        }

        // 2. worker deque 残留（TileTask）
        for (auto& ctx : workers_)
        {
            TileTask t;
            while (ctx->deque->StealTop(t))
            {
                if (!t.batch || t.tileCount == 0) continue;
                BatchState* batch = t.batch;
                BatchStorage* storage = batch->storage;
                const uint32_t generation = storage->generation.load(std::memory_order_acquire);
                if (t.firstTile == kClaimTokenMarker)
                {
                    ExecuteClaimToken(batch, kMaxTrackedWorkers, t.batchGen);
                    if (storage->generation.load(std::memory_order_acquire) == generation &&
                        batch->tilesRemaining.load(std::memory_order_acquire) != 0)
                        touched.push_back(batch);
                    continue;
                }
                // deque 中是轻量 TileTask（无 work 回调）；逐 tile 执行，range 完成后平衡 taskDone。
                const uint32_t end = std::min(t.firstTile + t.tileCount, batch->tileCount);
                for (uint32_t i = t.firstTile; i < end; ++i)
                    executor_(batch, i);
                if (taskDone_)
                {
                    activeTasks.fetch_sub(1, std::memory_order_acq_rel);
                    taskDone_(batch, t.batchGen);
                    RecordStatCount(totalTasksDone, 1);
                }
                if (storage->generation.load(std::memory_order_acquire) == generation &&
                    batch->tilesRemaining.load(std::memory_order_acquire) != 0)
                    touched.push_back(batch);
            }
        }

        // 3. 未退役的批登记给 Shutdown 兜底（ForceFinalizeBatch 会补 cleanup 与句柄终态）。
        std::sort(touched.begin(), touched.end());
        touched.erase(std::unique(touched.begin(), touched.end()), touched.end());
        for (auto* batch : touched)
            if (batch->tilesRemaining.load(std::memory_order_acquire) != 0)
                drainedBatches.push_back(batch);
    }

    // ============================================================
    // SubmitBatch — 预切分为 RangeTask 推入 Injector，唤醒 worker
    // 标准 Chase-Lev：任务经 Injector 分发，worker 从 Injector 拉取推入 deque。
    // ============================================================


    // Injector 满：有限退避（yield + pause），避免提交线程 busy-loop
    bool ChaseLevScheduler::PushTaskBackoff(RangeTask* task) noexcept
    {
        if (!task) return false;
        uint64_t rounds = 0;
        uint32_t backoff = 0;
        while (!injector_.Push(task))
        {
            // Stop 开始后可能已无消费者：绝不为入队无限自旋（调度器正在排空）。
            if (quit_.load(std::memory_order_acquire) ||
                !running_.load(std::memory_order_acquire))
                return false;
            ++backoff;
            if ((backoff & 15) == 0)
                std::this_thread::yield();
            else
                CpuPause();
            if (backoff > 4096)
            {
                std::this_thread::yield();
                // 队列已满且可能没人在消费：defer 窗口不逐批唤醒，worker 睡死后注入器永远腾不空
                // （隐式批 Flush 会在这里 100% 单核空转）。每轮退避强制补一次唤醒。
                WakePending();
                backoff = 0;
            }
            // 唤醒也腾不出槽位说明消费者本身在等：交回调用方，由提交线程同步执行这份工作。
            if (++rounds >= kPushBackoffLimit) return false;
        }
        return true;
    }

#ifdef ENTJOY_TESTING
    uint32_t ChaseLevScheduler::DebugFillInjectorForTests()
    {
        uint32_t pushed = 0;
        while (pushed < kInjectorCapacity)
        {
            RangeTask* task = new (std::nothrow) RangeTask();
            if (!task) break;
            if (!injector_.Push(task)) { delete task; break; }
            ++pushed;
        }
        return pushed;
    }

    uint32_t ChaseLevScheduler::DebugDrainInjectorForTests()
    {
        uint32_t drained = 0;
        RangeTask* task = nullptr;
        while (injector_.Pop(task))
        {
            delete task;
            ++drained;
        }
        return drained;
    }

    bool ChaseLevScheduler::DebugPushBackoffForTests(RangeTask* task) noexcept
    {
        return PushTaskBackoff(task);
    }
#endif


    // JobSystem_Tiles 的提交入口已 AcquireState + g_backendBatchesOutstanding++ 后才进到这里；
    // 未能真正入队时必须平掉这两笔账，否则 state 引用与全局计数永久泄漏（DrainAll/统计会永久等）。
    static void AbortSubmittedBatch(BatchState* batch, std::exception_ptr exception) noexcept
    {
        HandleState* state = batch ? batch->handle : nullptr;
        AbortUnsubmittedBatch(batch, std::move(exception));
        if (!state) return;
        g_backendBatchesOutstanding.fetch_sub(1, std::memory_order_acq_rel);
        g_backendBatchesOutstanding.notify_all();
        ReleaseState(state);
    }

    void ChaseLevScheduler::SubmitBatch(BatchState* batch) noexcept
    {
        if (!batch || batch->tileCount == 0) return;
        const uint32_t wc = workerCount_;
        if (wc == 0)
        {
            // 关停竞态（Stop 已把 worker 清零）按取消收尾；非关停期的拒绝仍可观测。
            if (g_shuttingDown.load(std::memory_order_acquire))
            {
                AbortSubmittedBatch(batch, {});
                return;
            }
            try
            {
                AbortSubmittedBatch(
                    batch,
                    std::make_exception_ptr(std::runtime_error(
                        "JobSystem has no workers")));
            }
            catch (...)
            {
                // If constructing the diagnostic exception itself fails,
                // still publish a terminal state through the no-throw path.
                AbortSubmittedBatch(batch, {});
            }
            return;
        }

        // 提交窗口：Stop 先置 closed 再等它归零，之后才排空 ⇒ 入队不会落在排空之后。
        if (!BeginPublish())
        {
            AbortSubmittedBatch(batch, {});
            return;
        }
        struct PublishScope
        {
            ChaseLevScheduler* self;
            ~PublishScope() { self->EndPublish(); }
        } publishScope{ this };

        const uint32_t tileCount = batch->tileCount;
        const bool spDiag = SchedPhase::Enabled();

        // ── token（令牌）提交（唯一路径）──
        // 只投 O(workers) 个令牌，令牌内 nextTile.fetch_add 细粒度认领（流量 O(tiles)→O(workers)，消除洪泛背压）。
        // workerCap 限制并行时实际参与 ≤ 令牌数。
        const bool capMode = batch->workerCount > 0 &&
            static_cast<uint32_t>(batch->workerCount) < wc;
        // assist 开启时将调用线程计入令牌上限；所有令牌共享原子认领游标。
        const uint32_t tokenTarget = static_cast<uint32_t>(ResolveExecutorCount(
            static_cast<int>(capMode ? batch->workerCount : wc)));
        const uint32_t tokenCapacity = std::min(tokenTarget, tileCount);
        if (tokenCapacity == 0) return;
        uint32_t tokenCount = tokenCapacity;
        RangeTask* borrowed = nullptr;
        if (batch->storage)
        {
            batch->storage->nextDispatchTask.store(0, std::memory_order_relaxed);
            try
            {
                // 发布后描述符地址保持不变，额外令牌只预留已有槽位。
                batch->storage->dispatchTasks.resize(tokenCapacity);
                borrowed = batch->storage->dispatchTasks.data();
                batch->storage->nextDispatchTask.store(1, std::memory_order_relaxed);
                tokenCount = 1;
            }
            catch (...) {} // 描述符预留失败时使用现有池任务与同步兜底。
        }
        batch->pendingTasks.store(tokenCount, std::memory_order_release);
        activeTasks.fetch_add(static_cast<int64_t>(tokenCount), std::memory_order_acq_rel);
        // 本批这一代的代次快照。所有令牌（入队的、以及兜底直执的）都携带它；
        // 结算侧 ChaseLevTaskDone 用它拒绝"批已被回收复用后才到达"的迟到结算。
        const uint32_t batchGen = batch->storage
            ? batch->storage->generation.load(std::memory_order_relaxed)
            : 0u;

        // 兜底（罕见：Stop 竞态 / 堆耗尽）：本线程同步执行一个认领令牌（原语义）。
        auto runFallbackToken = [&](uint32_t) noexcept { ExecuteClaimToken(batch, kMaxTrackedWorkers, batchGen); };

        // ── Stop 竞态守卫 ──
        // `quit_`/`running_` 一旦置位，worker 会退出且 DrainRemaining 已排空注入器：此后推入的 token
        // 再无人消费 ⇒ batch->pendingTasks 永不归零 ⇒ TryFinalizeChaseLevBatch 不执行
        // ⇒ cleanup/ReleaseBatch/HandleState/g_backendBatchesOutstanding 全部残留（泄漏），
        // 且调用方 JobHandle::Complete() 永久阻塞、JobSystem_GetStats 卡在 WaitForBackendBatches。
        // 拒绝入队时按既有 directTokens 语义在提交线程同步执行，保证每个发布 tile 都达终态。
        if (quit_.load(std::memory_order_acquire) || !running_.load(std::memory_order_acquire))
        {
            for (uint32_t i = 0; i < tokenCount; ++i)
                runFallbackToken(i);
            return;
        }

        uint64_t spT1 = 0;
        if (spDiag) spT1 = MonotonicNowNs();

        // PushMany：批量创建 token 任务 + 一次 CAS 批量入队注入器
        constexpr uint32_t kMaxBulkTokens = 64;   // 栈数组上限（worker 数实际 ≤ 64）
        RangeTask* bulk[kMaxBulkTokens];
        uint32_t directTokens = 0;
        uint32_t pushedTokens = 0;
        for (uint32_t base = 0; base < tokenCount; base += kMaxBulkTokens)
        {
            const uint32_t n = std::min(kMaxBulkTokens, tokenCount - base);

            // 循环期间 Stop 可能已经开始：不再入队，本组逻辑 token 转由提交线程同步执行兜底
            // （与分配的 OOM 兜底同语义：不分配 task，仅计入 directTokens，末尾统一 ExecuteClaimToken）。
            if (quit_.load(std::memory_order_acquire) || !running_.load(std::memory_order_acquire))
            {
                directTokens += n;
                continue;
            }

            uint32_t allocated = 0;
            for (uint32_t i = 0; i < n; ++i)
            {
                RangeTask* task = borrowed ? borrowed + base + i : s_taskPool_.Acquire();
                if (borrowed) task->poolIndex = RangeTask::BorrowedPoolIndex;
                if (!task)
                {
                    task = new (std::nothrow) RangeTask();
                    if (!task)
                    {
                        // Keep the task accounting exact even when the heap is exhausted:
                        // the token is executed by the submitting thread below (directTokens).
                        ++directTokens;
                        continue;
                    }
                    // 池耗尽兜底（poolIndex=UINT32_MAX → Release 时 delete）
                    task->poolIndex = UINT32_MAX;
                }
                task->batch = batch;
                task->batchGen = batchGen;
                task->firstTile = kClaimTokenMarker;
                task->tileCount = 1;
                bulk[allocated++] = task;
            }
            uint32_t pushed = injector_.PushMany(bulk, allocated);
            pushedTokens += pushed;
            while (pushed < allocated)
            {
                // 注入器容量不足：剩余项逐个退避入队（不丢任务）
                if (!PushTaskBackoff(bulk[pushed]))
                {
                    // Stop 竞态：入队循环后在本线程执行等效 token；pendingTasks 已含它，退役不会提前。
                    s_taskPool_.Release(bulk[pushed]);
                    ++directTokens;
                }
                else
                {
                    ++pushedTokens;
                }
                ++pushed;
            }
            // 分配失败时这些逻辑 token 由 directTokens 表示而非队列项。
        }
        RecordStatCount(totalTasksPushed, pushedTokens);

        // 未入队 token 由本线程同步执行兜底（罕见：OOM/Stop 竞态），保证每个发布 tile 都被执行
        // 或达终态，pendingTasks 不会永久为正。
        for (uint32_t i = 0; i < directTokens; ++i)
            ExecuteClaimToken(batch, kMaxTrackedWorkers, batchGen);

        uint64_t spT2 = 0;
        if (spDiag) spT2 = MonotonicNowNs();
        // deferNotify：窗口内跳过逐批唤醒，由 Flush 统一广播。depth<=0 才唤醒：
        // 负值（Flush 下溢）也广播，防止批量任务被永久搁置（下溢使 ==0 永不成立 → 永不唤醒）。
        if (g_submitDeferDepth.load(std::memory_order_relaxed) <= 0)
        {
            if (WakePollEnabled())
            {
                // 真并行趟按真实需求判 —— `tokenCount`（= min(workerCap, workerCount_, tileCount)）
                // 才是这一趟会发布的令牌数 / 真正需要的并行度；`batch->workerCount` 只是上限
                // （一趟只有 k 个 tile 时，唤醒超过 k 个 worker 是纯浪费，而且那正是小 pass 的形状）。
                // 该口径保守：唤醒只会更多、不会更少。
                WakePollDecideAfterPush(*this, static_cast<int>(tokenCount), /*isBatch=*/true);
            }
            else
            {
                wakeEpoch.fetch_add(1, std::memory_order_release);
                // 与停靠侧的「记停靠 → 复查 epoch」构成 Dekker 配对：两侧都要 seq_cst 栅栏，
                // 否则 ARM64 允许 StoreLoad 重排，双方都读到旧值 ⇒ 唤醒丢失、worker 睡死。
                std::atomic_thread_fence(std::memory_order_seq_cst);
                // 只有"确有等待者、且已醒人数不够本批名额"时才付 futex 广播（+ IPI）。
                //   已醒的 worker 在自旋区会看到注入器里的 token；睡着的 worker 不必为用不上的名额被叫醒。
                const int parked = parkedWorkers.load(std::memory_order_acquire);
                const int awake = static_cast<int>(workerCount_) - parked;
                const int need = batch->workerCount > 0
                    ? static_cast<int>(batch->workerCount) : static_cast<int>(workerCount_);
                if (parked > 0 && awake < need)
                    wakeEpoch.notify_all();
                else
                    g_notifySkipped.fetch_add(1, std::memory_order_relaxed);
            }
        }
        if (spDiag)
        {
            const uint64_t t3 = MonotonicNowNs();
            SchedPhase::Add(SchedPhase::SubmitTokens, spT2 - spT1);
            SchedPhase::Add(SchedPhase::SubmitNotify, t3 - spT2);
        }
    }

    // ============================================================
    // 参与令牌：按需发布，原子认领 nextTile 直到空
    // ============================================================

    void ChaseLevScheduler::PublishDemandTokenIfNeeded(BatchState* batch, uint32_t batchGen) noexcept
    {
        auto* storage = batch->storage;
        if (!storage) return;
        uint32_t next = storage->nextDispatchTask.load(std::memory_order_relaxed);
        const uint32_t capacity = static_cast<uint32_t>(storage->dispatchTasks.size());
        if (next == 0 || next >= capacity) return;
        const uint32_t executors = static_cast<uint32_t>(ResolveExecutorCount(static_cast<int>(WorkerCount())));
        // 队列与在飞数仅作供给提示；工作所有权由原子认领与 pendingTasks 保证。
        if (activeTasks.load(std::memory_order_relaxed) >= executors ||
            injector_.ApproxSize() != 0) return;
        if (batch->tilesRemaining.load(std::memory_order_relaxed) == 0 ||
            (batch->sliceCount == 0 && batch->nextTile.load(std::memory_order_relaxed) >= batch->tileCount)) return;
        if (!IsRunning()) return;
        if (!storage->nextDispatchTask.compare_exchange_strong(next, next + 1, std::memory_order_relaxed)) return;
        RangeTask* task = storage->dispatchTasks.data() + next;
        task->poolIndex = RangeTask::BorrowedPoolIndex;
        task->batch = batch;
        task->batchGen = batchGen;
        task->firstTile = kClaimTokenMarker;
        task->tileCount = 1;
        // 父令牌使 storage 保持存活；子令牌先登记引用，再向队列发布。
        batch->pendingTasks.fetch_add(1, std::memory_order_acq_rel);
        activeTasks.fetch_add(1, std::memory_order_acq_rel);
        if (!injector_.Push(task))
        {
            // 未发布的预留直接回滚；正在执行的父令牌保证 pendingTasks 不会归零。
            activeTasks.fetch_sub(1, std::memory_order_acq_rel);
            batch->pendingTasks.fetch_sub(1, std::memory_order_acq_rel);
            return;
        }
        RecordStatCount(totalTasksPushed, 1);
        if (g_submitDeferDepth.load(std::memory_order_relaxed) <= 0) WakePending();
    }

    void ChaseLevScheduler::ExecuteClaimToken(BatchState* batch, uint32_t workerIndex, uint32_t batchGen, TileAccount account) noexcept
    {
        if (!batch) return;
        // 令牌认领计数（`[M-16] 令牌 worker/main`）。
        if (workerIndex >= kMaxTrackedWorkers)
            g_mainClaimedTokens.fetch_add(1, std::memory_order_relaxed);
        else
            g_workerClaimedTokens.fetch_add(1, std::memory_order_relaxed);
        // timing 诊断：记录 worker 进入批次（首/末 worker 时间）
        ChaseLevRecordWorkerEntry(batch);
        DebugBeginExec(batch->diagnosticId, batch->tileCount, batch->workerCount, false);
        const uint64_t previousBatchId = g_currentBatchId;
        SetCurrentBatchId(batch->diagnosticId);
        E1::Begin();
        if (workerIndex < kMaxTrackedWorkers)
            workerCurrentBatch[workerIndex].store(batch->diagnosticId, std::memory_order_relaxed);

        const uint32_t end = batch->tileCount;
        const uint32_t claimWorkers = batch->workerCount > 0
            ? std::min(workerCount_, batch->workerCount) : workerCount_;
        const uint32_t claimExecutors = static_cast<uint32_t>(ResolveExecutorCount(static_cast<int>(claimWorkers)));
        PublishDemandTokenIfNeeded(batch, batchGen);
        // ECS tiles already group chunks by entity count. Claim them separately
        // so the scheduler preserves that balancing granularity.
        const bool ecsTiles = batch->tiles && end > 0 &&
            (batch->tiles[0].kind == TileKind::ChunkCallbacks ||
             batch->tiles[0].kind == TileKind::ChunkRange ||
             batch->tiles[0].kind == TileKind::EntityBatchRange);
        const uint32_t defaultClaimCap = ecsTiles ? 1u : kClaimBatchSize;
        // 注意 `tileCount / workers` 这一项保留 ⇒ 小批次自动退回细粒度，只有大批次被摊薄。
        // 上限可覆盖（优先级从高到低）：job 的 claimCapOverride（0 = 不覆盖）、
        // `ENTJOY_CLAIM_BATCH`（0 = 用内置默认）、内建 kClaimBatchSize。
        const uint32_t claimCap =
            (batch->claimCapOverride != 0) ? batch->claimCapOverride
            : ((g_claimBatchSize != 0) ? g_claimBatchSize : defaultClaimCap);
        // `ENTJOY_CLAIM_SPAN`：把"每次认领的元素跨度"钉住，而不是钉 tile 数 —— 只对薄 tile
        // （itemsPerTile 小）抬高 cap；较厚 tile 沿用当前认领上限，限制尾部工作量。
        // 另有调用点声明腿（`claimSpanOverride`：单位=元素、与 tile 厚薄无关），优先级高于该全局规则。
        uint32_t capEff = claimCap;
        // ⚠ 两条规则都只作用于"等宽 GeneralRange"，且不能只看 totalElements 的数值：chunk/entity 路
        //   根本不设它（会继承被复用 BatchStorage 的陈旧值），packed 路显式置 0
        //   ⇒ 只看数值会让门在这两条路径上误开。故要求"kind == GeneralRange"这一硬条件，
        //   并用 `totalElements >= tileCount` 兜住语义（GeneralRange 下 = length ≥ rc，恒成立）。
        // 声明腿共用同一几何前置条件 ⇒ 这里把"几何合格"与"是否走全局规则"拆成两件事。
        const bool geomEligible =
            batch->tileCount > 0 &&
            batch->totalElements >= batch->tileCount &&
            // 等宽不物化路本身就是"等宽 GeneralRange"（此时 tiles == nullptr）⇒ 直接算合格；
            // 否则要求 tiles[0].kind == GeneralRange（chunk/entity/packed 一律不合格）。
            (batch->uniformTileSize != 0 ||
             (batch->tiles != nullptr && batch->tiles[0].kind == TileKind::GeneralRange));
        if (geomEligible)
        {
            const uint32_t itemsPerTile = batch->totalElements / batch->tileCount;
            // 调用点声明腿：声明值优先，且与 tile 厚薄无关。
            //   `capEff = clamp(声明元素数 / itemsPerTile, 1, tileCount)` —— 单位是元素，
            //   所以内批（tile 大小）怎么变，"每次内核调用的元素数"都不变。
            //   ⚠ 声明值可以缩小 cap（厚 tile 声明小跨度时 c 会 < claimCap）—— 这是刻意的：
            //     声明的就是"我要的元素跨度"，没有隐藏下限（`step` 另有 [1, tileCount] 钳位）。
            if (batch->claimSpanOverride != 0 && itemsPerTile > 0)
            {
                uint32_t cd = batch->claimSpanOverride / itemsPerTile;
                if (cd < 1) cd = 1;
                if (cd > batch->tileCount) cd = batch->tileCount;
                capEff = cd;
            }
            // 未声明 ⇒ 全局规则：认领跨度按元素给（`g_claimSpanElems` / `ENTJOY_CLAIM_SPAN`，默认 1024），
            // 上限取每 worker 公平份额 ⇒ 不会退化成静态切分；下限取 `claimCap` ⇒ 粗 tile 逐位同旧行为。
            // ⚠ 批表的 per-job claim 声明（`claimCapOverride`）与全局 `ENTJOY_CLAIM_BATCH` 压过本规则，
            //   与"批表 > API > 学习 > env > 默认"的既有优先级一致。
            else if (itemsPerTile > 0
                     && itemsPerTile <= kClaimSpanMaxItemsPerTile
                     && batch->claimCapOverride == 0
                     && g_claimBatchSize == 0)
            {
                const uint32_t span = g_claimSpanElems;
                if (span > 0)
                {
                    uint32_t c = span / itemsPerTile;
                    if (c < claimCap) c = claimCap;
                    const uint32_t fair = batch->tileCount / claimExecutors;
                    if (c > fair) c = fair;
                    if (c < 1) c = 1;
                    capEff = c;
                }
            }
        }
        uint32_t step = std::clamp(
            batch->tileCount / claimExecutors,
            1u, capEff);
        uint32_t executed = 0;
        // `ENTJOY_TILE_FASTPATH`：firstTileAt 每个令牌只判一次（逐 tile 判会多一次 load+compare；
        // 语义差 = "首个令牌开始" vs "首个 tile 开始"，只影响 JCC execSpan/诊断）。
        if (g_tileFastPath && end > 0 &&
            (batch->funcHash != 0 || batch->timingOn || g_nativeActivityCaptureEnabled.load(std::memory_order_relaxed)) &&
            batch->firstTileAt.load(std::memory_order_relaxed) == 0)
        {
            uint64_t empty = 0;
            batch->firstTileAt.compare_exchange_strong(empty, MonotonicNowNs(),
                std::memory_order_release, std::memory_order_relaxed);
        }
        // ── 切片认领 + 空手才窃取 ──
        // 由调用点声明 sliceCount（ResolveClaimSliced / InitSliceCursors）开启；语义见
        // JobSystemInternal.h 的 BatchState 注释块。
        //   ① 常态：worker 只从自己那一段的游标取 tile（独占 cacheline ⇒ 零跨核弹跳 + 顺序访问）；
        //   ② 空手才窃取：自己那段跑干后，才去别的段的游标上偷（每 tile 仍只被发放一次）。
        // "段"始终可被空手者窃取 ⇒ 均匀 job 拿零争用、异构 job 保均衡，无需按 job 分类。
        // 认领点探针开关（每令牌取一次；默认关 ⇒ on=false，ClaimProbe* 全是空操作）
        const bool claimProbe = g_claimStatEnabled.load(std::memory_order_relaxed);
        if (batch->sliceCount > 0 && end > 0)
        {
            // 切片路：段内游标每次 fetch_add 的是连续 tile。
            const uint32_t mySlice = batch->sliceTaken.fetch_add(1, std::memory_order_relaxed);
            TileAcctGroupBegin(batch);
            if (mySlice < batch->sliceCount)
            {
                const uint32_t sliceEnd = batch->storage->slices->ends[mySlice];
                while (true)
                {
                    const uint64_t cp0 = ClaimProbeBegin(claimProbe);
                    const uint32_t t = batch->storage->slices->cursors[mySlice].next.fetch_add(
                        step, std::memory_order_relaxed);
                    ClaimProbeEnd(claimProbe, cp0);
                    if (t >= sliceEnd) break;
                    const uint32_t last = std::min(sliceEnd, t + step);
                    PublishDemandTokenIfNeeded(batch, batchGen);
                    const uint32_t fast = TileExecuteUniformRun(batch, t, last - t);
                    if (fast > 0) { executed += fast; continue; }
                    for (uint32_t i = t; i < last; ++i) { executor_(batch, i); ++executed; }
                }
            }
            // 空手才窃取：从别的段偷。起点按 workerIndex 错开，避免所有空手者挤同一条游标行。
            const uint32_t slices = batch->sliceCount;
            for (uint32_t k = 1; k <= slices; ++k)
            {
                const uint32_t i = (mySlice + workerIndex + k) % slices;
                if (i == mySlice) continue;
                const uint32_t sliceEnd = batch->storage->slices->ends[i];
                while (true)
                {
                    const uint64_t cp0 = ClaimProbeBegin(claimProbe);
                    const uint32_t t = batch->storage->slices->cursors[i].next.fetch_add(
                        step, std::memory_order_relaxed);
                    ClaimProbeEnd(claimProbe, cp0);
                    if (t >= sliceEnd) break;
                    const uint32_t last = std::min(sliceEnd, t + step);
                    PublishDemandTokenIfNeeded(batch, batchGen);
                    const uint32_t fast = TileExecuteUniformRun(batch, t, last - t);
                    if (fast > 0) { executed += fast; continue; }
                    for (uint32_t u = t; u < last; ++u) { executor_(batch, u); ++executed; }
                }
            }
            TileAcctGroupFlush();
        }
        else
        {
        // 认领组聚合记账（固定启用）：组内 tile 只本地计数，组末一次 fetch_sub。
        // 见 JobSystemInternal.h 的语义说明；executor_ 为 noexcept 路径，循环体不会抛出。
        TileAcctGroupBegin(batch);
        while (true)
        {
            const uint64_t cp0 = ClaimProbeBegin(claimProbe);
            const uint32_t start = batch->nextTile.fetch_add(
                step, std::memory_order_relaxed);
            ClaimProbeEnd(claimProbe, cp0);
            if (start >= end) break;
            const uint32_t last = std::min(end, start + step);
            // 等宽路（内批 ≤ 16 的调用点，如对齐档 batch=1 的 MarkDead/Flow 各趟）：
            // 逐 tile 仍各一次内核调用（契约不变），但走直调把链路从多跳压成 1 跳。
            PublishDemandTokenIfNeeded(batch, batchGen);
            const uint32_t fast = TileExecuteUniformRun(batch, start, last - start);
            if (fast > 0) { executed += fast; continue; }
            for (uint32_t t = start; t < last; ++t)
            {
                executor_(batch, t);
                ++executed;
            }
        }
        TileAcctGroupFlush();
        }
        // 令牌认领的 tile 按执行者口径计数（local/stolen/assist 三态）
        switch (account)
        {
        case TileAccount::Local:  RecordStatCount(g_localTiles, executed); break;
        case TileAccount::Stolen: RecordStatCount(g_stolenTiles, executed); break;
        case TileAccount::Assist: RecordStatCount(g_assistTiles, executed); break;
        }
        RecordStatCount(g_workerExecutedRanges, 1);

        ClaimProbeFlush();
        if (workerIndex < kMaxTrackedWorkers)
            workerCurrentBatch[workerIndex].store(0, std::memory_order_relaxed);
        E1::End(workerIndex);
        SetCurrentBatchId(previousBatchId);
        DebugEndExec();
        if (workerIndex < kMaxTrackedWorkers)
            RecordStatCount(tasksExecuted[workerIndex], 1);

        // 令牌完成：pendingTasks--（双条件退役由 ChaseLevTaskDone 检查；带代次做迟到校验）
        if (taskDone_)
        {
            activeTasks.fetch_sub(1, std::memory_order_acq_rel);
            taskDone_(batch, batchGen);
            RecordStatCount(totalTasksDone, 1);
        }
    }

    // ============================================================
    // SubmitWork — 通用 work 任务（无 batch）
    // ============================================================

    bool ChaseLevScheduler::SubmitWork(void (*fn)(void*), void* ctx, void (*cleanup)(void*)) noexcept
    {
        if (!fn || !running_.load(std::memory_order_acquire) ||
            quit_.load(std::memory_order_acquire)) return false;
        RangeTask* task = s_taskPool_.Acquire();
        if (!task)
        {
            try
            {
                task = new RangeTask();   // 池耗尽兜底（poolIndex=UINT32_MAX → Release 时 delete）
            }
            catch (...)
            {
                return false;
            }
            task->poolIndex = UINT32_MAX;
        }
        task->batch = nullptr;
        task->firstTile = 0;
        task->tileCount = 0;
        task->workFn = fn;
        task->workCtx = ctx;
        task->workCleanup = cleanup;
        task->workState = nullptr;

        return PublishWorkTask(task);
    }
    alignas(64) std::atomic<int64_t> ChaseLevScheduler::pendingWorkTasks{ 0 };

    bool ChaseLevScheduler::BeginPublish() noexcept
    {
        publishers_.fetch_add(1, std::memory_order_seq_cst);
        if (closed_.load(std::memory_order_seq_cst))
        {
            publishers_.fetch_sub(1, std::memory_order_seq_cst);
            return false;
        }
        return true;
    }

    void ChaseLevScheduler::EndPublish() noexcept
    {
        publishers_.fetch_sub(1, std::memory_order_seq_cst);
    }

    bool ChaseLevScheduler::PublishWorkTask(RangeTask* task) noexcept
    {

        // 先记账再入队：否则 worker 可能在入队后、记账前跑完并先减，出现「计数为 0 但仍在执行」。
        if (!BeginPublish())
        {
            if (!task->workState) s_taskPool_.Release(task);
            return false;
        }
        pendingWorkTasks.fetch_add(1, std::memory_order_acq_rel);
        if (!PushTaskBackoff(task))
        {
            pendingWorkTasks.fetch_sub(1, std::memory_order_acq_rel);
            EndPublish();
            if (!task->workState) s_taskPool_.Release(task);
            return false;
        }
        EndPublish();

        // 与 SubmitBatch 保持同一守卫：defer 窗口内（depth>0）跳过逐 job 广播。
        // 窗口关闭处会无条件 WakePending 一次 ⇒ 不会丢唤醒；任务已进入注入器，仍在自旋的 worker
        // 会自行领取（入 park 前有 IsEmpty 复查）⇒ 推迟广播不改变可观察语义，只把 N 次广播合并为 1 次。
        if (g_submitDeferDepth.load(std::memory_order_relaxed) <= 0)
        {
            if (WakePollEnabled())
            {
                // 不可拆分 work 的初始需求为一个执行者；积压由接手者补足通知。
                WakePollDecideAfterPush(*this, /*needWorkers=*/1, /*isBatch=*/false);
            }
            else
            {
                wakeEpoch.fetch_add(1, std::memory_order_release);
                wakeEpoch.notify_all();
            }
        }
        return true;
    }

    // 通知额度只在停靠冷路径中修改；覆盖同一份需求的通知在等待者恢复前合并。
    // 判定与生效都在 parkMutex_ 内：锁外的「已有额度」早退与发布方的 push 之间没有锁边，
    // 弱内存序下被既有额度唤醒的等待者可能读到 push 之前的视图，任务要等到下一次任意唤醒。
    bool ChaseLevScheduler::WakeWorkers(uint32_t needed) noexcept
    {
        const auto hint = parkedWorkers.load(std::memory_order_acquire);
        if (hint <= 0) return false;
        needed = std::min(needed, static_cast<uint32_t>(hint));
        uint32_t additional;
        bool wakeAll;
        {
            std::lock_guard<std::mutex> lock(parkMutex_);
            const auto waiting = static_cast<uint32_t>(parkedWorkers.load(std::memory_order_relaxed));
            needed = std::min(needed, waiting);
            const auto pending = pendingWakes_.load(std::memory_order_relaxed);
            if (pending >= needed) return false;
            additional = needed - pending;
            pendingWakes_.store(needed, std::memory_order_seq_cst);
            wakeAll = needed == waiting;
        }
        if (wakeAll) parkCv_.notify_all();
        else
        {
            for (uint32_t i = 0; i < additional; ++i) parkCv_.notify_one();
        }
        return true;
    }

    uint32_t ChaseLevScheduler::SearchingWorkers(uint32_t limit) const noexcept
    {
        uint32_t found = 0;
        for (uint32_t i = 0; i < kMaxTrackedWorkers && found < limit; ++i)
            if (searchingWorkers_[i].load(std::memory_order_relaxed)) ++found;
        return found;
    }

    void ChaseLevScheduler::WakeForQueuedWork() noexcept
    {
        if (!WakePollEnabled()) return;
        const auto registered = static_cast<uint32_t>(wakeIdlePollers.load(std::memory_order_seq_cst));
        const bool worker = ChaseLevScheduler_IsWorkerThread();
        if (!worker && registered > 0) return;
        if (parkedWorkers.load(std::memory_order_acquire) <= 0 ||
            g_submitDeferDepth.load(std::memory_order_relaxed) > 0) return;
        const auto ready = injector_.ApproxSize();
        // 后台执行者已接手工作后，再按实际积压展开并行度。
        // 调用线程只补首个通知，让已在途的执行者继续承接积压。
        const auto covered = worker && registered > 0 ? SearchingWorkers(ready) : 0u;
        if (ready > covered) WakeWorkers(worker ? ready - covered : 1u);
    }

    void ChaseLevScheduler::WakePending() noexcept
    {
        wakeEpoch.fetch_add(1, std::memory_order_release);
        if (WakePollEnabled())
        {
            {
                std::lock_guard<std::mutex> lock(parkMutex_);
                pendingWakes_.store(static_cast<uint32_t>(parkedWorkers.load(std::memory_order_relaxed)),
                    std::memory_order_seq_cst);
            }
            parkCv_.notify_all();
        }
        else wakeEpoch.notify_all();
    }

    // ============================================================
    // TryAssistOne — 主线程协助执行：从 Injector 或其他 worker 窃取
    // ============================================================

    bool ChaseLevScheduler::TryAssistOne(bool scanDeques) noexcept
    {
        uint32_t state = assistGate_.load(std::memory_order_acquire);
        do
        {
            if (state & kAssistClosed) return false;
        } while (!assistGate_.compare_exchange_weak(state, state + 1,
            std::memory_order_acquire, std::memory_order_relaxed));
        // 主线程没有 worker 槽位：窃取仍从 deque 0 起扫，计账走 main 分支（accountIndex 越界即跳过数组写入）
        const bool executed = StealAndExecute(0, kMaxTrackedWorkers, true, scanDeques);
        if (assistGate_.fetch_sub(1, std::memory_order_release) == (kAssistClosed | 1u))
            assistGate_.notify_all();
        return executed;
    }

    // ============================================================
    // ApplyAffinity — 运行时切换 worker CPU 亲和性
    // ============================================================

    void ChaseLevScheduler::ApplyAffinity(bool enabled) noexcept
    {
#if defined(_WIN32)
        std::lock_guard<std::mutex> lock(lifecycleMutex_);
        if (stopping_) return;
        bindThreads_ = enabled;
        for (uint32_t i = 0; i < workers_.size(); ++i)
        {
            auto* ctx = workers_[i].get();
            if (!ctx->thread.joinable()) continue;
#if defined(_MSC_VER)
            HANDLE handle = ctx->thread.native_handle();
#else
            // MinGW 的 std::thread::native_handle() 返回 pthread_t（uintptr_t），
            // 不是 Win32 HANDLE，需经 pthread_gethandle 转换。
            HANDLE handle = pthread_gethandle(ctx->thread.native_handle());
#endif
            if (enabled)
            {
                // 绑定逻辑核心 1+i（与 WorkerLoop 启动时一致）。
                // ⚠ `static_cast<KAFFINITY>(1) << (1 + i)` 在 `1+i >= 位宽(64)` 时是 UB，且结果
                //   掩码为 0 ⇒ SetThreadGroupAffinity 静默失败/不绑核。worker 数由用户请求（可达数百），
                //   必须显式跳过超范围的核心；跨 processor group（cpuIndex ≥ 64）需要
                //   GROUP_AFFINITY.Group，这里不做 —— 保持"系统自选核心"比写入非法掩码安全。
                // 掩码计算提取为纯函数 ComputeAffinityMask（ThreadAffinity.h），
                // 使 `>= 位宽 ⇒ nullopt` 这一分支可被 AffinityMaskTests 覆盖。
                const auto mask = ComputeAffinityMask(i);
                if (mask.has_value())
                {
                    GROUP_AFFINITY affinity{};
                    affinity.Group = 0;
                    affinity.Mask = *mask;
                    ::SetThreadGroupAffinity(handle, &affinity, nullptr);
                }
            }
            else
            {
                // 清除：允许当前 group 所有核心
                GROUP_AFFINITY affinity{};
                affinity.Group = 0;
                affinity.Mask = static_cast<KAFFINITY>(~static_cast<KAFFINITY>(0));
                ::SetThreadGroupAffinity(handle, &affinity, nullptr);
            }
        }
#else
        std::lock_guard<std::mutex> lock(lifecycleMutex_);
        if (stopping_) return;
        bindThreads_ = enabled;
#endif
    }

    // 本线程是否为本调度器的 worker（仅 WorkerLoop 入口置位）。用途：`Scheduler::Shutdown()`
    // 只拒绝自己人（worker 调 Shutdown 会 join 自身死锁），不拒绝其它非主线程调用 ——
    // 后者会让 `AppDomain.ProcessExit` 兜底关停（跑在运行时线程上）被误拒 ⇒ 关停统计整段不打印。
    static thread_local bool tl_isSchedulerWorker = false;

    bool ChaseLevScheduler_IsWorkerThread() noexcept { return tl_isSchedulerWorker; }

    // ============================================================
    // WorkerLoop — 标准 Chase-Lev 工作循环
    //
    //   1. PopBottom(myDeque)           — LIFO，owner-only，零竞争
    //   2. injector_.Pop → PushBottom   — 从 Injector 拉取推入 deque
    //   3. StealTop(otherDeque)         — 从其他 worker 窃取
    //   4. Park                         — 停靠登记、复查、等待通知额度
    //   5. quit_ → 排空 deque 后退出
    // ============================================================

    void ChaseLevScheduler::WorkerLoop(uint32_t workerIndex, WorkerContext& ctx) noexcept
    {
        // 标记"当前线程是本调度器的 worker"（见 ChaseLevScheduler_IsWorkerThread 的用途：
        // 只有 worker 调 Shutdown 才会 join 自身死锁；其它非主线程调用是安全的）。
        tl_isSchedulerWorker = true;
        WorkerIndexManager::SetCurrentIndex(static_cast<int>(workerIndex));

#if defined(_WIN32)
        if (bindThreads_)
            BindCurrentThreadToLogicalProcessor(1 + workerIndex);
        ::SetThreadPriority(::GetCurrentThread(), THREAD_PRIORITY_NORMAL);
#endif
        const int pinnedCpu = PinWorker(workerIndex);
        if (TopoDumpEnabled())
        {
#if defined(_WIN32)
            std::fprintf(stderr, "[PIN] w%u entry-logical=%u pinned=%d\n",
                         static_cast<unsigned>(workerIndex),
                         static_cast<unsigned>(::GetCurrentProcessorNumber()),
                         pinnedCpu);
#else
            std::fprintf(stderr, "[PIN] w%u pinned=%d\n",
                         static_cast<unsigned>(workerIndex), pinnedCpu);
#endif
        }

        SparseTileDeque* myDeque = ctx.deque.get();
        TileTask task;
        uint64_t seenStamp;  // park epoch（第 5 步赋值后 wait 使用）

        // ── 自适应自旋预算 ──
        // 执行过任务的 worker 拉满 kSpinMax → 新批到达仍自旋，零唤醒；空转指数退火
        // （下限 kSpinMin）快速让出 CPU；activeTasks>0 用更大窗口（kSpinBusy，下一任务即将被认领）。
        // thread_local：每 worker 独立一份。
        thread_local uint32_t spinBudget = kSpinBase;
        // `ENTJOY_WAKE_POLL`：本 worker 是否已登记在"搜索区"里（粘性，见第 5 步的注释）。
        const bool wakePoll = WakePollEnabled();
        bool idleRegistered = false;
        bool searching = false;
        auto workFound = [&]
        {
            if (wakePoll)
            {
                searchingWorkers_[workerIndex].store(false, std::memory_order_relaxed);
                searching = false;
                // 发布者若观察到此前的搜索状态，本次复查会接手其已发布工作。
                std::atomic_thread_fence(std::memory_order_seq_cst);
            }
            WakeForQueuedWork();
        };

        while (true)
        {
            if (wakePoll && !searching)
            {
                searchingWorkers_[workerIndex].store(true, std::memory_order_relaxed);
                searching = true;
            }
            bool got = false;

            // ---- 1. 本地 PopBottom（LIFO，owner-only，零竞争）----
            got = myDeque->PopBottom(task);
            if (got && workerIndex < kMaxTrackedWorkers)
                RecordStatCount(dequePopped[workerIndex], 1);

            if (got && task.batch && task.tileCount > 0)
            {
                workFound();
                spinBudget = kSpinMax;   // 有活：拉高自旋预算
                // workerCap 令牌（firstTile==kClaimTokenMarker）：认领循环执行，内部已 taskDone
                if (task.firstTile == kClaimTokenMarker)
                {
                    ExecuteClaimToken(task.batch, workerIndex, task.batchGen);
                    continue;
                }
                // 记录 worker 进入批次时间（供 timing 诊断）
                ChaseLevRecordWorkerEntry(task.batch);

                if (TopoDumpEnabled())
                {
                    static thread_local bool dumpedSteady = false;
                    if (!dumpedSteady)
                    {
                        dumpedSteady = true;
#if defined(_WIN32)
                        std::fprintf(stderr, "[PIN] w%u steady-logical=%u\n",
                                     static_cast<unsigned>(workerIndex),
                                     static_cast<unsigned>(::GetCurrentProcessorNumber()));
#else
                        std::fprintf(stderr, "[PIN] w%u steady\n",
                                     static_cast<unsigned>(workerIndex));
#endif
                    }
                }

                // 执行从 deque 取出的任务
                if (workerIndex < kMaxTrackedWorkers)
                    RecordStatCount(tasksExecuted[workerIndex], 1);
                RecordStatCount(g_localTiles, task.tileCount);
                RecordStatCount(g_workerExecutedRanges, 1);

                uint32_t end = task.firstTile + task.tileCount;
                if (end > task.batch->tileCount) end = task.batch->tileCount;

                DebugBeginExec(task.batch->diagnosticId, task.batch->tileCount,
                               task.batch->workerCount, false);
                const uint64_t previousBatchId = g_currentBatchId;
                SetCurrentBatchId(task.batch->diagnosticId);
                E1::Begin();
                if (workerIndex < kMaxTrackedWorkers)
                    workerCurrentBatch[workerIndex].store(
                        task.batch->diagnosticId, std::memory_order_relaxed);

                TileAcctGroupBegin(task.batch);
                for (uint32_t t = task.firstTile; t < end; ++t)
                    executor_(task.batch, t);
                TileAcctGroupFlush();

                if (workerIndex < kMaxTrackedWorkers)
                    workerCurrentBatch[workerIndex].store(0, std::memory_order_relaxed);
                E1::End(workerIndex);
                SetCurrentBatchId(previousBatchId);
                DebugEndExec();

                // 所有执行的任务都需要 taskDone（pendingTasks--）
                if (taskDone_)
                {
                    activeTasks.fetch_sub(1, std::memory_order_acq_rel);
                    taskDone_(task.batch, task.batchGen);
                    RecordStatCount(totalTasksDone, 1);
                }
                continue;
            }

            // ---- 2. 从 Injector 拉取（FIFO，1 CAS）----
            RangeTask* rangeTask = nullptr;
            if (injector_.Pop(rangeTask))
            {
                workFound();
                spinBudget = kSpinMax;   // 有活：拉高自旋预算
                // 通用 work（batch==nullptr）直接执行：TileTask 无 work 回调，入 deque 会丢失 work。
                if (rangeTask->batch == nullptr)
                {
                    RunWorkTask(rangeTask);
                    continue;
                }
                // Copy and release the descriptor before publishing stealable work.
                // A thief can retire and reuse its batch storage immediately.
                const TileTask queuedTask{
                    rangeTask->batch,
                    rangeTask->firstTile,
                    rangeTask->tileCount,
                    rangeTask->batchGen
                };
                s_taskPool_.Release(rangeTask);
                myDeque->PushBottom(queuedTask);
                if (workerIndex < kMaxTrackedWorkers)
                    RecordStatCount(dequePushed[workerIndex], 1);

                // 继续循环，下一轮 PopBottom 会取出执行
                continue;
            }

            // ---- 3. 从其他 worker deque 窃取（FIFO，1 CAS per victim）----
            RecordStatCount(g_stealAttempts, 1);
            for (uint32_t offset = 1; offset < workerCount_; ++offset)
            {
                const uint32_t victimIdx = (workerIndex + offset) % workerCount_;
                // 空 deque 提前跳过（同上：空判语义不变，空转不再进全局计数）
                if (workers_[victimIdx]->deque->IsEmpty())
                    continue;
                g_victimScans.fetch_add(1, std::memory_order_relaxed);
                if (workers_[victimIdx]->deque->StealTop(task))
                {
                    got = true;
                    RecordStatCount(g_stealSuccesses, 1);
                    g_stealCount.fetch_add(1, std::memory_order_relaxed);
                    if (workerIndex < kMaxTrackedWorkers)
                        dequeStolen[workerIndex].fetch_add(1, std::memory_order_relaxed);
                    break;
                }
            }
            if (!got)
                g_stealEmptyExits.fetch_add(1, std::memory_order_relaxed);

            if (got && task.batch && task.tileCount > 0)
            {
                workFound();
                spinBudget = kSpinMax;   // 有活（窃取成功）：拉高自旋预算
                // workerCap 令牌：认领循环执行，内部已 taskDone
                if (task.firstTile == kClaimTokenMarker)
                {
                    ExecuteClaimToken(task.batch, workerIndex, task.batchGen, TileAccount::Stolen);
                    continue;
                }
                // 记录 worker 进入批次时间（供 timing 诊断）
                ChaseLevRecordWorkerEntry(task.batch);

                if (workerIndex < kMaxTrackedWorkers)
                    RecordStatCount(tasksExecuted[workerIndex], 1);
                RecordStatCount(g_stolenTiles, task.tileCount);
                RecordStatCount(g_workerExecutedRanges, 1);

                uint32_t end = task.firstTile + task.tileCount;
                if (end > task.batch->tileCount) end = task.batch->tileCount;

                DebugBeginExec(task.batch->diagnosticId, task.batch->tileCount,
                               task.batch->workerCount, false);
                const uint64_t previousBatchId = g_currentBatchId;
                SetCurrentBatchId(task.batch->diagnosticId);
                E1::Begin();
                if (workerIndex < kMaxTrackedWorkers)
                    workerCurrentBatch[workerIndex].store(
                        task.batch->diagnosticId, std::memory_order_relaxed);

                TileAcctGroupBegin(task.batch);
                for (uint32_t t = task.firstTile; t < end; ++t)
                    executor_(task.batch, t);
                TileAcctGroupFlush();

                if (workerIndex < kMaxTrackedWorkers)
                    workerCurrentBatch[workerIndex].store(0, std::memory_order_relaxed);
                E1::End(workerIndex);
                SetCurrentBatchId(previousBatchId);
                DebugEndExec();

                // 所有执行的任务都需要 taskDone（pendingTasks--）
                if (taskDone_)
                {
                    activeTasks.fetch_sub(1, std::memory_order_acq_rel);
                    taskDone_(task.batch, task.batchGen);
                    RecordStatCount(totalTasksDone, 1);
                }
                continue;
            }

            // ---- 4. 无工作 ----
        drain_quit:   // Stop 竞态入口：spin/park 期检测到 quit 直接进入排空退出
            if (quit_.load(std::memory_order_acquire))
            {
                searchingWorkers_[workerIndex].store(false, std::memory_order_relaxed);
                searching = false;
                // 这是"离开搜索区登记"的第二个出口（第一个是停靠协议入口）。注意必须写在
                // quit 分支里：本标签每轮都会经过（正常"没找到活"也落到这里），写在标签下会每轮
                // 清一次登记，退化成"每 job 一次共享行 RMW"。
                // 两个出口合起来覆盖了 worker 退出 while 循环的全部路径（唯二的 break 都在本分支里），
                // 所以登记计数严格配平 —— 残留 >0 会让提交侧永久跳过广播。
                if (wakePoll && idleRegistered)
                {
                    wakeIdlePollers.fetch_sub(1, std::memory_order_seq_cst);
                    idleRegistered = false;
                }
                // 退出前协作排空 Injector + 自己 deque，防止遗留任务永久悬挂。
                bool anyWork = true;
                while (anyWork)
                {
                    anyWork = false;

                    // 从 Injector 拉取（协作排空）
                    RangeTask* rangeTask = nullptr;
                    if (injector_.Pop(rangeTask))
                    {
                        anyWork = true;
                        ExecuteAndRelease(rangeTask, workerIndex);
                        continue; // 继续排空
                    }

                    // 从 deque 弹出
                    if (myDeque->PopBottom(task))
                    {
                        anyWork = true;
                        if (task.batch && task.tileCount > 0)
                        {
                            // workerCap 令牌：认领循环执行，内部已 taskDone
                            if (task.firstTile == kClaimTokenMarker)
                            {
                                ExecuteClaimToken(task.batch, workerIndex, task.batchGen);
                                continue;
                            }
                            uint32_t end2 = task.firstTile + task.tileCount;
                            if (end2 > task.batch->tileCount) end2 = task.batch->tileCount;
                            const uint64_t previousBatchId = g_currentBatchId;
                            SetCurrentBatchId(task.batch->diagnosticId);
                            E1::Begin();
                            TileAcctGroupBegin(task.batch);
                            for (uint32_t t = task.firstTile; t < end2; ++t)
                                executor_(task.batch, t);
                            TileAcctGroupFlush();
                            E1::End(workerIndex);
                            SetCurrentBatchId(previousBatchId);
                            // 从 deque 执行的任务也需要 taskDone
                            if (taskDone_)
                            {
                                activeTasks.fetch_sub(1, std::memory_order_acq_rel);
                                taskDone_(task.batch, task.batchGen);
                                RecordStatCount(totalTasksDone, 1);
                            }
                        }
                    }
                }
                break;
            }

            // ---- 5. Park — 自适应自旋（覆盖新批到达窗口）+ atomic::wait（跨平台 futex）----
            {
                uint64_t spinStamp = wakeEpoch.load(std::memory_order_acquire);
                // activeTasks>0 → 更大自旋窗：与 JobCostCache 协同，轻任务塌缩后未参与
                // worker 停在自旋区，避免每帧重复 park+唤醒。
                const bool globalBusy =
                    activeTasks.load(std::memory_order_acquire) > 0;
                // `ENTJOY_SPIN_NEEDS_WORK`（默认开，`=0` 关闭）：大自旋窗只在"注入器里还有可认领的活"时才给。
                // 动机：批的 workerCount 被物理核封顶后（见 ApplyPhysCoreCapForSmallJob），未被唤醒的 worker
                //   仍因 `activeTasks>0` 拿 kSpinBusy 硬自旋整整一波 ⇒ 与真正干活的 worker 抢 SMT 执行单元。
                //   本开关让它们在注入器为空时走普通退火预算（→ 逐步 park）。
                const bool spinNeedsWork = SpinNeedsWorkEnabled();
                const bool busy = globalBusy &&
                    (!spinNeedsWork || !injector_.IsEmpty());
                const uint32_t spinCap = busy ? SpinBusyCap() : spinBudget;
                // `ENTJOY_WAKE_POLL`：登记"我在搜索区"——搜索区每轮都读注入器，所以登记中的
                // worker 一定能自己领到新 token；提交侧据此决定"一个字节都不写"。
                //
                // 粘性登记：只在"进入停靠协议"时登记一次，突发期内保持登记 ⇒ 那条共享行几乎不被写。
                // 安全性：登记中的 worker 要么在搜索区里读注入器、要么在执行任务，执行完必然回主循环
                // 读注入器，而离开登记态的唯一出口是停靠协议入口——那里紧接着就是 fence + 最后一次
                // 读注入器（不变量 I2）。所以"提交侧看到有人在登记"⇒ 那个人的下一次读必然在 push 之后。
                if (wakePoll)
                {
                    searchingWorkers_[workerIndex].store(true, std::memory_order_relaxed);
                    searching = true;
                }
                if (wakePoll && !idleRegistered)
                {
                    wakeIdlePollers.fetch_add(1, std::memory_order_seq_cst);
                    idleRegistered = true;
                }
                uint32_t s = 0;
                while (s < spinCap)
                {
                    if (quit_.load(std::memory_order_acquire))
                        goto drain_quit;
                    // 新批/新任务 → 回主循环认领
                    if (wakeEpoch.load(std::memory_order_acquire) != spinStamp)
                    {
                        g_hotSpinHits.fetch_add(1, std::memory_order_relaxed);
                        goto main_loop;
                    }
                    if (!injector_.IsEmpty() || !myDeque->IsEmpty())
                    {
                        g_hotSpinHits.fetch_add(1, std::memory_order_relaxed);
                        goto main_loop;
                    }
                    CpuPause();
                    ++s;
                }
                // 本轮无活：指数退火（快速让出 CPU 回 park），下限 kSpinMin 保底。
                if (spinBudget > kSpinMin)
                    spinBudget /= 2;
                if (!injector_.IsEmpty())
                {
                    g_hotSpinHits.fetch_add(1, std::memory_order_relaxed);
                    goto main_loop;
                }
            }

// ---- 5b. Park ----
            // 快照早于停靠登记与队列复查，保证显式 Flush/退出能被观察到。
            seenStamp = wakeEpoch.load(std::memory_order_acquire);
            if (WakePollEnabled())
            {
                searchingWorkers_[workerIndex].store(false, std::memory_order_relaxed);
                searching = false;
                if (idleRegistered)
                {
                    wakeIdlePollers.fetch_sub(1, std::memory_order_seq_cst);
                    idleRegistered = false;
                }
                bool waited = false;
                {
                    std::unique_lock<std::mutex> lock(parkMutex_);
                    parkedWorkers.fetch_add(1, std::memory_order_seq_cst);
                    std::atomic_thread_fence(std::memory_order_seq_cst); // SleepFence，与发布侧配对
                    if (!quit_.load(std::memory_order_acquire) && injector_.IsEmpty() && myDeque->IsEmpty() &&
                        wakeEpoch.load(std::memory_order_acquire) == seenStamp)
                    {
                        waited = true;
                        parkCv_.wait(lock, [this] {
                            return quit_.load(std::memory_order_acquire) ||
                                pendingWakes_.load(std::memory_order_relaxed) > 0;
                        });
                    }
                    // 恢复与复查后取消停靠都消费一次额度，防止通知积累。
                    const auto pending = pendingWakes_.load(std::memory_order_relaxed);
                    if (pending > 0) pendingWakes_.store(pending - 1, std::memory_order_seq_cst);
                    parkedWorkers.fetch_sub(1, std::memory_order_seq_cst);
                }
                if (waited) g_parkWakeCount.fetch_add(1, std::memory_order_relaxed);
                if (quit_.load(std::memory_order_acquire)) goto drain_quit;
                continue;
            }
            if (quit_.load(std::memory_order_acquire))
                goto drain_quit;
            if (!injector_.IsEmpty() || !myDeque->IsEmpty())
                goto main_loop;
            // 登记"我在停靠"，随后复查 epoch 防丢失唤醒
            // （唤醒者先 bump epoch 再读本计数；若它读到 0 而跳过了广播，这里必能看到 epoch 已变 ⇒ 不睡）。
            // 两侧都有 seq_cst 栅栏：缺它时 ARM64 会把下面的 epoch 读提到登记之前，两侧同时看空。
            parkedWorkers.fetch_add(1, std::memory_order_acq_rel);
            std::atomic_thread_fence(std::memory_order_seq_cst);
            if (wakeEpoch.load(std::memory_order_acquire) != seenStamp)
            {
                parkedWorkers.fetch_sub(1, std::memory_order_acq_rel);
                continue;
            }
            wakeEpoch.wait(seenStamp, std::memory_order_relaxed);
            parkedWorkers.fetch_sub(1, std::memory_order_acq_rel);
            // 真的在 futex 上睡过并被唤醒（`[M-16] 唤醒=`）。
            g_parkWakeCount.fetch_add(1, std::memory_order_relaxed);
            continue; // 唤醒后回到主循环

        main_loop:
            ; // 回到 while(true) 顶部
        }
        // worker 线程退出主循环时，把本线程计数尾巴（<1024 次的部分）合并进全局，
        // 否则读取侧永远看不到它。
        WakePollFlushCurrentThread();
    }

    // ============================================================
    // 查询
    // ============================================================

    bool ChaseLevScheduler::IsRunning() const noexcept
    {
        return running_.load(std::memory_order_acquire);
    }

    uint32_t ChaseLevScheduler::WorkerCount() const noexcept
    {
        return workerCount_;
    }

    void ChaseLevScheduler::WaitIdle() noexcept
    {
        // activeTasks 覆盖 batch 令牌，pendingWorkTasks 覆盖 work/direct 任务；两者归零即无排队且无在跑。
        // worker 调用会等自己 ⇒ 直接返回。
        if (ChaseLevScheduler_IsWorkerThread()) return;
        uint32_t backoff = 0;
        while (activeTasks.load(std::memory_order_acquire) > 0 ||
               pendingWorkTasks.load(std::memory_order_acquire) > 0)
        {
            if ((++backoff & 63u) == 0)
                std::this_thread::yield();
            else
                CpuPause();
        }
    }

    SparseTileDeque* ChaseLevScheduler::GetWorkerDeque(uint32_t workerIndex) noexcept
    {
        if (workerIndex >= workers_.size()) return nullptr;
        return workers_[workerIndex]->deque.get();
    }

    void ChaseLevScheduler::DumpState(const char* tag) const noexcept
    {
        // 停靠登记与通知额度分别记录，便于核对等待协议。
        std::fprintf(stderr, "[ChaseLev:%s] workers=%zu quit=%d running=%d pushed=%llu done=%llu injector=%u"
            " idlePollers=%llu parked=%d pendingWake=%u wakePoll=%d\n",
            tag, workers_.size(),
            (int)quit_.load(std::memory_order_acquire),
            (int)running_.load(std::memory_order_acquire),
            (unsigned long long)totalTasksPushed.load(std::memory_order_relaxed),
            (unsigned long long)totalTasksDone.load(std::memory_order_relaxed),
            injector_.ApproxSize(),
            (unsigned long long)wakeIdlePollers.load(std::memory_order_acquire),
            parkedWorkers.load(std::memory_order_acquire),
            static_cast<unsigned>(pendingWakes_.load(std::memory_order_relaxed)),
            (int)WakePollEnabled());
        for (uint32_t i = 0; i < workers_.size(); ++i)
        {
            const auto& dq = *workers_[i]->deque;
            std::fprintf(stderr, "  worker[%u] empty=%d approx=%u curBatch=%llu"
                " dqP=%llu dqC=%llu dqS=%llu exec=%llu\n",
                i, (int)dq.IsEmpty(), dq.ApproxSize(),
                (unsigned long long)workerCurrentBatch[i].load(std::memory_order_relaxed),
                (unsigned long long)dequePushed[i].load(std::memory_order_relaxed),
                (unsigned long long)dequePopped[i].load(std::memory_order_relaxed),
                (unsigned long long)dequeStolen[i].load(std::memory_order_relaxed),
                (unsigned long long)tasksExecuted[i].load(std::memory_order_relaxed));
        }
        std::fflush(stderr);
    }
} // namespace JobSystem
