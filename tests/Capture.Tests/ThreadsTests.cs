namespace Capture.Tests;

/// <summary>Stopping worker threads and their processor time (<see cref="Threads"/>), and calling handlers (<see cref="HandlerGuard"/>).</summary>
public sealed class ThreadsTests
{
    [Fact]
    public void A_thread_that_ends_in_time_has_stopped_and_one_that_does_not_is_left_running()
    {
        using var release = new ManualResetEventSlim(false);
        var stuck = new Thread(() => release.Wait()) { IsBackground = true, Name = "stuck" };
        stuck.Start();
        var quick = new Thread(() => { }) { IsBackground = true, Name = "quick" };
        quick.Start();

        Assert.True(Threads.Stop(quick, TimeSpan.FromSeconds(5), "nothing"));
        Assert.False(Threads.Stop(stuck, TimeSpan.FromMilliseconds(50), "leaving it"));
        Assert.True(stuck.IsAlive);
        Assert.True(Threads.Stop(new Thread(() => { }), TimeSpan.Zero, "nothing")); // never started

        release.Set();
        Assert.True(Threads.Stop(stuck, TimeSpan.FromSeconds(5), "nothing"));
    }

    [Fact]
    public void A_thread_s_processor_time_grows_while_it_works_and_not_while_it_sleeps()
    {
        TimeSpan start = Threads.CurrentCpuTime();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (Threads.CurrentCpuTime() - start < TimeSpan.FromMilliseconds(100))
        {
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(30), "spinning did not add to the thread's processor time");
        }

        TimeSpan before = Threads.CurrentCpuTime();
        Thread.Sleep(300);
        Assert.True(Threads.CurrentCpuTime() - before < TimeSpan.FromMilliseconds(100), "sleeping added to the thread's processor time");
    }

    [Fact]
    public void A_handler_that_throws_loses_that_call_and_the_failures_are_counted()
    {
        var guard = new HandlerGuard("The test handler");
        var seen = new List<int>();
        Action<int> handlers = value =>
        {
            if (value % 2 == 0)
            {
                throw new InvalidOperationException($"{value} is even");
            }
        };
        handlers += seen.Add; // after the one that throws: misses the calls it threw on

        for (int value = 1; value <= 5; value++)
        {
            guard.Invoke(handlers, value);
        }

        guard.Invoke<int>(null, 7); // no handlers: nothing to do
        Assert.Equal([1, 3, 5], seen);
        Assert.Equal(2, guard.Failures);
    }
}
