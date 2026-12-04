namespace Capture;

/// <summary>
/// The one way a worker thread is stopped: it has been told to stop (a flag, an event), and is
/// given a while to finish. One that does not is left running (all of them are background threads,
/// which end with the process), and so is whatever it may still be using: freeing that under it
/// could crash the process, while leaving it only costs memory until the process ends. That is
/// said once, as a warning naming the thread and what was left.
/// </summary>
internal static class Threads
{
    /// <summary>
    /// Waits up to <paramref name="timeout"/> for <paramref name="thread"/> to end; true if it has
    /// (or never started). Otherwise warns, saying what follows (<paramref name="consequence"/>).
    /// </summary>
    /// <param name="consequence">What the caller does about it, for the warning: "leaving the encoder behind".</param>
    public static bool Stop(Thread thread, TimeSpan timeout, string consequence)
    {
        if (thread.ThreadState.HasFlag(ThreadState.Unstarted) || thread.Join(timeout))
        {
            return true;
        }

        Log.Warn($"The {thread.Name} thread did not stop within {timeout.TotalSeconds:0.#} s; {consequence}.");
        return false;
    }
}
