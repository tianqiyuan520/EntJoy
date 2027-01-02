#include "Exports.h"

#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <random>
#include <vector>

namespace
{
    struct ProbeContext
    {
        int Node;
        std::atomic<int>* State;
        std::atomic<int>* Visits;
        std::atomic<int>* Failures;
        std::vector<int> Dependencies;
    };

    void ProbeJob(void* raw)
    {
        auto* context = static_cast<ProbeContext*>(raw);
        for (int dependency : context->Dependencies)
        {
            if (context->State[dependency].load(std::memory_order_acquire) == 0)
                context->Failures->fetch_add(1, std::memory_order_relaxed);
        }
        context->State[context->Node].store(1, std::memory_order_release);
        context->Visits[context->Node].fetch_add(1, std::memory_order_relaxed);
    }

    void ProbeCleanup(void* raw)
    {
        delete static_cast<ProbeContext*>(raw);
    }

    [[noreturn]] void Fail(const char* message)
    {
        std::fprintf(stderr, "FAIL: %s\n", message);
        std::abort();
    }
}

int main()
{
    if (JobSystem_Initialize(2) != 0) Fail("initialize");

    for (int seed : { 1, 17, 97, 1234 })
    {
        std::mt19937 random(static_cast<unsigned>(seed));
        constexpr int maxNodes = 256;
        std::atomic<int> state[maxNodes];
        std::atomic<int> visits[maxNodes];
        std::atomic<int> failures[1];
        for (int i = 0; i < maxNodes; i++)
        {
            state[i].store(0, std::memory_order_relaxed);
            visits[i].store(0, std::memory_order_relaxed);
        }
        failures[0].store(0, std::memory_order_relaxed);

        struct LiveHandle
        {
            void* Handle;
            int Node;
        };
        std::vector<LiveHandle> live;
        live.reserve(160);
        int nextNode = 0;

        for (int operation = 0; operation < 200; operation++)
        {
            if (!live.empty() && (random() % 100) < 20)
            {
                size_t completed = random() % live.size();
                void* handle = live[completed].Handle;
                JobSystem_Complete(handle);
                JobSystem_ReleaseHandle(handle);
                live.erase(live.begin() + static_cast<long long>(completed));
                continue;
            }

            auto* context = new ProbeContext{
                nextNode, state, visits, failures, {}
            };
            void* dependency = nullptr;
            if (!live.empty() && (random() % 100) < 60)
            {
                size_t picked = random() % live.size();
                context->Dependencies.push_back(live[picked].Node);
                dependency = live[picked].Handle;
            }
            void* handle = JobSystem_Schedule(&ProbeJob, context, &ProbeCleanup, dependency);
            if (handle == nullptr) Fail("schedule returned null");
            live.push_back({ handle, nextNode });
            nextNode++;
        }

        for (const LiveHandle& entry : live)
        {
            JobSystem_Complete(entry.Handle);
            JobSystem_ReleaseHandle(entry.Handle);
        }
        if (failures[0].load(std::memory_order_relaxed) != 0) Fail("dependency ordering violated");
        for (int node = 0; node < nextNode; node++)
        {
            int count = visits[node].load(std::memory_order_relaxed);
            if (count != 1)
            {
                std::fprintf(stderr, "FAIL: seed=%d node=%d visits=%d failures=%d\n",
                    seed, node, count, failures[0].load(std::memory_order_relaxed));
                std::abort();
            }
        }
    }

    JobSystem_DrainAll();
    if (JobSystem_GetLiveHandleCount() != 0) Fail("live handle state leaked");
    JobSystem_Shutdown();
    std::printf("PASS: native handle lifecycle fuzz (800 jobs)\n");
    return 0;
}
