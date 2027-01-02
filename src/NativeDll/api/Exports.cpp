#include "Exports.h"
#include "JobSystem.h"
#include "JobSystemInternal.h"
#include "ChaseLevScheduler.h"
#include "ThreadAffinity.h"
#include "ChunkJobData.h"
#include "EntityBatchData.h"
#include "NativeEcsLayouts.h"
#include "NativeExecutionError.h"
#include "JobProfiler.h"
#include "JobDebuggerGUI.h"
#include "NativeContainers.h"
#include "JobContextPool.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <stdexcept>
#include <limits>
#include <atomic>
#include <mutex>
#include <algorithm>
#include <string>

#include "../include/JobSystemStatsFields.h"

static_assert(sizeof(JobSystem::JobSystemStatsSnapshot) == sizeof(JobSystemStatsNative),
    "JobSystemStatsSnapshot must match the C ABI layout.");
#define JOB_STATS_LAYOUT_CHECK(type, name) \
    static_assert(offsetof(JobSystem::JobSystemStatsSnapshot, name) == offsetof(JobSystemStatsNative, name), #name);
JOB_STATS_FIELDS(JOB_STATS_LAYOUT_CHECK)
#undef JOB_STATS_LAYOUT_CHECK
#undef JOB_STATS_FIELDS

// 加载期输出当前 SIMD 配置（DLL 加载时执行）
//
// 【约束】加载期（`_CRT_INIT` = DllMain 期，持有 loader lock）一律不做 I/O：
//   stderr 可能是父进程（Godot `_console.exe` / Start-Process）的管道，在 loader lock
//   里写管道会阻塞；加载期任一环节失败的表现就是 `ERROR_DLL_INIT_FAILED (0x8007045A)`
//   （整个 DLL 载不进来）。
//   ⇒ 所有加载期 banner 先追加进内存缓冲（实现与说明在 JobSystemInternal.h + JobSystem.cpp），
//     由 `JobSystem_Initialize()` 一次性 flush 到 stderr；输出文本（含 `[SIMD] …` 与
//     `[JOBBATCHTABLE] …`）与原先逐字节一致，只是推迟到 Initialize。
struct SimdInfo {
    SimdInfo() {
#if defined(__AVX2__)
        JobSystem::LoadBannerAppend("[SIMD] AVX2 8-wide\n");
#elif defined(__AVX__)
        JobSystem::LoadBannerAppend("[SIMD] AVX 8-wide\n");
#elif defined(__SSE4_2__) || defined(__SSE4_1__) || defined(__SSE__) || defined(_M_X64)
        JobSystem::LoadBannerAppend("[SIMD] SSE4 4-wide\n");
#elif defined(__ARM_NEON) || defined(__aarch64__) || defined(_M_ARM64)
        JobSystem::LoadBannerAppend("[SIMD] NEON 4-wide\n");
#else
        JobSystem::LoadBannerAppend("[SIMD] SCALAR 1-wide\n");
#endif
    }
} g_simdInfo;

// 解析并取得一个 state 引用；调用方必须用 JobSystem::ReleaseState 释放（或转移给 JobHandle）。
// 不能在 Resolve 与 Acquire 之间留窗口：最后一次 Release 可能已把 state 送进回收/复用。
static JobSystem::HandleState* fromHandleAcquired(void* ptr)
{
    return JobSystem::ResolveHandleAndAcquire(ptr);
}

static void* toHandle(JobSystem::JobHandle& handle)
{
    return JobSystem::EncodeHandle(handle.ReleaseOwnership());
}

namespace {
    using EntJoy::CaptureExecutionError;
    using EntJoy::executionError;

    // C ABI 的四条 ECS 入口使用同一映射；未知值保持协助调度语义。
    JobSystem::ChunkScheduleMode ResolveChunkScheduleMode(int mode) noexcept
    {
        switch (mode)
        {
        case 0: return JobSystem::ChunkScheduleMode::PublishNoAssist;
        case 2: return JobSystem::ChunkScheduleMode::DeferTinyOnly;
        case 3: return JobSystem::ChunkScheduleMode::ImmediateNative;
        case 4: return JobSystem::ChunkScheduleMode::DeferredPublish;
        case 5: return JobSystem::ChunkScheduleMode::DeferredPublishNoAssist;
        default: return JobSystem::ChunkScheduleMode::PublishAssist;
        }
    }

    JobSystem::JobHandle AcquireDependencyOrThrow(void* dependency)
    {
        if (!dependency) return JobSystem::JobHandle();
        auto* state = fromHandleAcquired(dependency);
        if (!state) throw std::invalid_argument("JobSystem: stale or invalid dependency handle.");
        return JobSystem::JobHandle(state, false);
    }

    // These exports own the context on entry. The scheduler transfers it on a returned handle.
    template <typename Submit>
    void* ScheduleOwnedContext(const char* api, void* context, ContextCleanupFunc cleanup,
        void* dependency, Submit&& submit) noexcept
    {
        try
        {
            auto dep = AcquireDependencyOrThrow(dependency);
            auto handle = submit(dep);
            return toHandle(handle);
        }
        catch (const std::exception& ex) { JobSystem::ReportScheduleFailure(api, ex.what()); }
        catch (...) { JobSystem::ReportScheduleFailure(api, "non-std exception"); }
        try { if (cleanup) cleanup(context); } catch (...) {}
        return nullptr;
    }

    void* ScheduleBatchContext(const char* api, BatchJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, int batchSize, int claimGeom, void* dependency, bool indexedRanges) noexcept
    {
        auto geom = static_cast<uint32_t>(claimGeom);
        if (geom != JobSystem::kClaimGeomSpread && geom != JobSystem::kClaimGeomAdjacent)
            geom = JobSystem::kClaimGeomAuto;
        return ScheduleOwnedContext(api, context, cleanup, dependency, [&](const JobSystem::JobHandle& dep) {
            return JobSystem::Scheduler::ScheduleParallelForBatch(func, context, length,
                batchSize, cleanup, dep, geom, indexedRanges);
        });
    }

    template <typename Submit>
    int ScheduleCopiedContext(const void* source, int bytes, void** outHandle, Submit&& submit) noexcept
    {
        if (!outHandle) return 1;
        *outHandle = nullptr;
        constexpr int headerSize = 2 * sizeof(void*);
        if (bytes < 0 || bytes > (std::numeric_limits<int>::max)() - headerSize || (bytes > 0 && !source))
            return 1;
        void* context = nullptr;
        if (bytes > 0)
        {
            auto* raw = static_cast<char*>(JobSystem_RentJobContext(bytes + headerSize));
            if (!raw) return 2;
            std::memcpy(raw, &bytes, sizeof(bytes));
            context = raw + headerSize;
            std::memcpy(context, source, static_cast<size_t>(bytes));
        }
        // Existing scheduling exports consume context on entry, including failure cleanup.
        *outHandle = submit(context);
        return *outHandle ? 0 : 3;
    }

    // 提交期 defer 窗口的异常安全守卫：异常路径析构也保证 fetch_sub 与 fetch_add 配对，
    // 防 depth 泄漏导致后续 SubmitBatch 永久跳过唤醒。
    struct DeferWindow {
        DeferWindow() noexcept { JobSystem::g_submitDeferDepth.fetch_add(1, std::memory_order_relaxed); }
        ~DeferWindow() { JobSystem::g_submitDeferDepth.fetch_sub(1, std::memory_order_relaxed); }
    };
}


extern "C"
{
    uint32_t JobSystem_GetAbiVersion()
    {
        // ABI 2: JobSystem_Initialize returns an int status code.
        // ABI 3: 删除 6 个死 stats 字段（directAssistClaims / exhaustedTickets /
        //        scheduleToPublishEwmaNs / publishToFirstMainClaimEwmaNs /
        //        publishToFirstWorkerClaimEwmaNs / queueLockWaitEwmaNs）—— 布局已变，
        //        故必须升版本，使旧二进制在加载期被拒绝，而不是按错位偏移静默读错。
        // ABI 6: 分配器回调增加 alignment 参数（UnsafeList 扩容按 alignof(T) 对齐）。
        // ABI 7: 分配器回调增加 owner token 输出/输入（UnsafeList 所有权代次校验）。
        return 7u;
    }

    uint64_t JobSystem_GetEcsLayout(int index)
    {
        return EntJoy::EcsLayouts::fingerprint(index);
    }

    int JobSystem_Initialize(int numThreads)
    {
        // 加载期 banner 只在调用方显式请求诊断时输出（JobSystem_ReportStartup），这里不代打。
        // 返回 0=成功，非 0=失败；不再静默吞掉初始化失败，让 C# 据此回退 Managed backend。
        try
        {
            return JobSystem::Scheduler::Initialize(numThreads) ? 0 : 1;
        }
        catch (...) { return 1; }
    }

    void JobDebuggerGUI_Launch()
    {
        JobSystem::JobDebuggerGUI::Launch();
    }

    int JobSystem_GetWorkerCount()
    {
        return JobSystem::CurrentWorkerCount();
    }

    void JobSystem_Shutdown()
    {
        JobSystem::Scheduler::Shutdown();
    }

    void JobSystem_PrewakeWorkers()
    {
        JobSystem::Scheduler::PrewakeWorkers();
    }

    // 排空所有在飞批，但不关 worker；`JobSystem_Shutdown` 是终态，不能复用。
    void JobSystem_DrainAll()
    {
        // DrainAll waits for every backend batch and must not be called by one
        // of the jobs it is waiting for.
        if (JobSystem::IsExecutingJob()) return;
        JobSystem::DrainAll();
    }

    void JobSystem_ConfigureTilesPerWorker(int tilesPerWorker)
    {
        JobSystem::Scheduler::ConfigureTilesPerWorker(tilesPerWorker);
    }

    void JobSystem_ConfigureGuided(int enabled, int k, int floor)
    {
        JobSystem::Scheduler::ConfigureGuided(enabled, k, floor);
    }

    void JobSystem_SetJobCostCacheEnabled(int enabled)
    {
        JobSystem::g_jobCostCacheEnabled.store(enabled != 0, std::memory_order_release);
    }

    int JobSystem_BindBatchName(const char* name, void* func)
    {
        return JobSystem::BindJobBatchName(name, func);
    }

    void JobSystem_RegisterPersistentAllocator(PersistentAllocCallback alloc, PersistentFreeCallback free)
    {
        JobSystem_RegisterAllocator(4, alloc, free);
    }

    // 托管 Persistent 回调槽单一存储归属 NativeDll.dll：跨 DLL 经这两个导出访问器共享同一槽，
    // 避免 inline+static 各持副本（回退 malloc/free → 堆损坏）；显式 dllexport 确保进导出表。
    namespace {
        PersistentAllocCallback g_persistentAlloc = nullptr;
        PersistentFreeCallback  g_persistentFree  = nullptr;
        std::once_flag g_allocatorOnce[5];
        std::atomic<PersistentAllocCallback> g_allocators[5]{};
        std::atomic<PersistentFreeCallback> g_deallocators[5]{};
    }
    ENTJOY_PERSISTENT_ALLOC_API PersistentAllocCallback* EntJoy_GetPersistentAllocRef() { return &g_persistentAlloc; }
    ENTJOY_PERSISTENT_ALLOC_API PersistentFreeCallback*  EntJoy_GetPersistentFreeRef()  { return &g_persistentFree; }
    ENTJOY_PERSISTENT_ALLOC_API PersistentAllocCallback EntJoy_GetAllocatorAlloc(int32_t label) {
        return label >= 2 && label <= 4 ? g_allocators[label].load(std::memory_order_acquire) : nullptr;
    }
    ENTJOY_PERSISTENT_ALLOC_API PersistentFreeCallback EntJoy_GetAllocatorFree(int32_t label) {
        return label >= 2 && label <= 4 ? g_deallocators[label].load(std::memory_order_acquire) : nullptr;
    }
    void JobSystem_RegisterAllocator(int32_t label, PersistentAllocCallback alloc, PersistentFreeCallback free)
    {
        if (label < 2 || label > 4 || !alloc || !free) return;
        std::call_once(g_allocatorOnce[label], [=] {
            if (label == 4) { g_persistentAlloc = alloc; g_persistentFree = free; }
            g_deallocators[label].store(free, std::memory_order_release);
            g_allocators[label].store(alloc, std::memory_order_release);
        });
        if (g_allocators[label].load(std::memory_order_acquire) != alloc ||
            g_deallocators[label].load(std::memory_order_acquire) != free) std::abort();
    }

    void JobSystem_RegisterCurrentBatchId(CurrentBatchIdCallback cb)
    {
        JobSystem::RegisterCurrentBatchIdCallback(cb);
    }

    // batchId→Job名 解析器（C# 注册，供 ImGui Timeline 用）。GUI-only，存静态指针。
    namespace { BatchJobNameResolver g_batchNameResolver = nullptr; BatchJobNameClear g_batchNameClear = nullptr; }

    void JobSystem_RegisterNameResolver(BatchJobNameResolver cb, BatchJobNameClear clearCb)
    {
        g_batchNameResolver = cb;
        g_batchNameClear = clearCb;
    }

    const BatchJobNameResolver& JobSystem_GetNameResolver()
    {
        return g_batchNameResolver;
    }

    void JobSystem_ClearNameResolver()
    {
        if (g_batchNameClear) g_batchNameClear();
    }

    void JobSystem_RecordDirectCall(const char* jobName, unsigned int tiles)
    {
        JobSystem::RecordDirectCall(jobName, tiles);
    }

    uint64_t JobSystem_BeginDirectCall(const char* jobName, unsigned int tiles)
    {
        return JobSystem::BeginDirectCall(jobName, tiles);
    }

    void JobSystem_EndDirectCall(uint64_t id)
    {
        JobSystem::EndDirectCall(id);
    }

    void* JobSystem_Schedule(JobFunc func, void* context, ContextCleanupFunc cleanup, void* dependency)
    {
        return ScheduleOwnedContext("JobSystem_Schedule", context, cleanup, dependency, [&](const JobSystem::JobHandle& dep) {
            return JobSystem::Scheduler::Schedule(func, context, cleanup, dep);
        });
    }

    int JobSystem_ScheduleCopiedContext(JobFunc func, const void* source, int bytes, void* dependency, void** outHandle)
    {
        return ScheduleCopiedContext(source, bytes, outHandle, [&](void* context) {
            return JobSystem_Schedule(func, context, &JobSystem_ReleaseJobContext, dependency);
        });
    }

    int JobSystem_ScheduleParallelForCopiedContext(BatchJobFunc func, const void* source, int bytes,
        int length, int batchSize, int claimGeom, int indexedRanges, void* dependency, void** outHandle)
    {
        return ScheduleCopiedContext(source, bytes, outHandle, [&](void* context) {
            return indexedRanges
                ? JobSystem_ScheduleParallelForRange(func, context, &JobSystem_ReleaseJobContext, length, batchSize, claimGeom, dependency)
                : JobSystem_ScheduleParallelForBatchEx(func, context, &JobSystem_ReleaseJobContext, length, batchSize, claimGeom, dependency);
        });
    }

    void* JobSystem_ScheduleFor(IndexJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, void* dependency)
    {
        return ScheduleOwnedContext("JobSystem_ScheduleFor", context, cleanup, dependency, [&](const JobSystem::JobHandle& dep) {
            return JobSystem::Scheduler::ScheduleFor(func, context, length, cleanup, dep);
        });
    }

    void* JobSystem_ScheduleForBatch(BatchJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, void* dependency)
    {
        return ScheduleOwnedContext("JobSystem_ScheduleForBatch", context, cleanup, dependency, [&](const JobSystem::JobHandle& dep) {
            return JobSystem::Scheduler::ScheduleForBatch(func, context, length, cleanup, dep);
        });
    }

    void* JobSystem_ScheduleParallelForBatch(BatchJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, int batchSize, void* dependency)
    {
        // 旧导出：claimGeom 缺省 0（Auto）。
        return JobSystem_ScheduleParallelForBatchEx(func, context, cleanup, length, batchSize, 0, dependency);
    }

    // 调用点在代码里声明认领几何的入口。
    //   claimGeom: 0=Auto（默认）1=Spread（每 worker 独占连续段 + 空手尾部窃取）
    //              2=Adjacent（共享游标发相邻窗口；Melee 的空间复用靠它）
    //   只在 1/2 时生效；批表第四字段（显式声明）优先级更高。
    void* JobSystem_ScheduleParallelForBatchEx(BatchJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, int batchSize, int claimGeom, void* dependency)
    {
        return ScheduleBatchContext("JobSystem_ScheduleParallelForBatch", func, context, cleanup,
            length, batchSize, claimGeom, dependency, false);
    }

    void* JobSystem_ScheduleParallelForRange(BatchJobFunc func, void* context, ContextCleanupFunc cleanup,
        int length, int batchSize, int claimGeom, void* dependency)
    {
        return ScheduleBatchContext("JobSystem_ScheduleParallelForRange", func, context, cleanup,
            length, batchSize, claimGeom, dependency, true);
    }

    // 整批只返回一个句柄：只关心“全部完成”的调用方用它省掉逐作业状态。
    int JobSystem_ScheduleBatchSingle(const JobBatchDesc* descs, int count, void** outHandle)
    {
        if (!outHandle) return 0;
        *outHandle = nullptr;
        if (!descs || count <= 0) return 0;
        // 与批入口同一阈值：作业数太少时打包的固定开销不划算，交给调用方回退逐作业提交。
        if (count < 4) return 0;
        try
        {
            static thread_local std::vector<JobSystem::PackedPlainJobDesc> singleBuf;
            singleBuf.clear();
            singleBuf.reserve(static_cast<size_t>(count));
            for (int i = 0; i < count; ++i)
            {
                const JobBatchDesc& d = descs[i];
                if (!d.func || d.dependency) return 0;
                const bool ranged = d.kind == 2 && d.batchSize > 0 && d.length > 0 && d.length <= d.batchSize;
                if (d.kind != 0 && d.kind != 1 && !ranged) return 0;   // 多 tile 作业不走单句柄批
                singleBuf.push_back(JobSystem::PackedPlainJobDesc{
                    reinterpret_cast<JobFunc>(d.func),
                    d.context,
                    d.cleanup,
                    0,
                    ranged ? d.length : 0,
                    d.kind,
                    d.length });
            }
            const int n = JobSystem::SubmitPackedPlainJobsSingle(
                singleBuf.data(), count, outHandle);
            if (n == 0) singleBuf.clear();   // 未接管：context 所有权仍在调用方
            return n;
        }
        catch (...) { *outHandle = nullptr; return 0; }
    }

    int JobSystem_ScheduleBatch(const JobBatchDesc* descs, int count, void** outHandles)
    {
        if (!outHandles || count <= 0) return 0;
        std::fill_n(outHandles, count, nullptr);
        if (!descs) return 0;
        // 打包 fast path 的最小 run 长度：短 run 走逐描述符路径，避免为 1-3 个 job
        // 付一个 batch（BatchStorage + token 提交 + 退役）的固定成本。
        constexpr int kPackMinRun = 4;
        int ok = 0;
        // 单描述符提交；返回是否成功提交。
        auto submitOne = [&](int idx) -> bool {
            outHandles[idx] = nullptr;
            const JobBatchDesc& d0 = descs[idx];
            if (!d0.func) return false;
            JobSystem::JobHandle dep;
            if (d0.dependency)
            {
                auto* dependency = fromHandleAcquired(d0.dependency);
                if (!dependency) return false;
                dep = JobSystem::JobHandle(dependency, false);
            }
            JobSystem::JobHandle handle;
            switch (d0.kind)
            {
            case 0: // IJob
                handle = JobSystem::Scheduler::Schedule(
                    reinterpret_cast<JobFunc>(d0.func), d0.context, d0.cleanup, dep);
                break;
            case 1: // IJobFor
                handle = JobSystem::Scheduler::ScheduleFor(
                    reinterpret_cast<IndexJobFunc>(d0.func), d0.context, d0.length, d0.cleanup, dep);
                break;
            case 2: // IJobParallelFor（auto-batch 语义：batchFunc(ctx,start,count)）
                handle = JobSystem::Scheduler::ScheduleParallelForBatch(
                    reinterpret_cast<BatchJobFunc>(d0.func), d0.context, d0.length, d0.batchSize, d0.cleanup, dep);
                break;
            default:
                return false;
            }
            outHandles[idx] = toHandle(handle);
            return true;
        };
        try
        {
            {
                // deferNotify 窗口：本批 submit 结束后统一唤醒一次（异常路径由 DeferWindow 兜底）。
                DeferWindow deferWindow;
                // 打包描述符暂存：thread_local 复用容量，避免每帧一次大数组分配。
                static thread_local std::vector<JobSystem::PackedPlainJobDesc> packBuf;
                // 大批提交期间周期性唤醒：避免整批提交完才唤醒、worker 空转一段。
                auto wakeScheduler = JobSystem::LoadChaseLevScheduler();
                constexpr int kWakeEvery = 64;
                int i = 0;
                while (i < count)
                {
                    outHandles[i] = nullptr;
                    const JobBatchDesc& d = descs[i];
                    if (!d.func)
                    {
                        ++i;
                        continue;
                    }

                    // ---- 打包提交：连续、无依赖的 plain IJob（kind==0）合并为一个 batch ----
                    // 只合并"完全同形"的描述符（无依赖）。任一描述符带依赖即就地断开 run
                    // —— 依赖语义与 IJobFor/IJobParallelFor 的既有提交路径逐位不变。
                    // 单 tile 的描述符可以共用一个 batch：IJob，或 batchSize 覆盖完整长度的
                    // IJobParallelFor（恰好一个 tile），后者打包不改变并行度。
                    auto packable = [](const JobBatchDesc& desc) {
                        if (!desc.func || desc.dependency) return false;
                        if (desc.kind == 0 || desc.kind == 1) return true;
                        return desc.kind == 2 && desc.batchSize > 0 && desc.length > 0 &&
                            desc.length <= desc.batchSize;
                    };
                    if (packable(d))
                    {
                        int j = i;
                        while (j < count && packable(descs[j])) ++j;
                        const int runLen = j - i;
                        bool packed = false;
                        if (runLen >= kPackMinRun)
                        {
                            try
                            {
                                packBuf.clear();
                                packBuf.reserve(static_cast<size_t>(runLen));
                                for (int k = i; k < j; ++k)
                                {
                                    const bool ranged = descs[k].kind == 2;
                                    packBuf.push_back(JobSystem::PackedPlainJobDesc{
                                        reinterpret_cast<JobFunc>(descs[k].func),
                                        descs[k].context,
                                        descs[k].cleanup,
                                        0,
                                        ranged ? descs[k].length : 0,
                                        descs[k].kind,
                                        descs[k].length });
                                }
                                const int n = JobSystem::SubmitPackedPlainJobs(
                                    packBuf.data(), runLen, outHandles + i);
                                // 全有或全无：只有整段成功才接受打包结果；
                                // 否则整段回退逐描述符（打包未消费任何 context）。
                                if (n == runLen)
                                {
                                    ok += n;
                                    packed = true;
                                }
                                else if (n > 0)
                                {
                                    // 事务契约被打破时才可达：native 已接管前 n 个描述符，
                                    // 它们不得再提交一次；剩余 [i+n, j) 由调用方逐个提交。
                                    ok += n;
                                    for (int k = i + n; k < j; ++k)
                                        if (submitOne(k)) ++ok;
                                    i = j;
                                    continue;
                                }
                            }
                            catch (...)
                            {
                                // 降级：整段落入下方逐描述符路径。
                            }
                        }
                        if (packed)
                        {
                            i = j;
                            continue;
                        }
                        // 整段回退：逐描述符提交 run 内全部描述符（异常与既有路径一致地
                        // 穿透到外层 catch，返回已成功提交数）。
                        for (int k = i; k < j; ++k)
                        {
                            if (submitOne(k))
                            {
                                ++ok;
                                if (wakeScheduler && (ok % kWakeEvery) == 0) wakeScheduler->WakePending();
                            }
                        }
                        i = j;
                        continue;
                    }

                    // ---- 带依赖 / IJobFor / IJobParallelFor：逐描述符路径 ----
                    if (submitOne(i))
                    {
                        ++ok;
                        if (wakeScheduler && (ok % kWakeEvery) == 0) wakeScheduler->WakePending();
                    }
                    ++i;
                }
            }
            if (auto scheduler = JobSystem::LoadChaseLevScheduler())
                scheduler->WakePending();   // 统一唤醒一次
        }
        catch (...)
        {
            // OOM：返回已成功提交的数量，不穿透 C ABI。defer 窗口已 RAII 关闭但统一
            // 唤醒被跳过，此处补广播防止已提交批滞留无人唤醒。
            if (auto scheduler = JobSystem::LoadChaseLevScheduler())
                scheduler->WakePending();
        }
        return ok;
    }

    int JobSystem_TakeLastError(char* buffer, int capacity)
    {
        return JobSystem::TakeJobSystemError(buffer, capacity);
    }

    const char* JobSystem_CompleteChecked(void* handle)
    {
        if (!handle) return nullptr;
        if (JobSystem::IsExecutingJob())
            return "JobSystem_Complete cannot be called from an executing job.";
        auto* state = fromHandleAcquired(handle);
        if (!state) return "JobSystem_Complete received a stale or invalid handle.";
        // 把解析时取得的引用转移给临时 JobHandle；Complete 等待/抛异常期间 state 都不会被回收。
        return CaptureExecutionError([&] { JobSystem::JobHandle(state, false).Complete(); });
    }

    const char* JobSystem_CompleteWithPendingErrors(void* handle, int* pending)
    {
        const char* error = JobSystem_CompleteChecked(handle);
        if (pending) *pending = JobSystem::HasPendingStateExceptions() ? 1 : 0;
        return error;
    }

    const char* JobSystem_TakeCompletedError(void* handle)
    {
        auto* state = fromHandleAcquired(handle);
        if (!state) return nullptr;
        std::exception_ptr error;
        if (state->completed.load(std::memory_order_acquire))
            error = JobSystem::TakeStateException(state);
        JobSystem::ReleaseState(state);
        return error ? CaptureExecutionError([&] { std::rethrow_exception(error); }) : nullptr;
    }

    int JobSystem_HasCompletedError(void* handle)
    {
        auto* state = fromHandleAcquired(handle);
        if (!state) return 0;
        const bool has = state->completed.load(std::memory_order_acquire)
            && state->hasException.load(std::memory_order_acquire);
        JobSystem::ReleaseState(state);
        return has ? 1 : 0;
    }

    void JobSystem_Complete(void* handle)
    {
        JobSystem_CompleteChecked(handle);
    }

    const char* JobSystem_RunBatchChecked(BatchJobFunc func, void* context, int start, int count)
    {
        if (!func) return "Native batch function is missing.";
        if (count < 0) return "Native batch count cannot be negative.";
        return CaptureExecutionError([&]
        {
            JobSystem::EnterExecutionScope();
            try { func(context, start, count); }
            catch (...) { JobSystem::ExitExecutionScope(); throw; }
            JobSystem::ExitExecutionScope();
        });
    }

    const char* JobSystem_RunSingleChecked(JobFunc func, void* context)
    {
        if (!func) return "Native job function is missing.";
        return CaptureExecutionError([&]
        {
            JobSystem::EnterExecutionScope();
            try { func(context); }
            catch (...) { JobSystem::ExitExecutionScope(); throw; }
            JobSystem::ExitExecutionScope();
        });
    }

    uint64_t JobSystem_GetDiagnosticBatchId(void* handle)
    {
        // 读 handle 的 diagnosticBatchId。调用方须在 Complete 之后、Release 之前
        // 调用（此时 batch 必已 submit、id 已设置，且调用方引用使 state 存活）。
        if (!handle) return 0;
        auto* state = fromHandleAcquired(handle);
        if (!state) return 0;
        const uint64_t id = state->diagnosticBatchId.load(std::memory_order_acquire);
        JobSystem::ReleaseState(state);
        return id;
    }

    int JobSystem_GetWorkerSnapshots(WorkerSnapshot* buffer, int maxCount)
    {
        if (!buffer || maxCount <= 0) return 0;
        const int workerCount = std::min(JobSystem::CurrentWorkerCount(), JobSystem::kMaxTrackedWorkers);
        const int count = (maxCount < workerCount) ? maxCount : workerCount;
        for (int i = 0; i < count; ++i)
        {
            auto& snap = buffer[i];
            snap.workerIndex = i;
            snap.currentBatchId = JobSystem::g_workerCurrentBatchId[i].load(std::memory_order_relaxed);
            snap.currentTile = JobSystem::g_workerCurrentTile[i].load(std::memory_order_relaxed);
            snap.tileCount = JobSystem::g_workerBatchTileCount[i].load(std::memory_order_relaxed);
            snap.isActive = JobSystem::g_workerIsActive[i].load(std::memory_order_relaxed);
        }
        return count;
    }

    uint64_t JobSystem_CompleteAndRelease(void* handle)
    {
        // 接管调用方引用：等待完成后读 diagnosticBatchId，引用析构自动释放；
        // 即 C# 的 Complete+GetDiagnosticBatchId+ReleaseHandle 三合一（省 2 次 P/Invoke）。
        if (!handle) return 0;
        JobSystem::HandleState* state = fromHandleAcquired(handle);
        if (!state)
        {
            JobSystem::NoteStaleHandleRelease();
            return 0;
        }
        if (JobSystem::IsExecutingJob())
        {
            // 不能等待当前批次，但仍消费调用方传入的单一所有权，避免泄漏。
            JobSystem::ReleaseState(state);   // 解析时取得的临时引用
            JobSystem::ReleaseState(state);   // 消费调用方句柄引用
            return 0;
        }
        uint64_t id = 0;
        {
            JobSystem::JobHandle jobHandle(state, false); // 消费调用方句柄引用
            try
            {
                jobHandle.Complete();
            }
            catch (...) {}   // C++ 异常不穿透 C ABI
            id = state->diagnosticBatchId.load(std::memory_order_acquire);
        }
        JobSystem::ReleaseState(state); // 解析时取得的临时引用
        return id;
    }

    void JobSystem_SubmitDeferBump()
    {
        int depth = JobSystem::g_submitDeferDepth.load(std::memory_order_relaxed);
        while (depth != std::numeric_limits<int>::max()
            && !JobSystem::g_submitDeferDepth.compare_exchange_weak(
                depth, depth + 1, std::memory_order_relaxed, std::memory_order_relaxed)) {}
    }

    void JobSystem_SubmitDeferFlush()
    {
        int depth = JobSystem::g_submitDeferDepth.load(std::memory_order_relaxed);
        while (depth > 0
            && !JobSystem::g_submitDeferDepth.compare_exchange_weak(
                depth, depth - 1, std::memory_order_relaxed, std::memory_order_relaxed)) {}
        if (depth <= 1)   // 归零：统一唤醒一次；失配 Flush 保持 0，不下溢
        {
            if (auto scheduler = JobSystem::LoadChaseLevScheduler())
                scheduler->WakePending();
        }
    }

    void JobSystem_RetainHandle(void* handle)
    {
        if (!handle) return;
        // 解析时已在槽锁内取得一个引用；Retain 的语义就是把这个引用交给调用方。
        auto* state = fromHandleAcquired(handle);
        if (!state) return;
    }

    int JobSystem_IsCompleted(void* handle)
    {
        if (!handle) return 1;
        auto* state = fromHandleAcquired(handle);
        if (!state) return 1;
        const bool completed = state->completed.load(std::memory_order_acquire);
        JobSystem::ReleaseState(state);
        return completed ? 1 : 0;
    }

    void JobSystem_ReleaseHandle(void* handle)
    {
        if (!handle) return;
        auto* state = fromHandleAcquired(handle);
        // 句柄已被回收（陈旧）时解析为空：计入可观测计数，不做任何释放。
        if (!state) { JobSystem::NoteStaleHandleRelease(); return; }
        JobSystem::ReleaseState(state);   // 解析时取得的临时引用
        JobSystem::ReleaseState(state);   // 消费句柄自带的引用
    }

    void* JobSystem_RentJobContext(int bytes)
    {
        try { return JobSystem::ContextMemory::Rent(bytes); }
        catch (...) { return nullptr; }
    }

    void JobSystem_ReturnJobContext(void* context, int bytes)
    {
        try { JobSystem::ContextMemory::Return(context, bytes); }
        catch (...) { std::free(context); }
    }

    void JobSystem_ReleaseJobContext(void* context)
    {
        if (!context) return;
        constexpr int headerSize = 2 * sizeof(void*);
        auto* raw = static_cast<char*>(context) - headerSize;
        int bytes;
        std::memcpy(&bytes, raw, sizeof(bytes));
        JobSystem_ReturnJobContext(raw, bytes + headerSize);
    }

    uint64_t JobSystem_GetCurrentBatchId()
    {
        return JobSystem::g_currentBatchId;
    }

    void JobSystem_ReleaseHandles(void** handles, int count)
    {
        if (!handles || count <= 0) return;
        for (int i = 0; i < count; ++i)
        {
            if (!handles[i]) continue;
            JobSystem_ReleaseHandle(handles[i]);
        }
    }

    int JobSystem_CollectDependencyHandles(void* handle, void** outHandles, int capacity)
    {
        // 返回组合句柄的传递依赖句柄（每个带一个新引用，由调用方 ReleaseHandle）；
        // outHandles==nullptr 时只查询数量。用于 C# 包装原生组合句柄时收集子批异常。
        if (!handle) return 0;
        auto* state = fromHandleAcquired(handle);
        if (!state) return 0;
        const int count = JobSystem::CollectDependencyHandles(state, outHandles, capacity);
        JobSystem::ReleaseState(state);
        return count;
    }

    void* JobSystem_CombineDependencies(void** handles, int count)
    {
        if (count <= 0 || !handles)
            return nullptr;
        try
        {
            auto combined = JobSystem::CombineBorrowedHandles(handles, count);
            return toHandle(combined);
        }
        catch (...) { return nullptr; }
    }

    int64_t JobSystem_GetLiveHandleCount()
    {
        return JobSystem::g_liveHandleStates.load(std::memory_order_relaxed);
    }

    void JobSystem_GetHandleGenCounters(uint64_t* out, int count)
    {
        JobSystem::GetHandleGenCounters(out, count);
    }

    void* JobSystem_ScheduleChunkJob(
        ChunkJobFunc func,
        void* context,
        ContextCleanupFunc cleanup,
        const ChunkJobData* chunks,
        int chunkCount,
        void* dependency)
    {
        if (!func || chunkCount < 0 || (chunkCount > 0 && !chunks))
            return nullptr;
        try
        {
            auto dep = AcquireDependencyOrThrow(dependency);
            auto handle = JobSystem::Scheduler::ScheduleChunks(func, context, cleanup, chunks, chunkCount, dep, JobSystem::ChunkScheduleMode::PublishAssist, 0, 0);
            return toHandle(handle);
        }
        catch (const std::exception& ex)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkJob", ex.what());
            return nullptr;
        }
        catch (...)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkJob", "non-std exception");
            return nullptr;
        }
    }

    void* JobSystem_ScheduleChunkJobEx(
        ChunkJobFunc func,
        void* context,
        ContextCleanupFunc cleanup,
        const ChunkJobData* chunks,
        int chunkCount,
        void* dependency,
        int scheduleMode,
        int workerCap,
        int rangeSize,
        uint32_t unitGeneration)
    {
        if (!func || chunkCount < 0 || (chunkCount > 0 && !chunks))
            return nullptr;
        try
        {
            auto dep = AcquireDependencyOrThrow(dependency);
            const auto mode = ResolveChunkScheduleMode(scheduleMode);
            auto handle = JobSystem::Scheduler::ScheduleChunks(func, context, cleanup, chunks, chunkCount, dep, mode, workerCap, rangeSize, unitGeneration);
            return toHandle(handle);
        }
        catch (const std::exception& ex)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkJobEx", ex.what());
            return nullptr;
        }
        catch (...)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkJobEx", "non-std exception");
            return nullptr;
        }
    }

    void* JobSystem_ScheduleChunkRangeJobEx(
        ChunkRangeJobFunc func,
        void* context,
        ContextCleanupFunc cleanup,
        const ChunkJobData* chunks,
        int chunkCount,
        void* dependency,
        int scheduleMode,
        int workerCap,
        int rangeSize,
        uint32_t unitGeneration)
    {
        if (!func || chunkCount < 0 || (chunkCount > 0 && !chunks))
            return nullptr;
        try
        {
            auto dep = AcquireDependencyOrThrow(dependency);
            const auto mode = ResolveChunkScheduleMode(scheduleMode);
            auto handle = JobSystem::Scheduler::ScheduleChunkRanges(func, context, cleanup, chunks, chunkCount, dep, mode, workerCap, rangeSize, unitGeneration);
            return toHandle(handle);
        }
        catch (const std::exception& ex)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkRangeJobEx", ex.what());
            return nullptr;
        }
        catch (...)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleChunkRangeJobEx", "non-std exception");
            return nullptr;
        }
    }

    void* JobSystem_ScheduleEntityBatchJobEx(
        EntityBatchRangeJobFunc func,
        void* context,
        ContextCleanupFunc cleanup,
        const EntityBatchData* batches,
        int batchCount,
        void* dependency,
        int scheduleMode,
        int workerCap,
        int rangeSize,
        int jobKind,
        uint32_t unitGeneration)
    {
        try
        {
            if (!func || batchCount < 0 || (batchCount > 0 && !batches))
                throw std::invalid_argument("JobSystem: invalid entity batch arguments.");
            auto dep = AcquireDependencyOrThrow(dependency);
            const auto mode = ResolveChunkScheduleMode(scheduleMode);
            const auto kind = jobKind == 0
                ? JobSystem::EcsJobKind::Chunk
                : JobSystem::EcsJobKind::Entity;
            auto handle = JobSystem::Scheduler::ScheduleEntityBatches(func, context, cleanup, batches, batchCount, dep, mode, workerCap, rangeSize, kind, unitGeneration);
            return toHandle(handle);
        }
        catch (const std::exception& ex)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleEntityBatchJobEx", ex.what());
            return nullptr;
        }
        catch (...)
        {
            JobSystem::ReportScheduleFailure("JobSystem_ScheduleEntityBatchJobEx", "non-std exception");
            return nullptr;
        }
    }

    // 同步执行：直接调适配器，不建状态、不发布句柄；异常留给托管侧取走。
    void* JobSystem_RunEntityBatchSyncEx(
        EntityBatchRangeJobFunc func,
        void* context,
        const EntityBatchData* batches,
        int batchCount,
        int jobKind,
        uint32_t unitGeneration)
    {
        (void)jobKind;
        (void)unitGeneration;
        if (!func || batchCount < 0 || (batchCount > 0 && !batches))
        {
            std::snprintf(executionError, sizeof(executionError), "JobSystem: invalid entity batch arguments.");
            return nullptr;
        }
        if (CaptureExecutionError([&]
        {
            JobSystem::EnterExecutionScope();
            try { func(context, batches, 0, batchCount); }
            catch (...) { JobSystem::ExitExecutionScope(); throw; }
            JobSystem::ExitExecutionScope();
        })) return nullptr;
        executionError[0] = '\0';
        return reinterpret_cast<void*>(1);
    }

    const char* JobSystem_GetSyncRunError()
    {
        return executionError[0] == '\0' ? nullptr : executionError;
    }

    void* JobSystem_ScheduleAndCompleteEntityBatchJobEx(
        EntityBatchRangeJobFunc func,
        void* context,
        ContextCleanupFunc cleanup,
        const EntityBatchData* batches,
        int batchCount,
        void* dependency,
        int scheduleMode,
        int workerCap,
        int rangeSize,
        int jobKind,
        uint32_t unitGeneration)
    {
        void* result = nullptr;
        const char* error = CaptureExecutionError([&] {
            if (!func || batchCount < 0 || (batchCount > 0 && !batches))
                throw std::invalid_argument("JobSystem: invalid entity batch arguments.");
            auto dep = AcquireDependencyOrThrow(dependency);
            const auto mode = ResolveChunkScheduleMode(scheduleMode);
            // 一步完成 Schedule+Complete，消除 P/Invoke 往返（主线程尽早进入 assist）
            const auto kind = jobKind == 0
                ? JobSystem::EcsJobKind::Chunk
                : JobSystem::EcsJobKind::Entity;
            auto handle = JobSystem::Scheduler::ScheduleEntityBatches(func, context, cleanup, batches, batchCount, dep, mode, workerCap, rangeSize, kind, unitGeneration);
            handle.Complete();
            result = toHandle(handle);
        });
        if (error) return nullptr;
        executionError[0] = '\0';
        return result;
    }

    uint32_t JobSystem_GetStatsSize()
    {
        // 布局防御：必须与 C# NativeJobSystemStats（Marshal.SizeOf）相等。
        // 新增统计字段时若不同步，C# GetStats 会越界写 → 堆损坏。
        return static_cast<uint32_t>(sizeof(JobSystemStatsNative));
    }

    uint64_t JobSystem_GetStatsLayoutFingerprint()
    {
        return JobStatsLayoutFingerprint();
    }

    void JobSystem_GetStats(JobSystemStatsNative* stats)
    {
        if (!stats) return;
        // GetStatsSnapshot drains backend batches. Calling it from a native job
        // would wait for the current batch and deadlock the worker.
        if (JobSystem::IsExecutingJob())
        {
            *stats = JobSystemStatsNative{};
            return;
        }
        JobSystem::JobSystemStatsSnapshot snapshot{};
        JobSystem::GetStatsSnapshot(&snapshot);
        std::memcpy(stats, &snapshot, sizeof(*stats));
    }

    JOB_API void JobSystem_ConfigureClaim(int spanElems, int batchCap, int adaptiveEnabled)
    {
        JobSystem::SetClaimConfig(spanElems, batchCap, adaptiveEnabled);
    }

    namespace
    {
        bool FindConfigKey(const char* name, JobSystemConfig::Key& key)
        {
            if (name == nullptr) return false;
            for (int32_t i = 0; i < static_cast<int32_t>(JobSystemConfig::Key::Count); ++i)
            {
                const auto candidate = static_cast<JobSystemConfig::Key>(i);
                const char* envName = JobSystemConfig::EnvName(candidate);
                if (envName != nullptr && std::strcmp(envName, name) == 0)
                {
                    key = candidate;
                    return true;
                }
            }
            return false;
        }
    }

    JOB_API int32_t JobSystem_ConfigureSetting(const char* name, const char* value)
    {
        JobSystemConfig::Key key;
        if (!FindConfigKey(name, key)) return 0;
        if (!JobSystemConfig::SetRaw(key, value)) return 0;
        JobSystem::RefreshRuntimeConfig();
        return 1;
    }

    JOB_API const char* JobSystem_GetSettingValue(const char* name)
    {
        JobSystemConfig::Key key;
        if (!FindConfigKey(name, key)) return nullptr;
        return JobSystemConfig::GetRaw(key);
    }

    JOB_API void JobSystem_ReportStartup()
    {
        JobSystem::LoadBannerFlush();
    }

    JOB_API void JobSystem_ReportSummary()
    {
        JobSystem::Scheduler::ReportSummary();
    }
    void JobSystem_ResetStats()
    {
        // ResetStatsSnapshot has the same wait contract as GetStatsSnapshot.
        // The C# facade throws before reaching this export, while native users
        // receive a safe no-op instead of self-deadlocking.
        if (JobSystem::IsExecutingJob()) return;
        JobSystem::ResetStatsSnapshot();
    }

    // `ENTJOY_WAKE_POLL` 生效证据（见 Exports.h 的说明）。
    void JobSystem_GetWakePollCounters(unsigned long long* skips, unsigned long long* wakes)
    {
        // 计数走 thread_local 累加（热路径不写全局原子）⇒ 读取前先把本线程的尾巴合并进来，
        // 否则最近 <1024 次派发读不到（调用方通常是提交线程，正是计数的主要来源）。
        JobSystem::WakePollFlushCurrentThread();
        if (skips) *skips = JobSystem::g_wakePollSkips.load(std::memory_order_relaxed);
        if (wakes) *wakes = JobSystem::g_wakePollWakes.load(std::memory_order_relaxed);
    }

    // 认领几何生效证据（见 Exports.h）。
    void JobSystem_GetClaimGeomCounters(unsigned long long* spread, unsigned long long* adjacent,
                                        unsigned long long* autoDecl)
    {
        if (spread) *spread = JobSystem::g_claimGeomDeclSpread.load(std::memory_order_relaxed);
        if (adjacent) *adjacent = JobSystem::g_claimGeomDeclAdjacent.load(std::memory_order_relaxed);
        if (autoDecl) *autoDecl = JobSystem::g_claimGeomDeclAuto.load(std::memory_order_relaxed);
    }

    void JobSystem_SetTimingDiagnostics(int enabled)
    {
        JobSystem::SetTimingDiagnosticsEnabled(enabled != 0);
    }

    // 主线程 assist 运行时开关。默认关闭，由 API 控制。
    // g_mainThreadAssistEnabled 声明于 JobSystemInternal.h（namespace JobSystem 内）
    void JobSystem_SetMainThreadAssist(int enabled)
    {
        JobSystem::g_mainThreadAssistEnabled.store(enabled != 0, std::memory_order_relaxed);
    }

    // CPU 亲和性运行时开关：立即应用到主线程 + 所有 worker。
    void JobSystem_SetWorkerAffinity(int enabled)
    {
        JobSystem::g_workerAffinityEnabled.store(
            enabled != 0, std::memory_order_relaxed);
        // worker：遍历已启动线程设置/清除亲和性
        if (auto scheduler = JobSystem::LoadChaseLevScheduler())
            scheduler->ApplyAffinity(enabled != 0);
        // 主线程：绑定核心 0 或清除
#if defined(_WIN32)
        if (enabled)
            JobSystem::BindCurrentThreadToLogicalProcessor(0);
        else
            JobSystem::ClearCurrentThreadAffinity();
#endif
    }

    // ======================== Profiler API ========================

    void JobProfiler_SetEnabled(int enabled)
    {
        g_profilerEnabled.store(enabled != 0, std::memory_order_release);
        if (!enabled) {
            g_profilerBuffer.Clear();
        }
    }

    int JobProfiler_IsEnabled()
    {
        return g_profilerEnabled.load(std::memory_order_acquire) ? 1 : 0;
    }

    int JobProfiler_ReadAll(struct ProfilerEntry* buffer, int maxCount)
    {
        if (!buffer || maxCount <= 0) return 0;
        return static_cast<int>(g_profilerBuffer.ReadAll(static_cast<size_t>(maxCount), buffer));
    }

    void JobProfiler_Clear()
    {
        g_profilerBuffer.Clear();
    }

    void Trace_SetEnabled(int enabled)
    {
        JobSystem::TraceSetEnabled(enabled != 0);
    }

    int Trace_IsEnabled()
    {
        return JobSystem::TraceIsEnabled() ? 1 : 0;
    }

    int Trace_ReadAll(JobSystem::TraceEvent* buffer, int maxCount)
    {
        return JobSystem::TraceReadAll(buffer, maxCount);
    }

    uint64_t Trace_DroppedEvents()
    {
        return JobSystem::TraceDroppedEvents();
    }

    void Trace_Clear()
    {
        JobSystem::TraceClear();
    }

} // extern "C"
