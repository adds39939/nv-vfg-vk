// Linear blend out = (1 - t) * prev + t * curr on every channel, alpha included. The host passes
// weight = round(t * 65536) in [0, 65536]; each channel is then rounded half up:
//   out = ((65536 - weight) * prev + weight * curr + 32768) >> 16
// which is exactly round-half-up of the real blend for the quantised t, and returns prev at weight 0 and curr at
// weight 65536. Channel order does not matter, so the 8-bit kernel serves RGBA8 and BGRA8 alike.
#include "nvvfg_cuda.h"

NVVFG_INLINE nvvfg_u32 nvvfg_mix(nvvfg_u32 a, nvvfg_u32 b, nvvfg_u32 weight)
{
    return ((65536u - weight) * a + weight * b + 32768u) >> 16;
}

NVVFG_KERNEL void nvvfg_blend_rgba8(const nvvfg_u8* prev, nvvfg_u32 prevPitch, const nvvfg_u8* curr, nvvfg_u32 currPitch,
                                nvvfg_u8* dst, nvvfg_u32 dstPitch, int width, int height, nvvfg_u32 weight)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    const nvvfg_u32 a = nvvfg_row(prev, prevPitch, y)[x];
    const nvvfg_u32 b = nvvfg_row(curr, currPitch, y)[x];
    nvvfg_row_mut(dst, dstPitch, y)[x] = nvvfg_pack8(
        nvvfg_mix(a & 0xFFu, b & 0xFFu, weight),
        nvvfg_mix((a >> 8) & 0xFFu, (b >> 8) & 0xFFu, weight),
        nvvfg_mix((a >> 16) & 0xFFu, (b >> 16) & 0xFFu, weight),
        nvvfg_mix(a >> 24, b >> 24, weight));
}

NVVFG_KERNEL void nvvfg_blend_rgb10a2(const nvvfg_u8* prev, nvvfg_u32 prevPitch, const nvvfg_u8* curr, nvvfg_u32 currPitch,
                                  nvvfg_u8* dst, nvvfg_u32 dstPitch, int width, int height, nvvfg_u32 weight)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    const nvvfg_u32 a = nvvfg_row(prev, prevPitch, y)[x];
    const nvvfg_u32 b = nvvfg_row(curr, currPitch, y)[x];
    nvvfg_row_mut(dst, dstPitch, y)[x] = nvvfg_pack10(
        nvvfg_mix(a & 0x3FFu, b & 0x3FFu, weight),
        nvvfg_mix((a >> 10) & 0x3FFu, (b >> 10) & 0x3FFu, weight),
        nvvfg_mix((a >> 20) & 0x3FFu, (b >> 20) & 0x3FFu, weight),
        nvvfg_mix(a >> 30, b >> 30, weight));
}
