namespace Capture.Tests;

/// <summary>The session's timeline, and how its lengths are written for people.</summary>
public sealed class MediaClockTests
{
    [Theory]
    [InlineData(0, false, "00:00:00")]
    [InlineData(3_723.4, false, "01:02:03")]
    [InlineData(3_723.4, true, "01:02:03.4")]
    [InlineData(25 * 3_600 + 63, false, "25:01:03")] // a day and more counts on in hours
    public void A_length_is_hours_minutes_and_seconds(double seconds, bool tenths, string expected) =>
        Assert.Equal(expected, MediaClock.Describe(MediaClock.FromSeconds(seconds), tenths));

    [Fact]
    public void Ticks_convert_to_and_from_seconds_and_milliseconds()
    {
        Assert.Equal(15_000_000, MediaClock.FromSeconds(1.5));
        Assert.Equal(1.5, MediaClock.ToMilliseconds(15_000));
    }
}
