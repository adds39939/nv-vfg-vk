using NvVfgVk.Vulkan;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

internal static class Vk
{
    /// <summary>Throws <see cref="VulkanException"/> for an error code; success and status codes pass.</summary>
    public static void Check(VkResult result, string call)
    {
        if (result < 0)
        {
            throw new VulkanException(result, call);
        }
    }
}
