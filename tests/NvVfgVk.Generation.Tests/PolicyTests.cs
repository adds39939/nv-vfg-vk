using NvVfgVk.Core.Frames;
using NvVfgVk.Vfx;
using Vortice.Vulkan;

namespace NvVfgVk.Generation.Tests;

public sealed class PolicyTests
{
    private static readonly VkPresentModeKHR[] All = [VkPresentModeKHR.Fifo, VkPresentModeKHR.FifoRelaxed, VkPresentModeKHR.Mailbox, VkPresentModeKHR.Immediate];

    [Theory]
    [InlineData(VkPresentModeKHR.Fifo, VkPresentModeKHR.Fifo)]
    [InlineData(VkPresentModeKHR.FifoRelaxed, VkPresentModeKHR.FifoRelaxed)]
    [InlineData(VkPresentModeKHR.Mailbox, VkPresentModeKHR.Mailbox)]
    [InlineData(VkPresentModeKHR.Immediate, VkPresentModeKHR.Mailbox)]
    public void The_real_swapchain_keeps_vertical_sync_as_the_game_asked(VkPresentModeKHR asked, VkPresentModeKHR expected)
    {
        Assert.Equal(expected, FrameGenSwapchain.RealPresentMode(asked, All));
    }

    [Fact]
    public void Without_mailbox_a_game_without_vertical_sync_gets_immediate()
    {
        Assert.Equal(VkPresentModeKHR.Immediate, FrameGenSwapchain.RealPresentMode(VkPresentModeKHR.Immediate, [VkPresentModeKHR.Fifo, VkPresentModeKHR.Immediate]));
        Assert.Equal(VkPresentModeKHR.Fifo, FrameGenSwapchain.RealPresentMode(VkPresentModeKHR.Mailbox, [VkPresentModeKHR.Fifo]));
    }

    [Theory]
    [InlineData(VkPresentModeKHR.Fifo, 2u, 0u, 3u)]
    [InlineData(VkPresentModeKHR.Fifo, 4u, 0u, 4u)]
    [InlineData(VkPresentModeKHR.Mailbox, 2u, 0u, 4u)]
    [InlineData(VkPresentModeKHR.Mailbox, 4u, 0u, 5u)]
    [InlineData(VkPresentModeKHR.Mailbox, 2u, 3u, 3u)]
    public void The_real_swapchain_has_enough_images_and_no_more_than_the_surface_allows(VkPresentModeKHR mode, uint min, uint max, uint expected)
    {
        var capabilities = new VkSurfaceCapabilitiesKHR { minImageCount = min, maxImageCount = max };

        Assert.Equal(expected, FrameGenSwapchain.RealImageCount(mode, capabilities));
    }

    [Theory]
    [InlineData(VkFormat.B8G8R8A8Unorm, PixelFormat.Bgra8)]
    [InlineData(VkFormat.B8G8R8A8Srgb, PixelFormat.Bgra8)]
    [InlineData(VkFormat.R8G8B8A8Unorm, PixelFormat.Rgba8)]
    [InlineData(VkFormat.R8G8B8A8Srgb, PixelFormat.Rgba8)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, PixelFormat.Rgb10A2)]
    [InlineData(VkFormat.A2R10G10B10UnormPack32, PixelFormat.Unknown)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, PixelFormat.Unknown)]
    public void VFG_takes_the_formats_it_has_kernels_for(VkFormat format, PixelFormat expected)
    {
        Assert.Equal(expected, FrameGenSwapchain.PixelFormatOf(format));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(9, 4)]
    public void The_multiplier_is_two_to_four(int asked, int used)
    {
        Assert.Equal(used, new GenerationOptions(true, asked, VfgMode.Medium, false).ClampedMultiplier);
    }
}
