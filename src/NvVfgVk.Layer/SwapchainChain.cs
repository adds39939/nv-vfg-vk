using NvVfgVk.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// The <c>pNext</c> chain of a game's <c>VkSwapchainCreateInfoKHR</c>. The structures the layer knows are about how
/// a swapchain is presented and go down with it as they are, whoever makes it. A chain with a structure the layer does
/// not know is never given frame generation: what it asks for cannot be judged. The chain is the game's memory and is
/// not written to.
/// </summary>
internal static unsafe class SwapchainChain
{
    /// <summary>No chain a program passes is near this long: a longer one is treated as unknown.</summary>
    public const int MaxStructures = 16;

    /// <summary>Stands for "too long" where a structure type is reported.</summary>
    public const VkStructureType TooLong = (VkStructureType)0x7FFFFFFF;

    /// <summary>
    /// The size in bytes, on a 64-bit machine, of a structure that may extend a swapchain's create info and that a
    /// swapchain made in the game's place can be given as it is; zero for any other.
    /// <para>
    /// Not here on purpose: <c>VkImageUsageFlags2CreateInfoKHR</c>, which replaces the image usage frame generation sets.
    /// </para>
    /// </summary>
    public static int SizeOf(VkStructureType type) => (int)type switch
    {
        1000060012 => 24, // VkDeviceGroupSwapchainCreateInfoKHR { modes }
        1000091003 => 24, // VkSwapchainCounterCreateInfoEXT { surfaceCounters }
        1000147000 => 32, // VkImageFormatListCreateInfo { viewFormatCount, pViewFormats }
        1000213001 => 24, // VkSwapchainDisplayNativeHdrCreateInfoAMD { localDimmingEnable }
        1000255000 => 24, // VkSurfaceFullScreenExclusiveInfoEXT { fullScreenExclusive }
        1000255001 => 24, // VkSurfaceFullScreenExclusiveWin32InfoEXT { hmonitor }
        1000275002 => 32, // VkSwapchainPresentModesCreateInfoKHR { presentModeCount, pPresentModes }
        1000275004 => 32, // VkSwapchainPresentScalingCreateInfoKHR { scalingBehavior, presentGravityX, presentGravityY }
        1000292002 => 24, // VkSwapchainPresentBarrierCreateInfoNV { presentBarrierEnable }
        1000338001 => 32, // VkImageCompressionControlEXT { flags, compressionControlPlaneCount, pFixedRateFlags }
        1000505007 => 24, // VkSwapchainLatencyCreateInfoNV { latencyModeEnable }
        _ => 0,
    };

    /// <summary>The type of the first structure in a chain that is not in the table, <see cref="TooLong"/> for a chain too long to look through, or zero.</summary>
    public static VkStructureType FirstUnknown(void* chain)
    {
        var links = 0;
        for (var item = (ChainHeader*)chain; item != null; item = item->PNext)
        {
            if (++links > MaxStructures)
            {
                return TooLong;
            }

            if (SizeOf(item->SType) == 0)
            {
                return item->SType == 0 ? TooLong : item->SType;
            }
        }

        return 0;
    }
}
