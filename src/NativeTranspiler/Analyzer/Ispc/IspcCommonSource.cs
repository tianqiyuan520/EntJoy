namespace NativeTranspiler.Analyzer
{
    /// <summary>EntJoyCommon.ispc 的内容：ISPC 侧数学、向量结构与 Interlocked 宏。</summary>
    internal static class IspcCommonSource
    {
        public static string Generate()
        {
            // include guard：job 的 .ispc 与它 #include 的 helper .ispc 都会引入本文件，
            // 无 guard 会在同一翻译单元内重复定义 make_*/operator* → ISPC 报重定义。
            return "#ifndef __ENTJOY_ISPC_COMMON_DEFINED\n#define __ENTJOY_ISPC_COMMON_DEFINED\n" + @"
// NativeMath.ispc – ISPC compatible math library
struct float2 { float x; float y; };
struct int2   { int x; int y; };
struct uint2  { unsigned int x; unsigned int y; };

struct __EntJoyListHeader {
    void* uniform Data;
    uniform int Length;
    uniform int Capacity;
};

struct __EntJoyListView {
    uniform __EntJoyListHeader* uniform Header;
    void (* uniform Resize)(uniform __EntJoyListHeader* uniform header, uniform int length, uniform bool clear);
};

// Event payload and atomic counter have independent alignment requirements.
struct __EntJoyEventBuffer {
    uniform unsigned int8* data;
    uniform int* count;
    uniform int capacity;
    uniform int elementSize;
};

// helpers (static to avoid duplicate symbols) 
static struct float2 make_float2(float x, float y) {
    struct float2 r; r.x = x; r.y = y; return r;
}
static struct float2 make_float2(float v) { return make_float2(v, v); }
static struct int2 make_int2(int x, int y) {
    struct int2 r; r.x = x; r.y = y; return r;
}
static struct int2 make_int2(int v) { return make_int2(v, v); }
static struct uint2 make_uint2(unsigned int x, unsigned int y) {
    struct uint2 r; r.x = x; r.y = y; return r;
}
static struct uint2 make_uint2(unsigned int v) { return make_uint2(v, v); }
static uniform struct float2 make_uniform_float2(uniform float x, uniform float y) {
    uniform struct float2 r; r.x = x; r.y = y; return r;
}
static uniform struct float2 make_uniform_float2(uniform float v) { return make_uniform_float2(v, v); }
static uniform struct int2 make_uniform_int2(uniform int x, uniform int y) {
    uniform struct int2 r; r.x = x; r.y = y; return r;
}
static uniform struct int2 make_uniform_int2(uniform int v) { return make_uniform_int2(v, v); }
static uniform struct uint2 make_uniform_uint2(uniform unsigned int x, uniform unsigned int y) {
    uniform struct uint2 r; r.x = x; r.y = y; return r;
}
static uniform struct uint2 make_uniform_uint2(uniform unsigned int v) { return make_uniform_uint2(v, v); }

// type conversions
static struct float2 float2_from_int2(struct int2 v) { return make_float2(v.x, v.y); }
static uniform struct float2 float2_from_int2(uniform struct int2 v) { return make_uniform_float2(v.x, v.y); }
static struct int2 int2_from_float2(struct float2 v) { return make_int2((int)v.x, (int)v.y); }

// float2 operators 
static struct float2 operator-(struct float2 a) {
    return make_float2(-a.x, -a.y);
}
static struct float2 operator+(struct float2 a, struct float2 b) {
    struct float2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static struct float2 operator-(struct float2 a, struct float2 b) {
    struct float2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}
static struct float2 operator*(struct float2 a, struct float2 b) {
    struct float2 r; r.x = a.x * b.x; r.y = a.y * b.y; return r;
}
static struct float2 operator/(struct float2 a, struct float2 b) {
    struct float2 r; r.x = a.x / b.x; r.y = a.y / b.y; return r;
}
static struct float2 operator*(struct float2 v, float s) {
    struct float2 r; r.x = v.x * s; r.y = v.y * s; return r;
}
static struct float2 operator*(float s, struct float2 v) { return v * s; }
static struct float2 operator/(struct float2 v, float s) {
    struct float2 r; r.x = v.x / s; r.y = v.y / s; return r;
}
// uniform 变体：uniform 标量循环（for (uniform int) + if (programIndex!=0) return）里
//   所有局部都是 uniform，`uniform float2 * uniform float` 若只匹配上面的 varying 重载，
//   结果会是 varying struct，无法赋给 uniform 局部（探针 _probe5 实证）。
//   ISPC 允许仅靠 uniform/varying 区分重载；varying 场景传 uniform 实参会自动 splat，故两者可共存。
static uniform struct float2 operator*(uniform struct float2 v, uniform float s) {
    uniform struct float2 r; r.x = v.x * s; r.y = v.y * s; return r;
}
static uniform struct float2 operator*(uniform float s, uniform struct float2 v) { return v * s; }
static uniform struct float2 operator/(uniform struct float2 v, uniform float s) {
    uniform struct float2 r; r.x = v.x / s; r.y = v.y / s; return r;
}
static uniform struct float2 operator+(uniform struct float2 a, uniform struct float2 b) {
    uniform struct float2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static uniform struct float2 operator-(uniform struct float2 a, uniform struct float2 b) {
    uniform struct float2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}

// int2 operators 
static struct int2 operator-(struct int2 a) {
    return make_int2(-a.x, -a.y);
}
static struct int2 operator+(struct int2 a, struct int2 b) {
    struct int2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static struct int2 operator-(struct int2 a, struct int2 b) {
    struct int2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}
static struct int2 operator*(struct int2 a, struct int2 b) {
    struct int2 r; r.x = a.x * b.x; r.y = a.y * b.y; return r;
}
static struct int2 operator/(struct int2 a, struct int2 b) {
    struct int2 r; r.x = a.x / b.x; r.y = a.y / b.y; return r;
}
static struct int2 operator*(struct int2 v, int s) {
    struct int2 r; r.x = v.x * s; r.y = v.y * s; return r;
}
static struct int2 operator*(int s, struct int2 v) { return v * s; }
static struct int2 operator+(struct int2 a, int b) {
    struct int2 r; r.x = a.x + b; r.y = a.y + b; return r;
}
static struct int2 operator-(struct int2 a, int b) {
    struct int2 r; r.x = a.x - b; r.y = a.y - b; return r;
}

// uint2 operators 
static struct uint2 operator+(struct uint2 a, struct uint2 b) {
    struct uint2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static struct uint2 operator-(struct uint2 a, struct uint2 b) {
    struct uint2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}
static struct uint2 operator*(struct uint2 a, struct uint2 b) {
    struct uint2 r; r.x = a.x * b.x; r.y = a.y * b.y; return r;
}
static struct uint2 operator*(struct uint2 v, unsigned int s) {
    struct uint2 r; r.x = v.x * s; r.y = v.y * s; return r;
}

// uniform 变体：`for (uniform int)` 串行循环里 int2/uint2 局部是 uniform，
// 只匹配 varying 重载会得到 varying struct，无法赋值回 uniform 局部（G297C951C）。
static uniform struct int2 operator+(uniform struct int2 a, uniform struct int2 b) {
    uniform struct int2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static uniform struct int2 operator-(uniform struct int2 a, uniform struct int2 b) {
    uniform struct int2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}
static uniform struct int2 operator*(uniform struct int2 a, uniform struct int2 b) {
    uniform struct int2 r; r.x = a.x * b.x; r.y = a.y * b.y; return r;
}
static uniform struct int2 operator/(uniform struct int2 a, uniform struct int2 b) {
    uniform struct int2 r; r.x = a.x / b.x; r.y = a.y / b.y; return r;
}
static uniform struct int2 operator*(uniform struct int2 v, uniform int s) {
    uniform struct int2 r; r.x = v.x * s; r.y = v.y * s; return r;
}
static uniform struct int2 operator*(uniform int s, uniform struct int2 v) { return v * s; }
static uniform struct uint2 operator+(uniform struct uint2 a, uniform struct uint2 b) {
    uniform struct uint2 r; r.x = a.x + b.x; r.y = a.y + b.y; return r;
}
static uniform struct uint2 operator-(uniform struct uint2 a, uniform struct uint2 b) {
    uniform struct uint2 r; r.x = a.x - b.x; r.y = a.y - b.y; return r;
}
static uniform struct uint2 operator*(uniform struct uint2 a, uniform struct uint2 b) {
    uniform struct uint2 r; r.x = a.x * b.x; r.y = a.y * b.y; return r;
}
static uniform struct uint2 operator*(uniform struct uint2 v, uniform unsigned int s) {
    uniform struct uint2 r; r.x = v.x * s; r.y = v.y * s; return r;
}

template <typename T> static T extremum_component(T a, T b, uniform bool minimum) {
    if (isnan(a)) return a;
    if (isnan(b)) return b;
    if (a == 0 && b == 0) return ((intbits(a) != 0) == minimum) ? a : b;
    return (minimum ? a < b : a > b) ? a : b;
}
" + GenerateMathFunctions("varying", "make") + GenerateMathFunctions("uniform", "make_uniform")
  + GenerateSystemMathFunctions() + @"
template <typename T>
static inline T entjoy_atomic_add(uniform T * varying address, T value) {
    return atomic_add_global(address, value) + value;
}
template <typename T>
static inline uniform T entjoy_atomic_add(uniform T * uniform address, uniform T value) {
    return atomic_add_global(address, value) + value;
}
" + "\n#endif // __ENTJOY_ISPC_COMMON_DEFINED\n";
        }

        // 标量作业和并行 lane 使用同一套运算，只改变 ISPC 的数据宽度限定。
        private static string GenerateMathFunctions(string rate, string make) => $$"""

            static {{rate}} float dot({{rate}} struct float2 a, {{rate}} struct float2 b) { return a.x * b.x + a.y * b.y; }
            static {{rate}} float lengthsq({{rate}} struct float2 v) { return dot(v, v); }
            static {{rate}} double length_squared_double({{rate}} struct float2 v) {
                {{rate}} double x = ({{rate}} double)v.x, y = ({{rate}} double)v.y;
                return x * x + y * y;
            }
            static {{rate}} float length({{rate}} struct float2 v) { return ({{rate}} float)sqrt(length_squared_double(v)); }
            static {{rate}} struct float2 normalize({{rate}} struct float2 v) {
                if (!isfinite(v.x) || !isfinite(v.y)) return {{make}}_float2(0.f, 0.f);
                {{rate}} double squared = length_squared_double(v);
                if (squared == 0.0d) return {{make}}_float2(0.f, 0.f);
                {{rate}} double inverse = 1.0d / sqrt(squared);
                return {{make}}_float2(({{rate}} float)(({{rate}} double)v.x * inverse), ({{rate}} float)(({{rate}} double)v.y * inverse));
            }
            static {{rate}} struct float2 abs({{rate}} struct float2 v) {
                {{rate}} struct float2 r; r.x = abs(v.x); r.y = abs(v.y); return r;
            }
            static {{rate}} struct int2 abs({{rate}} struct int2 v) {
                {{rate}} struct int2 r; r.x = abs(v.x); r.y = abs(v.y); return r;
            }
            static {{rate}} float entjoy_min({{rate}} float a, {{rate}} float b) { return a < b ? a : b; }
            static {{rate}} float entjoy_max({{rate}} float a, {{rate}} float b) { return a > b ? a : b; }
            static {{rate}} int entjoy_min({{rate}} int a, {{rate}} int b) { return min(a, b); }
            static {{rate}} int entjoy_max({{rate}} int a, {{rate}} int b) { return max(a, b); }
            static {{rate}} float min_ieee_f({{rate}} float a, {{rate}} float b) { return extremum_component(a, b, true); }
            static {{rate}} float max_ieee_f({{rate}} float a, {{rate}} float b) { return extremum_component(a, b, false); }
            static {{rate}} double min_ieee({{rate}} double a, {{rate}} double b) { return extremum_component(a, b, true); }
            static {{rate}} double max_ieee({{rate}} double a, {{rate}} double b) { return extremum_component(a, b, false); }
            static {{rate}} struct float2 entjoy_min({{rate}} struct float2 a, {{rate}} struct float2 b) {
                return {{make}}_float2(min_ieee_f(a.x, b.x), min_ieee_f(a.y, b.y));
            }
            static {{rate}} struct int2 entjoy_min({{rate}} struct int2 a, {{rate}} struct int2 b) {
                return {{make}}_int2(min(a.x, b.x), min(a.y, b.y));
            }
            static {{rate}} struct float2 entjoy_max({{rate}} struct float2 a, {{rate}} struct float2 b) {
                return {{make}}_float2(max_ieee_f(a.x, b.x), max_ieee_f(a.y, b.y));
            }
            static {{rate}} struct int2 entjoy_max({{rate}} struct int2 a, {{rate}} struct int2 b) {
                return {{make}}_int2(max(a.x, b.x), max(a.y, b.y));
            }
            static {{rate}} struct float2 clamp({{rate}} struct float2 v, {{rate}} struct float2 lo, {{rate}} struct float2 hi) {
                return entjoy_min(entjoy_max(v, lo), hi);
            }
            static {{rate}} struct int2 clamp({{rate}} struct int2 v, {{rate}} struct int2 lo, {{rate}} struct int2 hi) {
                return entjoy_min(entjoy_max(v, lo), hi);
            }
            static {{rate}} int entjoy_clamp({{rate}} int v, {{rate}} int lo, {{rate}} int hi) {
                return min(max(v, lo), hi);
            }
            static {{rate}} struct float2 floor({{rate}} struct float2 v) {
                {{rate}} struct float2 r; r.x = floor(v.x); r.y = floor(v.y); return r;
            }
            static {{rate}} struct float2 ceil({{rate}} struct float2 v) {
                {{rate}} struct float2 r; r.x = ceil(v.x); r.y = ceil(v.y); return r;
            }
            static {{rate}} float distancesq({{rate}} float a, {{rate}} float b) { {{rate}} float d = b - a; return d * d; }
            static {{rate}} float distancesq({{rate}} struct float2 a, {{rate}} struct float2 b) { return lengthsq(b - a); }
            static {{rate}} float lerp({{rate}} float a, {{rate}} float b, {{rate}} float t) { return a + (b - a) * t; }
            static {{rate}} struct float2 lerp({{rate}} struct float2 a, {{rate}} struct float2 b, {{rate}} float t) {
                return a + (b - a) * t;
            }

            """;

        private static string GenerateSystemMathFunctions()
        {
            var code = new System.Text.StringBuilder();
            foreach (string name in new[] { "log10", "sinh", "cosh", "tanh" })
            {
                foreach (string type in new[] { "float", "double" })
                {
                    string native = type == "float" ? name + "f" : name;
                    code.AppendLine($$"""
                        extern "C" uniform {{type}} {{native}}(uniform {{type}});
                        static uniform {{type}} entjoy_{{name}}(uniform {{type}} x) { return {{native}}(x); }
                        static varying {{type}} entjoy_{{name}}(varying {{type}} x) {
                            varying {{type}} result = 0;
                            foreach_active (lane) { result = insert(result, lane, {{native}}(extract(x, lane))); }
                            return result;
                        }
                        """);
                }
            }
            foreach (string rate in new[] { "uniform", "varying" })
            {
                foreach (string type in new[] { "float", "double" })
                {
                    bool single = type == "float";
                    string suffix = single ? "f" : "d";
                    string infinity = single ? "floatbits(0x7F800000u)" : "doublebits(0x7FF0000000000000ull)";
                    string nan = single ? "floatbits(0x7FC00000u)" : "doublebits(0x7FF8000000000000ull)";
                    code.AppendLine($$"""
                        static {{rate}} {{type}} entjoy_log_base({{rate}} {{type}} x, {{rate}} {{type}} baseValue) {
                            if (isnan(x)) return x;
                            if (isnan(baseValue)) return baseValue;
                            if (baseValue == 1.0{{suffix}} || (x != 1.0{{suffix}} && (baseValue == 0.0{{suffix}} || baseValue == {{infinity}})))
                                return {{nan}};
                            return log(x) / log(baseValue);
                        }
                        """);
                }
                foreach (string type in new[] { "int8", "unsigned int8", "int16", "unsigned int16", "int", "unsigned int", "int64", "unsigned int64", "float", "double" })
                {
                    code.AppendLine($$"""
                        static {{rate}} {{type}} entjoy_clamp_ordered({{rate}} {{type}} x, {{rate}} {{type}} lo, {{rate}} {{type}} hi) {
                            return x < lo ? lo : (x > hi ? hi : x);
                        }
                        """);
                }
                foreach (string type in new[] { "float", "double" })
                {
                    bool single = type == "float";
                    string bits = single ? "floatbits" : "doublebits";
                    string sign = single ? "0x80000000u" : "0x8000000000000000ull";
                    string limit = single ? "1e8f" : "1e16d";
                    code.AppendLine($$"""
                        static {{rate}} {{type}} entjoy_round_mode({{rate}} {{type}} x, uniform int mode) {
                            switch (mode) {
                                case 1: {
                                    {{rate}} {{type}} whole = trunc(x);
                                    if (abs(x - whole) < 0.5d || !isfinite(x)) return whole;
                                    return whole + {{bits}}(intbits(({{type}})1) | (intbits(x) & {{sign}}));
                                }
                                case 2: return trunc(x);
                                case 3: return floor(x);
                                case 4: return ceil(x);
                                default: return round(x);
                            }
                        }
                        static {{rate}} {{type}} entjoy_round_digits_mode({{rate}} {{type}} x, uniform int digits, uniform int mode) {
                            if (!(abs(x) < {{limit}})) return x;
                            uniform {{type}} power = 1;
                            for (uniform int i = 0; i < digits; ++i) power *= 10;
                            return entjoy_round_mode(x * power, mode) / power;
                        }
                        static {{rate}} {{type}} entjoy_round_digits({{rate}} {{type}} x, uniform int digits) {
                            return entjoy_round_digits_mode(x, digits, 0);
                        }
                        """);
                }
            }
            return code.ToString();
        }

    }
}
