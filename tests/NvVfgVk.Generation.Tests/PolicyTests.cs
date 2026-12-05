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

    /// <summary>
    /// The formats frames are generated in, and how: eight and ten bits as they are, SDR or HDR10, and half floats
    /// turned into ten bits by what they hold. Nothing is taken in a colour space it would be wrong in.
    /// </summary>
    [Theory]
    [InlineData(VkFormat.B8G8R8A8Unorm, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Bgra8, HalfEncoding.None)]
    [InlineData(VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Bgra8, HalfEncoding.None)]
    [InlineData(VkFormat.B8G8R8A8Unorm, VkColorSpaceKHR.PassThroughEXT, PixelFormat.Bgra8, HalfEncoding.None)]
    [InlineData(VkFormat.R8G8B8A8Unorm, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Rgba8, HalfEncoding.None)]
    [InlineData(VkFormat.R8G8B8A8Srgb, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Rgba8, HalfEncoding.None)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Rgb10A2, HalfEncoding.None)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT, PixelFormat.Rgb10A2, HalfEncoding.None)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.PassThroughEXT, PixelFormat.Rgb10A2, HalfEncoding.None)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.ExtendedSrgbLinearEXT, PixelFormat.Rgb10A2, HalfEncoding.LinearBt709)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.Bt709LinearEXT, PixelFormat.Rgb10A2, HalfEncoding.LinearBt709)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.PassThroughEXT, PixelFormat.Rgb10A2, HalfEncoding.LinearBt709)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.Bt2020LinearEXT, PixelFormat.Rgb10A2, HalfEncoding.LinearBt2020)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.SrgbNonLinear, PixelFormat.Rgb10A2, HalfEncoding.Encoded)]
    public void VFG_takes_the_formats_it_has_kernels_for(VkFormat format, VkColorSpaceKHR colorSpace, PixelFormat vfg, HalfEncoding half)
    {
        var taken = GenerationFormat.Of(format, colorSpace);
        Assert.Equal(new GenerationFormat(vfg, half), taken);
        Assert.Equal(half == HalfEncoding.None ? 4 : 8, taken!.Value.BytesPerPixel);
    }

    [Theory]
    [InlineData(VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.SrgbNonLinear)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10HlgEXT)]
    [InlineData(VkFormat.B8G8R8A8Unorm, VkColorSpaceKHR.Hdr10St2084EXT)]
    [InlineData(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.DisplayP3LinearEXT)]
    [InlineData(VkFormat.R16G16B16A16Unorm, VkColorSpaceKHR.SrgbNonLinear)]
    public void Other_formats_are_not_taken(VkFormat format, VkColorSpaceKHR colorSpace)
    {
        Assert.Null(GenerationFormat.Of(format, colorSpace));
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
