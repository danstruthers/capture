using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture;

/// <summary>
/// The one way a worker thread is stopped: it has been told to stop (a flag, an event), and is
/// given a while to finish. One that does not is left running (all of them are background threads,
/// which end with the process), and so is whatever it may still be using: freeing that under it
/// could crash the process, while leaving it only costs memory until the process ends. That is
/// said once, as a warning naming the thread and what was left. And how much processor time the
/// calling thread has had.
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

    /// <summary>
    /// The processor time the calling thread has had (kernel and user), as Windows counts it: in
    /// whole clock ticks (about 15.6 ms) charged to the thread running at each, so right over many
    /// of them rather than for one short call.
    /// </summary>
    public static unsafe TimeSpan CurrentCpuTime()
    {
        FILETIME created, exited, kernel, user;
        if (!GetThreadTimes(GetCurrentThread(), &created, &exited, &kernel, &user))
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromTicks(Ticks(kernel) + Ticks(user));

        static long Ticks(FILETIME time) => (long)(((ulong)time.dwHighDateTime << 32) | time.dwLowDateTime);
    }
}
