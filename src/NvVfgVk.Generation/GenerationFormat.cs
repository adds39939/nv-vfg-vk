using NvVfgVk.Core.Frames;
using Vortice.Vulkan;

namespace NvVfgVk.Generation;

/// <summary>
/// What a swapchain's frames are to frame generation: the format VFG is given them in, and for a swapchain of half floats
/// what they hold, which decides how they are turned into that format and VFG's frames back (<see cref="HalfConversion"/>).
/// </summary>
/// <param name="Vfg">The format VFG is given: RGBA8, BGRA8 or RGB10A2.</param>
/// <param name="Half">What a 16-bit floating-point swapchain's half floats hold; none for a swapchain whose frames go to VFG as they are.</param>
public readonly record struct GenerationFormat(PixelFormat Vfg, HalfEncoding Half)
{
    /// <summary>A pixel of the swapchain's, in bytes: 4, or 8 for half floats.</summary>
    public int BytesPerPixel => Half == HalfEncoding.None ? 4 : 8;

    /// <summary>
    /// What frames of <paramref name="format"/> in <paramref name="colorSpace"/> are to VFG, or null when it is not given
    /// them. Eight bits of RGBA or BGRA and ten of A2B10G10R10 go as they are, SDR or HDR10 alike: VFG makes frames
    /// between codes, whatever they encode. Half floats are turned into ten bits: linear light into HDR10, values
    /// already encoded into the same values. <c>PASS_THROUGH</c> is what Wine's Wayland driver gives the swapchain of a
    /// game whose colour space it hands the compositor itself (for half floats, scRGB).
    /// </summary>
    public static GenerationFormat? Of(VkFormat format, VkColorSpaceKHR colorSpace) => (format, colorSpace) switch
    {
        (VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb, VkColorSpaceKHR.SrgbNonLinear or VkColorSpaceKHR.PassThroughEXT) =>
            new GenerationFormat(PixelFormat.Rgba8, HalfEncoding.None),
        (VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR.SrgbNonLinear or VkColorSpaceKHR.PassThroughEXT) =>
            new GenerationFormat(PixelFormat.Bgra8, HalfEncoding.None),
        (VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.SrgbNonLinear or VkColorSpaceKHR.Hdr10St2084EXT or VkColorSpaceKHR.PassThroughEXT) =>
            new GenerationFormat(PixelFormat.Rgb10A2, HalfEncoding.None),
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.ExtendedSrgbLinearEXT or VkColorSpaceKHR.Bt709LinearEXT or VkColorSpaceKHR.PassThroughEXT) =>
            new GenerationFormat(PixelFormat.Rgb10A2, HalfEncoding.LinearBt709),
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.Bt2020LinearEXT) =>
            new GenerationFormat(PixelFormat.Rgb10A2, HalfEncoding.LinearBt2020),
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.SrgbNonLinear) =>
            new GenerationFormat(PixelFormat.Rgb10A2, HalfEncoding.Encoded),
        _ => null,
    };
}
