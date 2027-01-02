#pragma once

#include <cstdio>
#include <exception>

namespace EntJoy
{
enum class ExecutionErrorKind : char { Argument = 1, Digits, RoundingMode, Overflow, Arithmetic, DivideByZero };
    inline constexpr char executionErrorTag = 0x1f;
    struct ExecutionError { ExecutionErrorKind kind; const char* message; };

    inline thread_local char executionError[1024];

    template<typename Execute>
    const char* CaptureExecutionError(Execute&& execute) noexcept
    {
        try
        {
            execute();
            return nullptr;
        }
        catch (const ExecutionError& error)
        {
            std::snprintf(executionError, sizeof(executionError), "%c%c%s",
                executionErrorTag, static_cast<char>(error.kind), error.message);
        }
        catch (const std::exception& error)
        {
            const char* message = error.what();
            std::snprintf(executionError, sizeof(executionError), "%s%s",
                message[0] == executionErrorTag ? "\x1f" : "", message);
        }
        catch (...)
        {
            std::snprintf(executionError, sizeof(executionError), "unknown C++ exception");
        }
        return executionError;
    }
}
