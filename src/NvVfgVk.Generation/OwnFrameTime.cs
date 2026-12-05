namespace NvVfgVk.Generation;

/// <summary>
/// A game's own frame time: the median interval of a clock that stops while the layer holds the game at acquire. Any
/// interval counts, however short (a game that draws little takes almost no time of its own); the measuring starts
/// again where the presents' own intervals break (<see cref="FrameInterval"/>). Not thread-safe; allocation-free.
/// </summary>
internal sealed class OwnFrameTime
{
    private readonly long[] _intervals = new long[FrameInterval.Window];
    private readonly long[] _sorted = new long[FrameInterval.Window];
    private int _count;
    private int _next;
    private long _last = -1;
    private long _median;

    /// <summary>The median own frame time, or 0 until there are <see cref="FrameInterval.Minimum"/> intervals since the measuring started.</summary>
    public long MedianNs => _count >= FrameInterval.Minimum ? _median : 0;

    /// <summary>
    /// A frame presented at <paramref name="ownNs"/> on the game's own clock; <paramref name="steady"/>: the presents'
    /// interval did not break (false starts the measuring again from this frame).
    /// </summary>
    public void Observe(long ownNs, bool steady)
    {
        var last = _last;
        _last = ownNs;
        if (!steady || last < 0)
        {
            _count = 0;
            _next = 0;
            _median = 0;
            return;
        }

        _intervals[_next] = Math.Max(0, ownNs - last);
        _next = (_next + 1) % _intervals.Length;
        _count = Math.Min(_count + 1, _intervals.Length);
        var sorted = _sorted.AsSpan(0, _count);
        _intervals.AsSpan(0, _count).CopyTo(sorted);
        sorted.Sort();
        _median = sorted[_count / 2];
    }
}
