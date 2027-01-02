#include "JobSystemInternal.h"
#include "JobSystemConfig.h"
#include "JobContextPool.h"
#include "ChaseLevScheduler.h"
#include "CpuPause.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <stdexcept>
#include <thread>
#include <utility>

#if defined(_MSC_VER) && (defined(_M_IX86) || defined(_M_X64))
#include <immintrin.h>
#endif

namespace JobSystem
{
    static std::atomic<uint32_t> pendingStateExceptions{0};
    // ── 托管侧 ABI 钉子（C# NativeJobHandle.IsCompletedFast）──────────────────────────────
    // 托管侧不走 P/Invoke、直接读 HandleState 前 8 字节判定"已完成"（每帧每个被覆盖的写句柄
    // 少两次跨层调用）。这里把布局钉死：refCount 4 字节 @0 → completed 1 字节 @4（偏移 5 是
    // backendRetired，恒为 1，所以托管侧必须按 1 字节读）。
    static_assert(offsetof(HandleState, completed) == 4,
        "C# NativeJobHandle.IsCompletedFast 依赖 HandleState::completed 位于偏移 4");
    static_assert(sizeof(std::atomic<bool>) == 1,
        "C# NativeJobHandle.IsCompletedFast 按 1 字节读取 completed");

    // ============================================================
    // Complete 分段诊断（`ENTJOY_DIAG_NATIVE_PHASE=1`）
    //
    // 按段累加纳秒与次数（快路径 / 自旋 / completedCv 阻塞等待 / 等 backendRetired / 取异常），
    // `Scheduler::Shutdown` 时打印一次（不新增导出、不改协议）。
    // 未启用时每段只有一次静态 bool 读，热路径零成本。
    // ============================================================
    namespace DiagPhase
    {
        enum : int { FastPath = 0, Spin2048 = 1, Spin256 = 2, BlockWait = 3, WaitRetired = 4, ExcCheck = 5, Count = 6 };
        std::atomic<uint64_t> g_sumNs[Count];
        std::atomic<uint64_t> g_calls[Count];
        std::atomic<uint64_t> g_entries;

        bool Enabled()
        {
            static const bool enabled = JobSystemConfig::GetBool(JobSystemConfig::Key::DiagNativePhase);
            return enabled;
        }

        inline void Add(int slot, uint64_t ns)
        {
            g_sumNs[slot].fetch_add(ns, std::memory_order_relaxed);
            g_calls[slot].fetch_add(1, std::memory_order_relaxed);
        }

        void Dump()
        {
            if (!Enabled()) return;
            static const char* kNames[Count] = {
                "fastpath(already completed)",
                "spin2048(to completed)",
                "spin256(to completed)",
                "blockWait(completedCv)",
                "waitBackendRetired",
                "excCheck" };
            const uint64_t entries = g_entries.load(std::memory_order_relaxed);
            uint64_t sumAll = 0;
            for (int i = 0; i < Count; ++i) sumAll += g_sumNs[i].load(std::memory_order_relaxed);
            std::printf("[NPHS] JobSystem_Complete: entries=%llu sum=%.1f us (sum of segment means=%.3f us/entry)\n",
                (unsigned long long)entries, sumAll / 1000.0,
                entries ? (sumAll / 1000.0) / (double)entries : 0.0);
            for (int i = 0; i < Count; ++i)
            {
                const uint64_t ns = g_sumNs[i].load(std::memory_order_relaxed);
                const uint64_t n = g_calls[i].load(std::memory_order_relaxed);
                std::printf("[NPHS]   %-28s calls=%llu total=%.1f us mean=%.3f us\n",
                    kNames[i], (unsigned long long)n, ns / 1000.0, n ? (ns / 1000.0) / (double)n : 0.0);
            }
            std::fflush(stdout);
        }
    }

    // ============================================================
    // E1：忙比 / 相位尾部 / 批级并行度（`ENTJOY_DIAG_E1=1`，默认档零成本）
    //
    // 三个问题各自对应一组指标：
    //   ① 忙比      = Σ_tile执行时间 / (worker 数 × 墙钟)                  —— 有多少并行松弛
    //   ② 相位尾部  = 批完成链分段 + 启停斜坡（按参与度分桶）              —— 每批的串行尾/启停
    //   ③ 批内并行度= Σ(批内 worker busy) / 批墙钟（每批"平均同时几个在干"）—— 大批内部是否吃饱
    // 归属按线程（TLS lane），不信传入的 workerIndex（后者会让两线程写同一槽）。
    // 未启用时每执行窗口只有一次静态 bool 读。
    // ============================================================
    namespace E1
    {
        // —— ① 忙比 ——
        std::atomic<uint64_t> g_busyNs[kMaxTrackedWorkers];
        std::atomic<uint64_t> g_windows[kMaxTrackedWorkers];
        std::atomic<uint64_t> g_mainBusyNs{ 0 };
        std::atomic<uint64_t> g_mainWindows{ 0 };
        std::atomic<uint32_t> g_nextLane{ 0 };
        std::atomic<int32_t>  g_workers{ 0 };
        std::atomic<int64_t>  g_startNs{ 0 };
        std::atomic<int64_t>  g_lastPrintNs{ 0 };
        std::atomic<uint64_t> g_lastBusyNs{ 0 };
        std::atomic<uint64_t> g_badWindows{ 0 };
        std::atomic<uint64_t> g_orphanEnds{ 0 };
        // —— ③ 批级：参与度 / 墙钟 / Σbusy / 并发度 ——
        std::atomic<uint64_t> g_batchCount[16];
        std::atomic<uint64_t> g_batchWallNs[16];
        std::atomic<uint64_t> g_batchBusyNs[16];
        std::atomic<uint64_t> g_concSumMilli[16];
        std::atomic<uint64_t> g_concHist[16];
        std::atomic<uint64_t> g_tileCountBatches[25];
        std::atomic<uint64_t> g_tileCountWallNs[25];
        std::atomic<uint64_t> g_batchTotal{ 0 };
        std::atomic<uint64_t> g_batchTotalWallNs{ 0 };
        std::atomic<uint64_t> g_batchTotalBusyNs{ 0 };
        std::atomic<uint64_t> g_curBatchBusyNs{ 0 };   // 当前批 Σbusy（本工作量批不重叠）
        // —— 批间空隙 ——
        std::atomic<uint64_t> g_gapNs{ 0 };
        std::atomic<uint64_t> g_gapCount{ 0 };
        std::atomic<uint64_t> g_gapMaxNs{ 0 };
        std::atomic<uint64_t> g_lastTopologyNs{ 0 };
        // —— ② 退役链分段 ——
        std::atomic<uint64_t> g_retireNs[7];
        std::atomic<uint64_t> g_retireCount[7];
        std::atomic<uint64_t> g_retireMaxNs{ 0 };
        std::atomic<uint64_t> g_retireBucket[5];
        std::atomic<uint64_t> g_retireBucketNs[5];
        // —— ② 启停斜坡（按参与度分桶）——
        std::atomic<uint64_t> g_spreadNs[16];
        std::atomic<uint64_t> g_spreadCount[16];
        std::atomic<uint64_t> g_spreadMaxNs[16];
        thread_local int64_t  t_begin = 0;
        thread_local int32_t  t_depth = 0;
        thread_local int32_t  t_lane = -1;
        thread_local bool     t_isMain = false;

        static constexpr int64_t kMaxWindowNs = 2000000000LL;   // 单窗口上限 2 s
        static int64_t g_intervalNs = 3000000000LL;            // `ENTJOY_DIAG_E1_MS=<ms>` 可覆盖

        static inline int64_t Now() noexcept
        {
            return std::chrono::duration_cast<std::chrono::nanoseconds>(
                std::chrono::steady_clock::now().time_since_epoch()).count();
        }

        bool Enabled() noexcept
        {
            static const bool enabled = [] {
                if (!JobSystemConfig::GetBool(JobSystemConfig::Key::DiagE1)) return false;
                g_intervalNs = static_cast<long long>(JobSystemConfig::GetInt(JobSystemConfig::Key::DiagE1Ms)) * 1000000LL;
                return true;
            }();
            return enabled;
        }

        static uint64_t SumBusy() noexcept
        {
            uint64_t total = 0;
            for (int i = 0; i < kMaxTrackedWorkers; ++i)
                total += g_busyNs[i].load(std::memory_order_relaxed);
            return total;
        }

        static int WorkerCount() noexcept
        {
            const int w = g_workers.load(std::memory_order_relaxed);
            return w > 0 ? w : 1;
        }

        void Reset() noexcept
        {
            if (!Enabled()) return;
            for (int i = 0; i < kMaxTrackedWorkers; ++i)
            {
                g_busyNs[i].store(0, std::memory_order_relaxed);
                g_windows[i].store(0, std::memory_order_relaxed);
            }
            g_mainBusyNs.store(0, std::memory_order_relaxed);
            g_mainWindows.store(0, std::memory_order_relaxed);
            g_nextLane.store(0, std::memory_order_relaxed);
            g_workers.store(0, std::memory_order_relaxed);
            g_badWindows.store(0, std::memory_order_relaxed);
            g_orphanEnds.store(0, std::memory_order_relaxed);
            for (int i = 0; i < 16; ++i)
            {
                g_batchCount[i].store(0, std::memory_order_relaxed);
                g_batchWallNs[i].store(0, std::memory_order_relaxed);
                g_batchBusyNs[i].store(0, std::memory_order_relaxed);
                g_concSumMilli[i].store(0, std::memory_order_relaxed);
                g_concHist[i].store(0, std::memory_order_relaxed);
                g_spreadNs[i].store(0, std::memory_order_relaxed);
                g_spreadCount[i].store(0, std::memory_order_relaxed);
                g_spreadMaxNs[i].store(0, std::memory_order_relaxed);
            }
            for (int i = 0; i < 25; ++i)
            {
                g_tileCountBatches[i].store(0, std::memory_order_relaxed);
                g_tileCountWallNs[i].store(0, std::memory_order_relaxed);
            }
            for (int i = 0; i < 7; ++i)
            {
                g_retireNs[i].store(0, std::memory_order_relaxed);
                g_retireCount[i].store(0, std::memory_order_relaxed);
            }
            for (int i = 0; i < 5; ++i)
            {
                g_retireBucket[i].store(0, std::memory_order_relaxed);
                g_retireBucketNs[i].store(0, std::memory_order_relaxed);
            }
            g_retireMaxNs.store(0, std::memory_order_relaxed);
            g_batchTotal.store(0, std::memory_order_relaxed);
            g_batchTotalWallNs.store(0, std::memory_order_relaxed);
            g_batchTotalBusyNs.store(0, std::memory_order_relaxed);
            g_curBatchBusyNs.store(0, std::memory_order_relaxed);
            g_gapNs.store(0, std::memory_order_relaxed);
            g_gapCount.store(0, std::memory_order_relaxed);
            g_gapMaxNs.store(0, std::memory_order_relaxed);
            g_lastTopologyNs.store(0, std::memory_order_relaxed);
            const int64_t now = Now();
            g_startNs.store(now, std::memory_order_relaxed);
            g_lastPrintNs.store(now, std::memory_order_relaxed);
            g_lastBusyNs.store(0, std::memory_order_relaxed);
        }

        void Begin() noexcept
        {
            if (!Enabled()) return;
            if (t_depth < 0 || t_depth > 4) t_depth = 0;
            if (t_depth++ != 0) return;
            t_begin = Now();
            if (t_lane < 0)
            {
                t_isMain = (std::this_thread::get_id() == g_mainThreadId);
                const uint32_t lane = g_nextLane.fetch_add(1, std::memory_order_relaxed);
                t_lane = lane < static_cast<uint32_t>(kMaxTrackedWorkers)
                    ? static_cast<int32_t>(lane) : (kMaxTrackedWorkers - 1);
                if (g_workers.load(std::memory_order_relaxed) == 0)
                {
                    const int n = g_numThreads.load(std::memory_order_relaxed);
                    if (n > 0) g_workers.store(n, std::memory_order_relaxed);
                }
            }
        }

        void End(uint32_t workerIndex) noexcept
        {
            (void)workerIndex;
            if (!Enabled()) return;
            if (t_depth <= 0) { g_orphanEnds.fetch_add(1, std::memory_order_relaxed); return; }
            if (--t_depth != 0) return;
            const int64_t now = Now();
            const int64_t d = now - t_begin;
            if (d < 0 || d > kMaxWindowNs) { g_badWindows.fetch_add(1, std::memory_order_relaxed); return; }
            const uint64_t du = static_cast<uint64_t>(d);
            if (t_isMain || t_lane < 0)
            {
                g_mainBusyNs.fetch_add(du, std::memory_order_relaxed);
                g_mainWindows.fetch_add(1, std::memory_order_relaxed);
            }
            else
            {
                g_busyNs[t_lane].fetch_add(du, std::memory_order_relaxed);
                g_windows[t_lane].fetch_add(1, std::memory_order_relaxed);
            }
            g_curBatchBusyNs.fetch_add(du, std::memory_order_relaxed);   // ③ 归属当前批

            int64_t last = g_lastPrintNs.load(std::memory_order_relaxed);
            if (now - last >= g_intervalNs &&
                g_lastPrintNs.compare_exchange_strong(last, now, std::memory_order_relaxed))
            {
                const uint64_t busy = SumBusy();
                const uint64_t dBusy = busy - g_lastBusyNs.exchange(busy, std::memory_order_relaxed);
                const int64_t dt = now - last;
                const int w = WorkerCount();
                const double ratio = (dt > 0)
                    ? static_cast<double>(dBusy) / (static_cast<double>(dt) * w) : 0.0;
                std::printf("[E1] t=%.1fs dt=%.1fs busy_ratio=%.4f busy=%.1fms wall=%.1fms workers=%d\n",
                    static_cast<double>(now - g_startNs.load(std::memory_order_relaxed)) / 1e9,
                    static_cast<double>(dt) / 1e9, ratio, static_cast<double>(dBusy) / 1e6,
                    static_cast<double>(dt) / 1e6, w);
                std::fflush(stdout);
            }
        }

        // 批完成：参与度 / 墙钟 / Σbusy / 并发度 分桶。
        void RecordBatch(uint32_t tileCount, uint32_t enteredWorkers, uint64_t wallNs) noexcept
        {
            if (!Enabled()) return;
            const int b = enteredWorkers > 15u ? 15 : static_cast<int>(enteredWorkers);
            const uint64_t busyNs = g_curBatchBusyNs.exchange(0, std::memory_order_relaxed);
            g_batchCount[b].fetch_add(1, std::memory_order_relaxed);
            g_batchWallNs[b].fetch_add(wallNs, std::memory_order_relaxed);
            g_batchBusyNs[b].fetch_add(busyNs, std::memory_order_relaxed);
            if (wallNs > 0)
            {
                const double conc = static_cast<double>(busyNs) / static_cast<double>(wallNs);
                g_concSumMilli[b].fetch_add(static_cast<uint64_t>(conc * 1000.0), std::memory_order_relaxed);
                int ci = static_cast<int>(conc + 0.5);
                if (ci > 15) ci = 15;
                if (ci < 0) ci = 0;
                g_concHist[ci].fetch_add(1, std::memory_order_relaxed);
            }
            int t = 0;
            for (uint32_t v = tileCount; v > 1u; v >>= 1) ++t;
            if (t > 24) t = 24;
            g_tileCountBatches[t].fetch_add(1, std::memory_order_relaxed);
            g_tileCountWallNs[t].fetch_add(wallNs, std::memory_order_relaxed);
            g_batchTotal.fetch_add(1, std::memory_order_relaxed);
            g_batchTotalWallNs.fetch_add(wallNs, std::memory_order_relaxed);
            g_batchTotalBusyNs.fetch_add(busyNs, std::memory_order_relaxed);
        }

        void RecordPublish(uint64_t publishedNs) noexcept
        {
            if (!Enabled()) return;
            g_curBatchBusyNs.store(0, std::memory_order_relaxed);   // 新批开始
            const uint64_t prev = g_lastTopologyNs.load(std::memory_order_relaxed);
            if (prev != 0 && publishedNs > prev)
            {
                const uint64_t gap = publishedNs - prev;
                g_gapNs.fetch_add(gap, std::memory_order_relaxed);
                g_gapCount.fetch_add(1, std::memory_order_relaxed);
                uint64_t mx = g_gapMaxNs.load(std::memory_order_relaxed);
                while (gap > mx && !g_gapMaxNs.compare_exchange_weak(mx, gap, std::memory_order_relaxed)) {}
            }
        }

        void MarkTopologyDone(uint64_t topologyDoneNs) noexcept
        {
            if (!Enabled()) return;
            g_lastTopologyNs.store(topologyDoneNs, std::memory_order_relaxed);
        }

        void RecordWorkerSpread(uint32_t enteredWorkers, uint64_t spreadNs) noexcept
        {
            if (!Enabled()) return;
            const int b = enteredWorkers > 15u ? 15 : static_cast<int>(enteredWorkers);
            g_spreadNs[b].fetch_add(spreadNs, std::memory_order_relaxed);
            g_spreadCount[b].fetch_add(1, std::memory_order_relaxed);
            uint64_t mx = g_spreadMaxNs[b].load(std::memory_order_relaxed);
            while (spreadNs > mx && !g_spreadMaxNs[b].compare_exchange_weak(mx, spreadNs, std::memory_order_relaxed)) {}
        }

        void RetirePhase(int slot, uint64_t ns) noexcept
        {
            if (!Enabled()) return;
            if (slot < 0 || slot >= kRetireSlots) return;
            g_retireNs[slot].fetch_add(ns, std::memory_order_relaxed);
            g_retireCount[slot].fetch_add(1, std::memory_order_relaxed);
            if (slot == kRetireTotal)
            {
                uint64_t mx = g_retireMaxNs.load(std::memory_order_relaxed);
                while (ns > mx && !g_retireMaxNs.compare_exchange_weak(mx, ns, std::memory_order_relaxed)) {}
                int b = 0;
                if (ns >= 100000) b = 4; else if (ns >= 20000) b = 3; else if (ns >= 5000) b = 2; else if (ns >= 2000) b = 1;
                g_retireBucket[b].fetch_add(1, std::memory_order_relaxed);
                g_retireBucketNs[b].fetch_add(ns, std::memory_order_relaxed);
            }
        }

        void Dump() noexcept
        {
            if (!Enabled()) return;
            const int64_t start = g_startNs.load(std::memory_order_relaxed);
            if (start == 0) return;
            const int64_t now = Now();
            const int64_t wall = now - start;
            const int w = WorkerCount();
            const uint64_t busy = SumBusy();
            const double ratio = (wall > 0)
                ? static_cast<double>(busy) / (static_cast<double>(wall) * w) : 0.0;
            std::printf("[E1] TOTAL t=%.1fs workers=%d busy_ratio=%.4f busy=%.1fms wall=%.1fms\n",
                static_cast<double>(wall) / 1e9, w, ratio,
                static_cast<double>(busy) / 1e6, static_cast<double>(wall) / 1e6);
            std::printf("[E1] main_exec_busy_ms=%.1f windows=%llu (main thread tile execution; NOT in busy_ratio)\n",
                static_cast<double>(g_mainBusyNs.load(std::memory_order_relaxed)) / 1e6,
                (unsigned long long)g_mainWindows.load(std::memory_order_relaxed));
            std::printf("[E1] health: bad_windows=%llu orphan_ends=%llu (0 is ideal)\n",
                (unsigned long long)g_badWindows.load(std::memory_order_relaxed),
                (unsigned long long)g_orphanEnds.load(std::memory_order_relaxed));
            std::printf("[E1] tail/wake EWMA(us): submitToFirstWorker=%.2f workerStartSpread=%.2f lastTileToTopologyDone=%.2f completeWakeToReturn=%.2f\n",
                static_cast<double>(g_submitToFirstWorkerEwmaNs.load(std::memory_order_relaxed)) / 1000.0,
                static_cast<double>(g_workerStartSpreadEwmaNs.load(std::memory_order_relaxed)) / 1000.0,
                static_cast<double>(g_lastTileToTopologyDoneEwmaNs.load(std::memory_order_relaxed)) / 1000.0,
                static_cast<double>(g_completeWakeToReturnEwmaNs.load(std::memory_order_relaxed)) / 1000.0);
            const uint64_t totalWall = g_batchTotalWallNs.load(std::memory_order_relaxed);
            const uint64_t totalBusy = g_batchTotalBusyNs.load(std::memory_order_relaxed);
            std::printf("[E1] batches n=%llu totalWall=%.1fms totalBusy=%.1fms meanConc=%.2f (meanConc must be <= workers)\n",
                (unsigned long long)g_batchTotal.load(std::memory_order_relaxed),
                static_cast<double>(totalWall) / 1e6, static_cast<double>(totalBusy) / 1e6,
                totalWall > 0 ? static_cast<double>(totalBusy) / static_cast<double>(totalWall) : 0.0);
            std::printf("[E1] batch by entered-workers (n / wall_ms / busy_ms / meanConcurrency):");
            for (int i = 0; i < 16; ++i)
            {
                const uint64_t c = g_batchCount[i].load(std::memory_order_relaxed);
                if (!c) continue;
                const uint64_t bw = g_batchWallNs[i].load(std::memory_order_relaxed);
                const uint64_t bb = g_batchBusyNs[i].load(std::memory_order_relaxed);
                std::printf(" w%d:n=%llu,wall=%.1f,busy=%.1f,conc=%.2f", i, (unsigned long long)c,
                    static_cast<double>(bw) / 1e6, static_cast<double>(bb) / 1e6,
                    bw > 0 ? static_cast<double>(bb) / static_cast<double>(bw) : 0.0);
            }
            std::printf("\n");
            std::printf("[E1] batch concurrency histogram (avg busy workers per batch, rounded):");
            for (int i = 0; i < 16; ++i)
            {
                const uint64_t c = g_concHist[i].load(std::memory_order_relaxed);
                if (c) std::printf(" c%d:n=%llu", i, (unsigned long long)c);
            }
            std::printf("\n");
            std::printf("[E1] batch by log2(tiles):");
            for (int i = 0; i < 25; ++i)
            {
                const uint64_t c = g_tileCountBatches[i].load(std::memory_order_relaxed);
                if (c) std::printf(" 2^%d:n=%llu,wall=%.1fms", i, (unsigned long long)c,
                    static_cast<double>(g_tileCountWallNs[i].load(std::memory_order_relaxed)) / 1e6);
            }
            std::printf("\n");
            const uint64_t gapN = g_gapCount.load(std::memory_order_relaxed);
            std::printf("[E1] inter-batch gap n=%llu total=%.1fms mean=%.1fus max=%.1fus\n",
                (unsigned long long)gapN,
                static_cast<double>(g_gapNs.load(std::memory_order_relaxed)) / 1e6,
                gapN ? static_cast<double>(g_gapNs.load(std::memory_order_relaxed)) / static_cast<double>(gapN) / 1000.0 : 0.0,
                static_cast<double>(g_gapMaxNs.load(std::memory_order_relaxed)) / 1000.0);
            std::printf("[E1] steal/dispatch: attempts=%llu success=%llu emptyExits=%llu victimScans=%llu stealCount=%llu hotSpin=%llu parkWake=%llu claimedW=%llu claimedM=%llu\n",
                (unsigned long long)g_stealAttempts.load(std::memory_order_relaxed),
                (unsigned long long)g_stealSuccesses.load(std::memory_order_relaxed),
                (unsigned long long)g_stealEmptyExits.load(std::memory_order_relaxed),
                (unsigned long long)g_victimScans.load(std::memory_order_relaxed),
                (unsigned long long)g_stealCount.load(std::memory_order_relaxed),
                (unsigned long long)g_hotSpinHits.load(std::memory_order_relaxed),
                (unsigned long long)g_parkWakeCount.load(std::memory_order_relaxed),
                (unsigned long long)g_workerClaimedTokens.load(std::memory_order_relaxed),
                (unsigned long long)g_mainClaimedTokens.load(std::memory_order_relaxed));
            // 认领点探针（`ENTJOY_CLAIM_STAT=1`）：认领 fetch_add 的往返周期。
            // 读法：把 mean 与"该几何下同时刻碰同一游标的 worker 数"对照 ——
            //   General（共享 nextTile）应显著高于切片路（每 worker 独占游标）；两者之比就是"弹跳"的量级。
            if (g_claimStatEnabled.load(std::memory_order_relaxed))
            {
                const uint64_t cn = g_claimProbeN.load(std::memory_order_relaxed);
                const uint64_t cc = g_claimProbeCycles.load(std::memory_order_relaxed);
                std::printf("[E1] claim probe: n=%llu total_us=%.1f mean=%.1fcyc (~%.1fns@3.8GHz) max=%llucyc\n",
                    (unsigned long long)cn,
                    static_cast<double>(cc) / 3.8e3,
                    cn ? static_cast<double>(cc) / static_cast<double>(cn) : 0.0,
                    cn ? static_cast<double>(cc) / static_cast<double>(cn) / 3.8 : 0.0,
                    (unsigned long long)g_claimProbeMax.load(std::memory_order_relaxed));
            }
            {
                static const char* kRetireNames[7] = {
                    "cas", "RecordFinalizedTiming", "longBatchBarrier",
                    "RunBatchCleanup", "CompleteState", "RecordTopologyCompletion", "TOTAL_lastTile2topology" };
                std::printf("[E1] retire chain(us/batch):");
                for (int i = 0; i < 7; ++i)
                {
                    const uint64_t n = g_retireCount[i].load(std::memory_order_relaxed);
                    std::printf(" %s=%.2f", kRetireNames[i],
                        n ? static_cast<double>(g_retireNs[i].load(std::memory_order_relaxed))
                            / static_cast<double>(n) / 1000.0 : 0.0);
                }
                std::printf(" (n=%llu max=%.1fus)\n",
                    (unsigned long long)g_retireCount[6].load(std::memory_order_relaxed),
                    static_cast<double>(g_retireMaxNs.load(std::memory_order_relaxed)) / 1000.0);
                std::printf("[E1] retire TOTAL buckets(us): <2:n=%llu(%.0fms) 2-5:n=%llu(%.0fms) 5-20:n=%llu(%.0fms) 20-100:n=%llu(%.0fms) >=100:n=%llu(%.0fms)\n",
                    (unsigned long long)g_retireBucket[0].load(std::memory_order_relaxed), static_cast<double>(g_retireBucketNs[0].load(std::memory_order_relaxed)) / 1e6,
                    (unsigned long long)g_retireBucket[1].load(std::memory_order_relaxed), static_cast<double>(g_retireBucketNs[1].load(std::memory_order_relaxed)) / 1e6,
                    (unsigned long long)g_retireBucket[2].load(std::memory_order_relaxed), static_cast<double>(g_retireBucketNs[2].load(std::memory_order_relaxed)) / 1e6,
                    (unsigned long long)g_retireBucket[3].load(std::memory_order_relaxed), static_cast<double>(g_retireBucketNs[3].load(std::memory_order_relaxed)) / 1e6,
                    (unsigned long long)g_retireBucket[4].load(std::memory_order_relaxed), static_cast<double>(g_retireBucketNs[4].load(std::memory_order_relaxed)) / 1e6);
            }
            std::printf("[E1] worker start spread by entered(us):");
            for (int i = 0; i < 16; ++i)
            {
                const uint64_t n = g_spreadCount[i].load(std::memory_order_relaxed);
                if (n) std::printf(" w%d:mean=%.1f,max=%.1f,n=%llu", i,
                    static_cast<double>(g_spreadNs[i].load(std::memory_order_relaxed)) / static_cast<double>(n) / 1000.0,
                    static_cast<double>(g_spreadMaxNs[i].load(std::memory_order_relaxed)) / 1000.0,
                    (unsigned long long)n);
            }
            std::printf("\n");
            std::printf("[E1] per_worker_busy_ratio=[");
            for (int i = 0; i < w && i < kMaxTrackedWorkers; ++i)
                std::printf("%s%.3f", i ? " " : "",
                    wall > 0 ? static_cast<double>(g_busyNs[i].load(std::memory_order_relaxed)) / static_cast<double>(wall) : 0.0);
            std::printf("]\n");
            std::fflush(stdout);
        }
    }
    // ---------- State lifecycle ----------
    // 无锁 continuation 节点：fn 完整构造后才 CAS 入原子槽（无发布竞态）。
    // CompleteState 摘取后执行并 delete。槽位 ≤1 节点，CAS 只对 nullptr 比较，
    // 无 Treiber 栈的 ABA 问题（不会拿陈旧节点指针做比较）。
    struct ContinuationNode {
        std::function<void()> fn;
        ContinuationNode* next{ nullptr };
    };

    // 执行并释放一条 continuation 链（含单个节点）；异常吞掉。
    static void RunContinuationChain(ContinuationNode* head) noexcept
    {
        while (head)
        {
            ContinuationNode* next = head->next;
            if (head->fn) { try { head->fn(); } catch (...) {} }
            delete head;
            head = next;
        }
    }

    // 兜底取回 state 上可能残留的 continuation（正常路径 CompleteState 已摘尽；
    // 仅供 RecycleState 防泄漏）。
    static void DrainContinuationSlot(HandleState* state) noexcept
    {
        if (auto* leftover = state->continuationSlot.exchange(nullptr, std::memory_order_acq_rel))
            RunContinuationChain(leftover);
    }

    // 线程槽：诊断计数按线程分槽（判定"创建"与"回收"是否落在同一批线程上）。
    static uint32_t StateThreadSlot() noexcept
    {
        thread_local const uint32_t slot = static_cast<uint32_t>(
            std::hash<std::thread::id>{}(std::this_thread::get_id()) % kStateThreadSlots);
        return slot;
    }

    void RecycleState(HandleState* state) noexcept
    {
        if (!state) return;
        // 回收即失去身份：迟到的释放/退还会在 liveTag 上被识别。
        state->liveTag.store(0, std::memory_order_release);
        DetachHandleSlot(state);
        if (!state->ownsBlock)
        {
            g_liveHandleStates.fetch_sub(1, std::memory_order_relaxed);
            // 下面三个计数都是纯诊断 RMW（只被 GetStatsSnapshot 读取），由 StatsEnabled() 统一 gate。
            if (StatsEnabled())
            {
                g_stateRecycled.fetch_add(1, std::memory_order_relaxed);
                g_stateRecycleByThread[StateThreadSlot()].fetch_add(1, std::memory_order_relaxed);
                if (WorkerIndexManager::GetCurrentIndex() >= 0)
                    g_stateRecycledOnWorker.fetch_add(1, std::memory_order_relaxed);
            }
        }
        // 释放依赖链持有引用（依赖 state 可能仍被自身 batch 持有，不会悬垂）。
        if (state->dependency)
        {
            auto* dep = state->dependency;
            state->dependency = nullptr;
            ReleaseState(dep);
        }
        for (auto* dep : state->dependencies)
            ReleaseState(dep);
        state->dependencies.clear();
        DrainContinuationSlot(state);
        state->hasExtraContinuations.store(false, std::memory_order_relaxed);
        if (auto* data = state->FindCold()) data->continuations.clear();
        // 仅当确有异常被记录过才取 exceptionMutex（每 job 回收一次的无谓加锁）。
        // 安全：RecycleState 只在 refCount 归零（ReleaseState 的 acq_rel fetch_sub 返回 1）时
        // 被调用，而记录方必须持有引用才能写 batchExceptionPtr ⇒ 其 release 与本次 acquire 同步，
        // hasException 不可能读到陈旧 false。
        if (state->hasException.load(std::memory_order_acquire))
        {
            std::lock_guard<std::mutex> lock(state->GetCold().exceptionMutex);
            state->GetCold().batchExceptionPtr = nullptr;
            pendingStateExceptions.fetch_sub(1, std::memory_order_relaxed);
        }
        state->hasException.store(false, std::memory_order_relaxed);
        if (state->ownsBlock)
        {
            const uint32_t bytes = state->blockBytes;
            void* base = state->blockBase ? state->blockBase : static_cast<void*>(state);
            g_liveHandleStates.fetch_sub(1, std::memory_order_relaxed);
            state->~HandleState();
            JobSystem::ContextMemory::Return(base, static_cast<int>(bytes));
            return;
        }
        state->diagnosticBatchId.store(0, std::memory_order_relaxed);
        state->completed.store(false, std::memory_order_relaxed);
        state->backendRetired.store(true, std::memory_order_relaxed);
        state->refCount.store(1, std::memory_order_relaxed);
        // Handles released after Shutdown cannot be reused by a later scheduler
        // generation. Destroy them directly instead of repopulating the pool
        // after Shutdown has already drained it.
        if (g_shuttingDown.load(std::memory_order_acquire))
        {
            delete state;
            return;
        }
        // 先入 per-thread 缓存；满额时一次性迁移共享池（一次锁 / 64 次回收）。
        // 进 TLS 缓存的条件 = "创建者 或 worker 线程"：worker 是回收热路径的主角
        //（每个 job 的 ReleaseState 都发生在 worker 上），但它们几乎从不调用 CreateState。
        // 不无条件放宽的理由：.NET 终结器线程 / 渲染线程等长期存活且从不创建 state 的线程
        // 若也进 TLS 缓存，被回收的 state 会永久堆在它们的缓存里，调度线程永远命中不到
        // → CreateState 退回每次 new。
        if (!t_stateCreator && WorkerIndexManager::GetCurrentIndex() < 0)
        {
            std::lock_guard<std::mutex> lock(g_statePoolMutex);
            if (g_statePool.size() < kMaxPooledStates)
                g_statePool.push_back(state);
            else
                delete state;
            return;
        }

        if (t_stateCache.entries.size() < (t_stateCreator ? kStateCacheCap : kStateCacheCapNonCreator))
        {
            t_stateCache.entries.push_back(state);
            return;
        }
        FlushStateCacheToSharedPool();
        t_stateCache.entries.push_back(state);
    }

    // 句柄 = (epoch << 24) | (slotIndex + 1)：低 24 位槽位、高 40 位代次；0 永不出现，
    // 因此空的 void* 仍然表示"无句柄"，而任何非空句柄都必须经过代次校验才能变成 state。
    static constexpr uint32_t kHandleSlotBits = 24;
    static constexpr uint32_t kHandleSlotMask = (1u << kHandleSlotBits) - 1u;
    static constexpr uint32_t kHandlePageBits = 12;
    static constexpr uint32_t kHandlePageSlots = 1u << kHandlePageBits;
    static constexpr uint32_t kHandleMaxPages = (kHandleSlotMask + 1u) >> kHandlePageBits;
    static constexpr uint64_t kHandleEpochMax = (1ull << (64 - kHandleSlotBits)) - 1ull;

    struct HandleSlot
    {
        std::atomic<uint64_t> generation{ 2 };   // 偶数 = 可解析（epoch = generation >> 1），奇数 = 回收中
        std::atomic<HandleState*> state{ nullptr };
        std::atomic_flag lock = ATOMIC_FLAG_INIT;
    };

    struct HandleSlotGuard
    {
        explicit HandleSlotGuard(HandleSlot* slot) noexcept : _slot(slot)
        {
            while (_slot->lock.test_and_set(std::memory_order_acquire)) {}
        }
        ~HandleSlotGuard() noexcept { _slot->lock.clear(std::memory_order_release); }
        HandleSlotGuard(const HandleSlotGuard&) = delete;
        HandleSlotGuard& operator=(const HandleSlotGuard&) = delete;
        HandleSlot* _slot;
    };

    static std::atomic<HandleSlot*> g_handlePages[kHandleMaxPages];
    static std::atomic<uint32_t> g_handlePageCount{ 0 };
    // 陈旧句柄的可观测计数：解析失败、释放陈旧句柄、代次耗尽退役的槽位。
    static std::atomic<uint64_t> g_handleStaleResolve{ 0 };
    static std::atomic<uint64_t> g_handleStaleRelease{ 0 };
    static std::atomic<uint64_t> g_handleSlotRetired{ 0 };

    void ResetHandleGenCountersForTests() noexcept
    {
        g_handleStaleResolve.store(0, std::memory_order_relaxed);
        g_handleStaleRelease.store(0, std::memory_order_relaxed);
        g_handleSlotRetired.store(0, std::memory_order_relaxed);
    }

    void NoteStaleHandleRelease() noexcept
    {
        g_handleStaleRelease.fetch_add(1, std::memory_order_relaxed);
    }

    void GetHandleGenCounters(uint64_t* out, int count) noexcept
    {
        if (!out || count < 3) return;
        out[0] = g_handleStaleResolve.load(std::memory_order_relaxed);
        out[1] = g_handleStaleRelease.load(std::memory_order_relaxed);
        out[2] = g_handleSlotRetired.load(std::memory_order_relaxed);
    }

    static std::mutex g_handleMutex;                  // 只保护槽位表：与状态池的锁分开，避免与回收路径互锁
    static std::vector<uint32_t> g_handleFreeSlots;   // 受 g_handleMutex 保护
#ifdef ENTJOY_TESTING
    bool g_failHandleSlotBindForTests = false;
#endif

    static HandleSlot* HandleSlotAt(uint32_t index) noexcept
    {
        return g_handlePages[index >> kHandlePageBits].load(std::memory_order_acquire)
             + (index & (kHandlePageSlots - 1u));
    }

    // 追加一页并把槽位灌进空闲链；只在持有 g_handleMutex 时调用。
    static bool GrowHandlePagesLocked() noexcept
    {
        const uint32_t page = g_handlePageCount.load(std::memory_order_acquire);
        if (page >= kHandleMaxPages) return false;
        HandleSlot* slots = new (std::nothrow) HandleSlot[kHandlePageSlots];
        if (!slots) return false;
        g_handlePages[page].store(slots, std::memory_order_release);
        g_handlePageCount.store(page + 1, std::memory_order_release);
        const uint32_t first = page << kHandlePageBits;
        for (uint32_t i = 0; i < kHandlePageSlots; ++i) g_handleFreeSlots.push_back(first + i);
        return true;
    }

    // 槽位空闲链走 TLS 缓存：绑槽/解绑在创建与回收的热路径上，每次拿全局锁会成为新的争用点。
    // 缓存上限与状态池同量级；线程退出时必须把缓存归还共享空闲链，否则槽位容量永久泄漏。
    static constexpr size_t kHandleSlotCacheCap = 32;
    struct HandleSlotCache
    {
        std::vector<uint32_t> entries;
        ~HandleSlotCache() noexcept
        {
            if (entries.empty()) return;
            try
            {
                std::lock_guard<std::mutex> lock(g_handleMutex);
                for (uint32_t index : entries) g_handleFreeSlots.push_back(index);
            }
            catch (...) { /* 进程退出/内存不足：槽位只增不减，宁可少回收也不越过 ABI */ }
            entries.clear();
        }
    };
    thread_local HandleSlotCache t_handleSlotCache;

    static uint32_t PopHandleSlotSlow() noexcept
    {
        try
        {
            std::lock_guard<std::mutex> lock(g_handleMutex);
            if (g_handleFreeSlots.empty() && !GrowHandlePagesLocked()) return 0xFFFFFFFFu;
            const uint32_t index = g_handleFreeSlots.back();
            g_handleFreeSlots.pop_back();
            return index;
        }
        catch (...) { return 0xFFFFFFFFu; }
    }

    static uint32_t PopHandleSlot() noexcept
    {
        if (t_handleSlotCache.entries.empty()) return PopHandleSlotSlow();
        const uint32_t index = t_handleSlotCache.entries.back();
        t_handleSlotCache.entries.pop_back();
        return index;
    }

    static void PushHandleSlot(uint32_t index) noexcept
    {
        if (t_handleSlotCache.entries.size() < kHandleSlotCacheCap)
        {
            try { t_handleSlotCache.entries.push_back(index); return; }
            catch (...) { }
        }
        try
        {
            std::lock_guard<std::mutex> lock(g_handleMutex);
            g_handleFreeSlots.push_back(index);
        }
        catch (...) { /* 归还失败就让该槽退役：宁可用新槽，也不复用旧代次 */ }
    }

    bool BindHandleSlot(HandleState* state) noexcept
    {
#ifdef ENTJOY_TESTING
        if (g_failHandleSlotBindForTests) return false;
#endif
        const uint32_t index = PopHandleSlot();
        if (index == 0xFFFFFFFFu) return false;
        HandleSlot* slot = HandleSlotAt(index);
        HandleSlotGuard guard(slot);
        const uint64_t epoch = slot->generation.load(std::memory_order_relaxed) >> 1;
        state->slotIndex = index;
        state->handleValue = (epoch << kHandleSlotBits) | (static_cast<uint64_t>(index) + 1u);
        slot->state.store(state, std::memory_order_release);
        return true;
    }

    void DetachHandleSlot(HandleState* state) noexcept
    {
        const uint32_t index = state->slotIndex;
        if (index == 0xFFFFFFFFu)
        {
            state->handleValue = 0;
            return;
        }
        HandleSlot* slot = HandleSlotAt(index);
        bool retired = false;
        {
            HandleSlotGuard guard(slot);
            // slotIndex/handleValue 的读侧（ResolveHandle/ResolveHandleAndAcquire）都在槽锁内，
            // 清零必须同锁，否则非原子 handleValue 会与并行解析构成数据竞争。
            state->slotIndex = 0xFFFFFFFFu;
            state->handleValue = 0;
            slot->state.store(nullptr, std::memory_order_release);
            const uint64_t next = slot->generation.load(std::memory_order_relaxed) + 2;
            if ((next >> 1) >= kHandleEpochMax)
                retired = true;
            else
                slot->generation.store(next, std::memory_order_release);
        }
        if (retired)
        {
            g_handleSlotRetired.fetch_add(1, std::memory_order_relaxed);
            return;   // 墓碑：该槽不再回到空闲链
        }
        PushHandleSlot(index);
    }

    void* EncodeHandle(HandleState* state) noexcept
    {
        return state ? reinterpret_cast<void*>(static_cast<uintptr_t>(state->handleValue)) : nullptr;
    }

    static constexpr uint32_t kHandleLiveTag = 0x4A4F5945u;

    // 在槽锁内验证身份并在锁内取得引用：解析与 AcquireState 之间不能被回收窗口插入。
    // refCount==0 的 state 可能已进入 RecycleState（尚未拿到槽锁），CAS 会拒绝复活它。
    static bool TryAcquireStateNoZero(HandleState* state) noexcept
    {
        uint32_t rc = state->refCount.load(std::memory_order_relaxed);
        while (rc != 0 && rc != 0xFFFFFFFFu)
        {
            if (state->refCount.compare_exchange_weak(rc, rc + 1,
                    std::memory_order_acq_rel, std::memory_order_relaxed))
                return true;
        }
        return false;
    }

    static HandleState* ResolveHandleLocked(void* raw, bool acquire) noexcept
    {
        if (!raw) return nullptr;
        const uint64_t value = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(raw));
        const uint32_t encoded = static_cast<uint32_t>(value & kHandleSlotMask);
        const uint32_t index = encoded - 1u;
        const uint32_t pages = g_handlePageCount.load(std::memory_order_acquire);
        const uint64_t epoch = value >> kHandleSlotBits;
        if (encoded != 0 && index < (pages << kHandlePageBits))
        {
            HandleSlot* slot = HandleSlotAt(index);
            HandleSlotGuard guard(slot);
            if ((slot->generation.load(std::memory_order_relaxed) >> 1) == epoch)
            {
                HandleState* state = slot->state.load(std::memory_order_relaxed);
                if (state && state->handleValue == value)
                {
                    if (!acquire) return state;
                    if (state->liveTag.load(std::memory_order_acquire) == kHandleLiveTag &&
                        TryAcquireStateNoZero(state))
                        return state;
                }
            }
        }
        g_handleStaleResolve.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }

    // 解析 ABI 句柄：槽位与代次都对上才返回 state，否则返回 nullptr（陈旧/伪造/越界）。
    // 不取得引用，仅供诊断/测试等调用方持有其他保活证据时使用。
    HandleState* ResolveHandle(void* raw) noexcept
    {
        return ResolveHandleLocked(raw, false);
    }

    // 解析句柄并转移一个 state 引用给调用方（ReleaseState 释放）；旧式 ResolveHandle+AcquireState
    // 之间若发生最后一次释放，会拿到已回收 state。所有 C ABI 句柄操作都必须走本入口。
    HandleState* ResolveHandleAndAcquire(void* raw) noexcept
    {
        return ResolveHandleLocked(raw, true);
    }
    HandleState* CreateStateInlinePooled(size_t payloadBytes, void** outPayload)
    {
        if (outPayload) *outPayload = nullptr;
        const size_t bytes = sizeof(HandleState) + payloadBytes;
        // 池只保 16 字节对齐，而 HandleState 要求 64：多租一行再向上对齐，原始指针留作归还。
        void* raw = JobSystem::ContextMemory::Rent(static_cast<int>(bytes + 64));
        if (!raw) throw std::bad_alloc();
        const uintptr_t aligned = (reinterpret_cast<uintptr_t>(raw) + 63u) & ~static_cast<uintptr_t>(63u);
        void* block = reinterpret_cast<void*>(aligned);
        auto* state = new (block) HandleState(false);
        state->ownsBlock = true;
        state->blockBase = raw;
        state->blockBytes = static_cast<uint32_t>(bytes + 64);
        state->liveTag.store(kHandleLiveTag, std::memory_order_release);
        if (!BindHandleSlot(state))
        {
            // 槽位耗尽：在 state 暴露给调度/句柄前失败，避免"已提交却返回空句柄"。
            state->liveTag.store(0, std::memory_order_relaxed);
            state->~HandleState();
            JobSystem::ContextMemory::Return(raw, static_cast<int>(bytes + 64));
            throw std::bad_alloc();
        }
        g_liveHandleStates.fetch_add(1, std::memory_order_relaxed);
        if (outPayload) *outPayload = (void*)(reinterpret_cast<unsigned char*>(state) + sizeof(HandleState));
        return state;
    }

    HandleState* CreateState(bool completed)
    {
        t_stateCreator = true;
        // 一次 relaxed 载入，旁路本函数内全部 4 个纯诊断 RMW（池命中/补池/新分配/线程槽）。
        const bool stats = StatsEnabled();
        if (stats)
            g_stateCreateByThread[StateThreadSlot()].fetch_add(1, std::memory_order_relaxed);
        HandleState* state = nullptr;
        if (!t_stateCache.entries.empty())
        {
            state = t_stateCache.entries.back();
            t_stateCache.entries.pop_back();
            if (stats)
                g_statePoolHit.fetch_add(1, std::memory_order_relaxed);
        }
        else
        {
            // 从共享池批量补满线程缓存（一次锁 / 64 次创建），池空则 new。
            std::lock_guard<std::mutex> lock(g_statePoolMutex);
            const size_t available = std::min(g_statePool.size(), kStateCacheCap);
            if (available > 0)
            {
                state = g_statePool.back();
                g_statePool.pop_back();
                for (size_t i = 1; i < available; ++i)
                {
                    t_stateCache.entries.push_back(g_statePool.back());
                    g_statePool.pop_back();
                }
                if (stats)
                    g_statePoolRefill.fetch_add(1, std::memory_order_relaxed);
            }
            else
            {
                if (stats)
                    g_statePoolNew.fetch_add(1, std::memory_order_relaxed);
            }
        }
        if (!state) state = new HandleState(completed);
        state->directWithoutDependency = false;
        state->refCount.store(1, std::memory_order_relaxed);
        state->completed.store(completed, std::memory_order_relaxed);
        state->backendRetired.store(true, std::memory_order_relaxed);
        state->diagnosticBatchId.store(0, std::memory_order_relaxed);
        state->continuationSlot.store(nullptr, std::memory_order_relaxed);
        state->hasExtraContinuations.store(false, std::memory_order_relaxed);
        if (auto* data = state->FindCold()) data->continuations.clear();
        state->hasException.store(false, std::memory_order_relaxed);
        state->dependency = nullptr;
        state->dependencies.clear();
        state->liveTag.store(kHandleLiveTag, std::memory_order_release);
        if (!BindHandleSlot(state))
        {
            state->liveTag.store(0, std::memory_order_relaxed);
            delete state;
            throw std::bad_alloc();
        }
        g_liveHandleStates.fetch_add(1, std::memory_order_relaxed);
        return state;
    }

    // 把依赖 state 挂到被依赖 state 上并持引用，保证传递协助链不会悬垂。
    // 释放点在 RecycleState（refcount 归零时）。仅在依赖未完成（需要等）时调用。
    void RetainDependency(HandleState* state, HandleState* dep) noexcept
    {
        if (!state || !dep) return;
        AcquireState(dep);
        state->dependency = dep;
    }

    void AcquireState(HandleState* state) noexcept
    {
        if (state) state->refCount.fetch_add(1, std::memory_order_relaxed);
    }

    // RecycleState 释放依赖时会再次进入 ReleaseState。用线程本地显式栈接管这条
    // 引用释放链，避免深层组合依赖按 C++ 调用栈递归回收。
    thread_local std::vector<HandleState*> g_releaseWork;
    thread_local bool g_drainingReleaseWork = false;

    static void ReleaseStateOne(HandleState* state) noexcept
    {
        if (!state) return;
        if (state->liveTag.load(std::memory_order_acquire) != kHandleLiveTag)
            return;

        const uint32_t previous = state->refCount.fetch_sub(1, std::memory_order_acq_rel);
        if (previous == 1)
        {
            RecycleState(state);
        }
        else if (previous == 0)
        {
            // 重复释放（C ABI 没有句柄校验）：下溢会把同一 state 二次入池/二次回收并破坏堆。
            // 这里回填计数并忽略这一次释放——宁可泄漏一个 state，也不要堆损坏。
            state->refCount.fetch_add(1, std::memory_order_acq_rel);
        }
    }

    void ReleaseState(HandleState* state) noexcept
    {
        if (!state) return;
        if (g_drainingReleaseWork)
        {
            try { g_releaseWork.push_back(state); }
            catch (...) { ReleaseStateOne(state); }
            return;
        }

        g_drainingReleaseWork = true;
        try
        {
            g_releaseWork.push_back(state);
        }
        catch (...)
        {
            // 初始入队失败时退回直接释放。正常回收过程中新增的依赖由上面的
            // 嵌套入口继续入队，且其分配失败路径已经在入口内处理。
            g_drainingReleaseWork = false;
            ReleaseStateOne(state);
            return;
        }
        while (!g_releaseWork.empty())
        {
            auto* current = g_releaseWork.back();
            g_releaseWork.pop_back();
            ReleaseStateOne(current);
        }
        g_drainingReleaseWork = false;
    }

    void RecordStateException(HandleState* state, std::exception_ptr exception) noexcept
    {
        if (!state || !exception) return;
        try
        {
            std::lock_guard<std::mutex> lock(state->GetCold().exceptionMutex);
            if (!state->GetCold().batchExceptionPtr)
            {
                state->GetCold().batchExceptionPtr = std::move(exception);
                pendingStateExceptions.fetch_add(1, std::memory_order_relaxed);
                // release 发布"有异常"标志，供 RecycleState 无锁跳过 exceptionMutex。
                state->hasException.store(true, std::memory_order_release);
            }
        }
        catch (...)
        {
            // Exception recording is best effort if allocation/locking itself
            // fails.  The worker must still reach its completion protocol.
        }
    }

    std::exception_ptr TakeStateException(HandleState* state) noexcept
    {
        if (!state || !state->hasException.load(std::memory_order_acquire)) return {};
        try
        {
            std::lock_guard<std::mutex> lock(state->GetCold().exceptionMutex);
            auto exception = state->GetCold().batchExceptionPtr;
            state->GetCold().batchExceptionPtr = nullptr;
            if (exception) pendingStateExceptions.fetch_sub(1, std::memory_order_relaxed);
            state->hasException.store(false, std::memory_order_release);
            return exception;
        }
        catch (...)
        {
            return {};
        }
    }

    bool HasPendingStateExceptions() noexcept
    {
        return pendingStateExceptions.load(std::memory_order_relaxed) != 0;
    }

    std::mutex g_longBatchBarrierMutex;
    std::vector<HandleState*> g_longBatchBarriers;
    std::atomic<uint32_t> g_longBatchBarrierCount{ 0 };
    thread_local HandleState* g_completingBatchState = nullptr;

    void RegisterLongBatchBarrier(HandleState* state) noexcept
    {
        if (!state || state->backendRetired.load(std::memory_order_acquire))
            return;
        AcquireState(state);
        try
        {
            std::lock_guard<std::mutex> lock(g_longBatchBarrierMutex);
            g_longBatchBarriers.push_back(state);
            // 与列表在同一把锁内同增，保证 count==0 ⇒ 列表必空（保守真值）。
            g_longBatchBarrierCount.fetch_add(1, std::memory_order_release);
        }
        catch (...)
        {
            // 入列失败（分配异常）时平衡上面的 AcquireState，避免引用泄漏。
            ReleaseState(state);
        }
    }

    static void WaitBackendRetired(HandleState* state) noexcept;   // 定义见 Complete 段（含兜底唤醒看门狗）

    void ConsumeLongBatchBarriers() noexcept
    {
        // worker 或正在执行 job 的线程绝不能在此同步等另一个长批退役：
        // barrier 批的剩余令牌可能就在本 worker 的 deque 里（或所有 worker 都在嵌套调度中），
        // 等待会把执行资源本身占住。延后给主线程/非执行路径（Schedule/Complete 之外的下一次
        // Schedule、GetStats、Shutdown）消费；barrier 状态由 RegisterLongBatchBarrier 持引用保活。
        if (ChaseLevScheduler_IsWorkerThread() || IsExecutingJob())
            return;
        // 无锁短路：长批 barrier 是罕见事件（批墙钟 > 800 µs 才登记），而本函数在每次
        // Schedule/Complete 上都被调用。stale-0 最多让已登记的 barrier 延后到下一次
        // Flush/Shutdown 消费（等价于"没有下一次提交就不消费"），不产生泄漏也不阻塞退役。
        if (g_longBatchBarrierCount.load(std::memory_order_acquire) == 0)
            return;

        std::vector<HandleState*> barriers;
        std::vector<HandleState*> deferred;
        {
            std::lock_guard<std::mutex> lock(g_longBatchBarrierMutex);
            barriers.swap(g_longBatchBarriers);
            // 与 swap 同锁：并发登记者的 fetch_add 要么在本行之前（列表已含它）要么在其之后，
            // 两种情况 count 都等于列表实际长度，不会丢计数。
            g_longBatchBarrierCount.fetch_sub(
                static_cast<uint32_t>(barriers.size()), std::memory_order_release);
        }
        for (auto* state : barriers)
        {
            if (state == g_completingBatchState)
            {
                deferred.push_back(state);
                continue;
            }
            WaitBackendRetired(state);   // defer 窗口补广播 + 等待退役
            ReleaseState(state);
        }
        if (!deferred.empty())
        {
            std::lock_guard<std::mutex> lock(g_longBatchBarrierMutex);
            g_longBatchBarriers.insert(
                g_longBatchBarriers.end(), deferred.begin(), deferred.end());
            g_longBatchBarrierCount.fetch_add(
                static_cast<uint32_t>(deferred.size()), std::memory_order_release);
        }
    }

    // 排空 extras 向量（调用方不得持 mtx）。CompleteState 与 AddContinuationOrRunNow
    // 的"发布后补排空"共用：两侧都在同一把锁内摘取，谁摘到谁执行 ⇒ 每条恰执行一次。
    static void DrainExtraContinuations(HandleState* state)
    {
        std::vector<std::function<void()>> extra;
        {
            std::lock_guard<std::mutex> lock(state->GetCold().mtx);
            if (state->hasExtraContinuations.exchange(false, std::memory_order_relaxed))
                extra.swap(state->GetCold().continuations);
        }
        for (auto& cont : extra)
            if (cont) { try { cont(); } catch (...) {} }
    }

    void CompleteState(HandleState* state)
    {
        if (!state) return;
        if (state->completed.exchange(true, std::memory_order_seq_cst)) return;

        // 无锁快路径：原子摘取 continuation 槽（≤1 节点）。completed 先置位再摘取，
        // 保证 AddContinuationOrRunNow 的 G2 重检能看到本摘取已发生或未发生。
        ContinuationNode* node = state->continuationSlot.load(std::memory_order_acquire);
        if (node) node = state->continuationSlot.exchange(nullptr, std::memory_order_acq_rel);
        state->NotifyBlockedWaiters();
        if (node) RunContinuationChain(node);

        // 多 continuation（同 handle 扇出）溢出到 mtx + vector。hasExtra 原子跳过空
        // 路径，使单 continuation 的常见完成路径零 mutex。这里只是快路径提示：
        // 本函数读标记与登记方判 completed 互不排序，漏排空由登记方的发布后回查兜住。
        if (state->hasExtraContinuations.load(std::memory_order_seq_cst))
            DrainExtraContinuations(state);
    }

    void AddContinuationOrRunNow(HandleState* state, std::function<void()> continuation)
    {
        if (!state || state->completed.load(std::memory_order_acquire))
        {
            if (continuation) continuation();
            return;
        }
        // 无锁快路径：单 continuation 直接 CAS 入原子槽。fn 先完整 move 进节点再发布，
        // 无数据竞态；CAS 失败时 move 回调用方走慢路径。
        auto* node = new ContinuationNode{ {}, nullptr };
        node->fn.swap(continuation);
        ContinuationNode* expected = nullptr;
        if (state->continuationSlot.compare_exchange_strong(
            expected, node, std::memory_order_acq_rel, std::memory_order_relaxed))
        {
            // 发布后已完成：Completer 可能已摘取本节点（正常执行），也可能漏掉
            // （摘取早于本 CAS）——此时自己取回并执行，保证每节点恰执行一次。
            if (state->completed.load(std::memory_order_acquire))
            {
                if (auto* mine = state->continuationSlot.exchange(nullptr, std::memory_order_acq_rel))
                    RunContinuationChain(mine);
            }
            return;
        }
        continuation.swap(node->fn);
        delete node;

        // 慢路径：槽已占（第 2+ 个 continuation）。mtx 内判 completed，完成后不再入列。
        std::function<void()> toRun;
        {
            std::lock_guard<std::mutex> lock(state->GetCold().mtx);
            if (state->completed.load(std::memory_order_acquire)) toRun = std::move(continuation);
            else
            {
                state->GetCold().continuations.emplace_back(std::move(continuation));
                // 入列与置标记同处锁内：Completer 在同一把锁里收发该标记，不会漏检。
                state->hasExtraContinuations.store(true, std::memory_order_seq_cst);
            }
        }
        if (toRun) { toRun(); return; }
        // 发布后回查 completed：完成方若已置位，本函数补排空（与它共用同一把锁摘取，
        // 谁摘到谁执行 ⇒ 每条恰一次）；若未置位，完成方随后的标记读取必看到本次置位并由它排空。
        // 两侧都读到"否"要求读写全序成环，seq_cst 下不可能。
        if (state->completed.load(std::memory_order_seq_cst))
            DrainExtraContinuations(state);
    }

    struct BackendAsyncContext
    {
        std::function<void()> work;
        HandleState* state{ nullptr };
    };

    // ============================================================
    // BackendAsyncContext 池化（两级池：线程本地缓存 + 共享池兜底）
    //
    // 必要性：对象在提交线程（多为 main）获取、由执行完成该 job 的 worker 释放 ⇒
    // 只有让 worker 释放的实例经共享池回流，提交线程的 acquire 才可能命中。
    // 线程退出时 TLS 缓存整体交还共享池（worker 在 Shutdown 的 Stop()/join 期间退出，
    // 此后 ClearAsyncContextPool 统一删除）。
    // 语义不变：work/state 每次 acquire 时覆盖赋值（复用 std::function 对象本身），
    // cleanup 回调与异常捕获路径完全未改。
    // ============================================================
    std::mutex g_asyncCtxPoolMutex;
    std::vector<BackendAsyncContext*> g_asyncCtxPool;
    constexpr size_t kAsyncCtxCacheCap = 16;
    constexpr size_t kMaxPooledAsyncCtx = 256;

    struct ThreadAsyncCtxCache
    {
        std::vector<BackendAsyncContext*> entries;
        ~ThreadAsyncCtxCache()
        {
            if (entries.empty()) return;
            std::lock_guard<std::mutex> lock(g_asyncCtxPoolMutex);
            for (auto* p : entries)
            {
                if (g_asyncCtxPool.size() < kMaxPooledAsyncCtx) g_asyncCtxPool.push_back(p);
                else delete p;
            }
            entries.clear();
        }
    };
    thread_local ThreadAsyncCtxCache t_asyncCtxCache;

    static void SpillAsyncCtxCacheToSharedPool()
    {
        if (t_asyncCtxCache.entries.empty()) return;
        std::lock_guard<std::mutex> lock(g_asyncCtxPoolMutex);
        for (auto* p : t_asyncCtxCache.entries)
        {
            if (g_asyncCtxPool.size() < kMaxPooledAsyncCtx) g_asyncCtxPool.push_back(p);
            else delete p;
        }
        t_asyncCtxCache.entries.clear();
    }

    // Shutdown 路径：主线程缓存先交还共享池，再清空共享池（与 BatchContext/BatchStorage 同序）。
    void FlushAsyncContextCacheToSharedPool()
    {
        SpillAsyncCtxCacheToSharedPool();
    }

    void ClearAsyncContextPool() noexcept
    {
        std::vector<BackendAsyncContext*> idle;
        try
        {
            std::lock_guard<std::mutex> lock(g_asyncCtxPoolMutex);
            idle.swap(g_asyncCtxPool);
        }
        catch (...) { return; }
        for (auto* p : idle) delete p;
    }

    static BackendAsyncContext* AcquireAsyncContext()
    {
        BackendAsyncContext* ctx = nullptr;
        if (!t_asyncCtxCache.entries.empty())
        {
            ctx = t_asyncCtxCache.entries.back();
            t_asyncCtxCache.entries.pop_back();
            return ctx;
        }
        {
            std::lock_guard<std::mutex> lock(g_asyncCtxPoolMutex);
            if (!g_asyncCtxPool.empty())
            {
                ctx = g_asyncCtxPool.back();
                g_asyncCtxPool.pop_back();
                // 一次性补满线程缓存（一次锁 / 最多 kAsyncCtxCacheCap 次获取）
                for (size_t i = 1; i < kAsyncCtxCacheCap && !g_asyncCtxPool.empty(); ++i)
                {
                    t_asyncCtxCache.entries.push_back(g_asyncCtxPool.back());
                    g_asyncCtxPool.pop_back();
                }
                return ctx;
            }
        }
        return new BackendAsyncContext{};
    }

    static void ReleaseAsyncContext(BackendAsyncContext* ctx) noexcept
    {
        if (!ctx) return;
        // 释放捕获（含 C# 侧闭包）并清 state，避免复用对象把上一次 job 的引用带过去。
        ctx->work = nullptr;
        ctx->state = nullptr;
        try
        {
            if (t_asyncCtxCache.entries.size() < kAsyncCtxCacheCap)
            {
                t_asyncCtxCache.entries.push_back(ctx);
                return;
            }
            SpillAsyncCtxCacheToSharedPool();
            t_asyncCtxCache.entries.push_back(ctx);
        }
        catch (...)
        {
            delete ctx;   // 池化失败绝不吞掉实例（否则内存泄漏）
        }
    }

    static void RunBackendAsync(void* raw) noexcept
    {
        auto* context = static_cast<BackendAsyncContext*>(raw);
        try
        {
            context->work();
        }
        catch (...)
        {
            // 正常路径由操作自身收尾完成；此为意外异常的兜底边界：保持句柄终结状态
            // 并释放在飞引用，避免 Complete() 永久阻塞。
            if (context->state)
            {
                RecordStateException(context->state, std::current_exception());
                try { CompleteState(context->state); } catch (...) {}
            }
        }
        if (context->state)
            ReleaseState(context->state);
    }

    static void CompleteBackendAsync(void* raw) noexcept
    {
        // 交还池复用（见上方 BackendAsyncContext 池化注释）。
        ReleaseAsyncContext(static_cast<BackendAsyncContext*>(raw));
    }

    bool SubmitBackendAsync(
        std::function<void()> work,
        HandleState* state,
        void (*failureCleanup)(void*),
        void* failureContext) noexcept
    {
        BackendAsyncContext* context = nullptr;
        try
        {
            auto scheduler = LoadChaseLevScheduler();
            if (!scheduler || !scheduler->IsRunning())
            {
                // 关停竞态：gate 读到「开」、提交时后端已停 ⇒ 取消（不记异常）。调用时后端本就
                // 停着则是可观测的拒绝，仍按异常上报。
                if (g_shuttingDown.load(std::memory_order_acquire))
                    return CancelSubmittedState(state, failureCleanup, failureContext);
                throw std::runtime_error("JobSystem backend is not running");
            }

            context = AcquireAsyncContext();
            if (!context)
                throw std::bad_alloc();
            context->state = state;
            context->work = std::move(work);
            // 统一走 Chase-Lev SubmitWork：worker 异步执行，不阻塞调用线程。
            // SubmitWork 内部 PushTaskBackoff 有限退避，injector 满时短暂自旋。
            if (!scheduler->SubmitWork(
                    &RunBackendAsync, context, &CompleteBackendAsync))
            {
                CompleteBackendAsync(context);
                context = nullptr;
                if (g_shuttingDown.load(std::memory_order_acquire))
                    return CancelSubmittedState(state, failureCleanup, failureContext);
                throw std::runtime_error("JobSystem backend rejected asynchronous work");
            }
            // Ownership of context and the acquired state reference now belongs
            // to the queued RangeTask/RunBackendAsync wrapper.
            return true;
        }
        catch (...)
        {
            if (context)
                CompleteBackendAsync(context);
            if (state)
            {
                // 调用方在进入前已取得在飞引用，所有失败路径必须消费；清理先于发布
                // 完成执行，调用方不会观察到句柄已终结而 context 仍存活。
                RecordStateException(state, std::current_exception());
                if (failureCleanup)
                {
                    try
                    {
                        failureCleanup(failureContext);
                    }
                    catch (...)
                    {
                        RecordStateException(state, std::current_exception());
                    }
                }
                try { CompleteState(state); }
                catch (...) { RecordStateException(state, std::current_exception()); }
                ReleaseState(state);
            }
            else if (failureCleanup)
            {
                try { failureCleanup(failureContext); }
                catch (...) {}
            }
            return false;
        }
    }

    // ============================================================
    // JCC/分块决策计数仪器（`ENTJOY_DIAG_JCC=1`，默认关 ⇒ 零开销）
    // 打印每个 return 路径的次数 + 返回 chunk 的 log2 分布 + 每批 workerCount。
    // ============================================================
    namespace
    {
        std::atomic<uint64_t> g_jccDiagPath[16];
        std::atomic<uint64_t> g_jccDiagChunkBucket[32];
        std::atomic<uint64_t> g_jccDiagWorkerBucket[16];
        std::atomic<uint64_t> g_jccDiagCalls{ 0 };
        // ⚠ 索引必须与 `JccDiagNote(slot, …)` 的 slot 号严格对齐（下方各 return 处的常量）。
        //    slot 3 = "membound_coarse" 已随该 A/B 开关删除而不再有调用点，但保留占位
        //    以维持后续索引（4..9）与 slot 号一致。
        const char* const kJccDiagPathNames[11] = {
            "empty", "explicit", "membound", "membound_coarse(retired)", "unknown_coarse",
            "stage1", "sched_dominated", "two_factor", "single_factor", "tail_fallback", "-" };
    }

    static inline void JccDiagBucket(std::atomic<uint64_t>* buckets, uint32_t n, uint32_t v) noexcept
    {
        uint32_t b = 0;
        while (b + 1 < n && (1u << (b + 1)) <= v) ++b;
        buckets[b].fetch_add(1, std::memory_order_relaxed);
    }

    void JccDiagNoteWorkers(uint32_t workers) noexcept
    {
        if (!g_jccDiagEnabled) return;
        JccDiagBucket(g_jccDiagWorkerBucket, 16, workers < 1 ? 1u : workers);
    }

    void JccDiagMaybeDump() noexcept;

    static inline int JccDiagNote(int path, int chunk) noexcept
    {
        if (!g_jccDiagEnabled) return chunk;
        if (path >= 0 && path < 16) g_jccDiagPath[path].fetch_add(1, std::memory_order_relaxed);
        JccDiagBucket(g_jccDiagChunkBucket, 32, static_cast<uint32_t>(chunk < 1 ? 1 : chunk));
        JccDiagMaybeDump();
        return chunk;
    }

    void JccDiagMaybeDump() noexcept
    {
        if (!g_jccDiagEnabled) return;
        const uint64_t n = g_jccDiagCalls.fetch_add(1, std::memory_order_relaxed) + 1;
        if (n != 1 && (n % 8192) != 0) return;
        char buf[2048];
        int off = std::snprintf(buf, sizeof(buf), "[JCC-DIAG] calls=%llu paths=", (unsigned long long)n);
        for (int i = 0; i < 11 && off > 0 && off < (int)sizeof(buf) - 40; ++i)
        {
            const uint64_t c = g_jccDiagPath[i].load(std::memory_order_relaxed);
            if (c == 0) continue;
            off += std::snprintf(buf + off, sizeof(buf) - off, " %s=%llu",
                kJccDiagPathNames[i], (unsigned long long)c);
        }
        if (off > 0) std::fprintf(stderr, "%.*s\n", off, buf);
        off = std::snprintf(buf, sizeof(buf), "[JCC-DIAG] calls=%llu chunk[2^k]=", (unsigned long long)n);
        for (int b = 0; b < 32 && off > 0 && off < (int)sizeof(buf) - 24; ++b)
        {
            const uint64_t c = g_jccDiagChunkBucket[b].load(std::memory_order_relaxed);
            if (c == 0) continue;
            off += std::snprintf(buf + off, sizeof(buf) - off, " %d:%llu", b, (unsigned long long)c);
        }
        if (off > 0) std::fprintf(stderr, "%.*s\n", off, buf);
        off = std::snprintf(buf, sizeof(buf), "[JCC-DIAG] calls=%llu workers[2^k]=", (unsigned long long)n);
        for (int b = 0; b < 16 && off > 0 && off < (int)sizeof(buf) - 24; ++b)
        {
            const uint64_t c = g_jccDiagWorkerBucket[b].load(std::memory_order_relaxed);
            if (c == 0) continue;
            off += std::snprintf(buf + off, sizeof(buf) - off, " %d:%llu", b, (unsigned long long)c);
        }
        if (off > 0) std::fprintf(stderr, "%.*s\n", off, buf);
    }

    int ResolveChunkSize(int length, int requestedChunk)
    {
        return ResolveChunkSize(length, requestedChunk, 0);
    }

    // ENTJOY_MIN_TILES_PER_WORKER：0 关闭下限（用于同会话 A/B），缺省取 kMinTilesPerWorker。
    static int MinTilesPerWorker()
    {
        static const int value = JobSystemConfig::GetInt(JobSystemConfig::Key::MinTilesPerWorker);
        return value;
    }
    int ResolveChunkSize(int length, int requestedChunk, uint32_t funcHash,
        bool* outJccFine)
    {
        bool schedDominated = false;
        int chunk = ResolveChunkSizeCore(length, requestedChunk, funcHash, outJccFine, &schedDominated);
        // 自动分块的下限：每个执行者至少 kMinTilesPerWorker 个 tile。
        // 成本模型按"每 tile 目标耗时"反推的 chunk 在大 N、低单元素成本时会让 tile 数贴近执行者数，
        // 尾部一次慢 tile 就无人可分担；显式请求与极小 N 不受此限。
        if (requestedChunk > 0 || length <= 0 || chunk <= 0 || schedDominated) return chunk;
        const int workers = ResolveExecutorCount(g_numThreads.load(std::memory_order_relaxed));
        const long long minTiles = static_cast<long long>(workers) * MinTilesPerWorker();
        if (minTiles <= 1 || static_cast<long long>(length) < minTiles * 16) return chunk;
        const int cap = static_cast<int>(static_cast<long long>(length) / minTiles);
        if (chunk > cap) chunk = std::max(16, cap);
        return chunk;
    }

    int ResolveChunkSizeCore(int length, int requestedChunk, uint32_t funcHash,
        bool* outJccFine, bool* outSchedDominated)
    {        if (outJccFine) *outJccFine = false;
        if (outSchedDominated) *outSchedDominated = false;
        if (length <= 0) return JccDiagNote(0, 1);
        if (requestedChunk > 0) return JccDiagNote(1, requestedChunk);
        const int wc = ResolveExecutorCount(g_numThreads.load(std::memory_order_relaxed));
        const int configuredTpw = std::max(1, g_configuredTilesPerWorker.load(std::memory_order_relaxed));
        const int64_t referenceTiles = static_cast<int64_t>(wc) * configuredTpw;
        const int referenceChunk = std::max(16, static_cast<int>(CeilDiv(static_cast<int64_t>(length), referenceTiles)));

        // 自动 batch：仅当成本缓存开启且有该 job 成本数据时（热路径开销极小）。
        if (funcHash != 0 && g_jobCostCacheEnabled.load(std::memory_order_relaxed))
        {
            // ---- 带宽/延迟绑定自适应 ----
            // memory-bound job 总耗时由共享 DRAM 带宽主导，按元素成本推 tile 数会错标 →
            // 固定 tpw；compute-bound 走下方公式。两阶段学习：先采粗样本，再以粗成本
            // 为代理产细样本，TryClassify 定 mode（mem-bound / parallel）。
            const auto mode = g_jobCostCache.GetMode(funcHash);
            const bool robustNow = g_jobCostCache.IsRobust();
            const int tpwChunk = referenceChunk;
            // mem-bound 分支的每-tile 目标串行时间（成本已知时用它反推 tile 大小）。
            constexpr double kMemBoundTileBudgetNs = 20000.0;
            if (mode == JobSystem::kModeMemBound)
            {
                // 健壮模式：mem-bound 期周期探针（每 kRobustProbeInterval 次解析放一次公式分块）。
                // 否则锁死后 mem-bound 分支永不产出细样本 ⇒ 判错就永久错、无法纠正。
                const bool probe = robustNow && g_jobCostCache.ProbeDue(funcHash);
                if (!probe)
                {
                    // mem-bound 的 tile 大小按"每 tile 目标串行时间"给，而不是固定 tiles/worker：
                    // 同一 tpw 下重核（~88 ns/元素）与流式核（~1.5 ns/元素）的最优 tile 差一个数量级，
                    // 全局常数必然顾此失彼（8 worker、1e6 元素实测：重核要 ~250 元素/tile，
                    // 流式核要 ≥1953）。成本未知时退回 tpw。
                    const double memPerElem = g_jobCostCache.GetPerElemCost(funcHash);
                    int memChunk = tpwChunk;
                    if (memPerElem > 0.0)
                    {
                        const double byCost = kMemBoundTileBudgetNs / memPerElem;
                        memChunk = static_cast<int>(std::clamp(byCost, 16.0, 32768.0));
                    }
                    if (g_jobCostCacheVerbose)
                        std::printf("[JCC] R length=%d MEM-BOUND → chunk=%d (perElem=%.2f ns)\n",
                            length, memChunk, memPerElem);
                    return JccDiagNote(2, memChunk);
                }
                if (g_jobCostCacheVerbose)
                    std::printf("[JCC] R length=%d MEM-BOUND PROBE → formula\n", length);
            }
            else if (robustNow && mode == JobSystem::kModeUnknown)
            {
                // ⚠ 关键：未分类期必须交错放粗/细两种分块。若只先采几个粗样本再永远走公式，
                // 重 job 的粗样本够不到健壮判据的样本下限 ⇒ mode 永为 unknown ⇒ 永远细粒度
                //（grad 受益但 Melee 受损）。
                if (!g_jobCostCache.ParityProbe(funcHash))
                {
                    if (g_jobCostCacheVerbose)
                        std::printf("[JCC] R length=%d UNKNOWN → tpw chunk (parity coarse)\n", length);
                    return JccDiagNote(4, tpwChunk);
                }
                if (g_jobCostCacheVerbose)
                    std::printf("[JCC] R length=%d UNKNOWN → formula (parity fine)\n", length);
            }
            const double perElemNs = g_jobCostCache.GetPerElemCost(funcHash);
            if (!robustNow && mode == JobSystem::kModeUnknown && !g_jobCostCache.HasLearnedCoarse(funcHash))
            {
                // 阶段 1：粗样本未齐 → tpw（perElemNs 通常为 0，本分支与兜底一致）
                return JccDiagNote(5, tpwChunk);
            }
            // 阶段 2（或 parallel 稳态）：细成本优先，缺省用粗成本代理（学习中/冷启动）
            double costNs = perElemNs;
            if (costNs <= 0.0) costNs = g_jobCostCache.GetCoarseCost(funcHash);
            if (costNs > 0.0)
            {
                constexpr double kTargetTileUsDefault = 150.0;     // 目标每 tile 串行量（历史值）
                const double kTargetTileUs =
                    (g_jccTargetTileUs > 0.0) ? g_jccTargetTileUs : kTargetTileUsDefault;
                // tiles 上限 = workers × max(16, 配置的 tpw)。
                // 语义：自适应允许比兜底更细，但不允许比兜底的上限还粗。
                const int kMaxAdaptiveTpw =
                    std::max(16, configuredTpw);
                const int maxAdaptiveTiles = static_cast<int>(std::min<int64_t>(length,
                    static_cast<int64_t>(wc) * kMaxAdaptiveTpw));
                constexpr int kMaxAutoChunk = 32768;        // 单 tile 最多 32k 元素
                constexpr double kSchedulingOverheadNs = 16000.0;  // ~16μs per tile
                const int chunkTpw4 = referenceChunk;

                // ── 两因子（C_fixed 每 tile 固定 + C_elem 每元素）优先 ──
                const double cfixed = g_jobCostCache.GetPerTileCost(funcHash);
                const double celem = perElemNs > 0.0 ? perElemNs : costNs;
                if (cfixed > 0.0 && celem > 0.0)
                {
                    // Light kernels amortize claiming and callback costs over one
                    // contiguous range per worker. Explicit batches return earlier.
                    const double tileTimeTpw =
                        cfixed + (static_cast<double>(length) / static_cast<double>(referenceTiles)) * celem;
                    // 串行工作量不到一个 tile 的成本量级：多 tile 只会把认领/收尾开销放大。
                    // 实测 n=120：单 tile 1.24 µs，8 tile 3.39 µs。`ENTJOY_SINGLETILE_WORK_NS` 覆盖（0=关）。
                    static const double kSingleTileWorkNs = JobSystemConfig::GetDouble(JobSystemConfig::Key::SingleTileWorkNs);
                    if (kSingleTileWorkNs > 0.0 && static_cast<double>(length) * celem <= kSingleTileWorkNs)
                    {
                        if (g_jobCostCacheVerbose)
                            std::printf("[JCC] R length=%d SCHED-DOMINATED single tile (work=%.0f ns)\n",
                                length, static_cast<double>(length) * celem);
                        if (outJccFine) *outJccFine = false;
                        if (outSchedDominated) *outSchedDominated = true;
                        return JccDiagNote(10, length);
                    }
                    if (tileTimeTpw < kSchedulingOverheadNs)
                    {
                        const int chunkSched = std::max(16, CeilDiv(length, wc));
                        // Keep feeding the learned candidate channel; robust mode
                        // classifies only ranges finer than its reference as fine.
                        if (g_jobCostCacheVerbose)
                            std::printf("[JCC] R length=%d SCHED-DOMINATED chunk=%d rc=%d tileNs=%.0f\n",
                                length, chunkSched, CeilDiv(length, chunkSched), tileTimeTpw);
                        if (outJccFine) *outJccFine = g_jobCostCache.IsRobust() ? false : true;
                        if (outSchedDominated) *outSchedDominated = true;
                        return JccDiagNote(6, chunkSched);
                    }
                    // 执行主导：目标每 tile ≈150µs，tileSize = (target − C_fixed)/C_elem，
                    // 下限 256 元素/tile 防 C_fixed 占比过高。
                    double tileSize = (kTargetTileUs * 1000.0 - cfixed) / celem;
                    if (tileSize < 256.0) tileSize = 256.0;
                    int targetTiles = static_cast<int>(length / tileSize + 0.9999);
                    if (targetTiles < wc) targetTiles = wc;
                    if (targetTiles > maxAdaptiveTiles) targetTiles = maxAdaptiveTiles;
                    const int chunk2f = std::max(1, CeilDiv(length, targetTiles));
                    // 健壮模式：只有严格细于 tpw 兜底的分块才算细样本（否则会系统性推高比值
                    // ⇒ 全判 mem-bound）。
                    if (g_jobCostCacheVerbose)
                        std::printf("[JCC] R length=%d TWO-FACTOR chunk=%d rc=%d targetUs=%.0f\n",
                            length, chunk2f, CeilDiv(length, chunk2f), kTargetTileUs);
                    if (outJccFine) *outJccFine = g_jobCostCache.IsRobust() ? (chunk2f < chunkTpw4) : true;
                    return JccDiagNote(7, chunk2f);
                }

                // ── 单因子回退（冷启动，C_fixed 未学）：既有公式 ──
                if (outJccFine && !robustNow) *outJccFine = true;   // JCC 公式产出（细粒度学习样本）
                const double totalUs = length * costNs / 1000.0;
                // perElem 是「并行 wall 稀释」成本，直接用它算 tiles 会产出巨型 tile
                // 「串行总量」：totalUs × wc ≈ 单 worker 串行所需时间。
                const double serialUs = totalUs * wc;
                double targetTilesD = std::clamp(serialUs / kTargetTileUs, 1.0,
                    static_cast<double>(maxAdaptiveTiles));
                int targetTiles = static_cast<int>(targetTilesD);
                if (targetTiles < 1) targetTiles = 1;
                // 安全护栏：单 tile 元素数上限（kMaxAutoChunk）。
                int floorTiles = CeilDiv(length, kMaxAutoChunk);
                if (floorTiles > wc) floorTiles = wc;
                if (targetTiles < floorTiles) targetTiles = floorTiles;
                int chunk = std::max(1, CeilDiv(length, targetTiles));
                // Floor：chunk 不比 tpw 兜底更粗，防止快 job 退化（tpw 冗余吸收 worker 抖动）。
                double tileTimeNs = costNs * chunkTpw4;
                bool schedulingDominated = (tileTimeNs < kSchedulingOverheadNs);
                double jccTiles = length * costNs * wc / (kTargetTileUs * 1000.0);
                bool loadBalancingOK = (jccTiles >= wc);
                if (!schedulingDominated || !loadBalancingOK) {
                    chunk = std::min(chunk, chunkTpw4);
                }
                if (g_jobCostCacheVerbose)
                    std::printf("[JCC] R length=%d perElem=%.2fns totalUs=%.1f serialUs=%.1f formula=%d floor=%d chunk=%d rc=%d\n",
                        length, costNs, totalUs, serialUs, (int)(serialUs / kTargetTileUs),
                        floorTiles, chunk, CeilDiv(length, chunk));
                // 健壮模式：只有严格细于 tpw 兜底的分块才算细样本（见上面的理由）。
                if (outJccFine && robustNow) *outJccFine = (chunk < chunkTpw4);
                return JccDiagNote(8, chunk);
            }
        }
        // 冷启动 / flag 关闭 / 无数据 → tpw 兜底：batch = N/(W×k) 随 N 自动缩放，
        // 无需每 job 标代价。
        return JccDiagNote(9, referenceChunk);
    }

    // ============================================================
    // JobHandle
    // ============================================================
    JobHandle::JobHandle(HandleState* state, bool addRef) noexcept : _state(state) {
        if (addRef) Acquire(_state);
    }
    JobHandle::JobHandle(const JobHandle& other) noexcept : _state(other._state) { Acquire(_state); }
    JobHandle::JobHandle(JobHandle&& other) noexcept : _state(other._state) { other._state = nullptr; }
    JobHandle& JobHandle::operator=(const JobHandle& other) noexcept {
        if (this != &other) { Acquire(other._state); Release(_state); _state = other._state; }
        return *this;
    }
    JobHandle& JobHandle::operator=(JobHandle&& other) noexcept {
        if (this != &other) { Release(_state); _state = other._state; other._state = nullptr; }
        return *this;
    }
    JobHandle::~JobHandle() { Release(_state); }

    void JobHandle::Acquire(HandleState* state) noexcept {
        if (state) state->refCount.fetch_add(1, std::memory_order_relaxed);
    }
    void JobHandle::Release(HandleState* state) noexcept {
        ReleaseState(state);
    }

    // CpuPause() defined in CpuPause.h (unity build safe)

    // Chase-Lev 退役是异步的（completed 由最后 tile 设置，退役由最后 taskDone 触发）。
    // Complete() 返回前等 backendRetired，保证"Complete 后 batch 已完全退役"
    // （cleanup/存储回收已完成）——测试与用户代码依赖这一契约。
    // 存在未关闭 deferNotify 窗口时补广播（C++ Complete 不自动 Flush，
    // defer 窗口内提交的 job 可能无人唤醒，这里补一次）。
    static void WaitBackendRetired(HandleState* state) noexcept
    {
        if (!state) return;
        if (state->backendRetired.load(std::memory_order_acquire))
            return;
        if (g_submitDeferDepth.load(std::memory_order_relaxed) > 0)
        {
            if (auto scheduler = LoadChaseLevScheduler())
                scheduler->WakePending();
        }
        int idleSpins = 0;
        while (!state->backendRetired.load(std::memory_order_acquire))
        {
            // 逻辑完成后仍可能有未消费令牌；assist 保持到退役，支持执行者占满时的嵌套等待。
            if (g_mainThreadAssistEnabled.load(std::memory_order_relaxed))
            {
                if ((idleSpins & 15) == 0)
                {
                    if (auto scheduler = LoadChaseLevScheduler(); scheduler && scheduler->TryAssistOne())
                    {
                        idleSpins = 0;
                        continue;
                    }
                }
                CpuPause();
                if (++idleSpins == 256)
                {
                    std::this_thread::yield();
                    idleSpins = 0;
                }
            }
            else
                state->backendRetired.wait(false, std::memory_order_relaxed);
        }
    }

    // C++ 异常协议：Complete 的每个退出点在等退役后调用；异常通过冷路径
    // mutex 一次性摘取，多个 Complete 调用不会并发读写 exception_ptr。
    static void RethrowBatchException(HandleState* state)
    {
        auto ex = TakeStateException(state);
        if (ex) std::rethrow_exception(ex);
    }

    void JobHandle::Complete() const
    {
        if (!_state) return;

        const bool diag = DiagPhase::Enabled();
        uint64_t mark = 0;
        if (diag)
        {
            DiagPhase::g_entries.fetch_add(1, std::memory_order_relaxed);
            mark = MonotonicNowNs();
        }
        // 统一收尾（等退役 → 取异常 → return）。
        //   exitSlot       = "等到 completed 是在哪一段"（spin2048 / spin256 / blockWait / fastpath）——
        //                    这是判定"每 job 的等待到底是自旋还是阻塞"的关键：自旋等待有上界（µs 级），
        //                    一旦落到 blockWait 就是"等了 256 µs 超时轮"的量级。
        //   WaitRetired 段 = 等 backendRetired（cleanup + 存储回收）
        //   ExcCheck 段    = 摘取并重抛 job 异常
        auto finish = [&](int exitSlot) {
            if (diag)
            {
                uint64_t n = MonotonicNowNs();
                DiagPhase::Add(exitSlot, n - mark);
                mark = n;
            }
            WaitBackendRetired(_state);
            if (diag)
            {
                uint64_t n = MonotonicNowNs();
                DiagPhase::Add(DiagPhase::WaitRetired, n - mark);
                mark = n;
            }
            RethrowBatchException(_state);
            if (diag) DiagPhase::Add(DiagPhase::ExcCheck, MonotonicNowNs() - mark);
        };

        const uint64_t diagnosticId =
            _state->diagnosticBatchId.load(std::memory_order_acquire);
        if (diagnosticId != 0)
            PushTraceEvent(TraceEventType::CompleteEnter, diagnosticId, -1, 0, 0);

        if (_state->completed.load(std::memory_order_acquire))
        {
            if (diag)
            {
                uint64_t n = MonotonicNowNs();
                DiagPhase::Add(DiagPhase::FastPath, n - mark);
                mark = n;
            }
            finish(DiagPhase::FastPath);
            return;
        }

        // 等待期先从 Injector 取任务；并行批和提交时依赖未完成的任务还会扫描 worker deque。
        // 就绪直通任务由 Injector 消费者直接执行，等待它时只需协助 Injector。

        // Phase 2: 先密集 spin（过早 yield 触发完整 OS 上下文切换）。
        // Chase-Lev：主线程 spin 期间即协助认领执行，消除"慢 worker 被抢占
        // + 主线程干等"的尾延迟。
        // 主线程第一段自旋窗固定为 2048：主线程自旋会与某个 worker 抢 SMT 执行单元，
        // 但自旋期的协助对大批同样有用 ⇒ 缩短窗口/按批次时长自适应实测均为净零，不提供 env 旋钮。
        constexpr int spinCount = 2048;
        for (int i = 0; i < spinCount; i++)
        {
            if (_state->completed.load(std::memory_order_acquire))
            {
                finish(DiagPhase::Spin2048);
                return;
            }
            // Chase-Lev：spin 期间协助认领（每 16 次，更积极兜底慢 worker）
            if (g_mainThreadAssistEnabled.load(std::memory_order_relaxed) && (i & 15) == 0)
            {
                if (auto scheduler = LoadChaseLevScheduler(); scheduler && !scheduler->TryAssistOne(!_state->directWithoutDependency)) { /* 无可认领，继续 spin */ }
            }
            CpuPause();
        }
        if (_state->completed.load(std::memory_order_acquire))
        {
            finish(DiagPhase::Spin2048);
            return;
        }

        // Brief yield — let other threads run if the job is truly not done.
        std::this_thread::yield();

        // One more short spin after yielding.
        for (int i = 0; i < 256; i++)
        {
            if (_state->completed.load(std::memory_order_acquire))
            {
                finish(DiagPhase::Spin256);
                return;
            }
            if (g_mainThreadAssistEnabled.load(std::memory_order_relaxed) && (i & 15) == 0)
            {
                if (auto scheduler = LoadChaseLevScheduler(); scheduler && !scheduler->TryAssistOne(!_state->directWithoutDependency)) { /* 无可认领 */ }
            }
            CpuPause();
        }
        if (_state->completed.load(std::memory_order_acquire))
        {
            finish(DiagPhase::Spin256);
            return;
        }

        // Phase 3: blocking wait with periodic 主线程协助。
        // 正常路径：worker 完成 → notify_all → 谓词满足立即唤醒；
        // Chase-Lev：主线程也参与认领执行，兜底"最后一片被 OS 抢占"的尾延迟。
        g_waitFallbacks.fetch_add(1, std::memory_order_relaxed);
        g_completeWaitLoops.fetch_add(1, std::memory_order_relaxed);
        constexpr auto kCompleteRevisit = std::chrono::microseconds(256); // 256µs 回访间隔（更快兜底）
        while (!_state->completed.load(std::memory_order_acquire))
        {
            // 先 assist 再 wait：避免干等 256µs 的停顿窗口；每轮最多 assist 16 次，
            // 防止链条级联时主线程无限 assist 不回查 completed。
            if (g_mainThreadAssistEnabled.load(std::memory_order_relaxed))
            {
                // 调度器已关（Stop 进行中/已停）时没有可认领的任务，直接落到下面的阻塞等待：
                // 早退 continue 会跳过带超时的 wait，变成 100% 占核空转。
                if (auto scheduler = LoadChaseLevScheduler())
                {
                    for (int assistN = 0; assistN < 16; ++assistN)
                    {
                        if (_state->completed.load(std::memory_order_acquire)) break;
                        if (!scheduler->TryAssistOne(!_state->directWithoutDependency)) break;
                    }
                }
            }

            if (_state->completed.load(std::memory_order_acquire)) break;

            // 无事可做才 wait（短超时兜底）
            {
                HandleState::ColdState* waiting;
                try { waiting = &_state->GetCold(); }
                catch (...) { std::this_thread::yield(); continue; }
                std::unique_lock<std::mutex> lock(waiting->mtx);
                if (!waiting->completedCv.wait_for(lock, kCompleteRevisit,
                        [state = _state] { return state->completed.load(std::memory_order_acquire); }))
                {
                    // 超时：继续 assist 循环
                }
            }
        }
        finish(DiagPhase::BlockWait);
        const uint64_t completeWakeAt = MonotonicNowNs();
        const uint64_t completeReturnAt = MonotonicNowNs();
        if (completeReturnAt >= completeWakeAt)
            UpdateUnsignedEwma(
                g_completeWakeToReturnEwmaNs,
                std::max<uint64_t>(1, completeReturnAt - completeWakeAt));
    }

    bool JobHandle::IsCompleted() const noexcept {
        return !_state || _state->completed.load(std::memory_order_acquire);
    }
    HandleState* JobHandle::State() const noexcept { return _state; }

    template <bool RequireValid, typename GetState>
    static JobHandle CombineStates(int count, const GetState& getState)
    {
        std::vector<HandleState*> pending;
        for (int i = 0; i < count; ++i)
        {
            auto* state = getState(i);
            if constexpr (RequireValid)
                if (!state) return {};
            if (state && !state->completed.load(std::memory_order_acquire)) pending.push_back(state);
        }
        if (pending.empty()) return JobHandle(CreateState(true));
        auto remaining = std::make_shared<std::atomic<int>>(static_cast<int>(pending.size()));
        JobHandle result(CreateState(false));
        auto* cs = result.State();
        // 合成 state 持有每个父依赖的引用，保证传递协助链不悬垂；
        // 在 RecycleState 释放。
        cs->dependencies = std::move(pending);
        for (auto* ds : cs->dependencies) AcquireState(ds);
        for (auto* ds : cs->dependencies) {
            AcquireState(cs);
            try
            {
                AddContinuationOrRunNow(ds, [cs, remaining]() noexcept {
                    try
                    {
                        if (remaining->fetch_sub(1, std::memory_order_acq_rel) == 1) CompleteState(cs);
                    }
                    catch (...) { RecordStateException(cs, std::current_exception()); }
                    ReleaseState(cs);
                });
            }
            catch (...)
            {
                CompleteStateAfterException(cs, std::current_exception());
                ReleaseState(cs);
                break;
            }
        }
        return result;
    }

    JobHandle JobHandle::CombineDependencies(const std::vector<JobHandle>& handles)
    {
        return CombineStates<false>(static_cast<int>(handles.size()), [&](int i) { return handles[i].State(); });
    }

    JobHandle CombineBorrowedHandles(void* const* handles, int count)
    {
        // 进来的句柄是 (代次 | 槽位) 编码值：任一项解析失败即整次合并失败，
        // 不能把陈旧子句柄静默当成"已完成"，否则调用方会拿到一个"看起来成功"的组合句柄。
        // 解析时取引用并在整个合并窗口持有：避免子句柄在 Resolve 与 CombineStates 的
        // Acquire 之间被最后一个持有者释放/回收。
        std::vector<HandleState*> acquired;
        try
        {
            acquired.reserve(static_cast<size_t>(count));
            for (int i = 0; i < count; ++i)
            {
                HandleState* state = ResolveHandleAndAcquire(handles[i]);
                if (!state)
                {
                    for (HandleState* ref : acquired) ReleaseState(ref);
                    return {};
                }
                acquired.push_back(state);
            }
            JobHandle combined = CombineStates<false>(count, [&](int i) { return acquired[static_cast<size_t>(i)]; });
            for (HandleState* ref : acquired) ReleaseState(ref);
            return combined;
        }
        catch (...)
        {
            for (HandleState* ref : acquired) ReleaseState(ref);
            throw;
        }
    }

    // 原生组合句柄（经 C ABI 创建、再由 C# 公开 NativeJobHandle(IntPtr) 包装）没有
    // C# 侧 DependencyBlock；把其传递依赖 state 的编码句柄交给托管侧逐个收集异常。
    // outHandles == nullptr / capacity <= 0 时只返回总数，不取引用。
    int CollectDependencyHandles(HandleState* root, void** outHandles, int capacity) noexcept
    {
        if (!root) return 0;
        try
        {
            std::vector<HandleState*> work;
            std::vector<HandleState*> unique;
            for (HandleState* dep : root->dependencies) work.push_back(dep);
            while (!work.empty())
            {
                HandleState* state = work.back();
                work.pop_back();
                if (!state) continue;
                bool seen = false;
                for (HandleState* existing : unique)
                {
                    if (existing == state) { seen = true; break; }
                }
                if (seen) continue;
                unique.push_back(state);
                for (HandleState* dep : state->dependencies) work.push_back(dep);
            }
            if (!outHandles || capacity <= 0) return static_cast<int>(unique.size());
            int written = 0;
            for (HandleState* state : unique)
            {
                if (written >= capacity) break;
                void* encoded = EncodeHandle(state);
                if (!encoded) continue;
                // 返回给调用方的是一个新的原生引用，调用方用 JobSystem_ReleaseHandle 归还；
                // 仅在确实写入 outHandles 时取引用。
                AcquireState(state);
                outHandles[written++] = encoded;
            }
            return written;
        }
        catch (...) { return 0; }
    }

} // namespace JobSystem
