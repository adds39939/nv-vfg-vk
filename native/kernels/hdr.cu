// Half-float frames (R16G16B16A16_SFLOAT: R, G, B, A half floats from the low bits up) to and from the RGB10A2 frames
// VFG takes. The arithmetic, the tables and the matrix are NvVfgVk.Core.Frames.HalfConversion's, which documents them
// and holds the same steps in C#:
//   to VFG:   half -> fixed point (2^-32, clamped to +-125.0) -> 3x3 matrix (2^-20, rounded half up)
//             -> the code whose interval of thresholds[] holds it (binary search over the 1024 codes)
//   back:     code -> values[code] -> the inverse matrix -> the nearest half float, ties to even
// Alpha goes as round(a x 3) and comes back as 0, 1/3, 2/3 or 1.
#include "nvvfg_cuda.h"

typedef long long nvvfg_s64;

// Rows of a 3x3 matrix in fixed point of 20 fractional bits, passed by value.
typedef struct
{
    int m[9];
} nvvfg_half_matrix;

#define NVVFG_HALF_LIMIT (125LL << 32)

NVVFG_INLINE const nvvfg_u64* nvvfg_row64(const nvvfg_u8* base, nvvfg_u32 pitch, int y)
{
    return (const nvvfg_u64*)(base + (nvvfg_u64)pitch * (nvvfg_u64)y);
}

NVVFG_INLINE nvvfg_u64* nvvfg_row64_mut(nvvfg_u8* base, nvvfg_u32 pitch, int y)
{
    return (nvvfg_u64*)(base + (nvvfg_u64)pitch * (nvvfg_u64)y);
}

// A half float as fixed point; infinities are the limit, a NaN is 0.
NVVFG_INLINE nvvfg_s64 nvvfg_half_to_fixed(nvvfg_u32 half)
{
    const nvvfg_u32 exponent = (half >> 10) & 31u;
    const nvvfg_u32 mantissa = half & 1023u;
    nvvfg_s64 magnitude;
    if (exponent == 31u)
    {
        magnitude = mantissa != 0u ? 0 : NVVFG_HALF_LIMIT;
    }
    else if (exponent == 0u)
    {
        magnitude = (nvvfg_s64)mantissa << 8;
    }
    else
    {
        magnitude = (nvvfg_s64)(1024u + mantissa) << (exponent + 7u);
    }

    if (magnitude > NVVFG_HALF_LIMIT)
    {
        magnitude = NVVFG_HALF_LIMIT;
    }

    return (half & 0x8000u) != 0u ? -magnitude : magnitude;
}

// The highest set bit of a value that is not 0, by halving.
NVVFG_INLINE int nvvfg_top_bit(nvvfg_u64 value)
{
    int top = 0;
    if ((value >> 32) != 0ull)
    {
        value >>= 32;
        top += 32;
    }

    if ((value >> 16) != 0ull)
    {
        value >>= 16;
        top += 16;
    }

    if ((value >> 8) != 0ull)
    {
        value >>= 8;
        top += 8;
    }

    if ((value >> 4) != 0ull)
    {
        value >>= 4;
        top += 4;
    }

    if ((value >> 2) != 0ull)
    {
        value >>= 2;
        top += 2;
    }

    if ((value >> 1) != 0ull)
    {
        top += 1;
    }

    return top;
}

// Fixed point as the nearest half float, ties to even; beyond the largest finite one it is that (0x7BFF). Zero is +0.
NVVFG_INLINE nvvfg_u32 nvvfg_fixed_to_half(nvvfg_s64 value)
{
    const nvvfg_u64 magnitude = value < 0 ? (nvvfg_u64)(-value) : (nvvfg_u64)value;
    if (magnitude == 0ull)
    {
        return 0u;
    }

    const int top = nvvfg_top_bit(magnitude);
    nvvfg_u32 bits;
    if (top >= 18)
    {
        const int shift = top - 10;
        nvvfg_u64 mantissa = magnitude >> shift;
        const nvvfg_u64 rest = magnitude & ((1ull << shift) - 1ull);
        const nvvfg_u64 half = 1ull << (shift - 1);
        if (rest > half || (rest == half && (mantissa & 1ull) != 0ull))
        {
            mantissa++;
        }

        int exponent = top - 17;
        if (mantissa == 2048ull)
        {
            mantissa = 1024ull;
            exponent++;
        }

        bits = exponent >= 31 ? 0x7BFFu : ((nvvfg_u32)exponent << 10) | (nvvfg_u32)(mantissa - 1024ull);
    }
    else
    {
        nvvfg_u64 steps = magnitude >> 8;
        const nvvfg_u64 rest = magnitude & 255ull;
        if (rest > 128ull || (rest == 128ull && (steps & 1ull) != 0ull))
        {
            steps++;
        }

        bits = (nvvfg_u32)steps;
    }

    return bits == 0u ? 0u : bits | (value < 0 ? 0x8000u : 0u);
}

// Row `row` (0, 3 or 6) of the matrix applied, rounded half up.
NVVFG_INLINE nvvfg_s64 nvvfg_apply(const nvvfg_half_matrix* matrix, int row, nvvfg_s64 r, nvvfg_s64 g, nvvfg_s64 b)
{
    return ((nvvfg_s64)matrix->m[row] * r + (nvvfg_s64)matrix->m[row + 1] * g + (nvvfg_s64)matrix->m[row + 2] * b +
            (1ll << 19)) >> 20;
}

// The code whose interval holds the value: thresholds[c] is the least value of code c, for c from 1.
NVVFG_INLINE nvvfg_u32 nvvfg_code_of(nvvfg_s64 value, const nvvfg_s64* thresholds)
{
    nvvfg_u32 code = 0u;
    for (nvvfg_u32 step = 512u; step != 0u; step >>= 1)
    {
        if (thresholds[code + step] <= value)
        {
            code += step;
        }
    }

    return code;
}

NVVFG_KERNEL void nvvfg_half_to_rgb10a2(const nvvfg_u8* src, nvvfg_u32 srcPitch, nvvfg_u8* dst, nvvfg_u32 dstPitch,
                                        int width, int height, nvvfg_half_matrix matrix, const nvvfg_s64* thresholds)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    const nvvfg_u64 p = nvvfg_row64(src, srcPitch, y)[x];
    const nvvfg_s64 r = nvvfg_half_to_fixed((nvvfg_u32)(p & 0xFFFFull));
    const nvvfg_s64 g = nvvfg_half_to_fixed((nvvfg_u32)((p >> 16) & 0xFFFFull));
    const nvvfg_s64 b = nvvfg_half_to_fixed((nvvfg_u32)((p >> 32) & 0xFFFFull));
    nvvfg_s64 a = nvvfg_half_to_fixed((nvvfg_u32)(p >> 48));
    a = a < 0 ? 0 : (a > (1ll << 32) ? (1ll << 32) : a);
    const nvvfg_u32 cr = nvvfg_code_of(nvvfg_apply(&matrix, 0, r, g, b), thresholds);
    const nvvfg_u32 cg = nvvfg_code_of(nvvfg_apply(&matrix, 3, r, g, b), thresholds);
    const nvvfg_u32 cb = nvvfg_code_of(nvvfg_apply(&matrix, 6, r, g, b), thresholds);
    const nvvfg_u32 ca = (nvvfg_u32)((a * 3 + (1ll << 31)) >> 32);
    nvvfg_row_mut(dst, dstPitch, y)[x] = nvvfg_pack10(cr, cg, cb, ca);
}

NVVFG_KERNEL void nvvfg_rgb10a2_to_half(const nvvfg_u8* src, nvvfg_u32 srcPitch, nvvfg_u8* dst, nvvfg_u32 dstPitch,
                                        int width, int height, nvvfg_half_matrix matrix, const nvvfg_s64* values)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    const nvvfg_u32 p = nvvfg_row(src, srcPitch, y)[x];
    const nvvfg_s64 r = values[p & 0x3FFu];
    const nvvfg_s64 g = values[(p >> 10) & 0x3FFu];
    const nvvfg_s64 b = values[(p >> 20) & 0x3FFu];
    const nvvfg_u64 hr = nvvfg_fixed_to_half(nvvfg_apply(&matrix, 0, r, g, b));
    const nvvfg_u64 hg = nvvfg_fixed_to_half(nvvfg_apply(&matrix, 3, r, g, b));
    const nvvfg_u64 hb = nvvfg_fixed_to_half(nvvfg_apply(&matrix, 6, r, g, b));
    const nvvfg_u32 alpha = p >> 30;
    const nvvfg_u64 ha = alpha == 0u ? 0x0000ull : alpha == 1u ? 0x3555ull : alpha == 2u ? 0x3955ull : 0x3C00ull;
    nvvfg_row64_mut(dst, dstPitch, y)[x] = hr | (hg << 16) | (hb << 32) | (ha << 48);
}
