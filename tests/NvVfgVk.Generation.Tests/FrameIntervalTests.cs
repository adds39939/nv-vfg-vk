namespace NvVfgVk.Generation.Tests;

public sealed class FrameIntervalTests
{
    private const long Frame60 = 16_666_667;

    [Fact]
    public void The_first_frame_has_nothing_before_it()
    {
        var interval = new FrameInterval();

        Assert.False(interval.Observe(1_000_000_000));
        Assert.Equal(0, interval.MedianNs);
    }

    [Fact]
    public void A_steady_rate_is_known_after_the_minimum_number_of_intervals()
    {
        var interval = new FrameInterval();
        var at = 1_000_000_000L;
        Assert.False(interval.Observe(at));
        for (var i = 1; i < FrameInterval.Minimum; i++)
        {
            Assert.False(interval.Observe(at += Frame60));
        }

        Assert.True(interval.Observe(at += Frame60));
        Assert.Equal(Frame60, interval.MedianNs);
    }

    [Fact]
    public void One_long_frame_does_not_move_the_median()
    {
        var interval = Steady(Frame60, 10, out var at);

        Assert.True(interval.Observe(at += Frame60 * 2));
        Assert.Equal(Frame60, interval.MedianNs);
    }

    [Fact]
    public void A_gap_of_three_frames_is_a_break_and_the_measuring_starts_again()
    {
        var interval = Steady(Frame60, 10, out var at);

        Assert.False(interval.Observe(at += Frame60 * 3));
        Assert.Equal(0, interval.MedianNs);
        Assert.False(interval.Observe(at += Frame60));
    }

    [Fact]
    public void A_quarter_second_is_a_break_whatever_the_rate()
    {
        // At 5 frames a second three frames is 600 ms: the absolute limit comes first.
        var interval = Steady(200_000_000, 5, out var at);

        Assert.False(interval.Observe(at + FrameInterval.LongestNs));
    }

    [Fact]
    public void Intervals_under_a_millisecond_are_not_counted()
    {
        var interval = Steady(Frame60, 10, out var at);

        Assert.True(interval.Observe(at += 200_000));
        Assert.Equal(Frame60, interval.MedianNs);
    }

    [Fact]
    public void The_median_follows_a_new_rate_within_the_window()
    {
        var interval = Steady(Frame60, FrameInterval.Window, out var at);
        const long Frame90 = 11_111_111;
        for (var i = 0; i < (FrameInterval.Window / 2) + 1; i++)
        {
            interval.Observe(at += Frame90);
        }

        Assert.Equal(Frame90, interval.MedianNs);
    }

    private static FrameInterval Steady(long step, int intervals, out long at)
    {
        var interval = new FrameInterval();
        at = 1_000_000_000;
        interval.Observe(at);
        for (var i = 0; i < intervals; i++)
        {
            interval.Observe(at += step);
        }

        return interval;
    }
}
