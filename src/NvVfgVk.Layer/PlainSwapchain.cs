using NvVfgVk.Core.Swapchains;
using NvVfgVk.Overlay;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// What frame generation is doing on one swapchain, as the menu's status block and <c>nvvfg ctl status</c> say it:
/// the one thing every kind of swapchain the layer keeps has to tell. A swapchain the layer left as the game asked
/// says it is unavailable and why (<see cref="PlainSwapchain"/>); one frames are generated for says what it is doing.
/// </summary>
internal interface IVfgStatusSource
{
    /// <summary>
    /// The status now. Called by the menu's frame (with the menu's gate held, on the thread that presents) a couple of
    /// times a second, and by the control channel's <c>status</c> on whichever thread presents: it must not wait, and
    /// should allocate nothing.
    /// </summary>
    /// <param name="state">The device the swapchain is of.</param>
    VfgStatus FrameStatus(DeviceState state);
}

/// <summary>
/// Something the menu can be drawn on and the status describes: a swapchain the layer left as the game asked, or one
/// frames are generated for.
/// </summary>
internal abstract class MenuHost : IVfgStatusSource
{
    /// <summary>Which of its device's swapchains it is, from 1.</summary>
    public abstract int Number { get; }

    public abstract int Width { get; }

    public abstract int Height { get; }

    /// <summary>The format the game's images are in.</summary>
    public abstract VkFormat Format { get; }

    /// <summary>The colour space the game asked for.</summary>
    public abstract VkColorSpaceKHR ColorSpace { get; }

    /// <summary>
    /// The surface the swapchain is on, when the layer saw it made: its keyboard is the one whose pointer is the
    /// menu's while the menu is here.
    /// </summary>
    public SurfaceState? Surface { get; set; }

    /// <summary>
    /// Why the menu is not drawn here, once that has been found out: it is not tried again on this swapchain, and
    /// another one of the game's may have it. Written and read with the menu's gate held.
    /// </summary>
    public string? NoMenu { get; set; }

    /// <summary>
    /// True when the GPU has finished every frame the menu was drawn into here: what drew it may then be destroyed.
    /// Any thread; it waits for nothing.
    /// </summary>
    public abstract bool OverlaysFinished();

    /// <summary>
    /// What the menu is drawn into here: the images that are presented, their format and how colours are written
    /// to them. Makes whatever else drawing on it needs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The menu cannot be drawn on it; the message says why.</exception>
    public abstract MenuTarget CreateMenuTarget(DeviceState state);

    public abstract VfgStatus FrameStatus(DeviceState state);
}

/// <summary>
/// A swapchain the layer left as the game asked for it: what it is and why frames are not generated for it, so that
/// the menu can be drawn on it and say so. Nothing is made for it until the menu is first shown on it, and its
/// presents are passed on untouched while the menu is closed.
/// </summary>
internal sealed unsafe class PlainSwapchain : MenuHost
{
    /// <summary><c>VK_SWAPCHAIN_CREATE_PROTECTED_BIT_KHR</c>.</summary>
    private const uint ProtectedFlag = 0x2;

    /// <summary>
    /// <c>VK_SWAPCHAIN_CREATE_DEFERRED_MEMORY_ALLOCATION_BIT_EXT</c>: an image has memory only once it has been
    /// acquired, and what draws the menu makes a view of every image at once.
    /// </summary>
    private const uint DeferredMemoryFlag = 0x8;

    private readonly VkSwapchainKHR _swapchain;
    private readonly VkFormat _format;
    private readonly VkColorSpaceKHR _colorSpace;
    private readonly VkImageUsageFlags _usage;
    private readonly VkSwapchainCreateFlagsKHR _flags;
    private readonly VkPresentModeKHR _presentMode;
    private readonly uint _layers;

    public PlainSwapchain(VkSwapchainKHR swapchain, int number, VkSwapchainCreateInfoKHR* info, VfgRefusal refusal, string? detail)
    {
        _swapchain = swapchain;
        Number = number;
        _format = info->imageFormat;
        _colorSpace = info->imageColorSpace;
        Width = (int)Math.Min(info->imageExtent.width, int.MaxValue);
        Height = (int)Math.Min(info->imageExtent.height, int.MaxValue);
        _usage = info->imageUsage;
        _flags = info->flags;
        _presentMode = info->presentMode;
        _layers = info->imageArrayLayers;
        Refusal = refusal;
        Detail = detail;
    }

    public VkSwapchainKHR Swapchain => _swapchain;

    public override int Number { get; }

    public override int Width { get; }

    public override int Height { get; }

    public override VkFormat Format => _format;

    public override VkColorSpaceKHR ColorSpace => _colorSpace;

    /// <summary>Why frames are not generated for it.</summary>
    public VfgRefusal Refusal { get; }

    /// <summary>What the log said in brackets about it, if anything.</summary>
    public string? Detail { get; }

    /// <summary>What submits the menu's frames for it. Null until the menu is first shown on it.</summary>
    public OverlayBinding? Drawing { get; private set; }

    /// <summary>How colours are written to a swapchain of this format and colour space, or null when the menu is not drawn in it.</summary>
    public static MenuEncoding? EncodingOf(VkFormat format, VkColorSpaceKHR colorSpace) => (format, colorSpace) switch
    {
        (VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm or VkFormat.A8B8G8R8UnormPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbEncoded,

        // Ten bits of SDR, as DXVK asks for where it can: the same values, more finely.
        (VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbEncoded,
        (VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb or VkFormat.A8B8G8R8SrgbPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbFormat,

        // A game that does its own HDR: the menu goes in at BT.2408's reference white, or at the brightness set. Wine's
        // Wayland driver presents a game's HDR10 and scRGB as PASS_THROUGH, handing the compositor the colour space
        // itself; eight bits of it are SDR.
        (VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT or VkColorSpaceKHR.PassThroughEXT) => MenuEncoding.Hdr10,
        (VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm, VkColorSpaceKHR.PassThroughEXT) => MenuEncoding.SrgbEncoded,
        (VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb, VkColorSpaceKHR.PassThroughEXT) => MenuEncoding.SrgbFormat,

        // Half floats: scRGB (linear BT.709, 1.0 at 80 nits), linear BT.2020, or values already encoded.
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.ExtendedSrgbLinearEXT or VkColorSpaceKHR.Bt709LinearEXT or VkColorSpaceKHR.PassThroughEXT) => MenuEncoding.ScRgb,
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.Bt2020LinearEXT) => MenuEncoding.LinearBt2020,
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbEncoded,
        _ => null,
    };

    /// <summary>Unavailable, for <see cref="Refusal"/>, at the rate the device presents.</summary>
    public override VfgStatus FrameStatus(DeviceState state) => VfgStatus.Plain(Refusal, Detail, state.PresentRate);

    public override bool OverlaysFinished() => Drawing?.OverlaysFinished() ?? true;

    public override MenuTarget CreateMenuTarget(DeviceState state)
    {
        if (EncodingOf(_format, _colorSpace) is not { } encoding)
        {
            throw new InvalidOperationException($"its pictures are {_format} in {_colorSpace}, which the menu is not drawn in");
        }

        if ((_usage & VkImageUsageFlags.ColorAttachment) == 0 || _layers != 1 || ((uint)_flags & (ProtectedFlag | DeferredMemoryFlag)) != 0
            || _presentMode is VkPresentModeKHR.SharedDemandRefresh or VkPresentModeKHR.SharedContinuousRefresh)
        {
            throw new InvalidOperationException("its pictures cannot be drawn over: they are not colour attachments of one layer, or they are protected, shared with the display, or given their memory only as they are acquired");
        }

        var vk = state.Dispatch;
        if (vk.GetSwapchainImagesKHR == null)
        {
            throw new InvalidOperationException("its pictures cannot be asked for");
        }

        var resources = SwapchainHooks.EnsureResources(state);
        if (resources.DrawFamilies.Length == 0)
        {
            throw new InvalidOperationException("none of the game's queues can draw");
        }

        uint count = 0;
        var result = vk.GetSwapchainImagesKHR(state.Device, _swapchain, &count, null);
        if (result != VkResult.Success || count is 0 or > 32)
        {
            throw new InvalidOperationException($"its pictures could not be counted: {result}, {count} of them");
        }

        var images = new VkImage[count];
        fixed (VkImage* p = images)
        {
            result = vk.GetSwapchainImagesKHR(state.Device, _swapchain, &count, p);
        }

        if (result != VkResult.Success || count != images.Length)
        {
            throw new InvalidOperationException($"its pictures could not be had: {result}");
        }

        try
        {
            Drawing ??= OverlayBinding.Create(resources.Device, resources.SetLoaderData, images.Length, resources.DrawFamilies);
        }
        catch (Exception e) when (e is NvVfgVk.Vulkan.VulkanException or ArgumentException)
        {
            throw new InvalidOperationException(e.Message, e);
        }

        return new MenuTarget(Width, Height, _format, images, VkImageLayout.PresentSrcKHR, encoding);
    }
}
