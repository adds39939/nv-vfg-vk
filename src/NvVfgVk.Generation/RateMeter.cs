namespace NvVfgVk.Generation;

/// <summary>Events in the last second, from the times of the last 512. Not thread-safe; allocation-free.</summary>
internal sealed class RateMeter
{
    private readonly long[] _times = new long[512];
    private int _count;
    private int _next;

    public void Note(long nowNs)
    {
        _times[_next] = nowNs;
        _next = (_next + 1) % _times.Length;
        _count = Math.Min(_count + 1, _times.Length);
    }

    /// <summary>How many were noted in the second before <paramref name="nowNs"/>.</summary>
    public int PerSecond(long nowNs)
    {
        var count = 0;
        for (var k = 1; k <= _count; k++)
        {
            if (nowNs - _times[(_next - k + _times.Length) % _times.Length] > 1_000_000_000)
            {
                break;
            }

            count++;
        }

        return count;
    }
}
