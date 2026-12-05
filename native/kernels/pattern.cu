// Test pattern. Every value is integer arithmetic on (x, y, width, height, frame), so the CPU reference in
// tests/NvVfgVk.Cuda.Tests reproduces it bit for bit. Bands, top to bottom (H = height, W = width):
//
//   [0, 7H/12)        eight colour bars, bar = 8x/W: white, yellow, cyan, green, magenta, red, blue, black
//   [7H/12, 9H/12)    a box max(W/16, 1) wide over a dark background, moving max(W/240, 1) px per frame and
//                     wrapping after W - boxWidth px
//   [9H/12, 10H/12)   8-bit: grey ramp 0..255 across the width.
//                     10-bit: upper half PQ code ramp 0..1023; lower half ten luminance steps, step = 10x/W
//   [10H/12, H)       frame counter: 32 cells W/32 wide, most significant bit first; a set bit is full scale
//
// 8-bit levels: bars 191 (75 %), box 255, background 48. 10-bit levels are full-range SMPTE ST 2084 (PQ) codes:
// bars 594 (203 nits, BT.2408 reference white), box 769 (1000 nits), background 307 (10 nits).
// Alpha is opaque in both formats.
#include "nvvfg_cuda.h"

#define NVVFG_BAR8 191u
#define NVVFG_BOX8 255u
#define NVVFG_BACKGROUND8 48u

#define NVVFG_BAR10 594u
#define NVVFG_BOX10 769u
#define NVVFG_BACKGROUND10 307u

// PQ codes of 0, 0.1, 1, 10, 100, 203, 400, 1000, 4000 and 10000 nits.
NVVFG_INLINE nvvfg_u32 nvvfg_pq_step(int index)
{
    switch (index)
    {
    case 0: return 0u;
    case 1: return 64u;
    case 2: return 153u;
    case 3: return 307u;
    case 4: return 520u;
    case 5: return 594u;
    case 6: return 668u;
    case 7: return 769u;
    case 8: return 923u;
    default: return 1023u;
    }
}

// Writes the colour of pixel (x, y) at scale maxCode (255 or 1023) into r, g, b.
NVVFG_INLINE void nvvfg_pattern_pixel(int x, int y, int width, int height, nvvfg_u32 frame, bool tenBit,
                                  nvvfg_u32* r, nvvfg_u32* g, nvvfg_u32* b)
{
    const nvvfg_u32 maxCode = tenBit ? 1023u : 255u;
    const int barsEnd = height * 7 / 12;
    const int boxEnd = height * 9 / 12;
    const int rampEnd = height * 10 / 12;

    if (y < barsEnd)
    {
        // Nibble k is bar k's channel mask (4 = red, 2 = green, 1 = blue): 7 6 3 2 5 4 1 0 from bar 0.
        const nvvfg_u32 masks = 0x01452367u;
        const int bar = x * 8 / width;
        const nvvfg_u32 mask = (masks >> (bar * 4)) & 0x7u;
        const nvvfg_u32 level = tenBit ? NVVFG_BAR10 : NVVFG_BAR8;
        *r = (mask & 4u) ? level : 0u;
        *g = (mask & 2u) ? level : 0u;
        *b = (mask & 1u) ? level : 0u;
        return;
    }

    if (y < boxEnd)
    {
        int boxWidth = width / 16;
        boxWidth = boxWidth < 1 ? 1 : boxWidth;
        int step = width / 240;
        step = step < 1 ? 1 : step;
        const nvvfg_u32 travel = (nvvfg_u32)(width - boxWidth);
        const int boxX = travel == 0u ? 0 : (int)(((frame % travel) * (nvvfg_u32)step) % travel);
        const bool inBox = x >= boxX && x < boxX + boxWidth;
        const nvvfg_u32 v = inBox ? (tenBit ? NVVFG_BOX10 : NVVFG_BOX8) : (tenBit ? NVVFG_BACKGROUND10 : NVVFG_BACKGROUND8);
        *r = v;
        *g = v;
        *b = v;
        return;
    }

    if (y < rampEnd)
    {
        nvvfg_u32 v;
        if (tenBit && y >= (boxEnd + rampEnd) / 2)
        {
            v = nvvfg_pq_step(x * 10 / width);
        }
        else
        {
            v = width > 1 ? (nvvfg_u32)x * maxCode / (nvvfg_u32)(width - 1) : 0u;
        }

        *r = v;
        *g = v;
        *b = v;
        return;
    }

    const int cellWidth = width / 32;
    const int cell = cellWidth > 0 ? x / cellWidth : 32;
    const bool on = cell < 32 && ((frame >> (31 - cell)) & 1u) != 0u;
    const nvvfg_u32 v = on ? maxCode : 0u;
    *r = v;
    *g = v;
    *b = v;
}

// swapRedBlue != 0 writes BGRA8 instead of RGBA8.
NVVFG_KERNEL void nvvfg_pattern_rgba8(nvvfg_u8* dst, nvvfg_u32 pitch, int width, int height, nvvfg_u32 frame, int swapRedBlue)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    nvvfg_u32 r, g, b;
    nvvfg_pattern_pixel(x, y, width, height, frame, false, &r, &g, &b);
    nvvfg_row_mut(dst, pitch, y)[x] = swapRedBlue ? nvvfg_pack8(b, g, r, 255u) : nvvfg_pack8(r, g, b, 255u);
}

NVVFG_KERNEL void nvvfg_pattern_rgb10a2(nvvfg_u8* dst, nvvfg_u32 pitch, int width, int height, nvvfg_u32 frame)
{
    int x, y;
    if (!nvvfg_pixel(width, height, &x, &y))
    {
        return;
    }

    nvvfg_u32 r, g, b;
    nvvfg_pattern_pixel(x, y, width, height, frame, true, &r, &g, &b);
    nvvfg_row_mut(dst, pitch, y)[x] = nvvfg_pack10(r, g, b, 3u);
}
