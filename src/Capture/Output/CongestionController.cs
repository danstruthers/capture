namespace Capture.Output;

/// <summary>
/// How much one viewer's network takes, worked out from what its browser says about the video it
/// receives, in the manner of the loss-based part of Google Congestion Control with a simple signal
/// from the round trip time:
/// <list type="bullet">
/// <item>More than 10% of the packets lost, in <see cref="ReportsInARow"/> reports in a row: the
/// estimate is cut by half the share lost (by 15% at 30% lost; the lesser share of the last two),
/// at most once a round trip (and 300 ms).</item>
/// <item>The round trip well above the lowest of the last 30 seconds (by 100 ms, and by as much again
/// as that lowest), in as many reports in a row: a queue is building up somewhere on the way, and
/// the estimate is cut by 15% in the same way.</item>
/// <item>Less than 2% lost, and the round trip not rising: the estimate grows by 8% a second.</item>
/// <item>In between: it stays. So does a single report of much lost, or of a long round trip: a
/// report can cover only a few packets (a still screen sends few), and a moment's hold-up on a
/// busy PC, at either end, looks the same. What lasts is the network.</item>
/// </list>
/// It is never above the ceiling (what the viewer's streams take in full) nor below
/// <see cref="FloorBps"/>. It starts at the ceiling: a viewer gets the full streams until its
/// network shows it cannot take them. <see cref="Reduced"/> says, with hysteresis, whether the viewer should get the
/// reduced streams instead.
/// <para>
/// Pure: the time is passed in (100-ns ticks on any clock that only goes forward), so tests need
/// not wait. Not thread-safe: the caller locks.
/// </para>
/// </summary>
internal sealed class CongestionController
{
    /// <summary>The lowest estimate, in bits per second.</summary>
    public const long FloorBps = 150_000;

    /// <summary>A share of packets lost above which the estimate is cut.</summary>
    internal const double HighLoss = 0.10;

    /// <summary>A share of packets lost below which the estimate may grow.</summary>
    internal const double LowLoss = 0.02;

    /// <summary>How much the estimate grows in a second without loss: 8%.</summary>
    internal const double IncreasePerSecond = 0.08;

    /// <summary>How many reports in a row have to show much lost, or a queue building up, before the estimate is cut.</summary>
    internal const int ReportsInARow = 2;

    /// <summary>What is left of the estimate after a round trip that shows a queue building up.</summary>
    internal const double DelayBackOff = 0.85;

    /// <summary>The viewer gets the reduced streams when the estimate falls below this share of the ceiling...</summary>
    internal const double ReduceBelow = 0.85;

    /// <summary>... and the full streams again once it is back at this share of it (and has been reduced long enough).</summary>
    internal const double RestoreAt = 0.95;

    private const long TicksPerMs = TimeSpan.TicksPerMillisecond;

    /// <summary>The least time between two cuts, before the round trip is added.</summary>
    private const long DecreaseHold = 300 * TicksPerMs;

    /// <summary>The round trips kept, to find the lowest.</summary>
    private const long RttWindow = 30 * TimeSpan.TicksPerSecond;

    /// <summary>How far above the lowest round trip it counts as rising: this, or a quarter of the lowest if more.</summary>
    private const double RisingMarginMs = 25;

    /// <summary>How far above the lowest round trip a queue is building up: this, or as much again as the lowest if more.</summary>
    private const double OveruseMarginMs = 100;

    /// <summary>The least time on the reduced streams before going back to the full ones.</summary>
    internal static readonly TimeSpan MinReducedTime = TimeSpan.FromSeconds(10);

    /// <summary>The most time on the reduced streams the hold grows to (it doubles each time the full streams were too much again).</summary>
    internal static readonly TimeSpan MaxReducedTime = TimeSpan.FromSeconds(60);

    /// <summary>Being cut back to the reduced streams within this long of going back to the full ones doubles the hold.</summary>
    internal static readonly TimeSpan RelapseWindow = TimeSpan.FromSeconds(30);

    private readonly Queue<(long At, double Ms)> _rtts = new();
    private double _estimate;
    private long _ceiling;
    private long _lastUpdate;
    private long _lastDecrease = long.MinValue / 2;
    private long _switchedAt;
    private long? _restoredAt;
    private long _hold = MinReducedTime.Ticks;
    private int _lossyInARow;   // reports in a row with more than HighLoss lost
    private double _lastLost;   // the share the last report said was lost
    private int _overuseInARow; // reports in a row with the round trip far above the lowest

    /// <param name="ceilingBps">What the viewer's streams take in full: the estimate starts there.</param>
    /// <param name="now">The time now, in 100-ns ticks.</param>
    public CongestionController(long ceilingBps, long now)
    {
        _ceiling = Math.Max(ceilingBps, FloorBps);
        _estimate = _ceiling;
        _lastUpdate = now;
    }

    /// <summary>How much the viewer's network takes, in bits per second: between <see cref="FloorBps"/> and <see cref="CeilingBps"/>.</summary>
    public long EstimateBps => (long)_estimate;

    /// <summary>What the viewer's streams take in full, in bits per second.</summary>
    public long CeilingBps => _ceiling;

    /// <summary>The last round trip reported, in milliseconds; null before one is.</summary>
    public double? RoundTripMs { get; private set; }

    /// <summary>Whether the viewer should get the reduced streams, its network not taking the full ones.</summary>
    public bool Reduced { get; private set; }

    /// <summary>
    /// What the viewer's streams take in full now (it chose others, or their bit rate changed). An
    /// estimate at the old ceiling (nothing has shown the network cannot take it) follows the new
    /// one; a lower estimate stays as it is, but never above the ceiling.
    /// </summary>
    public void SetCeiling(long ceilingBps, long now)
    {
        long ceiling = Math.Max(ceilingBps, FloorBps);
        bool atCeiling = _estimate >= _ceiling * 0.999;
        _ceiling = ceiling;
        _estimate = atCeiling ? ceiling : Math.Min(_estimate, ceiling);
        _estimate = Math.Clamp(_estimate, FloorBps, _ceiling);
        Decide(now);
    }

    /// <summary>
    /// A receiver report about the viewer's video: the share of packets lost since the last one
    /// (0 to 1; of a report about several streams, the worst), and the round trip, when it can be
    /// worked out. One call per report: a call per stream would let a clean stream reset the count
    /// of lossy reports in a row.
    /// </summary>
    public void OnReport(long now, double fractionLost, double? roundTripMs)
    {
        double? lowest = null;
        if (roundTripMs is { } reported)
        {
            RoundTripMs = reported;
            _rtts.Enqueue((now, reported));
        }

        while (_rtts.Count > 0 && now - _rtts.Peek().At > RttWindow)
        {
            _rtts.Dequeue();
        }

        foreach ((_, double ms) in _rtts)
        {
            lowest = lowest is null ? ms : Math.Min(lowest.Value, ms);
        }

        bool rising = false;
        bool overuse = false;
        if (roundTripMs is { } latest && lowest is { } low)
        {
            rising = latest > low + Math.Max(RisingMarginMs, low / 4);
            overuse = latest > low + Math.Max(OveruseMarginMs, low);
        }

        double seconds = Math.Clamp((now - _lastUpdate) / (double)TimeSpan.TicksPerSecond, 0, 1);
        _lastUpdate = now;

        _lossyInARow = fractionLost > HighLoss ? _lossyInARow + 1 : 0;
        double lessLost = Math.Min(fractionLost, _lastLost);
        _lastLost = fractionLost;
        _overuseInARow = overuse ? _overuseInARow + 1 : 0;
        bool lossLasts = _lossyInARow >= ReportsInARow;
        bool overuseLasts = _overuseInARow >= ReportsInARow;

        long hold = DecreaseHold + (long)((RoundTripMs ?? 0) * TicksPerMs);
        if (lossLasts || overuseLasts)
        {
            if (now - _lastDecrease >= hold)
            {
                _estimate *= lossLasts ? 1 - (0.5 * lessLost) : DelayBackOff;
                _lastDecrease = now;
            }
        }
        else if (fractionLost < LowLoss && !rising)
        {
            _estimate *= Math.Pow(1 + IncreasePerSecond, seconds);
        }

        _estimate = Math.Clamp(_estimate, FloorBps, _ceiling);
        Decide(now);
    }

    /// <summary>
    /// Whether the viewer gets the reduced streams: at once when the estimate falls below
    /// <see cref="ReduceBelow"/> of the ceiling; back to the full ones only once it is at
    /// <see cref="RestoreAt"/> again and the hold is over. The hold doubles, up to
    /// <see cref="MaxReducedTime"/>, each time the full streams prove too much again soon after.
    /// </summary>
    private void Decide(long now)
    {
        if (!Reduced && _estimate < ReduceBelow * _ceiling)
        {
            bool relapse = _restoredAt is { } restored && now - restored < RelapseWindow.Ticks;
            _hold = relapse ? Math.Min(_hold * 2, MaxReducedTime.Ticks) : MinReducedTime.Ticks;
            Reduced = true;
            _switchedAt = now;
        }
        else if (Reduced && _estimate >= RestoreAt * _ceiling && now - _switchedAt >= _hold)
        {
            Reduced = false;
            _restoredAt = now;
            _switchedAt = now;
        }
    }
}
