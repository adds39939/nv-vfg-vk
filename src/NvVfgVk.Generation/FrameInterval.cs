namespace NvVfgVk.Generation;

/// <summary>
/// The time between a game's frames, from when it presents them: the median of the last <see cref="Window"/>
/// intervals, so one long or short frame does not move the pacing of the frames made between the next two. A gap much
/// longer than that (a loading screen, the game paused, a hitch) is a break: nothing is made across it, and the frames
/// after it start the measuring again. Not thread-safe: the pacing thread owns it. Allocation-free.
/// </summary>
public sealed class FrameInterval
{
    /// <summary>How many intervals the median is taken over.</summary>
    public const int Window = 15;

    /// <summary>Intervals this many times the median or more are a break.</summary>
    public const double BreakFactor = 3.0;

    /// <summary>A gap this long is a break whatever the median: below 4 frames a second nothing is made.</summary>
    public const long LongestNs = 250_000_000;

    /// <summary>Intervals shorter than this are not a frame rate (two presents of the same frame, a burst after a stall).</summary>
    public const long ShortestNs = 1_000_000;

    private readonly long[] _intervals = new long[Window];
    private readonly long[] _sorted = new long[Window];
    private int _count;
    private int _next;
    private long _last;
    private long _median;

    /// <summary>The median interval, or 0 until there are <see cref="Minimum"/> of them since the last break.</summary>
    public long MedianNs => _count >= Minimum ? _median : 0;

    /// <summary>How many intervals there must be before the median is used.</summary>
    public static int Minimum => 3;

    /// <summary>
    /// A frame presented at <paramref name="presentNs"/>. Returns false when it comes after a break (or is the first):
    /// nothing is to be made between it and the frame before.
    /// </summary>
    public bool Observe(long presentNs)
    {
        if (_last == 0)
        {
            _last = presentNs;
            return false;
        }

        var interval = presentNs - _last;
        _last = presentNs;
        if (interval < ShortestNs)
        {
            // Not counted; the frame itself is still one to make frames before.
            return _count >= Minimum;
        }

        var median = MedianNs;
        if (interval >= LongestNs || (median > 0 && interval >= median * BreakFactor))
        {
            Reset(presentNs);
            return false;
        }

        _intervals[_next] = interval;
        _next = (_next + 1) % Window;
        _count = Math.Min(_count + 1, Window);
        _intervals.AsSpan(0, _count).CopyTo(_sorted);
        var sorted = _sorted.AsSpan(0, _count);
        sorted.Sort();
        _median = sorted[_count / 2];
        return _count >= Minimum;
    }

    /// <summary>Forgets every interval; the next frame starts the measuring again.</summary>
    public void Reset(long lastPresentNs = 0)
    {
        _count = 0;
        _next = 0;
        _median = 0;
        _last = lastPresentNs;
    }
}
