// Diagnostics. nvvfg_delay_ns keeps a stream busy for a set GPU time: tests use it to make a producer stream slow
// on purpose, so a missing cross-stream dependency shows up as a wrong result rather than passing by luck.
#include "nvvfg_cuda.h"

NVVFG_INLINE nvvfg_u64 nvvfg_global_timer_ns()
{
    nvvfg_u64 t;
    asm volatile("mov.u64 %0, %%globaltimer;" : "=l"(t));
    return t;
}

// Launch with one thread.
NVVFG_KERNEL void nvvfg_delay_ns(nvvfg_u64 nanoseconds)
{
    const nvvfg_u64 start = nvvfg_global_timer_ns();
    while (nvvfg_global_timer_ns() - start < nanoseconds)
    {
    }
}
