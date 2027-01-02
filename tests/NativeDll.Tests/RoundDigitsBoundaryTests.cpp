#include "NativeMath.h"

#include <bit>
#include <cstdint>
#include <cstdio>

using EntJoy::Mathematics::roundDigitsMode;

struct FVector
{
    uint32_t Input;
    int Digits;
    int Mode;
    uint32_t Expected;
};

struct DVector
{
    uint64_t Input;
    int Digits;
    int Mode;
    uint64_t Expected;
};

#include "RoundDigitsVectors.inc"

int main()
{
    int failures = 0;
    int floatChecked = 0;
    int doubleChecked = 0;

    for (const FVector& v : kFloatVectors)
    {
        float input = std::bit_cast<float>(v.Input);
        float result = roundDigitsMode<float>(input, v.Digits, v.Mode);
        uint32_t actual = std::bit_cast<uint32_t>(result);
        ++floatChecked;
        if (actual != v.Expected)
        {
            if (failures < 10)
            {
                std::printf("float mismatch input=0x%08X digits=%d mode=%d expected=0x%08X actual=0x%08X\n",
                    v.Input, v.Digits, v.Mode, v.Expected, actual);
            }
            ++failures;
        }
    }

    for (const DVector& v : kDoubleVectors)
    {
        double input = std::bit_cast<double>(v.Input);
        double result = roundDigitsMode<double>(input, v.Digits, v.Mode);
        uint64_t actual = std::bit_cast<uint64_t>(result);
        ++doubleChecked;
        if (actual != v.Expected)
        {
            if (failures < 10)
            {
                std::printf("double mismatch input=0x%016llX digits=%d mode=%d expected=0x%016llX actual=0x%016llX\n",
                    static_cast<unsigned long long>(v.Input), v.Digits, v.Mode,
                    static_cast<unsigned long long>(v.Expected), static_cast<unsigned long long>(actual));
            }
            ++failures;
        }
    }

    if (failures != 0)
    {
        std::printf("RoundDigitsBoundaryTests FAIL: %d mismatches (%d float, %d double vectors)\n",
            failures, floatChecked, doubleChecked);
        return 1;
    }
    std::printf("RoundDigitsBoundaryTests PASS: %d float + %d double vectors\n", floatChecked, doubleChecked);
    return 0;
}
