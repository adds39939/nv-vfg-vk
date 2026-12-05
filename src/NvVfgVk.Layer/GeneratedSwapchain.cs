using NvVfgVk.Core.Swapchains;
using NvVfgVk.Generation;
using NvVfgVk.Overlay;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// A swapchain frames are generated for: the <see cref="FrameGenSwapchain"/> that stands in for the game's, and what
/// the menu and the status need of it. The menu is drawn over the game's frame in the command buffer that copies it
/// for VFG, so that the frames made between have it too; the game's handle is the real swapchain's.
/// </summary>
internal sealed unsafe class GeneratedSwapchain : MenuHost
{
    private readonly uint[] _drawFamilies;

    public GeneratedSwapchain(FrameGenSwapchain engine, int number, VkSwapchainCreateInfoKHR* info, uint[] drawFamilies)
    {
        Engine = engine;
        Number = number;
        Format = info->imageFormat;
        ColorSpace = info->imageColorSpace;
        Width = (int)Math.Min(info->imageExtent.width, int.MaxValue);
        Height = (int)Math.Min(info->imageExtent.height, int.MaxValue);
        _drawFamilies = drawFamilies;
        engine.Overlay = RecordMenu;
    }

    public FrameGenSwapchain Engine { get; }

    /// <summary>The handle the game holds.</summary>
    public VkSwapchainKHR Handle => Engine.Handle;

    public override int Number { get; }

    public override int Width { get; }

    public override int Height { get; }

    public override VkFormat Format { get; }

    public override VkColorSpaceKHR ColorSpace { get; }

    /// <summary>
    /// Set by the present that draws the menu here, between <see cref="LayerMenu.Begin"/> and
    /// <see cref="LayerMenu.End"/>, on the thread that presents: the copy it submits has the menu recorded first.
    /// </summary>
    public bool MenuThisPresent { get; set; }

    /// <summary>True when frames presented from a queue of <paramref name="family"/> can have the menu drawn over them.</summary>
    public bool Draws(uint family) => Array.IndexOf(_drawFamilies, family) >= 0;

    public override bool OverlaysFinished() => Engine.CopiesFinished;

    public override MenuTarget CreateMenuTarget(DeviceState state)
    {
        if (PlainSwapchain.EncodingOf(Format, ColorSpace) is not { } encoding)
        {
            throw new InvalidOperationException($"its pictures are {Format} in {ColorSpace}, which the menu is not drawn in");
        }

        if (_drawFamilies.Length == 0)
        {
            throw new InvalidOperationException("none of the game's queues can draw");
        }

        // The layer's own images, which the game draws into and presents: they are colour attachments.
        return new MenuTarget(Width, Height, Format, Engine.Images, VkImageLayout.PresentSrcKHR, encoding);
    }

    public override VfgStatus FrameStatus(DeviceState state)
    {
        var g = Engine.Generation;
        double? ms = g.GenerationMs > 0 ? g.GenerationMs : null;
        return g.Phase switch
        {
            GenerationPhase.Off => new VfgStatus(VfgState.Off, g.Multiplier, VfgRefusal.None, null, g.GameFps, g.OutputFps, null),
            GenerationPhase.Starting => new VfgStatus(VfgState.Loading, g.Multiplier, VfgRefusal.None, null, g.GameFps, g.OutputFps, null),
            GenerationPhase.Waiting => new VfgStatus(VfgState.Waiting, g.Multiplier, VfgRefusal.None, null, g.GameFps, g.OutputFps, ms),
            GenerationPhase.Generating => new VfgStatus(VfgState.Generating, g.Multiplier, VfgRefusal.None, null, g.GameFps, g.OutputFps, ms),

            // Too fast for VFG is a moment's state, not a refusal: it passes as the game slows or the setting changes.
            _ when g.Problem == GenerationProblem.TooFast => new VfgStatus(VfgState.Waiting, g.Multiplier, VfgRefusal.None, g.Detail, g.GameFps, g.OutputFps, ms, g.Shortfall),
            _ => new VfgStatus(VfgState.Unavailable, 1, RefusalOf(g.Problem), g.Detail, g.GameFps, g.OutputFps, null),
        };
    }

    private static VfgRefusal RefusalOf(GenerationProblem problem) => problem switch
    {
        GenerationProblem.NoCuda => VfgRefusal.NoDeviceSupport,
        GenerationProblem.NoSdk or GenerationProblem.VfgFailed => VfgRefusal.SdkFailed,
        _ => VfgRefusal.SetupFailed,
    };

    private bool RecordMenu(VkCommandBuffer commands, uint image, uint family) =>
        MenuThisPresent && Draws(family) && LayerMenu.Overlay.Record(commands, (int)image);
}
