namespace Capture.Audio;

/// <summary>
/// Work that can block for seconds (opening or closing an audio device), each piece on a thread of
/// its own so that it does not tie up the shared thread pool, and kept track of until it is done,
/// so that shutting down can wait for it.
/// <para>Threads: any.</para>
/// </summary>
internal sealed class BackgroundWork
{
    private readonly object _lock = new();
    private readonly List<Task> _pending = [];

    /// <summary>Starts <paramref name="work"/> on a thread of its own.</summary>
    public Task<T> Run<T>(Func<T> work) => Track(Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

    /// <summary>Starts <paramref name="work"/> on a thread of its own.</summary>
    public Task Run(Action work) => Track(Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

    /// <summary>Runs <paramref name="then"/> on a thread of its own once <paramref name="task"/> is done.</summary>
    public Task Then<T>(Task<T> task, Action<Task<T>> then) =>
        Track(task.ContinueWith(then, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default));

    /// <summary>Waits until nothing started here is still running, for at most <paramref name="timeout"/>; false if something still is.</summary>
    public bool WaitUntilDone(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            Task[] pending;
            lock (_lock)
            {
                _pending.RemoveAll(task => task.IsCompleted);
                pending = [.. _pending];
            }

            TimeSpan left = deadline - DateTime.UtcNow;
            if (pending.Length == 0)
            {
                return true;
            }

            try
            {
                if (left <= TimeSpan.Zero || !Task.WaitAll(pending, left))
                {
                    return false;
                }
            }
            catch (AggregateException)
            {
                // Work that failed is done all the same.
            }
        }
    }

    private T Track<T>(T task)
        where T : Task
    {
        lock (_lock)
        {
            _pending.RemoveAll(done => done.IsCompleted);
            _pending.Add(task);
        }

        return task;
    }
}
