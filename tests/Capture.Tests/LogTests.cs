using System.Collections.Concurrent;
using System.Diagnostics;

namespace Capture.Tests;

/// <summary>The log: it goes on when the console stops taking output, and text from outside cannot pass for its lines.</summary>
/// <remarks>In the Media Foundation collection, as the tests that look at log lines (<see cref="LogLines"/>) are: none of them runs while another takes the log's output.</remarks>
[Collection(MediaFoundationCollection.Name)]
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

    [Fact]
    public void Text_from_a_viewer_cannot_pass_for_log_lines_of_its_own()
    {
        Assert.Equal("a?[31mred?", Log.Printable("a\u001b[31mred\u0007"));
        Assert.Equal("first\n    12:00:00.000 info  forged", Log.Printable("first\r\n12:00:00.000 info  forged"));
        Assert.Equal("tab\tkept", Log.Printable("tab\tkept"));

        string cut = Log.Printable(new string('x', 9000));
        Assert.StartsWith(new string('x', 8000) + " ... (1000 more characters)", cut);
    }
}
