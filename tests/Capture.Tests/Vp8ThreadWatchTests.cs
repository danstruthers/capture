using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Telling when a VP8 encoder's threads are starved of the processor (<see cref="Vp8ThreadWatch"/>):
/// encoding that takes longer than a frame lasts, and several times what the calling thread spends,
/// for two windows in a row; never an encoder that keeps up, or one that is only slow.
/// </summary>
public sealed class Vp8ThreadWatchTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromTicks(333_333); // 30 fps

    [Fact]
    public void Threads_kept_waiting_are_starved_after_two_windows_in_a_row_until_reset()
    {
        var watch = new Vp8ThreadWatch();

        // 300 ms a frame, 20 ms of it on the calling thread: a window is 7 frames (2.1 s).
        int frames = 0;
        while (!Add(watch, 300, 20))
        {
            frames++;
            Assert.True(frames < 100, "the starved threads were never told");
        }

        Assert.Equal((2 * 7) - 1, frames);
        Assert.True(Add(watch, 10, 9), "once starved, it stays so until reset");

        watch.Reset();
        Assert.False(Add(watch, 300, 20));
    }

    [Fact]
    public void One_starved_window_alone_is_not_enough()
    {
        var watch = new Vp8ThreadWatch();
        for (int window = 0; window < 10; window++)
        {
            Assert.False(Run(watch, 7, 300, 20) || Run(watch, 60, 10, 9), "a starved window followed by a good one");
        }
    }

    [Theory]
    [InlineData(10, 9)]  // a quiet PC: 1080p on two threads
    [InlineData(20, 5)]  // waiting for its threads, but keeping up
    [InlineData(60, 50)] // slower than the frames, but busy itself: a large picture, not starved threads
    public void An_encoder_that_keeps_up_or_is_only_slow_is_not_starved(int wallMs, int cpuMs)
    {
        var watch = new Vp8ThreadWatch();
        Assert.False(Run(watch, 600, wallMs, cpuMs));
    }

    private static bool Add(Vp8ThreadWatch watch, int wallMs, int cpuMs) =>
        watch.Add(TimeSpan.FromMilliseconds(wallMs), TimeSpan.FromMilliseconds(cpuMs), Frame);

    /// <summary>Adds <paramref name="frames"/> alike; whether any said starved.</summary>
    private static bool Run(Vp8ThreadWatch watch, int frames, int wallMs, int cpuMs)
    {
        bool starved = false;
        for (int i = 0; i < frames; i++)
        {
            starved |= Add(watch, wallMs, cpuMs);
        }

        return starved;
    }
}
