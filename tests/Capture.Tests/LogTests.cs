using System.Collections.Concurrent;
using System.Diagnostics;

namespace Capture.Tests;

public sealed class LogTests
{
    [Fact]
    public void Logging_goes_on_while_the_console_takes_no_output_and_says_what_it_dropped()
    {
        using var release = new ManualResetEventSlim(false);
        var written = new ConcurrentQueue<string>();
        Action<string, ConsoleColor?> console = Log.Output;
        Log.Output = (line, _) =>
        {
            // Like a console window with a selection in it: every write waits.
            release.Wait();
            written.Enqueue(line);
        };

        try
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 3000; i++)
            {
                Log.Info($"log test line {i}");
            }

            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"logging waited for the console ({timer.Elapsed})");

            release.Set();
            Assert.True(Log.Flush(TimeSpan.FromSeconds(20)), "the log did not catch up");
        }
        finally
        {
            release.Set();
            Log.Output = console;
        }

        int[] numbers = [.. written
            .Select(line => line.Split("log test line ") is [_, string number] ? int.Parse(number) : -1)
            .Where(number => number >= 0)];
        Assert.Equal(0, numbers[0]);
        Assert.Equal(numbers.Order(), numbers);
        Assert.InRange(numbers.Length, 100, 2999);
        Assert.Contains(written, line => line.Contains("log lines were dropped"));
    }
}
