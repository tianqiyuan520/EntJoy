#pragma once

#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cctype>
#include <cmath>
#include <mutex>
#include <optional>
#include <string>

// 调度器可调参数的唯一来源：类型、默认值、解析/范围、冻结策略与设置键都在表内。
// ENTJOY_* 键名仅用于代码侧设置 API 与诊断名；不会读取进程环境变量。
// 显式覆盖只作用于写入它的模块；头文件内的 inline 状态不跨 DLL。
namespace JobSystemConfig
{
    enum class Key : int32_t
    {
        JobWorkers = 0,
        WorkerAffinity,
        SpinBusy,
        SpinNeedsWork,
        JobPin,
        JobTopoDump,
        Stats,
        DiagTiming,
        DiagJcc,
        DiagNativeSched,
        DiagNativePhase,
        DiagE1,
        DiagE1Ms,
        MainAssist,
        PhysCapSmallJob,
        TilesUniform,
        TilesUniformAll,
        TileFastpath,
        TilesPerWorker,
        MinTilesPerWorker,
        SingleTileWorkNs,
        WakePoll,
        JobCostCache,
        JccVerbose,
        JccRobust,
        JccTargetUs,
        ClaimBatch,
        ClaimSpan,
        ClaimAdapt,
        ClaimStat,
        ForceInnerBatch,
        JobTileTrace,
        JobBatchTableDump,
        JobBatchTable,
        JobBatchByName,
        Count
    };

    enum class ValueType : uint8_t { Bool, Int, Double, String };
    enum class BoolMode : uint8_t
    {
        OneTrueDefaultFalse,
        ZeroFalseDefaultTrue,
        OneTrueDefaultTrue,
        TruthyDefaultFalse,
    };
    enum class StartupPolicy : uint8_t { StartupOnly, RuntimeWritable };

    struct Entry
    {
        const char* env = nullptr; // 设置键名（保留 ENTJOY_* 命名），不是环境变量来源。
        ValueType type = ValueType::String;
        BoolMode boolMode = BoolMode::OneTrueDefaultFalse;
        StartupPolicy policy = StartupPolicy::StartupOnly;
        bool defaultBool = false;
        int32_t defaultInt = 0;
        int32_t minInt = 0;
        int32_t maxInt = 0;
        bool clampInt = false;
        double defaultDouble = 0.0;
        double minDouble = 0.0;
        double maxDouble = 0.0;
        bool clampDouble = false;
        const char* defaultString = nullptr;
        bool hasOverride = false;
        std::string overrideValue;
    };

    inline Entry BoolEntry(const char* env, bool def, BoolMode mode,
        StartupPolicy policy = StartupPolicy::StartupOnly)
    {
        Entry e{}; e.env = env; e.type = ValueType::Bool; e.defaultBool = def; e.boolMode = mode; e.policy = policy;
        return e;
    }
    inline Entry IntEntry(const char* env, int32_t def, int32_t min, int32_t max, bool clamp,
        StartupPolicy policy = StartupPolicy::StartupOnly)
    {
        Entry e{}; e.env = env; e.type = ValueType::Int; e.defaultInt = def; e.minInt = min; e.maxInt = max;
        e.clampInt = clamp; e.policy = policy; return e;
    }
    inline Entry DoubleEntry(const char* env, double def, double min, double max, bool clamp,
        StartupPolicy policy = StartupPolicy::StartupOnly)
    {
        Entry e{}; e.env = env; e.type = ValueType::Double; e.defaultDouble = def; e.minDouble = min; e.maxDouble = max;
        e.clampDouble = clamp; e.policy = policy; return e;
    }
    inline Entry StringEntry(const char* env, const char* def,
        StartupPolicy policy = StartupPolicy::StartupOnly)
    {
        Entry e{}; e.env = env; e.type = ValueType::String; e.defaultString = def; e.policy = policy; return e;
    }

    inline Entry* Entries()
    {
        static Entry table[static_cast<int32_t>(Key::Count)] = {
            IntEntry("ENTJOY_JOB_WORKERS", 0, 0, 64, true),
            BoolEntry("ENTJOY_WORKER_AFFINITY", false, BoolMode::TruthyDefaultFalse),
            IntEntry("ENTJOY_SPIN_BUSY", 8192, 1, 2147483647, false),
            BoolEntry("ENTJOY_SPIN_NEEDS_WORK", true, BoolMode::ZeroFalseDefaultTrue),
            StringEntry("ENTJOY_JOB_PIN", "none"),
            BoolEntry("ENTJOY_JOB_TOPO_DUMP", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_STATS", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_DIAG_TIMING", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_DIAG_JCC", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_DIAG_NATIVE_SCHED", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_DIAG_NATIVE_PHASE", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_DIAG_E1", false, BoolMode::OneTrueDefaultFalse),
            IntEntry("ENTJOY_DIAG_E1_MS", 3000, 50, 600000, false),
            BoolEntry("ENTJOY_MAIN_ASSIST", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_PHYSCAP_SMALLJOB", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_TILES_UNIFORM", true, BoolMode::OneTrueDefaultTrue),
            BoolEntry("ENTJOY_TILES_UNIFORM_ALL", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_TILE_FASTPATH", true, BoolMode::OneTrueDefaultTrue),
            IntEntry("ENTJOY_TILES_PER_WORKER", 0, 1, 2147483647, false),
            IntEntry("ENTJOY_MIN_TILES_PER_WORKER", 8, 0, 2147483647, false),
            DoubleEntry("ENTJOY_SINGLETILE_WORK_NS", 3000.0, 0.0, 1000000.0, false),
            BoolEntry("ENTJOY_WAKE_POLL", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_JOB_COST_CACHE", true, BoolMode::ZeroFalseDefaultTrue),
            BoolEntry("ENTJOY_JCC_VERBOSE", false, BoolMode::OneTrueDefaultFalse),
            BoolEntry("ENTJOY_JCC_ROBUST", false, BoolMode::OneTrueDefaultFalse),
            DoubleEntry("ENTJOY_JCC_TARGET_US", 6400.0, 1.0, 100000.0, false),
            IntEntry("ENTJOY_CLAIM_BATCH", 0, 0, 4096, true),
            IntEntry("ENTJOY_CLAIM_SPAN", 1024, 0, 16384, true),
            BoolEntry("ENTJOY_CLAIM_ADAPT", true, BoolMode::OneTrueDefaultTrue),
            BoolEntry("ENTJOY_CLAIM_STAT", false, BoolMode::OneTrueDefaultFalse),
            IntEntry("ENTJOY_FORCE_INNER_BATCH", 0, 0, 1048576, true),
            IntEntry("ENTJOY_JOB_TILE_TRACE", 0, 0, 64, true),
            BoolEntry("ENTJOY_JOB_BATCH_TABLE_DUMP", false, BoolMode::OneTrueDefaultFalse,
                StartupPolicy::RuntimeWritable),
            StringEntry("ENTJOY_JOB_BATCH_TABLE", ""),
            StringEntry("ENTJOY_JOB_BATCH_BY_NAME", ""),
        };
        return table;
    }

    inline Entry& At(Key key)
    {
        const int32_t index = static_cast<int32_t>(key);
        if (index < 0 || index >= static_cast<int32_t>(Key::Count))
            std::abort();
        return Entries()[index];
    }

    inline const char* EnvName(Key key) { return At(key).env; }

    inline std::mutex& ConfigMutex()
    {
        static std::mutex mutex;
        return mutex;
    }

    inline bool& FrozenFlag()
    {
        static bool frozen = false;
        return frozen;
    }

    inline bool FreezeStartup()
    {
        std::lock_guard<std::mutex> lock(ConfigMutex());
        FrozenFlag() = true;
        return true;
    }

    inline bool IsFrozen()
    {
        std::lock_guard<std::mutex> lock(ConfigMutex());
        return FrozenFlag();
    }

    inline bool IsWritable(Key key)
    {
        return !FrozenFlag() || At(key).policy == StartupPolicy::RuntimeWritable;
    }

    inline std::optional<std::string> GetValue(Key key)
    {
        std::lock_guard<std::mutex> lock(ConfigMutex());
        Entry& entry = At(key);
        if (!entry.hasOverride) return std::nullopt;
        return entry.overrideValue;
    }

    inline const char* GetRaw(Key key)
    {
        thread_local std::string snapshots[static_cast<int32_t>(Key::Count)];
        auto value = GetValue(key);
        if (!value) return nullptr;
        std::string& snapshot = snapshots[static_cast<int32_t>(key)];
        snapshot = std::move(*value);
        return snapshot.c_str();
    }

    inline bool SetRaw(Key key, const char* utf8)
    {
        std::lock_guard<std::mutex> lock(ConfigMutex());
        Entry& entry = At(key);
        if (!IsWritable(key)) return false;
        if (utf8 == nullptr)
        {
            entry.hasOverride = false;
            entry.overrideValue.clear();
            return true;
        }
        entry.overrideValue = utf8;
        entry.hasOverride = true;
        return true;
    }

    inline bool GetBool(Key key)
    {
        const Entry& entry = At(key);
        auto value = GetValue(key);
        if (!value) return entry.defaultBool;
        const char* raw = value->c_str();
        switch (entry.boolMode)
        {
            case BoolMode::OneTrueDefaultFalse: return raw[0] == '1';
            case BoolMode::ZeroFalseDefaultTrue: return raw[0] != '0';
            case BoolMode::OneTrueDefaultTrue: return raw[0] == '1';
            case BoolMode::TruthyDefaultFalse:
            {
                char lower[8]{};
                for (int i = 0; i < 7 && raw[i] != '\0'; ++i)
                    lower[i] = static_cast<char>(std::tolower(static_cast<unsigned char>(raw[i])));
                return std::strcmp(lower, "1") == 0 || std::strcmp(lower, "true") == 0
                    || std::strcmp(lower, "on") == 0;
            }
        }
        return entry.defaultBool;
    }

    inline int32_t GetInt(Key key)
    {
        const Entry& entry = At(key);
        auto value = GetValue(key);
        if (!value) return entry.defaultInt;
        const char* raw = value->c_str();
        char* end = nullptr;
        long long parsed = std::strtoll(raw, &end, 10);
        if (end == raw || *end != '\0') return entry.defaultInt;
        if (parsed < entry.minInt)
            return entry.clampInt ? entry.minInt : entry.defaultInt;
        if (parsed > entry.maxInt)
            return entry.clampInt ? entry.maxInt : entry.defaultInt;
        return static_cast<int32_t>(parsed);
    }

    inline double GetDouble(Key key)
    {
        const Entry& entry = At(key);
        auto value = GetValue(key);
        if (!value) return entry.defaultDouble;
        const char* raw = value->c_str();
        char* end = nullptr;
        double parsed = std::strtod(raw, &end);
        if (end == raw || *end != '\0') return entry.defaultDouble;
        if (!std::isfinite(parsed)) return entry.defaultDouble;
        if (parsed < entry.minDouble)
            return entry.clampDouble ? entry.minDouble : entry.defaultDouble;
        if (parsed > entry.maxDouble)
            return entry.clampDouble ? entry.maxDouble : entry.defaultDouble;
        return parsed;
    }

    inline void SetInt(Key key, int32_t value)
    {
        char buffer[32];
        std::snprintf(buffer, sizeof(buffer), "%d", value);
        SetRaw(key, buffer);
    }

    inline const char* GetString(Key key) { return GetRaw(key); }
    inline void SetString(Key key, const char* value) { SetRaw(key, value); }
}
