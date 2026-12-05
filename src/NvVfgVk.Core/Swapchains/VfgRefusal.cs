namespace NvVfgVk.Core.Swapchains;

/// <summary>
/// Why frames are not generated for a swapchain. Decided once, when the swapchain is created; such a swapchain is
/// created exactly as the game asked, and the layer only draws its menu over it. The log, <c>nvvfg doctor</c>,
/// <c>nvvfg ctl status</c> and the menu show the code and the sentence.
/// </summary>
public enum VfgRefusal
{
    /// <summary>Nothing stands in the way: frames are generated for the swapchain.</summary>
    None = 0,

    /// <summary>This build of the layer draws the menu over every swapchain and generates no frames.</summary>
    NotImplemented,

    /// <summary>The game's format is not one Video Frame Generation takes.</summary>
    UnsupportedFormat,

    /// <summary>More than one array layer (stereo).</summary>
    Layered,

    /// <summary>Swapchain flags or a present mode the layer's own images cannot honour (protected content, split-instance binding, shared presentable images).</summary>
    UnsupportedFlags,

    /// <summary>The swapchain's create info carries an extension structure the layer does not know, so what it asks for cannot be judged.</summary>
    UnknownStructure,

    /// <summary>A size of nothing, or one beyond what an image can be.</summary>
    BadExtent,

    /// <summary>The device could not be given what sharing images with CUDA takes (external memory and semaphores, timeline semaphores, a queue of the layer's own).</summary>
    NoDeviceSupport,

    /// <summary>NVIDIA's VFX SDK with the Video Frame Generation feature was not found.</summary>
    NoSdk,

    /// <summary>The SDK was found but could not be loaded, or the feature could not be set up.</summary>
    SdkFailed,

    /// <summary>Creating the layer's own images, semaphores or swapchain failed.</summary>
    SetupFailed,

    /// <summary>The process was started with <c>NV_VFG_VK_PASS_THROUGH=1</c>: the layer is loaded and does nothing.</summary>
    PassThrough,

    /// <summary>
    /// The pictures are HDR in a format frame generation does not take: HLG, or ten bits other than A2B10G10R10, say.
    /// HDR10 in A2B10G10R10 (the game's own, or nv-hdr-vk's when it is nearer the game than this layer) and half floats
    /// are taken.
    /// </summary>
    Hdr,
}

/// <summary>What the game asked of a swapchain, as far as deciding about frame generation goes.</summary>
/// <param name="FormatSupported">The game's image format is one frame generation takes.</param>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="ArrayLayers">Layers per image.</param>
/// <param name="HasUnsupportedFlags">Protected, split-instance or any flag the layer does not know, or a shared present mode.</param>
/// <param name="HasUnknownStructure">The create info's chain has a structure the layer does not know.</param>
/// <param name="IsHdr">The pictures are in an HDR colour space (HDR10, HLG, scRGB and the like).</param>
public readonly record struct SwapchainRequest(
    bool FormatSupported,
    int Width,
    int Height,
    int ArrayLayers,
    bool HasUnsupportedFlags,
    bool HasUnknownStructure,
    bool IsHdr = false);

public static class VfgRefusals
{
    /// <summary>The largest side a swapchain with frame generation may have: what every desktop GPU's 2D images go to.</summary>
    public const int MaxSide = 16384;

    /// <summary>Every value, for tables and tests.</summary>
    public static ReadOnlySpan<VfgRefusal> All =>
    [
        VfgRefusal.None, VfgRefusal.NotImplemented, VfgRefusal.UnsupportedFormat, VfgRefusal.Layered,
        VfgRefusal.UnsupportedFlags, VfgRefusal.UnknownStructure, VfgRefusal.BadExtent, VfgRefusal.NoDeviceSupport,
        VfgRefusal.NoSdk, VfgRefusal.SdkFailed, VfgRefusal.SetupFailed, VfgRefusal.PassThrough, VfgRefusal.Hdr,
    ];

    /// <summary>
    /// What the request alone rules out, before the surface or the device is asked anything. The order is from what
    /// says most about the game to what says least.
    /// </summary>
    public static VfgRefusal OfRequest(in SwapchainRequest request)
    {
        if (!request.FormatSupported)
        {
            return request.IsHdr ? VfgRefusal.Hdr : VfgRefusal.UnsupportedFormat;
        }

        if (request.ArrayLayers != 1)
        {
            return VfgRefusal.Layered;
        }

        if (request.HasUnsupportedFlags)
        {
            return VfgRefusal.UnsupportedFlags;
        }

        if (request.HasUnknownStructure)
        {
            return VfgRefusal.UnknownStructure;
        }

        if (request.Width <= 0 || request.Height <= 0 || request.Width > MaxSide || request.Height > MaxSide)
        {
            return VfgRefusal.BadExtent;
        }

        return VfgRefusal.None;
    }

    /// <summary>The short name the log carries as <c>reason=</c>: lower case, hyphens, never changed once released.</summary>
    public static string Code(this VfgRefusal refusal) => refusal switch
    {
        VfgRefusal.None => "none",
        VfgRefusal.NotImplemented => "not-implemented",
        VfgRefusal.UnsupportedFormat => "unsupported-format",
        VfgRefusal.Layered => "layered",
        VfgRefusal.UnsupportedFlags => "unsupported-flags",
        VfgRefusal.UnknownStructure => "unknown-structure",
        VfgRefusal.BadExtent => "bad-extent",
        VfgRefusal.NoDeviceSupport => "no-device-support",
        VfgRefusal.NoSdk => "no-sdk",
        VfgRefusal.SdkFailed => "sdk-failed",
        VfgRefusal.SetupFailed => "setup-failed",
        VfgRefusal.PassThrough => "pass-through",
        VfgRefusal.Hdr => "hdr",
        _ => "unknown",
    };

    /// <summary>The refusal a code names, or null for a code that is not one.</summary>
    public static VfgRefusal? FromCode(string? code)
    {
        foreach (var refusal in All)
        {
            if (string.Equals(refusal.Code(), code, StringComparison.Ordinal))
            {
                return refusal;
            }
        }

        return null;
    }

    /// <summary>The most characters <see cref="Why"/> has.</summary>
    public const int MaxWhyLength = 105;

    /// <summary>For a person: what stood in the way and, where there is something to do, what (<see cref="Why"/> and <see cref="Advice"/>).</summary>
    public static string Describe(this VfgRefusal refusal) =>
        refusal.Advice() is { Length: > 0 } advice ? $"{refusal.Why()} {advice}" : refusal.Why();

    /// <summary>
    /// What the person can do about it, as a sentence; empty when there is nothing, or when <see cref="Why"/> has said
    /// it. Apart from <see cref="Why"/> because a line of the layer's log holds 240 bytes, and the two together are
    /// cut short just where the advice begins.
    /// </summary>
    public static string Advice(this VfgRefusal refusal) => refusal switch
    {
        VfgRefusal.NoSdk => "Run nvvfg install with a release's sdk/ beside it, or set NV_VFG_VK_SDK to the SDK's directory.",
        VfgRefusal.SdkFailed => "nvvfg doctor says why the SDK cannot be used.",
        VfgRefusal.Hdr => "Set the game's HDR to HDR10 or scRGB, where it offers them, or switch it off.",
        _ => "",
    };

    /// <summary>
    /// One sentence for a person, saying what stood in the way. Of <see cref="MaxWhyLength"/> characters at most, all
    /// of them ASCII: the layer's log says it after what the swapchain is, on a line of 240 bytes.
    /// </summary>
    public static string Why(this VfgRefusal refusal) => refusal switch
    {
        VfgRefusal.None => "Frames are generated for the swapchain.",
        VfgRefusal.NotImplemented => "This build of the layer draws only the menu: it generates no frames.",
        VfgRefusal.UnsupportedFormat => "The game's swapchain format is not one Video Frame Generation takes.",
        VfgRefusal.Layered => "The swapchain has more than one layer per image (stereo).",
        VfgRefusal.UnsupportedFlags => "The swapchain's flags or present mode are ones the layer cannot honour (protected or shared images).",
        VfgRefusal.UnknownStructure => "The swapchain was created with a structure this version of the layer does not know; the log names it.",
        VfgRefusal.BadExtent => "The swapchain's size is nothing, or larger than an image can be.",
        VfgRefusal.NoDeviceSupport => "The device lacks the external memory, semaphores or queue that sharing images with CUDA takes.",
        VfgRefusal.NoSdk => "NVIDIA's VFX SDK with the Video Frame Generation feature was not found.",
        VfgRefusal.SdkFailed => "The VFX SDK could not be loaded, or Video Frame Generation could not be set up; the log says why.",
        VfgRefusal.SetupFailed => "Creating the layer's own images or swapchain failed; the log has the Vulkan error.",
        VfgRefusal.PassThrough => "NV_VFG_VK_PASS_THROUGH is set: the layer is loaded and does nothing.",
        VfgRefusal.Hdr => "The pictures are HDR in a format Video Frame Generation is not given (HDR10 and 16-bit float are).",
        _ => "Unknown.",
    };
}
