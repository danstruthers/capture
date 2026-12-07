namespace Capture.Tests;

/// <summary>
/// A clock the test moves itself, as a <see cref="MediaClock"/> (<see cref="Media"/>) and as a
/// <see cref="TimeProvider"/> (this): both show the same time passing, so code that uses one for
/// its timeline and the other for its timers sees time pass alike.
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private long _ticks;

    /// <param name="ticks">Where <see cref="Media"/> begins, in 100 ns units.</param>
    public ManualClock(long ticks = 0)
    {
        _ticks = ticks;
        Media = new MediaClock(() => Ticks);
    }

    /// <summary>The clock as a <see cref="MediaClock"/>, which reads <see cref="Ticks"/>.</summary>
    public MediaClock Media { get; }

    /// <summary>The time now, in 100 ns units; setting it moves the <see cref="TimeProvider"/> by as much.</summary>
    public long Ticks
    {
        get => Interlocked.Read(ref _ticks);
        set => Interlocked.Exchange(ref _ticks, value);
    }

    /// <summary>Moves the clock on.</summary>
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => Start + TimeSpan.FromTicks(Ticks);

    /// <summary>The high-resolution timestamp follows the same time, in 100 ns units.</summary>
    public override long GetTimestamp() => Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
