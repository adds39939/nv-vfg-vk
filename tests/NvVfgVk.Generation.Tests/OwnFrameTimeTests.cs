namespace NvVfgVk.Generation.Tests;

public sealed class OwnFrameTimeTests
{
    [Fact]
    public void Time_held_at_acquire_is_not_the_games()
    {
        // A game that takes 2 ms a frame, held to one frame every 8 ms: presents 8 ms apart, its clock 2 ms apart.
        var own = new OwnFrameTime();
        long present = 1_000_000_000, held = 0;
        for (var i = 0; i < 20; i++)
        {
            present += 8_000_000;
            held += 6_000_000;
            own.Observe(present - held, steady: i > 0);
        }

        Assert.Equal(2_000_000, own.MedianNs);
    }

    [Fact]
    public void A_game_that_takes_almost_no_time_is_measured_too()
    {
        var own = new OwnFrameTime();
        var clock = 0L;
        for (var i = 0; i < 20; i++)
        {
            own.Observe(clock += 200_000, steady: i > 0);
        }

        Assert.Equal(200_000, own.MedianNs);
    }

    [Fact]
    public void A_break_starts_the_measuring_again()
    {
        var own = new OwnFrameTime();
        var clock = 0L;
        for (var i = 0; i < 20; i++)
        {
            own.Observe(clock += 5_000_000, steady: i > 0);
        }

        own.Observe(clock += 500_000_000, steady: false);
        Assert.Equal(0, own.MedianNs);
        for (var i = 0; i < FrameInterval.Minimum; i++)
        {
            own.Observe(clock += 10_000_000, steady: true);
        }

        Assert.Equal(10_000_000, own.MedianNs);
    }
}
