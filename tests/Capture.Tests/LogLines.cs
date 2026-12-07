using System.Collections.Concurrent;

namespace Capture.Tests;

/// <summary>
/// The log's lines while it lasts, for a test to look at; they still go where they went before.
/// Tests that use it are in the Media Foundation collection, as <see cref="LogTests"/> is, so that
/// no two of them take the log's output at once.
/// </summary>
internal sealed class LogLines : IDisposable
{
    private readonly Action<string, ConsoleColor?> _before = Log.Output;
    private readonly ConcurrentQueue<string> _lines = new();

    public LogLines()
    {
        // What was logged before (by the test before, say) is written out first: those lines are not this test's.
        Log.Flush(TestTimeouts.Brief);
        Log.Output = (line, color) =>
        {
            _lines.Enqueue(line);
            _before(line, color);
        };
    }

    /// <summary>The lines written so far that contain <paramref name="text"/>, once everything logged has been written.</summary>
    public IReadOnlyList<string> Matching(string text)
    {
        Assert.True(Log.Flush(TestTimeouts.Brief), "the log did not catch up");
        return [.. _lines.Where(line => line.Contains(text, StringComparison.Ordinal))];
    }

    public void Dispose() => Log.Output = _before;
}
