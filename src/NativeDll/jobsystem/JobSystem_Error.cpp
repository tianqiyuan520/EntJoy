// 作业系统错误通道：记录最近一次失败原因，供 C ABI 边界之外的托管侧读取。
//
// 为什么独立成 TU：`RecordJobFailureNoexcept` 被 `JobSystem_Scheduler.cpp` 调用，
// 而后者被所有原生测试目标链接。放进 Exports.cpp 会让"只链接作业核心"的目标
// 出现未解析符号；错误通道属于作业系统，不属于导出层。

#include "JobSystemInternal.h"

#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

namespace JobSystem
{
    namespace
    {
        std::mutex g_lastErrorMutex;
        std::string g_lastError;
    }

    void RecordJobSystemError(const char* api, const char* reason) noexcept
    {
        try
        {
            std::lock_guard<std::mutex> lock(g_lastErrorMutex);
            g_lastError.assign(api != nullptr ? api : "?");
            g_lastError.append(": ");
            g_lastError.append(reason != nullptr ? reason : "unknown error");
        }
        catch (...)
        {
        }
    }

    void ReportScheduleFailure(const char* api, const char* reason) noexcept
    {
        RecordJobSystemError(api, reason);
        std::fprintf(stderr, "[JobSystem] schedule failed: %s: %s\n",
            api != nullptr ? api : "?", reason != nullptr ? reason : "unknown error");
    }

    void RecordJobFailureNoexcept(const char* reason) noexcept
    {
        RecordJobSystemError("JobSystem", reason);
    }

    int TakeJobSystemError(char* buffer, int capacity) noexcept
    {
        if (buffer == nullptr || capacity <= 0) return 0;
        try
        {
            std::lock_guard<std::mutex> lock(g_lastErrorMutex);
            const size_t limit = static_cast<size_t>(capacity - 1);
            const int n = static_cast<int>(g_lastError.size() < limit ? g_lastError.size() : limit);
            std::memcpy(buffer, g_lastError.data(), static_cast<size_t>(n));
            buffer[n] = '\0';
            g_lastError.clear();
            return n;
        }
        catch (...)
        {
            buffer[0] = '\0';
            return 0;
        }
    }
}
