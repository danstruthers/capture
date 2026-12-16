using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture;

/// <summary>
/// How busy other programs keep the processors: the share of all of them, over the time since it
/// was last asked, that went neither to idling nor to this process. Not thread-safe.
/// </summary>
internal sealed class OtherProgramsLoad
{
    private (long Idle, long Busy, long Own)? _last;

    /// <summary>
    /// The share (0 to 1) of all the processors' time that other processes took since the last
    /// call; null the first time, when no time has passed, or if Windows will not say.
    /// </summary>
    public double? Sample()
    {
        if (Read() is not { } now)
        {
            return null;
        }

        (long Idle, long Busy, long Own)? last = _last;
        _last = now;
        if (last is not { } before)
        {
            return null;
        }

        return Share(now.Idle - before.Idle, now.Busy - before.Busy, now.Own - before.Own);
    }

    /// <summary>
    /// The share of the processors' time other processes took: of <paramref name="idle"/> plus
    /// <paramref name="busy"/>, the busy time that was not this process's own (<paramref name="own"/>);
    /// null when no time passed.
    /// </summary>
    internal static double? Share(long idle, long busy, long own)
    {
        long total = idle + busy;
        return total <= 0 ? null : Math.Clamp((busy - own) / (double)total, 0, 1);
    }

    /// <summary>The processors' idle and busy time, and this process's, in 100-ns ticks; null if Windows will not say.</summary>
    private static unsafe (long Idle, long Busy, long Own)? Read()
    {
        FILETIME idle, kernel, user, created, exited, ownKernel, ownUser;
        if (!GetSystemTimes(&idle, &kernel, &user) || !GetProcessTimes(GetCurrentProcess(), &created, &exited, &ownKernel, &ownUser))
        {
            return null;
        }

        // The kernel time GetSystemTimes gives includes the idle time.
        return (Ticks(idle), Ticks(kernel) + Ticks(user) - Ticks(idle), Ticks(ownKernel) + Ticks(ownUser));

        static long Ticks(FILETIME time) => (long)(((ulong)time.dwHighDateTime << 32) | time.dwLowDateTime);
    }
}
