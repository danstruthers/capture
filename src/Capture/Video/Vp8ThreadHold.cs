namespace Capture.Video;

/// <summary>
/// When a VP8 encoder that went over to one thread, its threads starved by a busy PC
/// (<see cref="Vp8ThreadWatch"/>), may go back to its usual threads: once it has been on one for
/// the hold, and then only when other programs took less than <see cref="CalmBelow"/> of the
/// processors since it last looked (it looks every <see cref="CheckEvery"/>). The hold is
/// <see cref="InitialHold"/>, doubled, up to <see cref="MaxHold"/>, each time the threads are
/// starved again within <see cref="RelapseWindow"/> of going back: a PC that is busy on and off
/// costs a key frame and a few slow seconds now and then, not all the time.
/// <para>
/// Pure: the time is passed in (100-ns ticks on any clock that only goes forward), and so is what
/// the load is. Not thread-safe: the encoding thread's.
/// </para>
/// </summary>
internal sealed class Vp8ThreadHold
{
    /// <summary>How long an encoder stays on one thread the first time.</summary>
    public static readonly TimeSpan InitialHold = TimeSpan.FromSeconds(30);

    /// <summary>The longest the hold grows to.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(10);

    /// <summary>Starved again within this long of going back: the hold doubles.</summary>
    public static readonly TimeSpan RelapseWindow = TimeSpan.FromMinutes(1);

    /// <summary>How often, once the hold is over, it looks at the load.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    /// <summary>The share of all the processors' time other programs may take for the encoder to go back to its threads.</summary>
    public const double CalmBelow = 0.5;

    private long? _oneSince;
    private long? _backAt;
    private long _hold = InitialHold.Ticks;
    private long _lookedAt;

    /// <summary>Whether the encoder is to be on one thread.</summary>
    public bool OnOne => _oneSince is not null;

    /// <summary>How long it stays on one thread this time, at least.</summary>
    public TimeSpan Hold => TimeSpan.FromTicks(_hold);

    /// <summary>The encoder's threads were seen starved at <paramref name="now"/>: it goes over to one.</summary>
    public void Starved(long now)
    {
        bool relapse = _backAt is { } back && now - back < RelapseWindow.Ticks;
        _hold = relapse ? Math.Min(_hold * 2, MaxHold.Ticks) : InitialHold.Ticks;
        _oneSince = now;
        _lookedAt = now;
    }

    /// <summary>
    /// Whether an encoder on one thread goes back to its usual threads at <paramref name="now"/>:
    /// the hold is over, and <paramref name="othersBusy"/> (asked at most every
    /// <see cref="CheckEvery"/>: the share of the processors' time other programs took since it was
    /// last asked, null when unknown) says the PC is calm.
    /// </summary>
    public bool GoesBack(long now, Func<double?> othersBusy)
    {
        if (_oneSince is not { } since || now - since < _hold || now - _lookedAt < CheckEvery.Ticks)
        {
            return false;
        }

        _lookedAt = now;
        if (othersBusy() is not { } busy || busy >= CalmBelow)
        {
            return false;
        }

        _oneSince = null;
        _backAt = now;
        return true;
    }
}
