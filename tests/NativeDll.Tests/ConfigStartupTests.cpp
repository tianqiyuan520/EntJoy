#include "JobSystemConfig.h"
#include "JobSystem.h"
#include "JobSystemInternal.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <string>

namespace
{
    int failures = 0;

    void Require(bool condition, const char* message)
    {
        if (!condition)
        {
            std::fprintf(stderr, "FAIL %s\n", message);
            ++failures;
        }
    }
}

int main()
{
    using namespace JobSystemConfig;

#if defined(_WIN32)
    _putenv_s("ENTJOY_SPIN_BUSY", "123");
#else
    setenv("ENTJOY_SPIN_BUSY", "123", 1);
#endif
    Require(GetInt(Key::SpinBusy) == 8192, "environment variables are not a configuration source");
    Require(SetRaw(Key::JobBatchTable, "1234:32"), "pre-start batch table write accepted");
    Require(SetRaw(Key::JobWorkers, "3"), "pre-start worker count write accepted");
    Require(SetRaw(Key::JobBatchTableDump, "1"), "pre-start runtime dump write accepted");
    Require(SetRaw(Key::TilesPerWorker, "0"), "pre-start invalid tiles-per-worker write accepted");
    Require(SetRaw(Key::JccTargetUs, "nan"), "pre-start NaN target write accepted");
    Require(GetDouble(Key::JccTargetUs) == 6400.0, "NaN double falls back to default");
    Require(SetRaw(Key::JccTargetUs, "1234.5"), "pre-start valid double write accepted");
    Require(GetDouble(Key::JccTargetUs) == 1234.5, "valid double override is readable");
    Require(GetInt(Key::TilesPerWorker) == 0, "zero tiles-per-worker stays zero for caller fallback");
    Require(GetBool(Key::TilesUniform), "unset default-true bool");

    JobSystem::Scheduler::Initialize(0);
    Require(JobSystem::g_numThreads.load(std::memory_order_relaxed) == 3,
        "pre-start worker override takes effect at Initialize");
    Require(JobSystem::LookupJobBatch(0x1234u) == 32u,
        "pre-start batch table override takes effect at Initialize");
    Require(JobSystem::g_jobBatchTableDump.load(std::memory_order_relaxed),
        "pre-start dump flag applies at Initialize");

    JobSystem::Scheduler::ConfigureTilesPerWorker(8);
    Require(JobSystem::g_configuredTilesPerWorker.load(std::memory_order_relaxed) == 8,
        "invalid tiles-per-worker falls back to caller value");

    Require(!SetRaw(Key::JobWorkers, "5"), "startup-only key rejects writes after freeze");
    Require(JobSystem::g_numThreads.load(std::memory_order_relaxed) == 3,
        "rejected startup write does not alter running worker count");
    Require(SetRaw(Key::JobBatchTableDump, "0"), "runtime-writable dump accepts writes after freeze");
    JobSystem::RefreshRuntimeConfig();
    Require(!JobSystem::g_jobBatchTableDump.load(std::memory_order_relaxed),
        "runtime dump update is visible immediately");
    Require(!SetRaw(Key::JccTargetUs, "1200.5"), "startup-only double write rejected after freeze");
    Require(!SetRaw(Key::JccTargetUs, nullptr), "startup-only clear rejected after freeze");
    Require(GetDouble(Key::JccTargetUs) == 1234.5, "rejected writes leave frozen value unchanged");

    JobSystem::Scheduler::Shutdown();
    if (failures != 0)
    {
        std::fprintf(stderr, "%d config checks failed\n", failures);
        return 1;
    }
    std::printf("PASS ConfigStartupTests\n");
    return 0;
}
