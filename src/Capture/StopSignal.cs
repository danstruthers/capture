namespace Capture;

/// <summary>
/// <c>capture --stop</c>: a named event, one per port, that a running capture client waits on as
/// it waits for Ctrl+C. It lets a script, a scheduled task or another console stop a capture
/// cleanly (the recordings are finalized), where ending the process would lose them.
/// </summary>
internal static class StopSignal
{
    /// <summary>The event's name: local to the Windows session, like the console a capture runs in.</summary>
    public static string NameFor(int port) => $@"Local\capture-stop-{port}";

    /// <summary>Calls <paramref name="stop"/> when <c>capture --stop</c> is run for this port. Dispose to stop listening.</summary>
    public static IDisposable Listen(int port, Action stop)
    {
        var signal = new EventWaitHandle(false, EventResetMode.ManualReset, NameFor(port));
        RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => stop(), null, Timeout.Infinite, executeOnlyOnce: true);
        return new Listening(signal, wait);
    }

    /// <summary>
    /// Asks the capture client on this port to stop, then waits until it has (its event is gone once
    /// it has finished). Returns the exit code for <c>capture --stop</c>: 0 once it has stopped, 1 if
    /// none is running or it is still stopping after <paramref name="patience"/>.
    /// </summary>
    public static int Send(int port, TimeSpan patience)
    {
        if (!EventWaitHandle.TryOpenExisting(NameFor(port), out EventWaitHandle? signal))
        {
            Console.Error.WriteLine($"capture: no capture client is running on port {port} in this Windows session.");
            return 1;
        }

        // Let go of it at once: while this process holds the event, it does not go away.
        using (signal)
        {
            signal.Set();
        }

        Console.WriteLine($"Stopping the capture client on port {port}...");
        DateTime deadline = DateTime.UtcNow + patience;
        while (DateTime.UtcNow < deadline)
        {
            if (!EventWaitHandle.TryOpenExisting(NameFor(port), out EventWaitHandle? still))
            {
                Console.WriteLine("Stopped.");
                return 0;
            }

            still.Dispose();
            Thread.Sleep(200);
        }

        Console.Error.WriteLine($"capture: the capture client on port {port} is still stopping after {patience.TotalSeconds:0} s.");
        return 1;
    }

    private sealed class Listening(EventWaitHandle signal, RegisteredWaitHandle wait) : IDisposable
    {
        /// <summary>Stops listening for the signal, and closes it.</summary>
        public void Dispose()
        {
            wait.Unregister(null);
            signal.Dispose();
        }
    }
}
