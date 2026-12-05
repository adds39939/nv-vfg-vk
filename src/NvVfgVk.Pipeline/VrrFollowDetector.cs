using NvVfgVk.Core.Time;

namespace NvVfgVk.Pipeline;

/// <summary>A stretch of a variable-refresh run in which the display stopped following the presents.</summary>
public readonly record struct VrrLossEpisode(long StartNs, long EndNs)
{
    public long DurationNs => EndNs - StartNs;
}

/// <summary>What <see cref="VrrFollowDetector"/> found over a run.</summary>
public sealed record VrrFollowSummary
{
    /// <summary>Episodes in which the display showed on its refresh grid instead of following (an open one closed at the end).</summary>
    public int Episodes { get; init; }

    public long TotalNs { get; init; }

    public long LongestNs { get; init; }

    /// <summary>Late shows (first pixel more than half the shortest refresh period after the slot's time) inside episodes and outside.</summary>
    public long LateInside { get; init; }

    public long LateOutside { get; init; }

    /// <summary>Timed shows seen (judged, and not judged at the ceiling).</summary>
    public long Shows { get; init; }

    /// <summary>
    /// Timed shows not judged because the slots were at the output's ceiling (no more than 1% longer than its shortest
    /// refresh period): there every show is a refresh after the one before whether the display follows or not, so being
    /// on the grid says nothing, and a display running late at its highest rate is the ceiling's to report.
    /// </summary>
    public long AtCeilingShows { get; init; }

    /// <summary>The first <see cref="VrrFollowDetector.LogCapacity"/> episodes.</summary>
    public IReadOnlyList<VrrLossEpisode> Log { get; init; } = [];

    /// <summary>"lost 2x for a total of 3.1 s (the longest 2.0 s)", "never lost", or "not judged" (every show at the ceiling).</summary>
    public string Describe() => Episodes == 0
        ? (Shows > 0 && AtCeilingShows == Shows ? "not judged" : "never lost")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"lost {Episodes}x for a total of {TotalNs / 1e9:0.0} s (the longest {LongestNs / 1e9:0.0} s)");
}

/// <summary>
/// Watches a variable-refresh run for stretches where the display stops following the presents and shows on its refresh
/// grid instead (KWin drops variable refresh for a fullscreen window when something covers it, focus moves, an overlay
/// appears): the app keeps handing presents over at their own times and the first pixels snap to the next refresh, so
/// many come late while the intervals look even. The same criterion as the start-up probe, made sustained: over the last
/// <see cref="Window"/> timed shows, at least half came more than <c>max(1 ms, a quarter of the refresh period)</c> later
/// after their hand-over than the delay expected while the display follows (the present loop's adaptive lead; the probe's
/// delay when none is given), and at least 60% of the pairs of
/// consecutive shows were a whole number of refreshes apart. Under variable refresh the first pixel comes the display's
/// delay (about 0.9 ms) after the hand-over; on the grid it comes anywhere up to a refresh later, so a drifting phase puts
/// most shows over the threshold, and the pairs land on the grid (a display that follows with a delay varying by
/// milliseconds puts few pairs a whole number of refreshes apart, so the two together do not mistake it for the grid).
/// The episode ends, back-dated to its last show late after hand-over, once <c>2 x Window</c> shows in a row have not been
/// (about 2 s at 60 Hz): on a grid whose phase drifts against the slots (30.000 → 60 on 119.88 Hz) the shows come on time
/// for a second or so of every cycle, and that would otherwise split one loss into two.
/// (A grid whose phase happens to sit within the threshold of the delay is not seen; its shows are on time.)
/// <para>Not at the output's ceiling (<c>atCeiling</c>: the slots no more than 1% longer than its shortest refresh
/// period, 4x 29.97 fps on 119.88 Hz; <see cref="CeilingPacingState"/>'s condition): there each flip comes at least a
/// shortest period after the one before, so consecutive shows are a whole refresh apart by construction, and a display
/// that has fallen behind at its highest rate shows every frame evenly late after its hand-over, which is exactly what
/// this looks for (a healthy 180 s 4x run was reported "lost 2x for a total of 120.2 s"). Shows made at the ceiling are
/// counted but not judged; the window starts afresh after them and an open episode is closed at its last late show. A
/// real loss at the ceiling looks the same (a fixed grid at the slots' own rate gives every slot its own refresh at a
/// steady offset that drifts with the source's clock): it cannot be told apart from the display running behind, and it
/// costs no frame either (latency up to a refresh, and one doubled refresh each time the phase wraps); the ceiling's
/// report and recovery cover both.</para>
/// Allocation-free; one thread (the present thread live, or <c>nvvfg verify</c> over a CSV).
/// </summary>
public sealed class VrrFollowDetector
{
    /// <summary>Timed shows the decision looks back over (about a second at 60 Hz).</summary>
    public const int Window = 60;

    /// <summary>Episodes kept for the summary (all are counted).</summary>
    public const int LogCapacity = 64;

    private const long GridToleranceNs = 250 * Nanoseconds.PerMicrosecond;

    private readonly byte[] _flags = new byte[Window];
    private readonly long[] _shown = new long[Window];
    private readonly VrrLossEpisode[] _log = new VrrLossEpisode[LogCapacity];
    private int _head;
    private int _fill;
    private int _off;
    private int _onGrid;
    private int _late;
    private long _lastShownNs = long.MinValue;
    private long _episodeStartNs = long.MinValue;
    private long _lastOffNs;
    private int _quiet;
    private int _episodes;
    private int _logged;
    private long _totalNs;
    private long _longestNs;
    private long _lateInside;
    private long _lateOutside;
    private long _shows;
    private long _atCeilingShows;
    private long _version;

    private const byte Off = 1;
    private const byte Grid = 2;
    private const byte Late = 4;

    /// <param name="followDelayNs">Hand-over to first pixel while the display follows (the probe's median).</param>
    public VrrFollowDetector(long followDelayNs)
    {
        FollowDelayNs = followDelayNs > 0 ? followDelayNs : 750 * Nanoseconds.PerMicrosecond;
    }

    public long FollowDelayNs { get; }

    /// <summary>The ceiling condition (<see cref="CeilingPacingState.IsAtCeiling"/>), for judging a recorded run as live. Pure.</summary>
    public static bool IsAtCeiling(long slotNs, double shortestPeriodNs) => CeilingPacingState.IsAtCeiling(slotNs, shortestPeriodNs);

    /// <summary>True while the display is not following (any thread).</summary>
    public bool IsLost => Volatile.Read(ref _episodeStartNs) != long.MinValue;

    /// <summary>Changes when an episode starts or ends (any thread).</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>Episodes so far, counting an open one (any thread).</summary>
    public int Episodes => Volatile.Read(ref _episodes);

    /// <summary>The open episode's start, or the last one's (any thread).</summary>
    public long EpisodeStartNs => Volatile.Read(ref _episodeStartNs);

    /// <summary>The last closed episode's duration (any thread).</summary>
    public long LastDurationNs { get; private set; }

    /// <summary>
    /// One timed show: when it was handed over and when its first pixel came, the output's shortest refresh period, and
    /// whether it was late (first pixel more than half that period after the slot's time). <paramref name="expectedDelayNs"/>
    /// is the delay from hand-over to first pixel expected now (the present loop's adaptive lead: the median of the recent
    /// delays, moved 0.1 ms per 64 shows at most); a show counts as late after its hand-over against it, so a display that
    /// follows with a delay that rises steadily (0.93 ms at the probe, 1.3 to 1.7 ms at the TV's ceiling) is not taken for
    /// the grid. 0: the delay given at construction (the start-up probe's).
    /// </summary>
    public void OnShown(long handoverNs, long shownNs, double periodNs, bool late, long expectedDelayNs = 0, bool atCeiling = false)
    {
        _shows++;
        if (atCeiling)
        {
            NotJudged(late);
            return;
        }

        var threshold = Math.Max(Nanoseconds.PerMillisecond, (long)(periodNs / 4));
        var expected = expectedDelayNs > 0 ? expectedDelayNs : FollowDelayNs;
        byte flags = 0;
        if (shownNs - handoverNs - expected > threshold)
        {
            flags |= Off;
        }

        if (_lastShownNs != long.MinValue && periodNs > 0)
        {
            var periods = (shownNs - _lastShownNs) / periodNs;
            if (periods >= 0.5 && Math.Abs(periods - Math.Round(periods)) * periodNs < GridToleranceNs)
            {
                flags |= Grid;
            }
        }

        _lastShownNs = shownNs;
        if (late)
        {
            flags |= Late;
            if (_episodeStartNs != long.MinValue)
            {
                _lateInside++;
            }
            else
            {
                _lateOutside++;
            }
        }

        if (_fill == Window)
        {
            Forget(_flags[_head]);
        }
        else
        {
            _fill++;
        }

        _flags[_head] = flags;
        _shown[_head] = shownNs;
        _head = (_head + 1) % Window;
        _off += (flags & Off) != 0 ? 1 : 0;
        _onGrid += (flags & Grid) != 0 ? 1 : 0;
        _late += (flags & Late) != 0 ? 1 : 0;
        if ((flags & Off) != 0)
        {
            _lastOffNs = shownNs;
            _quiet = 0;
        }
        else
        {
            _quiet++;
        }

        if (_episodeStartNs == long.MinValue)
        {
            if (_fill == Window && _off * 2 >= Window && _onGrid * 10 >= Window * 6)
            {
                Begin();
            }
        }
        else if (_off * 5 <= Window && _quiet >= 2 * Window)
        {
            End(_lastOffNs);
        }
    }

    /// <summary>
    /// A show at the ceiling: counted (and its lateness, outside any episode), not judged. An open episode ends at its last
    /// show late after hand-over; the window and the previous show are forgotten, so a decision below the ceiling rests on
    /// <see cref="Window"/> shows judged there.
    /// </summary>
    private void NotJudged(bool late)
    {
        _atCeilingShows++;
        if (_episodeStartNs != long.MinValue)
        {
            End(_lastOffNs);
        }

        if (late)
        {
            _lateOutside++;
        }

        _fill = 0;
        _head = 0;
        _off = 0;
        _onGrid = 0;
        _late = 0;
        _quiet = 0;
        _lastShownNs = long.MinValue;
    }

    /// <summary>Closes an open episode at <paramref name="endNs"/> (the run ended) and returns the totals.</summary>
    public VrrFollowSummary Finish(long endNs)
    {
        if (_episodeStartNs != long.MinValue)
        {
            End(Math.Max(endNs, _episodeStartNs));
        }

        return new VrrFollowSummary
        {
            Episodes = _episodes,
            TotalNs = _totalNs,
            LongestNs = _longestNs,
            LateInside = _lateInside,
            LateOutside = _lateOutside,
            Shows = _shows,
            AtCeilingShows = _atCeilingShows,
            Log = _log.AsSpan(0, _logged).ToArray(),
        };
    }

    private void Forget(byte flags)
    {
        _off -= (flags & Off) != 0 ? 1 : 0;
        _onGrid -= (flags & Grid) != 0 ? 1 : 0;
        _late -= (flags & Late) != 0 ? 1 : 0;
    }

    /// <summary>The episode starts at the window's first show that came late after its hand-over; the late shows in the
    /// window from there on move inside (they were counted before the decision was made).</summary>
    private void Begin()
    {
        var start = long.MinValue;
        var moved = 0;
        for (var i = 0; i < Window; i++)
        {
            var j = (_head + i) % Window;
            if (start == long.MinValue && (_flags[j] & Off) != 0)
            {
                start = _shown[j];
            }

            if (start != long.MinValue && (_flags[j] & Late) != 0)
            {
                moved++;
            }
        }

        _lateOutside -= moved;
        _lateInside += moved;
        Volatile.Write(ref _episodes, _episodes + 1);
        Volatile.Write(ref _episodeStartNs, start == long.MinValue ? _lastShownNs : start);
        Volatile.Write(ref _version, _version + 1);
    }

    private void End(long endNs)
    {
        var start = _episodeStartNs;
        var duration = Math.Max(0, endNs - start);
        _totalNs += duration;
        _longestNs = Math.Max(_longestNs, duration);
        if (_logged < LogCapacity)
        {
            _log[_logged++] = new VrrLossEpisode(start, start + duration);
        }

        LastDurationNs = duration;
        Volatile.Write(ref _episodeStartNs, long.MinValue);
        Volatile.Write(ref _version, _version + 1);
    }
}
