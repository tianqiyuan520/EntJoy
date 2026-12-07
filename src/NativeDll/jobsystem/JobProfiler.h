#pragma once

#include <atomic>
#include <cstdint>
#include <chrono>
#include <cstring>
#include <algorithm>

namespace JobSystem
{
    enum class TraceEventType : uint16_t
    {
        Publish,
        CompleteEnter,
        Claim,
        ExecuteBegin,
        ExecuteEnd,
        FinalizeBegin,
        HandleComplete,
        Park,
        Wake
    };

    struct TraceEvent
    {
        uint64_t timestampNs;
        uint64_t sequence;
        uint64_t batchId;
        int32_t tileIndex;
        int32_t entityStart;
        int32_t entityCount;
        int32_t threadId;
        int32_t processorIndex;
        int16_t workerIndex;
        uint16_t eventType;
    };

    inline constexpr int kMaxTraceEventsPerThread = 4096;

    // trace 开关（定义见 JobProfiler.cpp）。调用方热路径用它做快速守卫：
    // trace 关闭时跳过 PushTraceEvent（内联 relaxed load，零 call 开销）。
    extern std::atomic<bool> g_traceEnabled;

    void TraceSetEnabled(bool enabled) noexcept;
    void TracePrepareCurrentThread() noexcept;
    bool TraceIsEnabled() noexcept;
    int TraceReadAll(TraceEvent* buffer, int maxCount) noexcept;
    uint64_t TraceDroppedEvents() noexcept;
    void TraceClear() noexcept;
    void PushTraceEvent(
        TraceEventType type,
        uint64_t batchId,
        int tileIndex,
        int entityStart,
        int entityCount) noexcept;
}

// 单条 Profiler 记录。
struct alignas(16) ProfilerEntry {
    uint64_t jobNameHash;   // Job 名称哈希 (用于聚合)
    uint64_t startCycles;   // 开始时间戳 (std::chrono::steady_clock)
    uint64_t endCycles;     // 结束时间戳
    int32_t  threadIndex;   // Worker 线程索引 (-1 表示未知)
    int32_t  jobType;       // 作业类型: 0=IJob, 1=IJobFor, 2=ParallelFor, 3=ParallelForBatch, 4=Chunk
};

// 无锁环形缓冲区 (多生产者单消费者)
class ProfilerRingBuffer {
public:
    static constexpr size_t kMaxEntries = 1 << 18; // 256K 条目, ~16MB

    ProfilerRingBuffer() = default;

    // 写入一条记录 (多生产者安全)
    // 每槽写锁串行化极端环绕下的多个写者，原子字段保证读者与覆盖写无数据竞争。
    // seqlock 让读者跳过写入中的槽。
    void Push(const ProfilerEntry& e) {
        size_t idx = head_.fetch_add(1, std::memory_order_relaxed) & (kMaxEntries - 1);
        while (writer_[idx].test_and_set(std::memory_order_acquire)) {}
        seq_[idx].fetch_add(1, std::memory_order_acquire);   // 奇：写中
        entries_[idx].jobNameHash.store(e.jobNameHash, std::memory_order_relaxed);
        entries_[idx].startCycles.store(e.startCycles, std::memory_order_relaxed);
        entries_[idx].endCycles.store(e.endCycles, std::memory_order_relaxed);
        entries_[idx].threadIndex.store(e.threadIndex, std::memory_order_relaxed);
        entries_[idx].jobType.store(e.jobType, std::memory_order_relaxed);
        seq_[idx].fetch_add(1, std::memory_order_release);   // 偶：写完
        writer_[idx].clear(std::memory_order_release);
    }

    // 读取最近的 maxCount 条记录 (消费者)
    size_t Read(size_t maxCount, ProfilerEntry* dst) {
        size_t current = head_.load(std::memory_order_acquire);
        size_t avail = std::min({ maxCount, current, kMaxEntries });
        if (avail == 0) return 0;

        size_t start = (current - avail) & (kMaxEntries - 1);
        size_t n = 0;
        for (size_t i = 0; i < avail; ++i) {
            size_t slot = (start + i) & (kMaxEntries - 1);
            uint64_t s1 = seq_[slot].load(std::memory_order_acquire);
            if (s1 & 1) continue;                 // 写中，跳过
            dst[n] = LoadEntry(slot);
            uint64_t s2 = seq_[slot].load(std::memory_order_acquire);
            if (s1 != s2) continue;               // 读期间被写，跳过（极少）
            ++n;
        }
        return n;
    }

    // 读取并清空 (消费者)
    // 注意: exchange(0) 与并发 Push 存在竞态 — 已在 fetch_add 拿到高索引的
    // 生产者写入的 slot 可能已被消费者读取过。此为诊断基础设施，
    // 允许少量丢失/重复条目，不影响正确性。
    size_t ReadAll(size_t maxCount, ProfilerEntry* dst) {
        size_t current = head_.exchange(0, std::memory_order_acq_rel);
        size_t avail = std::min({ maxCount, current, kMaxEntries });
        if (avail == 0) return 0;

        size_t start = (current - avail) & (kMaxEntries - 1);
        size_t n = 0;
        for (size_t i = 0; i < avail; ++i) {
            size_t slot = (start + i) & (kMaxEntries - 1);
            uint64_t s1 = seq_[slot].load(std::memory_order_acquire);
            if (s1 & 1) continue;
            dst[n] = LoadEntry(slot);
            uint64_t s2 = seq_[slot].load(std::memory_order_acquire);
            if (s1 != s2) continue;
            ++n;
        }
        return n;
    }

    void Clear() {
        head_.store(0, std::memory_order_release);
    }

    size_t Count() const {
        return head_.load(std::memory_order_acquire);
    }

private:
    struct AtomicProfilerEntry {
        std::atomic<uint64_t> jobNameHash{ 0 };
        std::atomic<uint64_t> startCycles{ 0 };
        std::atomic<uint64_t> endCycles{ 0 };
        std::atomic<int32_t> threadIndex{ 0 };
        std::atomic<int32_t> jobType{ 0 };
    };

    ProfilerEntry LoadEntry(size_t slot) const {
        return ProfilerEntry{
            entries_[slot].jobNameHash.load(std::memory_order_relaxed),
            entries_[slot].startCycles.load(std::memory_order_relaxed),
            entries_[slot].endCycles.load(std::memory_order_relaxed),
            entries_[slot].threadIndex.load(std::memory_order_relaxed),
            entries_[slot].jobType.load(std::memory_order_relaxed) };
    }

    std::atomic<size_t> head_{ 0 };
    std::atomic<uint64_t> seq_[kMaxEntries]{};   // 偶=写完，奇=写中
    std::atomic_flag writer_[kMaxEntries]{};
    AtomicProfilerEntry entries_[kMaxEntries];
};

// 全局 Profiler 实例 (先声明，供 ProfilerScope 使用)
extern ProfilerRingBuffer g_profilerBuffer;
extern std::atomic<bool> g_profilerEnabled;

// ProfilerScope RAII 计时器 - 仅在 profiler 启用时记录
class ProfilerScope {
    uint64_t nameHash_;
    int32_t  threadIndex_;
    int32_t  jobType_;
    std::chrono::steady_clock::time_point start_;
    ProfilerRingBuffer* buffer_;
    bool active_;
public:
    ProfilerScope(ProfilerRingBuffer* buffer, uint64_t nameHash, int32_t threadIndex, int32_t jobType)
        : nameHash_(nameHash)
        , threadIndex_(threadIndex)
        , jobType_(jobType)
        , buffer_(buffer)
        , active_(buffer_ && g_profilerEnabled.load(std::memory_order_relaxed))
    {
        if (active_) {
            start_ = std::chrono::steady_clock::now();
        }
    }

    ~ProfilerScope() {
        if (active_) {
            auto end = std::chrono::steady_clock::now();
            ProfilerEntry entry;
            entry.jobNameHash = nameHash_;
            entry.startCycles = static_cast<uint64_t>(start_.time_since_epoch().count());
            entry.endCycles   = static_cast<uint64_t>(end.time_since_epoch().count());
            entry.threadIndex = threadIndex_;
            entry.jobType     = jobType_;
            buffer_->Push(entry);
        }
    }

    // 手动记录完成 (用于提前结束计时)
    void Complete() {
        if (active_) {
            auto end = std::chrono::steady_clock::now();
            ProfilerEntry entry;
            entry.jobNameHash = nameHash_;
            entry.startCycles = static_cast<uint64_t>(start_.time_since_epoch().count());
            entry.endCycles   = static_cast<uint64_t>(end.time_since_epoch().count());
            entry.threadIndex = threadIndex_;
            entry.jobType     = jobType_;
            buffer_->Push(entry);
            active_ = false; // 防止析构时重复写入
        }
    }
};

// Worker 线程索引管理
class WorkerIndexManager {
public:
    // 分配一个新的 worker 索引
    static int AllocateIndex() {
        static std::atomic<int> nextIndex{ 0 };
        return nextIndex.fetch_add(1, std::memory_order_relaxed);
    }

    // 获取当前线程的索引（注意：Get/Set 共享同一个 thread_local）
    static int GetCurrentIndex() {
        return CurrentIndexRef();
    }

    // 设置当前线程的索引
    static void SetCurrentIndex(int index) {
        CurrentIndexRef() = index;
    }

private:
    // 所有访问统一经过此函数返回的引用，确保跨函数共享同一个 thread_local
    static int& CurrentIndexRef() {
        thread_local int tls_index = -1;
        return tls_index;
    }
public:
};
