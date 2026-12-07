// NativeMath.h
#pragma once

#include "../include/NativeExecutionError.h"
#include <bit>
#include <cmath>
#include <cstdint>
#include <limits>
#include <type_traits>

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
		// float data[2] 确保 MSVC HFA 检测通过；x()/y() 提供语义化命名访问器
		struct float2 {
			float data[2];

			float2() { data[0] = 0; data[1] = 0; }
			float2(float v) { data[0] = v; data[1] = v; }
			float2(float x_, float y_) { data[0] = x_; data[1] = y_; }
			float2(const float2&) = default;
			float2& operator=(const float2&) = default;

			// 读路径专用：返回值。原访问器返回 `float&`，使 `float2 q = p[i]` 的读退化成两次
			// 4 字节标量读（编译器无法把两个分量合并成一次 8 字节载入），逐元素热循环实测 2.3× 代价
			// （tools/HotSpotMicro/count_place_shape.cpp：3.70ms vs 1.60ms / 100 万单位）。
			// x()/y() 保留引用语义供少量写路径（生成代码里 8 处赋值/复合赋值）使用。
			float xr() const { return data[0]; }
			float yr() const { return data[1]; }

			float& x() { return data[0]; }
			float& y() { return data[1]; }
			const float& x() const { return data[0]; }
			const float& y() const { return data[1]; }

			float2 operator+(const float2& rhs) const { return float2(x() + rhs.x(), y() + rhs.y()); }
			float2 operator-(const float2& rhs) const { return float2(x() - rhs.x(), y() - rhs.y()); }
			float2 operator*(const float2& rhs) const { return float2(x() * rhs.x(), y() * rhs.y()); }
			float2 operator/(const float2& rhs) const { return float2(x() / rhs.x(), y() / rhs.y()); }
			float2 operator*(float s) const { return float2(x() * s, y() * s); }
			friend float2 operator*(float s, const float2& v) { return v * s; }
			float2 operator/(float s) const { return float2(x() / s, y() / s); }
			float2 operator-() const { return float2(-x(), -y()); }
			float2 operator+() const { return *this; }

			float2& operator+=(const float2& rhs) { data[0] += rhs.data[0]; data[1] += rhs.data[1]; return *this; }
			float2& operator-=(const float2& rhs) { data[0] -= rhs.data[0]; data[1] -= rhs.data[1]; return *this; }
			float2& operator*=(const float2& rhs) { data[0] *= rhs.data[0]; data[1] *= rhs.data[1]; return *this; }
			float2& operator/=(const float2& rhs) { data[0] /= rhs.data[0]; data[1] /= rhs.data[1]; return *this; }
			float2& operator*=(float s) { data[0] *= s; data[1] *= s; return *this; }
			float2& operator/=(float s) { data[0] /= s; data[1] /= s; return *this; }

			bool operator==(const float2& rhs) const { return x() == rhs.x() && y() == rhs.y(); }
			bool operator!=(const float2& rhs) const { return !(*this == rhs); }
			float& operator[](int i) { return data[i]; }
			const float& operator[](int i) const { return data[i]; }

			float2(const struct int2& v);
			float2(const struct uint2& v);

			float2 xx() const { return float2(x(), x()); }
			float2 xy() const { return float2(x(), y()); }
			float2 yx() const { return float2(y(), x()); }
			float2 yy() const { return float2(y(), y()); }
		};

		// ========== int2 ==========
		struct int2 {
			int data[2];

			int2() { data[0] = 0; data[1] = 0; }
			int2(int v) { data[0] = v; data[1] = v; }
			int2(int x_, int y_) { data[0] = x_; data[1] = y_; }

			// 读路径专用：返回值，使一次 8 字节载入读完 int2（生成器把读上下文的 .x/.y 改写为 .xr()/.yr()）。
			// x()/y() 保留引用语义供写路径使用。
			int xr() const { return data[0]; }
			int yr() const { return data[1]; }

			int& x() { return data[0]; }
			int& y() { return data[1]; }
			const int& x() const { return data[0]; }
			const int& y() const { return data[1]; }

			int2 operator+(const int2& rhs) const { return int2(x() + rhs.x(), y() + rhs.y()); }
			int2 operator-(const int2& rhs) const { return int2(x() - rhs.x(), y() - rhs.y()); }
			int2 operator*(const int2& rhs) const { return int2(x() * rhs.x(), y() * rhs.y()); }
			int2 operator/(const int2& rhs) const { return int2(x() / rhs.x(), y() / rhs.y()); }
			int2 operator*(int s) const { return int2(x() * s, y() * s); }
			friend int2 operator*(int s, const int2& v) { return v * s; }
			int2 operator-() const { return int2(-x(), -y()); }

			int2& operator+=(const int2& rhs) { x() += rhs.x(); y() += rhs.y(); return *this; }
			int2& operator-=(const int2& rhs) { x() -= rhs.x(); y() -= rhs.y(); return *this; }

			bool operator==(const int2& rhs) const { return x() == rhs.x() && y() == rhs.y(); }
			bool operator!=(const int2& rhs) const { return !(*this == rhs); }
			int& operator[](int i) { return data[i]; }
			const int& operator[](int i) const { return data[i]; }

			int2(const float2& v) { data[0] = static_cast<int>(v.x()); data[1] = static_cast<int>(v.y()); }
			int2(const struct uint2& v);

			int2 xx() const { return int2(x(), x()); }
			int2 xy() const { return int2(x(), y()); }
			int2 yx() const { return int2(y(), x()); }
			int2 yy() const { return int2(y(), y()); }
		};

		// ========== uint2 ==========
		struct uint2 {
			uint32_t data[2];

			uint2() { data[0] = 0; data[1] = 0; }
			uint2(uint32_t v) { data[0] = v; data[1] = v; }
			uint2(uint32_t x_, uint32_t y_) { data[0] = x_; data[1] = y_; }

			// 读路径专用：返回值，使一次 8 字节载入读完 uint2（生成器把读上下文的 .x/.y 改写为 .xr()/.yr()）。
			// x()/y() 保留引用语义供写路径使用。
			uint32_t xr() const { return data[0]; }
			uint32_t yr() const { return data[1]; }

			uint32_t& x() { return data[0]; }
			uint32_t& y() { return data[1]; }
			const uint32_t& x() const { return data[0]; }
			const uint32_t& y() const { return data[1]; }

			uint2 operator+(const uint2& rhs) const { return uint2(x() + rhs.x(), y() + rhs.y()); }
			uint2 operator-(const uint2& rhs) const { return uint2(x() - rhs.x(), y() - rhs.y()); }
			uint2 operator*(const uint2& rhs) const { return uint2(x() * rhs.x(), y() * rhs.y()); }
			uint2 operator*(uint32_t s) const { return uint2(x() * s, y() * s); }

			bool operator==(const uint2& rhs) const { return x() == rhs.x() && y() == rhs.y(); }
			bool operator!=(const uint2& rhs) const { return !(*this == rhs); }
			uint32_t& operator[](int i) { return data[i]; }
			const uint32_t& operator[](int i) const { return data[i]; }

			uint2(const float2& v) { data[0] = static_cast<uint32_t>(v.x()); data[1] = static_cast<uint32_t>(v.y()); }
			uint2(const int2& v) { data[0] = static_cast<uint32_t>(v.x()); data[1] = static_cast<uint32_t>(v.y()); }
		};

		// ---------- 数学函数 ----------
		namespace detail {
			inline uint32_t magnitudeBits(float v) { return std::bit_cast<uint32_t>(v) & 0x7fffffffu; }
			inline constexpr uint32_t infinityBits = 0x7f800000u;

			inline double lengthSquaredDouble(const float2& v) {
				double x = v.x(), y = v.y();
				return x * x + y * y;
			}

			template<bool minimum, typename T>
			inline T extremumComponent(T a, T b) {
				using Bits = std::conditional_t<std::is_same_v<T, float>, uint32_t, uint64_t>;
				constexpr Bits sign = Bits(1) << (std::numeric_limits<Bits>::digits - 1);
				constexpr Bits infinity = std::bit_cast<Bits>(std::numeric_limits<T>::infinity());
				Bits aBits = std::bit_cast<Bits>(a), bBits = std::bit_cast<Bits>(b);
				if ((aBits & ~sign) > infinity) return a;
				if ((bBits & ~sign) > infinity) return b;
				// A bitwise sort key preserves IEEE ordering, including signed zero, under fast math.
				Bits aKey = (aBits & sign) ? ~aBits : aBits ^ sign;
				Bits bKey = (bBits & sign) ? ~bBits : bBits ^ sign;
				return std::bit_cast<T>((minimum ? aKey < bKey : aKey > bKey) ? aBits : bBits);
			}

			inline int absWrapping(int v) { return v == std::numeric_limits<int>::min() ? v : std::abs(v); }
		}

		inline float dot(const float2& a, const float2& b) { return a.x() * b.x() + a.y() * b.y(); }
		inline float lengthsq(const float2& v) { return dot(v, v); }
		inline float length(const float2& v) {
			uint32_t x = detail::magnitudeBits(v.x()), y = detail::magnitudeBits(v.y());
			if (x > detail::infinityBits || y > detail::infinityBits) return std::numeric_limits<float>::quiet_NaN();
			if (x == detail::infinityBits || y == detail::infinityBits) return std::numeric_limits<float>::infinity();
			return static_cast<float>(std::sqrt(detail::lengthSquaredDouble(v)));
		}
		inline float2 normalize(const float2& v) {
			if (detail::magnitudeBits(v.x()) >= detail::infinityBits ||
				detail::magnitudeBits(v.y()) >= detail::infinityBits) return float2(0);
			double squared = detail::lengthSquaredDouble(v);
			if (squared == 0) return float2(0);
			double inverse = 1.0 / std::sqrt(squared);
			return float2(static_cast<float>(v.x() * inverse), static_cast<float>(v.y() * inverse));
		}
		inline float2 abs(const float2& v) { return float2(std::abs(v.x()), std::abs(v.y())); }
		inline int2 abs(const int2& v) { return int2(detail::absWrapping(v.x()), detail::absWrapping(v.y())); }

		inline float2 min(const float2& a, const float2& b) {
			return float2(detail::extremumComponent<true>(a.x(), b.x()), detail::extremumComponent<true>(a.y(), b.y()));
		}
		inline int2 min(const int2& a, const int2& b) {
			return int2(a.x() < b.x() ? a.x() : b.x(), a.y() < b.y() ? a.y() : b.y());
		}
		inline float2 max(const float2& a, const float2& b) {
			return float2(detail::extremumComponent<false>(a.x(), b.x()), detail::extremumComponent<false>(a.y(), b.y()));
		}
		inline int2 max(const int2& a, const int2& b) {
			return int2(a.x() > b.x() ? a.x() : b.x(), a.y() > b.y() ? a.y() : b.y());
		}

		inline float2 clamp(const float2& v, const float2& minVal, const float2& maxVal) { return min(max(v, minVal), maxVal); }
		inline int2 clamp(const int2& v, const int2& minVal, const int2& maxVal) { return min(max(v, minVal), maxVal); }
		inline float2 floor(const float2& v) { return float2(std::floor(v.x()), std::floor(v.y())); }
		inline float2 ceil(const float2& v) { return float2(std::ceil(v.x()), std::ceil(v.y())); }
		inline float distancesq(float a, float b) { float d = b - a; return d * d; }
		inline float distancesq(const float2& a, const float2& b) { return lengthsq(b - a); }

		inline float min(float a, float b) { return a < b ? a : b; }
		inline int min(int a, int b) { return a < b ? a : b; }
		inline float max(float a, float b) { return a > b ? a : b; }
		inline int max(int a, int b) { return a > b ? a : b; }
		inline int clamp(int v, int minVal, int maxVal) { return min(max(v, minVal), maxVal); }
		inline float clamp(float v, float minVal, float maxVal) { return min(max(v, minVal), maxVal); }
		inline float floor(float x) { return std::floor(x); }
		inline float ceil(float x) { return std::ceil(x); }
		inline float lerp(float a, float b, float t) { return a + (b - a) * t; }
		inline float2 lerp(const float2& a, const float2& b, float t) { return a + (b - a) * t; }
		inline float minIeeeF(float a, float b) { return detail::extremumComponent<true>(a, b); }
		inline float maxIeeeF(float a, float b) { return detail::extremumComponent<false>(a, b); }
		inline double minIeee(double a, double b) { return detail::extremumComponent<true>(a, b); }
		inline double maxIeee(double a, double b) { return detail::extremumComponent<false>(a, b); }

		template<typename T>
		inline T roundToEven(T v) {
			T rounded = std::round(v);
			if (std::abs(rounded - v) != T(0.5)) return rounded;
			T magnitude = std::abs(rounded);
			if ((static_cast<uint64_t>(magnitude) & 1u) == 0) return rounded;
			return std::copysign(magnitude - T(1), v);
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
				case 1: return std::round(value);
				case 2: return std::trunc(value);
				case 3: return std::floor(value);
				case 4: return std::ceil(value);
				case 0: return roundToEven(value);
				default: throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
			}
		}

		template<typename T>
		inline T roundDigitsMode(T value, int digits, int mode) {
			constexpr int maxDigits = sizeof(T) == sizeof(float) ? 6 : 15;
			if (digits < 0 || digits > maxDigits)
				throw ExecutionError{ ExecutionErrorKind::Digits, "Rounding digits are out of range." };
			if (mode < 0 || mode > 4)
				throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
			constexpr T limit = sizeof(T) == sizeof(float) ? T(1e8) : T(1e16);
			if (!(std::abs(value) < limit)) return value;
			T power = T(1);
			for (int i = 0; i < digits; ++i) power *= T(10);
			return roundMode(value * power, mode) / power;
		}

		template<typename T>
		inline T roundDigits(T value, int digits) { return roundDigitsMode(value, digits, 0); }

		inline float2::float2(const int2& v) { data[0] = static_cast<float>(v.x()); data[1] = static_cast<float>(v.y()); }
		inline float2::float2(const uint2& v) { data[0] = static_cast<float>(v.x()); data[1] = static_cast<float>(v.y()); }
		inline int2::int2(const uint2& v) { data[0] = static_cast<int>(v.x()); data[1] = static_cast<int>(v.y()); }
	} // namespace Mathematics
} // namespace EntJoy
