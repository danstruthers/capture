using System.Diagnostics;

namespace Capture;

/// <summary>
/// The single timeline that video and audio timestamps are taken from, in Media Foundation
/// units (100 ns ticks) counted from when the capture session started.
/// </summary>
internal sealed class MediaClock
{
    /// <summary>Ticks (100 ns) in a second.</summary>
    public const long TicksPerSecond = 10_000_000;

    private readonly Func<long> _now;

    /// <summary>A clock that starts at 0 now and follows the high-resolution timer (<see cref="Stopwatch"/>).</summary>
    public MediaClock()
    {
        long origin = Stopwatch.GetTimestamp();
        _now = () => (long)((Stopwatch.GetTimestamp() - origin) * ((double)TicksPerSecond / Stopwatch.Frequency));
    }

    /// <summary>For tests: a clock that says what <paramref name="now"/> says, so that a test can move time on itself.</summary>
    internal MediaClock(Func<long> now) => _now = now;

    /// <summary>The time now, in ticks since the clock was made.</summary>
    public long Now => _now();

    /// <summary>Seconds as ticks.</summary>
    public static long FromSeconds(double seconds) => (long)(seconds * TicksPerSecond);

    /// <summary>Ticks as milliseconds.</summary>
    public static double ToMilliseconds(long ticks) => ticks * 1000.0 / TicksPerSecond;

    /// <summary>
    /// A length for people: hours, minutes and seconds ("01:02:03"; a day and more is "25:02:03"),
    /// with tenths of a second when asked ("01:02:03.4").
    /// </summary>
    public static string Describe(long ticks, bool tenths = false)
    {
        TimeSpan length = TimeSpan.FromTicks(ticks);
        string text = $"{(long)length.TotalHours:00}:{length.Minutes:00}:{length.Seconds:00}";
        return tenths ? $"{text}.{length.Milliseconds / 100}" : text;
    }
}
