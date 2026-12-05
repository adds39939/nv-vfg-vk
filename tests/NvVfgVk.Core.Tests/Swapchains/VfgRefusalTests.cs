using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Core.Tests.Swapchains;

/// <summary>Why a swapchain has no frames generated: decided from what the game asked, and said in the log, the status and the menu.</summary>
public sealed class VfgRefusalTests
{
    private static SwapchainRequest Request(bool formatSupported = true, bool isHdr = false) =>
        new(formatSupported, 2560, 1440, 1, HasUnsupportedFlags: false, HasUnknownStructure: false, isHdr);

    /// <summary>
    /// HDR pictures are refused as HDR, not as a format frame generation does not take: ten bits of SDR are taken, and
    /// a game whose pictures nv-hdr-vk made HDR above this layer is told what to do about the order.
    /// </summary>
    [Fact]
    public void HDR_pictures_are_refused_as_HDR_and_the_advice_names_the_order_with_nv_hdr_vk()
    {
        Assert.Equal(VfgRefusal.None, VfgRefusals.OfRequest(Request()));
        Assert.Equal(VfgRefusal.UnsupportedFormat, VfgRefusals.OfRequest(Request(formatSupported: false)));
        Assert.Equal(VfgRefusal.Hdr, VfgRefusals.OfRequest(Request(formatSupported: false, isHdr: true)));
        Assert.Equal("hdr", VfgRefusal.Hdr.Code());
        Assert.Equal(VfgRefusal.Hdr, VfgRefusals.FromCode("hdr"));
        Assert.Equal(
            "The pictures are HDR, and Video Frame Generation is given SDR only. Switch the game's own HDR off. With nv-hdr-vk, start the game with the launch options nvvfg doctor gives, which put nv-hdr-vk below this layer.",
            VfgRefusal.Hdr.Describe());
    }

    /// <summary>Each refusal has a code of its own, which reads back as it, and a reason that fits a line of the layer's log.</summary>
    [Fact]
    public void Every_refusal_has_a_code_of_its_own_and_a_reason_that_fits_the_log()
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var refusal in VfgRefusals.All)
        {
            Assert.True(codes.Add(refusal.Code()), refusal.Code());
            Assert.Equal(refusal, VfgRefusals.FromCode(refusal.Code()));
            Assert.InRange(refusal.Why().Length, 1, VfgRefusals.MaxWhyLength);
            Assert.All(refusal.Why(), c => Assert.InRange(c, ' ', '~'));
        }

        Assert.Equal(Enum.GetValues<VfgRefusal>().Length, VfgRefusals.All.Length);
    }
}
