using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Core.Tests.Swapchains;

/// <summary>What the menu and <c>nvvfg ctl status</c> say when VFG is too slow for the game's frames.</summary>
public sealed class VfgShortfallTests
{
    [Fact]
    public void Too_slow_at_high_says_by_how_much_and_what_a_lower_quality_reaches()
    {
        var shortfall = VfgShortfall.Of(VfgQuality.High, 4, 23.64, 15.0, 240.0);
        Assert.Equal("VFG is too slow at High", shortfall.Title);
        Assert.Equal("The 3 frames between two of the game's take 23.6 ms to make, and each of its frames leaves 15.0 ms: only the game's frames are shown.", shortfall.Reason);
        Assert.Equal("Lower the quality to reach 240 fps.", shortfall.Advice);
    }

    [Fact]
    public void At_low_there_is_no_lower_quality_and_the_multiplier_is_what_to_lower()
    {
        var shortfall = VfgShortfall.Of(VfgQuality.Low, 2, 7.9, 7.5, 240.0);
        Assert.Equal("VFG is too slow at Low", shortfall.Title);
        Assert.Equal("The frame between two of the game's takes 7.9 ms to make, and each of its frames leaves 7.5 ms: only the game's frames are shown.", shortfall.Reason);
        Assert.Equal("Lower the multiplier, or cap the game's frame rate.", shortfall.Advice);
    }

    /// <summary>The menu writes its lines again only when what they show changes: figures that read the same are equal.</summary>
    [Fact]
    public void Figures_that_read_the_same_are_equal()
    {
        Assert.Equal(VfgShortfall.Of(VfgQuality.Medium, 3, 12.04, 14.96, 239.6), VfgShortfall.Of(VfgQuality.Medium, 3, 11.98, 15.03, 240.4));
        Assert.NotEqual(VfgShortfall.Of(VfgQuality.Medium, 3, 12.04, 15.0, 240), VfgShortfall.Of(VfgQuality.Medium, 3, 12.16, 15.0, 240));
    }

    [Fact]
    public void A_status_that_waits_for_VFG_says_so_with_the_figures()
    {
        var status = new VfgStatus(VfgState.Waiting, 4, VfgRefusal.None, "the game's frames come faster than VFG can make the frames between them", 60, 60, 7.88, VfgShortfall.Of(VfgQuality.High, 4, 23.64, 15.0, 240.0));
        Assert.Equal("vfg=waiting multiplier=4 game_fps=60.0 output_fps=60.0 generation_ms=7.88 warning=too_slow needed_ms=23.6 budget_ms=15.0 target_fps=240", status.StatusPairs);
        Assert.Equal("waiting: VFG is too slow at High", status.Headline);

        // Waiting for a steady frame rate is no warning.
        var steadying = status with { Detail = null, Shortfall = null };
        Assert.Equal("vfg=waiting multiplier=4 game_fps=60.0 output_fps=60.0 generation_ms=7.88", steadying.StatusPairs);
        Assert.Equal("waiting", steadying.Headline);
    }
}
