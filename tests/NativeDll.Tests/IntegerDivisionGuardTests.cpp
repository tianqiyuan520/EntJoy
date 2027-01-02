#include "NativeMath.h"

#include <climits>
#include <cstdio>
#include <type_traits>

namespace
{
    int failures = 0;

    void Require(bool condition, const char* message)
    {
        if (condition) return;
        std::printf("FAIL: %s\n", message);
        ++failures;
    }

    template <typename T, typename Divide>
    void RequireThrowsDivideByZero(Divide&& divide, const char* message)
    {
        try
        {
            (void)divide();
            Require(false, message);
        }
        catch (const EntJoy::ExecutionError& error)
        {
            Require(error.kind == EntJoy::ExecutionErrorKind::DivideByZero, message);
        }
        catch (...)
        {
            Require(false, message);
        }
    }

    template <typename Divide>
    void RequireThrowsOverflow(Divide&& divide, const char* message)
    {
        try
        {
            (void)divide();
            Require(false, message);
        }
        catch (const EntJoy::ExecutionError& error)
        {
            Require(error.kind == EntJoy::ExecutionErrorKind::Overflow, message);
        }
        catch (...)
        {
            Require(false, message);
        }
    }
}

int main()
{
    Require(EntJoy::Arithmetic::Divide<int>(7, 2) == 3, "signed division truncates toward zero");
    Require(EntJoy::Arithmetic::Divide<int>(-7, 2) == -3, "signed negative division truncates toward zero");
    Require(EntJoy::Arithmetic::Remainder<int>(-7, 2) == -1, "signed remainder keeps the dividend sign");
    Require(EntJoy::Arithmetic::Divide<unsigned int>(7u, 2u) == 3u, "unsigned division");
    Require(EntJoy::Arithmetic::Remainder<unsigned int>(7u, 2u) == 1u, "unsigned remainder");
    Require(EntJoy::Arithmetic::Divide<long long>(-9LL, 4LL) == -2LL, "64-bit signed division");
    Require(EntJoy::Arithmetic::Remainder<unsigned long long>(9ULL, 4ULL) == 1ULL, "64-bit unsigned remainder");

    RequireThrowsDivideByZero<int>([] { return EntJoy::Arithmetic::Divide<int>(1, 0); },
        "signed division by zero throws DivideByZero");
    RequireThrowsDivideByZero<int>([] { return EntJoy::Arithmetic::Remainder<int>(1, 0); },
        "signed remainder by zero throws DivideByZero");
    RequireThrowsDivideByZero<unsigned int>([] { return EntJoy::Arithmetic::Divide<unsigned int>(1u, 0u); },
        "unsigned division by zero throws DivideByZero");
    RequireThrowsDivideByZero<unsigned int>([] { return EntJoy::Arithmetic::Remainder<unsigned int>(1u, 0u); },
        "unsigned remainder by zero throws DivideByZero");

    RequireThrowsOverflow([] { return EntJoy::Arithmetic::Divide<int>(INT_MIN, -1); },
        "INT_MIN / -1 throws Overflow");
    RequireThrowsOverflow([] { return EntJoy::Arithmetic::Remainder<int>(INT_MIN, -1); },
        "INT_MIN % -1 throws Overflow");
    RequireThrowsOverflow([] { return EntJoy::Arithmetic::Divide<long long>(LLONG_MIN, -1LL); },
        "LLONG_MIN / -1 throws Overflow");
    RequireThrowsOverflow([] { return EntJoy::Arithmetic::Remainder<long long>(LLONG_MIN, -1LL); },
        "LLONG_MIN % -1 throws Overflow");

    Require(EntJoy::Arithmetic::Divide<int>(INT_MIN, 1) == INT_MIN, "INT_MIN / 1 is safe");
    Require(EntJoy::Arithmetic::Remainder<int>(INT_MIN, 1) == 0, "INT_MIN % 1 is safe");
    Require(EntJoy::Arithmetic::Divide<int>(INT_MIN, 2) == INT_MIN / 2, "INT_MIN / 2 is safe");
    Require(EntJoy::Arithmetic::Divide<unsigned int>(UINT_MAX, 3u) == UINT_MAX / 3u,
        "UINT_MAX / 3 is safe");

    if (failures != 0)
    {
        std::printf("IntegerDivisionGuardTests: %d failure(s)\n", failures);
        return 1;
    }
    std::printf("IntegerDivisionGuardTests: PASS\n");
    return 0;
}
