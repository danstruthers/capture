namespace Capture.Audio;

/// <summary>
/// Lasting problems, by key (a device ID or an entry of the audio selection), each logged once
/// rather than at every check: again only if it changes, or once it has been cleared (the device
/// recorded again).
/// <para>Threads: not thread-safe; <see cref="AudioDeviceSupervisor"/> uses it under its lock.</para>
/// </summary>
internal sealed class ProblemLog
{
    private readonly Dictionary<string, string> _logged = new(AudioDevices.IdComparer);

    /// <summary>Whether any problem is logged and not yet over.</summary>
    public bool Any => _logged.Count > 0;

    /// <summary>Logs <paramref name="message"/> as a warning, unless it is what was last logged for <paramref name="key"/>.</summary>
    public void Report(string key, string message)
    {
        if (_logged.TryGetValue(key, out string? last) && last == message)
        {
            return;
        }

        _logged[key] = message;
        Log.Warn(message);
    }

    /// <summary>The problem is over; true if one had been logged.</summary>
    public bool Clear(string key) => _logged.Remove(key);

    /// <summary>Forgets the problems of everything else, so that it gets a fresh start if it comes back.</summary>
    public void ForgetAllBut(IEnumerable<string> keys)
    {
        var keep = new HashSet<string>(keys, AudioDevices.IdComparer);
        foreach (string key in _logged.Keys.Where(key => !keep.Contains(key)).ToArray())
        {
            _logged.Remove(key);
        }
    }
}
