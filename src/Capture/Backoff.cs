namespace Capture;

/// <summary>
/// When to try again something that keeps failing: <c>first</c> after the first failure, then
/// twice as long after each one that follows, at most <c>max</c>; a success starts it over. Time is
/// the caller's own clock, any that only goes forward, as a <see cref="TimeSpan"/> from its origin.
/// </summary>
internal struct Backoff(TimeSpan first, TimeSpan max)
{
    /// <summary>The failures since the last success.</summary>
    public int Failures { get; private set; }

    /// <summary>The wait before the next try; zero while nothing has failed.</summary>
    public TimeSpan Delay { get; private set; }

    /// <summary>When the next try may be made.</summary>
    public TimeSpan DueAt { get; private set; }

    /// <summary>Whether a failure says to wait still, at <paramref name="now"/>.</summary>
    public readonly bool IsWaiting(TimeSpan now) => Failures > 0 && now < DueAt;

    /// <summary>Counts a failure at <paramref name="now"/>, and works out when to try next.</summary>
    public void Failed(TimeSpan now)
    {
        Delay = Failures == 0 ? first : TimeSpan.FromTicks(Math.Min(Delay.Ticks * 2, max.Ticks));
        Failures++;
        DueAt = now + Delay;
    }

    /// <summary>It worked: the next failure waits the first delay again.</summary>
    public void Succeeded()
    {
        Failures = 0;
        Delay = TimeSpan.Zero;
    }
}
