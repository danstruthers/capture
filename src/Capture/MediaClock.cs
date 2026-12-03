using System.Diagnostics;

namespace Capture;

/// <summary>
/// The single timeline that video and audio timestamps are taken from, in Media Foundation
/// units (100 ns ticks) counted from when the capture session started.
/// </summary>
internal sealed class MediaClock
{
    public const long TicksPerSecond = 10_000_000;

    private readonly Func<long> _now;

    public MediaClock()
    {
        long origin = Stopwatch.GetTimestamp();
        _now = () => (long)((Stopwatch.GetTimestamp() - origin) * ((double)TicksPerSecond / Stopwatch.Frequency));
    }

    /// <summary>For tests: a clock that says what <paramref name="now"/> says, so that a test can move time on itself.</summary>
    internal MediaClock(Func<long> now) => _now = now;

    public long Now => _now();

    public static long FromSeconds(double seconds) => (long)(seconds * TicksPerSecond);

    public static double ToMilliseconds(long ticks) => ticks / 10_000.0;
}
