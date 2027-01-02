// NativeMath.h
#pragma once

#include "../include/NativeExecutionError.h"
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <type_traits>
#include <utility>

namespace EntJoy {
	namespace FastMath {
		inline int RoundToInt(float x) {
			return static_cast<int>(x + (x >= 0.0f ? 0.5f : -0.5f));
		}
		inline float SinReduced(float x) {
			const float x2 = x * x;
			return x * (1.0f + x2 * (-0.1666666664f + x2 * (0.0083333315f + x2 * (-0.0001984090f + x2 * 0.0000027526f))));
		}
		inline float CosReduced(float x) {
			const float x2 = x * x;
			return 1.0f + x2 * (-0.5f + x2 * (0.0416666418f + x2 * (-0.0013888378f + x2 * 0.0000247609f)));
		}
		inline float Sin(float x) {
			constexpr float twoOverPi = 0.63661977236758134f;
			constexpr float piOverTwo = 1.57079632679489662f;
			int quadrant = RoundToInt(x * twoOverPi);
			float reduced = x - quadrant * piOverTwo;
			switch (quadrant & 3) {
			case 0: return SinReduced(reduced);
			case 1: return CosReduced(reduced);
			case 2: return -SinReduced(reduced);
			default: return -CosReduced(reduced);
			}
		}
		inline float Cos(float x) {
			constexpr float twoOverPi = 0.63661977236758134f;
			constexpr float piOverTwo = 1.57079632679489662f;
			int quadrant = RoundToInt(x * twoOverPi);
			float reduced = x - quadrant * piOverTwo;
			switch (quadrant & 3) {
			case 0: return CosReduced(reduced);
			case 1: return -SinReduced(reduced);
			case 2: return -CosReduced(reduced);
			default: return SinReduced(reduced);
			}
		}
		inline float Sqrt(float x) { return std::sqrt(x); }
		inline float Log(float x) {
			// Fast log(x) for x>0: extract exponent + polynomial on [sqrt(0.5), sqrt(2)]
			int e;
			float m = std::frexp(x, &e);
			if (m < 0.7071067812f) { m *= 2.0f; e--; }
			float u = (m - 1.0f) / (m + 1.0f);
			float u2 = u * u;
			return u * (2.0f + u2 * (0.6666666667f + u2 * (0.4f + u2 * (0.2857142857f)))) + e * 0.69314718056f;
		}
		inline float Log10(float x) { return Log(x) * 0.4342944819f; }
	} // namespace FastMath

	namespace Mathematics {

		// ========== float2 ==========
		struct float2 {
			float x, y;

			float2() { x = 0; y = 0; }
			float2(float v) { x = v; y = v; }
			float2(float x_, float y_) { x = x_; y = y_; }
			float2(const float2&) = default;
			float2& operator=(const float2&) = default;

			float2 operator+(const float2& rhs) const { return float2(x + rhs.x, y + rhs.y); }
			float2 operator-(const float2& rhs) const { return float2(x - rhs.x, y - rhs.y); }
			float2 operator*(const float2& rhs) const { return float2(x * rhs.x, y * rhs.y); }
			float2 operator/(const float2& rhs) const { return float2(x / rhs.x, y / rhs.y); }
			float2 operator*(float s) const { return float2(x * s, y * s); }
			friend float2 operator*(float s, const float2& v) { return v * s; }
			float2 operator/(float s) const { return float2(x / s, y / s); }
			friend float2 operator+(float s, const float2& v) { return float2(s + v.x, s + v.y); }
			friend float2 operator-(float s, const float2& v) { return float2(s - v.x, s - v.y); }
			friend float2 operator/(float s, const float2& v) { return float2(s / v.x, s / v.y); }
			float2 operator-() const { return float2(-x, -y); }
			float2 operator+() const { return *this; }

			float2& operator+=(const float2& rhs) { x += rhs.x; y += rhs.y; return *this; }
			float2& operator-=(const float2& rhs) { x -= rhs.x; y -= rhs.y; return *this; }
			float2& operator*=(const float2& rhs) { x *= rhs.x; y *= rhs.y; return *this; }
			float2& operator/=(const float2& rhs) { x /= rhs.x; y /= rhs.y; return *this; }
			float2& operator*=(float s) { x *= s; y *= s; return *this; }
			float2& operator/=(float s) { x /= s; y /= s; return *this; }
			float2 operator%(const float2& rhs) const { return float2(std::fmod(x, rhs.x), std::fmod(y, rhs.y)); }
			float2 operator%(float s) const { return float2(std::fmod(x, s), std::fmod(y, s)); }
			friend float2 operator%(float s, const float2& v) { return float2(std::fmod(s, v.x), std::fmod(s, v.y)); }
			float2& operator%=(const float2& rhs) { x = std::fmod(x, rhs.x); y = std::fmod(y, rhs.y); return *this; }
			float2& operator%=(float s) { x = std::fmod(x, s); y = std::fmod(y, s); return *this; }
			float2& operator++() { ++x; ++y; return *this; }
			float2 operator++(int) { float2 previous = *this; ++x; ++y; return previous; }
			float2& operator--() { --x; --y; return *this; }
			float2 operator--(int) { float2 previous = *this; --x; --y; return previous; }

			bool operator==(const float2& rhs) const { return x == rhs.x && y == rhs.y; }
			bool operator!=(const float2& rhs) const { return !(*this == rhs); }
			float& operator[](int i) { return i == 0 ? x : y; }
			const float& operator[](int i) const { return i == 0 ? x : y; }

			float2(const struct int2& v);
			float2(const struct uint2& v);

			float2 xx() const { return float2(x, x); }
			float2 xy() const { return float2(x, y); }
			float2 yx() const { return float2(y, x); }
			float2 yy() const { return float2(y, y); }
		};

		// ========== int2 ==========
		struct int2 {
			int x, y;

			int2() { x = 0; y = 0; }
			int2(int v) { x = v; y = v; }
			int2(int x_, int y_) { x = x_; y = y_; }

			int2 operator+(const int2& rhs) const { return int2(x + rhs.x, y + rhs.y); }
			int2 operator-(const int2& rhs) const { return int2(x - rhs.x, y - rhs.y); }
			int2 operator*(const int2& rhs) const { return int2(x * rhs.x, y * rhs.y); }
			int2 operator/(const int2& rhs) const { return int2(x / rhs.x, y / rhs.y); }
			int2 operator*(int s) const { return int2(x * s, y * s); }
			friend int2 operator*(int s, const int2& v) { return v * s; }
			int2 operator-() const { return int2(-x, -y); }

			int2& operator+=(const int2& rhs) { x += rhs.x; y += rhs.y; return *this; }
			int2& operator-=(const int2& rhs) { x -= rhs.x; y -= rhs.y; return *this; }
			int2 operator/(int s) const { return int2(x / s, y / s); }
			int2 operator%(const int2& rhs) const { return int2(x % rhs.x, y % rhs.y); }
			int2 operator%(int s) const { return int2(x % s, y % s); }
			friend int2 operator+(int s, const int2& v) { return int2(s + v.x, s + v.y); }
			friend int2 operator-(int s, const int2& v) { return int2(s - v.x, s - v.y); }
			friend int2 operator/(int s, const int2& v) { return int2(s / v.x, s / v.y); }
			friend int2 operator%(int s, const int2& v) { return int2(s % v.x, s % v.y); }
			int2 operator+() const { return *this; }
			int2& operator*=(const int2& rhs) { x *= rhs.x; y *= rhs.y; return *this; }
			int2& operator*=(int s) { x *= s; y *= s; return *this; }
			int2& operator/=(const int2& rhs) { x /= rhs.x; y /= rhs.y; return *this; }
			int2& operator/=(int s) { x /= s; y /= s; return *this; }
			int2& operator%=(const int2& rhs) { x %= rhs.x; y %= rhs.y; return *this; }
			int2& operator%=(int s) { x %= s; y %= s; return *this; }
			int2& operator++() { ++x; ++y; return *this; }
			int2 operator++(int) { int2 previous = *this; ++x; ++y; return previous; }
			int2& operator--() { --x; --y; return *this; }
			int2 operator--(int) { int2 previous = *this; --x; --y; return previous; }

			bool operator==(const int2& rhs) const { return x == rhs.x && y == rhs.y; }
			bool operator!=(const int2& rhs) const { return !(*this == rhs); }
			int& operator[](int i) { return i == 0 ? x : y; }
			const int& operator[](int i) const { return i == 0 ? x : y; }

			int2(const float2& v) { x = static_cast<int>(v.x); y = static_cast<int>(v.y); }
			int2(const struct uint2& v);

			int2 xx() const { return int2(x, x); }
			int2 xy() const { return int2(x, y); }
			int2 yx() const { return int2(y, x); }
			int2 yy() const { return int2(y, y); }
		};

		// ========== uint2 ==========
		struct uint2 {
			uint32_t x, y;

			uint2() { x = 0; y = 0; }
			uint2(uint32_t v) { x = v; y = v; }
			uint2(uint32_t x_, uint32_t y_) { x = x_; y = y_; }

			uint2 operator+(const uint2& rhs) const { return uint2(x + rhs.x, y + rhs.y); }
			uint2 operator-(const uint2& rhs) const { return uint2(x - rhs.x, y - rhs.y); }
			uint2 operator*(const uint2& rhs) const { return uint2(x * rhs.x, y * rhs.y); }
			uint2 operator*(uint32_t s) const { return uint2(x * s, y * s); }
			uint2 operator/(const uint2& rhs) const { return uint2(x / rhs.x, y / rhs.y); }
			uint2 operator%(const uint2& rhs) const { return uint2(x % rhs.x, y % rhs.y); }
			uint2& operator+=(const uint2& rhs) { x += rhs.x; y += rhs.y; return *this; }
			uint2& operator-=(const uint2& rhs) { x -= rhs.x; y -= rhs.y; return *this; }
			uint2& operator*=(const uint2& rhs) { x *= rhs.x; y *= rhs.y; return *this; }
			uint2& operator*=(uint32_t s) { x *= s; y *= s; return *this; }
			uint2& operator/=(const uint2& rhs) { x /= rhs.x; y /= rhs.y; return *this; }
			uint2& operator%=(const uint2& rhs) { x %= rhs.x; y %= rhs.y; return *this; }
			uint2& operator++() { ++x; ++y; return *this; }
			uint2 operator++(int) { uint2 previous = *this; ++x; ++y; return previous; }
			uint2& operator--() { --x; --y; return *this; }
			uint2 operator--(int) { uint2 previous = *this; --x; --y; return previous; }

			bool operator==(const uint2& rhs) const { return x == rhs.x && y == rhs.y; }
			bool operator!=(const uint2& rhs) const { return !(*this == rhs); }
			uint32_t& operator[](int i) { return i == 0 ? x : y; }
			const uint32_t& operator[](int i) const { return i == 0 ? x : y; }

			uint2(const float2& v) { x = static_cast<uint32_t>(v.x); y = static_cast<uint32_t>(v.y); }
			uint2(const int2& v) { x = static_cast<uint32_t>(v.x); y = static_cast<uint32_t>(v.y); }
		};

		static_assert(sizeof(float2) == 8 && alignof(float2) == 4);
		static_assert(sizeof(int2) == 8 && alignof(int2) == 4);
		static_assert(sizeof(uint2) == 8 && alignof(uint2) == 4);
		static_assert(offsetof(float2, x) == 0 && offsetof(float2, y) == 4);
		static_assert(offsetof(int2, x) == 0 && offsetof(int2, y) == 4);
		static_assert(offsetof(uint2, x) == 0 && offsetof(uint2, y) == 4);
		static_assert(std::is_standard_layout_v<float2> && std::is_standard_layout_v<int2>
			&& std::is_standard_layout_v<uint2>);
		static_assert(std::is_trivially_copyable_v<float2> && std::is_trivially_copyable_v<int2>
			&& std::is_trivially_copyable_v<uint2>);

		// C# 的隐式转换允许标量在左：float/int/uint→float2（故 2f % v、1 / v、2 * v 合法），
		// int→int2（故 1 / v、2 % v 合法）；uint2 无隐式 scalar→pair 转换，不声明标量左重载。
		// 这里锁定重载解析结果类型，生成代码用到这些表达式时头文件编译即验证。
		static_assert(std::is_same_v<decltype(2.0f + std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2.0f - std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2.0f * std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2.0f / std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2.0f % std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 + std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 - std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 * std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 / std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 % std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2u + std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2u - std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2u * std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2u / std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2u % std::declval<float2>()), float2>);
		static_assert(std::is_same_v<decltype(2 + std::declval<int2>()), int2>);
		static_assert(std::is_same_v<decltype(2 - std::declval<int2>()), int2>);
		static_assert(std::is_same_v<decltype(2 * std::declval<int2>()), int2>);
		static_assert(std::is_same_v<decltype(2 / std::declval<int2>()), int2>);
		static_assert(std::is_same_v<decltype(2 % std::declval<int2>()), int2>);

		// ---------- 数学函数 ----------
		namespace Implementation {
			inline double lengthSquaredDouble(const float2& v) {
				double x = v.x, y = v.y;
				return x * x + y * y;
			}

			inline int absWrapping(int v) { return v == std::numeric_limits<int>::min() ? v : std::abs(v); }

			template<typename T>
			inline T minimumValue(T val1, T val2) {
				if (val1 != val2) {
					if (!std::isnan(val1)) {
						return val1 < val2 ? val1 : val2;
					}
					return val1;
				}
				return std::signbit(val1) ? val1 : val2;
			}

			template<typename T>
			inline T maximumValue(T val1, T val2) {
				if (val1 != val2) {
					if (!std::isnan(val1)) {
						return val2 < val1 ? val1 : val2;
					}
					return val1;
				}
				return std::signbit(val2) ? val1 : val2;
			}
		}

		inline float dot(const float2& a, const float2& b) { return a.x * b.x + a.y * b.y; }
		inline float lengthsq(const float2& v) { return dot(v, v); }
		inline float length(const float2& v) {
			return static_cast<float>(std::sqrt(Implementation::lengthSquaredDouble(v)));
		}
		inline float2 normalize(const float2& v) {
			double squared = Implementation::lengthSquaredDouble(v);
			if (squared <= 0 || std::isnan(squared) || std::isinf(squared)) return float2(0);
			double inverse = 1.0 / std::sqrt(squared);
			return float2(static_cast<float>(v.x * inverse), static_cast<float>(v.y * inverse));
		}
		inline float2 abs(const float2& v) { return float2(std::abs(v.x), std::abs(v.y)); }
		inline int2 abs(const int2& v) { return int2(Implementation::absWrapping(v.x), Implementation::absWrapping(v.y)); }

		inline float2 min(const float2& a, const float2& b) {
			return float2(Implementation::minimumValue(a.x, b.x), Implementation::minimumValue(a.y, b.y));
		}
		inline int2 min(const int2& a, const int2& b) {
			return int2(a.x < b.x ? a.x : b.x, a.y < b.y ? a.y : b.y);
		}
		inline float2 max(const float2& a, const float2& b) {
			return float2(Implementation::maximumValue(a.x, b.x), Implementation::maximumValue(a.y, b.y));
		}
		inline int2 max(const int2& a, const int2& b) {
			return int2(a.x > b.x ? a.x : b.x, a.y > b.y ? a.y : b.y);
		}

		inline float2 clamp(const float2& v, const float2& minVal, const float2& maxVal) { return min(max(v, minVal), maxVal); }
		inline int2 clamp(const int2& v, const int2& minVal, const int2& maxVal) { return min(max(v, minVal), maxVal); }
		inline float2 floor(const float2& v) { return float2(std::floor(v.x), std::floor(v.y)); }
		inline float2 ceil(const float2& v) { return float2(std::ceil(v.x), std::ceil(v.y)); }
		inline float distancesq(float a, float b) { float d = b - a; return d * d; }
		inline float distancesq(const float2& a, const float2& b) { return lengthsq(b - a); }

		inline float min(float a, float b) { return Implementation::minimumValue(a, b); }
		inline int min(int a, int b) { return a < b ? a : b; }
		inline float max(float a, float b) { return Implementation::maximumValue(a, b); }
		inline int max(int a, int b) { return a > b ? a : b; }
		inline int clamp(int v, int minVal, int maxVal) { return min(max(v, minVal), maxVal); }
		inline float clamp(float v, float minVal, float maxVal) { return min(max(v, minVal), maxVal); }
		inline float floor(float x) { return std::floor(x); }
		inline float ceil(float x) { return std::ceil(x); }
		inline float lerp(float a, float b, float t) { return a + (b - a) * t; }
		inline float2 lerp(const float2& a, const float2& b, float t) { return a + (b - a) * t; }
		inline float minIeeeF(float a, float b) {
			return Implementation::minimumValue(a, b);
		}
		inline float maxIeeeF(float a, float b) {
			return Implementation::maximumValue(a, b);
		}
		inline double minIeee(double a, double b) {
			return Implementation::minimumValue(a, b);
		}
		inline double maxIeee(double a, double b) {
			return Implementation::maximumValue(a, b);
		}

		template<typename T>
		inline T roundToEven(T value) {
			if constexpr (std::is_same_v<T, float>) {
				uint32_t bits = std::bit_cast<uint32_t>(value);
				uint32_t biasedExponent = (bits >> 23) & 0xFFu;
				if (biasedExponent <= 0x7Eu) {
					if ((bits << 1) == 0) return value;
					float result = ((biasedExponent == 0x7Eu) && ((bits & 0x7FFFFFu) != 0)) ? 1.0f : 0.0f;
					return std::copysign(result, value);
				}
				if (biasedExponent >= 0x96u) return value;
				uint32_t lastBitMask = 1u << (0x96u - biasedExponent);
				uint32_t roundBitsMask = lastBitMask - 1u;
				bits += lastBitMask >> 1;
				if ((bits & roundBitsMask) == 0)
					bits &= ~lastBitMask;
				else
					bits &= ~roundBitsMask;
				return std::bit_cast<float>(bits);
			} else {
				uint64_t bits = std::bit_cast<uint64_t>(value);
				uint32_t biasedExponent = static_cast<uint32_t>((bits >> 52) & 0x7FFu);
				if (biasedExponent <= 0x03FEu) {
					if ((bits << 1) == 0) return value;
					double result = ((biasedExponent == 0x03FEu) && ((bits & 0x000FFFFFFFFFFFFFull) != 0)) ? 1.0 : 0.0;
					return std::copysign(result, value);
				}
				if (biasedExponent >= 0x0433u) return value;
				uint64_t lastBitMask = 1ull << (0x0433u - biasedExponent);
				uint64_t roundBitsMask = lastBitMask - 1ull;
				bits += lastBitMask >> 1;
				if ((bits & roundBitsMask) == 0)
					bits &= ~lastBitMask;
				else
					bits &= ~roundBitsMask;
				return std::bit_cast<double>(bits);
			}
		}

		template<typename T>
		inline T clampOrdered(T value, T minimum, T maximum) {
			if (minimum > maximum)
				throw ExecutionError{ ExecutionErrorKind::Argument, "Minimum cannot be greater than maximum." };
			if (value < minimum) return minimum;
			return value > maximum ? maximum : value;
		}

		template<typename T>
		inline T absSigned(T value) {
			if (value == std::numeric_limits<T>::min())
				throw ExecutionError{ ExecutionErrorKind::Overflow, "Negating the minimum value of a signed number is invalid." };
			return value < 0 ? static_cast<T>(-value) : value;
		}

		template<typename T>
		inline int sign(T value) {
			if constexpr (std::is_floating_point_v<T>) {
				if (std::isnan(value))
					throw ExecutionError{ ExecutionErrorKind::Arithmetic, "Function does not accept floating point Not-a-Number values." };
			}
			return value > T(0) ? 1 : value < T(0) ? -1 : 0;
		}

		template<typename T>
		inline T remainderValue(T left, T right) {
			return std::remainder(left, right);
		}

		template<typename T>
		inline T logBase(T value, T base) {
			if (std::isnan(value)) return value;
			if (std::isnan(base)) return base;
			if (base == T(1) || (value != T(1) && (base == T(0) || base == std::numeric_limits<T>::infinity())))
				return std::numeric_limits<T>::quiet_NaN();
			return std::log(value) / std::log(base);
		}

		template<typename T>
		inline T roundMode(T value, int mode) {
			switch (mode) {
				case 1:
					if constexpr (std::is_same_v<T, float>)
						return std::trunc(value + std::copysign(0.49999997f, value));
					return std::trunc(value + std::copysign(0.49999999999999994, value));
				case 2: return std::trunc(value);
				case 3: return std::floor(value);
				case 4: return std::ceil(value);
				case 0: return roundToEven(value);
				default: throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
			}
		}

		template<typename T>
		inline T roundDigitsMode(T value, int digits, int mode) {
			// .NET 8 MathF.Round / Math.Round use the same-width rounding: float multiplies by
			// 10^digits in float (limit 1e8f, digits 0..6), double in double (limit 1e16, digits 0..15).
			constexpr int maxDigits = sizeof(T) == sizeof(float) ? 6 : 15;
			if (digits < 0 || digits > maxDigits)
				throw ExecutionError{ ExecutionErrorKind::Digits, "Rounding digits are out of range." };
			if (mode < 0 || mode > 4)
				throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
			constexpr T limit = sizeof(T) == sizeof(float) ? T(1e8) : T(1e16);
			if (std::abs(value) < limit) {
				T power;
				if constexpr (std::is_same_v<T, float>) {
					static constexpr float powers[] = { 1e0f, 1e1f, 1e2f, 1e3f, 1e4f, 1e5f, 1e6f };
					power = powers[digits];
				} else {
					static constexpr double powers[] = {
						1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15
					};
					power = powers[digits];
				}
				value = value * power;
				value = roundMode(value, mode);
				value /= power;
			}
			return value;
		}

		template<typename T>
		inline T roundDigits(T value, int digits) { return roundDigitsMode(value, digits, 0); }

		template<typename T, typename U>
		inline T unsignedRightShift(T value, U shift) {
			using Unsigned = std::conditional_t<sizeof(T) <= 4, uint32_t, uint64_t>;
			unsigned count = static_cast<unsigned>(shift) & (sizeof(T) * 8u - 1u);
			return static_cast<T>(static_cast<Unsigned>(value) >> count);
		}

		inline uint32_t asuint(float f) { return std::bit_cast<uint32_t>(f); }
		inline uint2 asuint(const float2& v) { return uint2(asuint(v.x), asuint(v.y)); }

		// C# `(uint)(float expression)` on x64 truncates through a 64-bit integer and keeps
		// the low 32 bits; NaN converts to 0 and values outside int64 also yield 0. Match
		// that in the C++ mirror instead of relying on an undefined out-of-range cast.
		inline uint32_t hashFloatToUint(float value) {
			if (std::isnan(value) || value >= 9223372036854775808.0f || value < -9223372036854775808.0f)
				return 0;
			return static_cast<uint32_t>(static_cast<int64_t>(value));
		}
		inline uint32_t hash(const float2& v) {
			return hashFloatToUint(v.x * 0x9e3779b9u) ^ hashFloatToUint(v.y * 0x85ebca77u);
		}
		inline uint32_t hash(const int2& v) {
			return (static_cast<uint32_t>(v.x) * 0x9e3779b9u) ^ (static_cast<uint32_t>(v.y) * 0x85ebca77u);
		}

		inline float2::float2(const int2& v) { x = static_cast<float>(v.x); y = static_cast<float>(v.y); }
		inline float2::float2(const uint2& v) { x = static_cast<float>(v.x); y = static_cast<float>(v.y); }
		inline int2::int2(const uint2& v) { x = static_cast<int>(v.x); y = static_cast<int>(v.y); }
	} // namespace Mathematics

	namespace Arithmetic {
		template <typename T>
		inline void CheckIntegerDivisor(T left, T right) {
			static_assert(std::is_integral_v<T>, "integer division requires an integral type");
			if (right == 0)
				throw ExecutionError{ ExecutionErrorKind::DivideByZero, "Attempted to divide by zero." };
			if constexpr (std::is_signed_v<T>) {
				if (left == (std::numeric_limits<T>::min)() && right == static_cast<T>(-1))
					throw ExecutionError{ ExecutionErrorKind::Overflow, "Arithmetic operation resulted in an overflow." };
			}
		}
		template <typename T>
		inline T Divide(T left, T right) {
			CheckIntegerDivisor(left, right);
			return static_cast<T>(left / right);
		}
		template <typename T>
		inline T Remainder(T left, T right) {
			CheckIntegerDivisor(left, right);
			return static_cast<T>(left % right);
		}
	} // namespace Arithmetic
} // namespace EntJoy
