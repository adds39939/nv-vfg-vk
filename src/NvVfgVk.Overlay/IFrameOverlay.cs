using Vortice.Vulkan;

namespace NvVfgVk.Overlay;

/// <summary>
/// Something drawn over a frame just before it is presented, so that the present waits for it: the layer's menu.
/// <see cref="OverlayBinding.TryDraw"/> takes one, and so can whatever presents frames of the layer's own.
/// </summary>
public interface IFrameOverlay
{
    /// <summary>
    /// Records what is to be drawn over target image <paramref name="image"/> into a command buffer the caller has
    /// begun and will end and submit. When the commands run the image is in the layout it is presented in, and they
    /// must leave it there.
    /// <para>
    /// Called only when everything recorded for this image the time before has finished executing: what was made for
    /// that frame can be written over.
    /// </para>
    /// </summary>
    /// <returns>False when nothing was recorded: the buffer is not submitted, and the frame goes as it was.</returns>
    bool Record(VkCommandBuffer commands, int image);
}
