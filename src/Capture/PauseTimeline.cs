namespace Capture;

/// <summary>Why a recording is paused. The names are the protocol's ("pci"); <see cref="PauseReasons.Label"/> is what the card says.</summary>
internal enum PauseReason
{
    /// <summary>Someone paused it by hand: a viewer's button or the console's P key, with no reason given.</summary>
    Manual,

    /// <summary>Payment card details are on screen or being said (PCI DSS).</summary>
    Pci,

    /// <summary>Something private is on screen or being said.</summary>
    Privacy,

    /// <summary>A break.</summary>
    Break,
}

/// <summary>What to call a <see cref="PauseReason"/>.</summary>
internal static class PauseReasons
{
    /// <summary>For people, and for the PAUSED card: "PCI".</summary>
    public static string Label(this PauseReason reason) => reason switch
    {
        PauseReason.Manual => "Manual",
        PauseReason.Pci => "PCI",
        PauseReason.Privacy => "Privacy",
        PauseReason.Break => "Break",
        _ => reason.ToString(),
    };
}

/// <summary>
/// When the recording was paused, and why, on the session clock. While paused, nothing captured is
/// kept: the video pipelines show the PAUSED card instead of the picture, and the audio mixer
/// mixes silence; recording and viewers alike.
/// <para>
/// Each of them asks about the time its media was captured, not the time it gets to ask: audio is
/// mixed a little behind real time, so it asks about a pause that may already have ended. The
/// pauses of the last minute are kept for that.
/// </para>
/// <para>Threads: any.</para>
/// </summary>
internal sealed class PauseTimeline(MediaClock clock)
{
    /// <summary>
    /// How long an ended pause is kept, in 100 ns ticks: a minute. It must be longer than the
    /// furthest behind real time anyone asks about a pause, or a pause would be forgotten before its
    /// audio is mixed. That is the audio mixer, which lags by its devices' latency and, at most,
    /// <see cref="Audio.AudioMixer.MaxFramesBehind"/> frames (a little over 2 s in all).
    /// </summary>
    private static readonly long Kept = 60 * MediaClock.TicksPerSecond;

    private readonly object _lock = new();
    private readonly List<Pause> _pauses = [];

    /// <summary>The clock the pauses are timed on.</summary>
    public MediaClock Clock => clock;

    /// <summary>Why it is paused now; null when it is not.</summary>
    public PauseReason? Current
    {
        get
        {
            lock (_lock)
            {
                return _pauses.Count > 0 && _pauses[^1].End == long.MaxValue ? _pauses[^1].Reason : null;
            }
        }
    }

    /// <summary>Pauses from now on, for this reason; a pause already on ends here, and this one takes over.</summary>
    public void Begin(PauseReason reason)
    {
        lock (_lock)
        {
            long now = clock.Now;
            EndLocked(now);
            _pauses.RemoveAll(pause => pause.End < now - Kept);
            _pauses.Add(new Pause(reason, now, long.MaxValue));
        }
    }

    /// <summary>Ends the pause, if there is one, now.</summary>
    public void End()
    {
        lock (_lock)
        {
            EndLocked(clock.Now);
        }
    }

    /// <summary>Why it was paused at this session time; null if it was not.</summary>
    public PauseReason? At(long time)
    {
        lock (_lock)
        {
            for (int i = _pauses.Count - 1; i >= 0; i--)
            {
                if (time >= _pauses[i].Start && time < _pauses[i].End)
                {
                    return _pauses[i].Reason;
                }
            }

            return null;
        }
    }

    /// <summary>Whether any part of the time from <paramref name="start"/> up to <paramref name="end"/> was paused.</summary>
    public bool Overlaps(long start, long end)
    {
        lock (_lock)
        {
            return _pauses.Any(pause => pause.Start < end && start < pause.End);
        }
    }

    private void EndLocked(long now)
    {
        if (_pauses.Count > 0 && _pauses[^1].End == long.MaxValue)
        {
            _pauses[^1] = _pauses[^1] with { End = now };
        }
    }

    private sealed record Pause(PauseReason Reason, long Start, long End);
}
