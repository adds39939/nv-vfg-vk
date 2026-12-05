using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Core.Tests.Swapchains;

/// <summary>Why a swapchain has no frames generated: decided from what the game asked, and said in the log, the status and the menu.</summary>
public sealed class VfgRefusalTests
{
    private static SwapchainRequest Request(bool formatSupported = true, bool isHdr = false) =>
        new(formatSupported, 2560, 1440, 1, HasUnsupportedFlags: false, HasUnknownStructure: false, isHdr);

    /// <summary>
    /// HDR pictures in a format frame generation does not take are refused as HDR, not as a format it does not take,
    /// and the game is told which of its HDR formats are taken.
    /// </summary>
    [Fact]
    public void HDR_pictures_in_a_format_not_taken_are_refused_as_HDR_and_the_advice_names_the_formats_taken()
    {
        Assert.Equal(VfgRefusal.None, VfgRefusals.OfRequest(Request()));
        Assert.Equal(VfgRefusal.UnsupportedFormat, VfgRefusals.OfRequest(Request(formatSupported: false)));
        Assert.Equal(VfgRefusal.Hdr, VfgRefusals.OfRequest(Request(formatSupported: false, isHdr: true)));
        Assert.Equal("hdr", VfgRefusal.Hdr.Code());
        Assert.Equal(VfgRefusal.Hdr, VfgRefusals.FromCode("hdr"));
        Assert.Equal(
            "The pictures are HDR in a format Video Frame Generation is not given (HDR10 and 16-bit float are). Set the game's HDR to HDR10 or scRGB, where it offers them, or switch it off.",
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
