namespace Capture.Audio;

internal enum AudioEntryState
{
    /// <summary>Nothing is being recorded or watched, so the device is not open.</summary>
    Idle,

    /// <summary>The device is being opened; some take a few seconds to wake up.</summary>
    Starting,

    /// <summary>The device is open and its audio is in the mix.</summary>
    Capturing,

    /// <summary>The device should be in the mix but cannot be; the status says why.</summary>
    Unavailable,
}

/// <summary>How one entry of the selection is doing.</summary>
/// <param name="Device">The device the entry stands for, when there is one.</param>
/// <param name="Format">What the device delivers, while it is being captured.</param>
internal sealed record AudioEntryStatus(string Id, AudioDeviceInfo? Device, AudioEntryState State, string? Problem = null, string? Format = null);

/// <summary>The devices open right now, for mixing: a snapshot, replaced whenever they change.</summary>
/// <param name="Latency">How far behind real time to mix: the slowest device's latency, in 100 ns units.</param>
internal sealed record OpenAudioSources(IReadOnlyList<IAudioSource> Sources, long Latency)
{
    /// <summary>With no device open, mixing (silence) runs this far behind real time.</summary>
    public static OpenAudioSources None { get; } = new([], 60 * 10_000);
}

/// <summary>
/// Keeps open exactly the devices the audio selection stands for, while audio is in use; none
/// otherwise, so that nothing listens to a microphone when nobody is recording or watching.
/// <para>
/// Opening a device can take seconds (a monitor's speakers have to wake up), so devices open in
/// the background, side by side, each on a thread of its own, and each is published to the mixer
/// (<see cref="Current"/>) when it is ready. Only a device someone has just selected is opened
/// while they wait, so that they can be told if it cannot be. While active, the devices are looked
/// at every two seconds: a device that stopped or was unplugged is opened again once it is back,
/// one that would not open is tried again less and less often, and an entry for Windows' default
/// device moves over when the default changes. Lasting problems are logged once.
/// </para>
/// <para>
/// Threads: <see cref="SetSelection"/> runs on the thread of the request that asked for it,
/// <see cref="SetActive"/> on the capture session's update thread, <see cref="CheckDevices"/> on a
/// timer thread, and each device opens and closes on a thread of its own, reporting back through
/// <c>Opened</c>. <c>_lock</c> guards all of the state, and is held only while deciding, never
/// while a device opens or closes. The mixer reads <see cref="Current"/> without it.
/// </para>
/// </summary>
internal sealed class AudioDeviceSupervisor : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>How long a device has to record before it counts as working again (see MarkProvenLocked).</summary>
    private static readonly TimeSpan ProvenAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long a newly selected device may take to open before the selection is refused.</summary>
    private static readonly TimeSpan DefaultOpenTimeout = TimeSpan.FromSeconds(15);

    private readonly MediaClock _clock;
    private readonly IAudioEndpoints _endpoints;
    private readonly TimeSpan _checkInterval;
    private readonly TimeProvider _time;
    private readonly TimeSpan _openTimeout;
    private readonly TimeSpan _maxRetryDelay;
    private readonly Timer _checkTimer;
    private readonly object _lock = new();

    private readonly Dictionary<string, IAudioSource> _open = new(AudioDevices.IdComparer);      // device ID -> its source
    private readonly Dictionary<string, DateTime> _openedAt = new(AudioDevices.IdComparer);     // device ID -> when it opened
    private readonly HashSet<string> _opening = new(AudioDevices.IdComparer);                   // device IDs being opened
    private readonly Dictionary<string, string> _openFailures = new(AudioDevices.IdComparer);    // device ID -> why it is not open
    private readonly Dictionary<string, Retry> _retries = new(AudioDevices.IdComparer);          // device ID -> when to try it again
    private readonly Dictionary<string, string> _reported = new(AudioDevices.IdComparer);        // device ID or entry -> the problem last logged
    private readonly List<Task> _pending = [];                                                  // devices opening and closing
    private string[] _selection;
    private Dictionary<string, Resolution> _resolved;
    private bool _active;
    private bool _disposed;
    private volatile OpenAudioSources _current = OpenAudioSources.None;

    /// <param name="selection">Device IDs and <see cref="AudioSelection.DefaultInput"/> / <see cref="AudioSelection.DefaultOutput"/>.</param>
    /// <param name="checkInterval">How often the devices are looked at while active; tests turn it off (infinite) and call <see cref="CheckDevices"/> themselves.</param>
    /// <param name="time">What time it is, for retries and for how long a device has been recording; tests move it on themselves.</param>
    /// <param name="openTimeout">How long a newly selected device may take to open (15 s).</param>
    /// <param name="maxRetryDelay">The longest wait before a device that would not open is tried again (a minute).</param>
    public AudioDeviceSupervisor(
        MediaClock clock,
        IAudioEndpoints endpoints,
        IEnumerable<string> selection,
        TimeSpan? checkInterval = null,
        TimeProvider? time = null,
        TimeSpan? openTimeout = null,
        TimeSpan? maxRetryDelay = null)
    {
        _clock = clock;
        _endpoints = endpoints;
        _checkInterval = checkInterval ?? CheckInterval;
        _time = time ?? TimeProvider.System;
        _openTimeout = openTimeout ?? DefaultOpenTimeout;
        _maxRetryDelay = maxRetryDelay ?? DefaultMaxRetryDelay;
        _selection = AudioSelection.Normalize(selection);
        _resolved = ResolveAll(_selection);
        _checkTimer = new Timer(_ => CheckDevices(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The devices open right now; read by the mixer without locking.</summary>
    public OpenAudioSources Current => _current;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The entries being recorded: device IDs and the stand-ins for the default devices.</summary>
    public IReadOnlyList<string> Selection
    {
        get
        {
            lock (_lock)
            {
                return _selection;
            }
        }
    }

    /// <summary>What is being recorded right now, for display.</summary>
    public string Description
    {
        get
        {
            lock (_lock)
            {
                string[] names = [.. _open.Values.Where(source => source.Failure is null).Select(source => source.Name)];
                return names.Length > 0 ? string.Join(" + ", names)
                    : _selection.Length == 0 ? "nothing (silence)"
                    : !_active ? "idle"
                    : _opening.Count > 0 ? "nothing yet: the devices are starting"
                    : "nothing: the selected devices cannot be recorded";
            }
        }
    }

    /// <summary>
    /// Whether <see cref="SetSelection"/> would take this selection, as far as can be told without
    /// opening anything: throws <see cref="RefusedException"/> as it would if there are too many
    /// entries, or one that is new names no device or one that is not connected. Changes nothing.
    /// </summary>
    public void Check(IEnumerable<string> entries)
    {
        string[] selection = CheckCount(entries);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CheckAddedLocked(selection, [.. selection.Except(_selection, AudioDevices.IdComparer)]);
        }
    }

    /// <summary>The selection as <see cref="SetSelection"/> keeps it; throws if it has too many entries.</summary>
    private static string[] CheckCount(IEnumerable<string> entries)
    {
        string[] selection = AudioSelection.Normalize(entries);
        return selection.Length > AudioSelection.MaxEntries
            ? throw new RefusedException($"At most {AudioSelection.MaxEntries} audio devices can be selected.")
            : selection;
    }

    /// <summary>Resolves the selection; throws if an entry that is new in it cannot be recorded.</summary>
    private Dictionary<string, Resolution> CheckAddedLocked(string[] selection, string[] added)
    {
        Dictionary<string, Resolution> resolved = ResolveAll(selection);
        foreach (string entry in added)
        {
            if (resolved[entry].Problem is { } problem)
            {
                throw new RefusedException($"{Label(entry, resolved[entry].Device)} cannot be recorded: {problem}.");
            }
        }

        return resolved;
    }

    /// <summary>
    /// Selects what to record. Throws <see cref="RefusedException"/>, leaving the current
    /// selection in place, if a newly selected entry cannot be recorded: it names no device, its
    /// device is not connected, or (while active) the device cannot be opened.
    /// </summary>
    public void SetSelection(IEnumerable<string> entries)
    {
        string[] selection = CheckCount(entries);

        // Decided under the lock...
        Dictionary<string, Resolution> resolved;
        AudioDeviceInfo[] needed;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string[] added = [.. selection.Except(_selection, AudioDevices.IdComparer)];
            if (added.Length == 0 && selection.Length == _selection.Length)
            {
                return;
            }

            resolved = CheckAddedLocked(selection, added);

            // While active, what was just selected is opened now: if it cannot be, the person is told and nothing changes.
            needed = _active
                ? [.. added.Select(entry => resolved[entry].Device!).DistinctBy(device => device.Id, AudioDevices.IdComparer).Where(device => !IsOpenLocked(device.Id))]
                : [];
        }

        // ...opened outside it, so that nothing else waits for a device that takes seconds to start...
        Dictionary<string, IAudioSource> opened = OpenNow(needed);

        // ...and applied under it again. If another selection was made meanwhile, this one replaces it.
        lock (_lock)
        {
            if (_disposed)
            {
                foreach (IAudioSource source in opened.Values)
                {
                    source.Dispose();
                }

                throw new ObjectDisposedException(nameof(AudioDeviceSupervisor));
            }

            _selection = selection;
            _resolved = resolved;
            var unused = new List<IAudioSource>();
            foreach ((string id, IAudioSource source) in opened)
            {
                if (_open.TryGetValue(id, out IAudioSource? existing))
                {
                    if (existing.Failure is null)
                    {
                        unused.Add(source); // opened in the background meanwhile
                        continue;
                    }

                    unused.Add(existing); // stopped by itself; replaced
                }

                MarkOpenedLocked(id, source);
            }

            unused.ForEach(CloseLater);
            Reconcile(); // closes what the new selection no longer needs, opens what it needs besides, and publishes
        }
    }

    /// <summary>Starts opening the selected devices, or closes them all. Returns at once: devices open in the background.</summary>
    public void SetActive(bool active)
    {
        lock (_lock)
        {
            if (active == _active || _disposed)
            {
                return;
            }

            // Back on: every device gets a fresh try, and the defaults are looked up again.
            if (active)
            {
                _retries.Clear();
                _resolved = ResolveAll(_selection);
            }

            _active = active;
            Reconcile();
            TimeSpan interval = active ? _checkInterval : Timeout.InfiniteTimeSpan;
            _checkTimer.Change(interval, interval);
        }
    }

    /// <summary>How each entry of the selection is doing.</summary>
    public IReadOnlyList<AudioEntryStatus> GetEntries()
    {
        lock (_lock)
        {
            return [.. _selection.Select(StatusOf)];
        }
    }

    /// <summary>
    /// Looks the devices up again: opens devices that stopped or were missing once they are back,
    /// and moves the default-device entries to the current defaults. Runs every two seconds while
    /// active.
    /// </summary>
    internal void CheckDevices()
    {
        if (!Monitor.TryEnter(_lock))
        {
            return; // a change is under way, and it ends the same way
        }

        try
        {
            if (!_active || _disposed)
            {
                return;
            }

            Dictionary<string, Resolution> previous = _resolved;
            _resolved = ResolveAll(_selection);
            foreach ((string entry, Resolution now) in _resolved)
            {
                if (AudioSelection.KindOfDefault(entry) is { } kind
                    && previous.GetValueOrDefault(entry).Device is { } before
                    && now.Device is { } after
                    && !AudioDevices.IdComparer.Equals(before.Id, after.Id))
                {
                    Log.Info($"Windows' default {AudioDevices.Describe(kind)} is now {after.Name}; recording that instead of {before.Name}.");
                }
            }

            Reconcile();
        }
        catch (Exception ex)
        {
            Log.Debug($"Checking the audio devices failed: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    /// <summary>For tests: waits until no device is opening or closing.</summary>
    internal bool WaitUntilSettled(TimeSpan timeout)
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

            if (left <= TimeSpan.Zero || !Task.WaitAll(pending, left))
            {
                return false;
            }
        }
    }

    /// <summary>Closes every device, here rather than in the background: the process may be about to end.</summary>
    public void Dispose()
    {
        IAudioSource[] open;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _active = false;
            open = [.. _open.Values];
            _open.Clear();
            _openedAt.Clear();
            Publish();
        }

        _checkTimer.Dispose();
        foreach (IAudioSource source in open)
        {
            source.Dispose();
        }

        // Devices still opening close themselves when they are done (see Opened).
        WaitUntilSettled(TimeSpan.FromSeconds(5));
    }

    /// <summary>"The default recording device (Microphone (USB Audio))", or the device's name.</summary>
    private static string Label(string entry, AudioDeviceInfo? device)
    {
        if (AudioSelection.KindOfDefault(entry) is { } kind)
        {
            string label = $"The default {AudioDevices.Describe(kind)}";
            return device is null ? label : $"{label} ({device.Name})";
        }

        return device?.Name ?? $"Audio device {entry}";
    }

    /// <summary>Runs device work on a thread of its own: opening or closing a device can block for seconds, which must not tie up the shared thread pool.</summary>
    private static Task<T> OnOwnThread<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task OnOwnThread(Action work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private bool IsOpenLocked(string id) => _open.TryGetValue(id, out IAudioSource? source) && source.Failure is null;

    /// <summary>Called holding _lock.</summary>
    private AudioEntryStatus StatusOf(string entry)
    {
        Resolution resolved = _resolved.GetValueOrDefault(entry);
        if (!_active)
        {
            return new AudioEntryStatus(entry, resolved.Device, AudioEntryState.Idle);
        }

        if (resolved.Problem is not null || resolved.Device is not { } device)
        {
            return new AudioEntryStatus(entry, resolved.Device, AudioEntryState.Unavailable, resolved.Problem ?? "unknown device");
        }

        if (_open.TryGetValue(device.Id, out IAudioSource? source))
        {
            return source.Failure is { } failure
                ? new AudioEntryStatus(entry, device, AudioEntryState.Unavailable, failure.Message)
                : new AudioEntryStatus(entry, device, AudioEntryState.Capturing, Format: source.Format);
        }

        return !_opening.Contains(device.Id) && _openFailures.TryGetValue(device.Id, out string? failed)
            ? new AudioEntryStatus(entry, device, AudioEntryState.Unavailable, failed)
            : new AudioEntryStatus(entry, device, AudioEntryState.Starting);
    }

    private Dictionary<string, Resolution> ResolveAll(string[] selection)
    {
        var resolved = new Dictionary<string, Resolution>(AudioDevices.IdComparer);
        foreach (string entry in selection)
        {
            resolved[entry] = Resolve(entry);
        }

        return resolved;
    }

    /// <summary>Which device an entry stands for right now, or why it stands for none that can be recorded.</summary>
    private Resolution Resolve(string entry)
    {
        try
        {
            if (AudioSelection.KindOfDefault(entry) is { } kind)
            {
                string? id = _endpoints.GetDefaultId(kind);
                AudioDeviceInfo? device = id is null ? null : _endpoints.Get(id);
                return device is null ? new Resolution(null, $"there is no {AudioDevices.Describe(kind)}") : new Resolution(device, null);
            }

            AudioDeviceInfo? known = _endpoints.Get(entry);
            return known is null ? new Resolution(null, "Windows has no audio device with this ID")
                : !known.IsConnected ? new Resolution(known, "not connected")
                : new Resolution(known, null);
        }
        catch (Exception ex)
        {
            return new Resolution(null, ex.Message);
        }
    }

    /// <summary>The devices that should be open: those the selection stands for, while active. A default entry and its device's own entry share one. Called holding _lock.</summary>
    private Dictionary<string, AudioDeviceInfo> Wanted()
    {
        var wanted = new Dictionary<string, AudioDeviceInfo>(AudioDevices.IdComparer);
        if (_active && !_disposed)
        {
            foreach (Resolution resolution in _resolved.Values)
            {
                if (resolution is { Problem: null, Device: { } device })
                {
                    wanted.TryAdd(device.Id, device);
                }
            }
        }

        return wanted;
    }

    /// <summary>
    /// Opens devices side by side and waits for all of them, for at most the open timeout (15 s).
    /// If one fails or does not answer, closes the others (and that one, should it ever answer) and
    /// throws why.
    /// </summary>
    private Dictionary<string, IAudioSource> OpenNow(IReadOnlyCollection<AudioDeviceInfo> devices)
    {
        (AudioDeviceInfo Device, Task<IAudioSource> Task)[] opening = [.. devices.Select(device => (device, OnOwnThread(() => _endpoints.Open(device, _clock))))];
        try
        {
            Task.WaitAll([.. opening.Select(item => item.Task)], _openTimeout);
        }
        catch (AggregateException)
        {
            // Looked at below.
        }

        if (opening.FirstOrDefault(item => !item.Task.IsCompletedSuccessfully) is { Task: not null } failed)
        {
            foreach ((_, Task<IAudioSource> task) in opening)
            {
                _ = task.ContinueWith(done => done.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
            }

            string reason = failed.Task.IsFaulted
                ? failed.Task.Exception!.InnerException!.Message
                : $"it did not respond within {_openTimeout.TotalSeconds:0.#} s.";
            throw new RefusedException($"{failed.Device.Name} cannot be recorded: {reason}", failed.Task.Exception?.InnerException);
        }

        return opening.ToDictionary(item => item.Device.Id, item => item.Task.Result, AudioDevices.IdComparer);
    }

    /// <summary>
    /// Brings the open devices in line with what is wanted: closes devices that are not wanted or
    /// stopped by themselves, and starts opening wanted ones that are not open (unless a recent
    /// failure says to wait). Logs lasting problems once, and publishes the result. Called holding _lock.
    /// </summary>
    private void Reconcile()
    {
        Dictionary<string, AudioDeviceInfo> wanted = Wanted();
        DateTime now = Now;

        foreach ((string id, IAudioSource source) in _open.ToArray())
        {
            bool proven = _openedAt.TryGetValue(id, out DateTime openedAt) && now - openedAt >= ProvenAfter;
            if (!wanted.ContainsKey(id) || source.Failure is not null)
            {
                _open.Remove(id);
                _openedAt.Remove(id);
                if (source.Failure is { } failure)
                {
                    ReportProblem(id, $"{source.Name} stopped: {failure.Message.TrimEnd('.')}.");

                    // One that had been recording for a while is opened again at once; one that
                    // failed soon after opening waits, longer each time, as if it had not opened.
                    if (proven)
                    {
                        _retries.Remove(id);
                    }
                    else
                    {
                        _openFailures[id] = failure.Message;
                        RetryLaterLocked(id);
                    }
                }

                CloseLater(source);
            }
            else if (proven && (_retries.ContainsKey(id) || _reported.Count > 0))
            {
                MarkProvenLocked(id, source);
            }
        }

        foreach (AudioDeviceInfo device in wanted.Values)
        {
            bool waiting = _retries.TryGetValue(device.Id, out Retry retry) && now < retry.At;
            if (!_open.ContainsKey(device.Id) && !_opening.Contains(device.Id) && !waiting)
            {
                _opening.Add(device.Id);
                OpenLater(device);
            }
        }

        foreach (string id in _openFailures.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
        {
            _openFailures.Remove(id);
        }

        if (_active)
        {
            foreach ((string entry, Resolution resolution) in _resolved)
            {
                if (resolution.Problem is { } problem)
                {
                    ReportProblem(entry, $"{Label(entry, resolution.Device)} cannot be recorded: {problem}. It is picked up when it is back.");
                }
            }
        }

        // Forget about what is no longer selected, so that it gets a fresh start if it is selected again.
        var keep = new HashSet<string>(_selection, AudioDevices.IdComparer);
        keep.UnionWith(wanted.Keys);
        foreach (string key in _reported.Keys.Where(key => !keep.Contains(key)).ToArray())
        {
            _reported.Remove(key);
        }

        foreach (string id in _retries.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
        {
            _retries.Remove(id);
        }

        Publish();
    }

    /// <summary>Gives the mixer the open devices as they are now. Called holding _lock.</summary>
    private void Publish() =>
        _current = _open.Count == 0
            ? OpenAudioSources.None
            : new OpenAudioSources([.. _open.Values], _open.Values.Max(source => source.Latency));

    private void OpenLater(AudioDeviceInfo device)
    {
        _pending.RemoveAll(task => task.IsCompleted);
        _pending.Add(OnOwnThread(() =>
        {
            try
            {
                Opened(device, _endpoints.Open(device, _clock), null);
            }
            catch (Exception ex)
            {
                Opened(device, null, ex);
            }
        }));
    }

    private void CloseLater(IAudioSource source)
    {
        _pending.RemoveAll(task => task.IsCompleted);
        _pending.Add(OnOwnThread(source.Dispose));
    }

    /// <summary>A device opened in the background is ready, or could not be opened.</summary>
    private void Opened(AudioDeviceInfo device, IAudioSource? source, Exception? error)
    {
        lock (_lock)
        {
            _opening.Remove(device.Id);
            bool wanted = Wanted().ContainsKey(device.Id);

            if (source is not null && wanted && !_open.ContainsKey(device.Id))
            {
                MarkOpenedLocked(device.Id, source);
                Publish();
            }
            else if (source is not null)
            {
                // No longer wanted (deselected, stopped, or shut down) while it was opening.
                if (_disposed)
                {
                    source.Dispose();
                }
                else
                {
                    CloseLater(source);
                }
            }
            else if (error is not null && wanted)
            {
                _openFailures[device.Id] = error.Message;
                RetryLaterLocked(device.Id);
                ReportProblem(device.Id, $"{device.Name} cannot be recorded: {error.Message.TrimEnd('.')}. It is tried again from time to time.");
            }
        }
    }

    /// <summary>A device is open and recording. Called holding _lock.</summary>
    private void MarkOpenedLocked(string id, IAudioSource source)
    {
        _open[id] = source;
        _openedAt[id] = Now;
        _openFailures.Remove(id);
        Log.Debug($"Recording {source.Name} ({source.Format}).");
    }

    /// <summary>
    /// A device has recorded for <see cref="ProvenAfter"/>: whatever went wrong with it before is
    /// over. Only now are its retries forgotten and its recovery logged, so that a device that
    /// opens and fails straight away does not count as recovered every time. Called holding _lock.
    /// </summary>
    private void MarkProvenLocked(string id, IAudioSource source)
    {
        _retries.Remove(id);

        // Problems logged for the device, or for an entry that stands for it, are over.
        bool recovered = _reported.Remove(id);
        foreach ((string entry, Resolution resolution) in _resolved)
        {
            recovered |= AudioDevices.IdComparer.Equals(resolution.Device?.Id, id) && _reported.Remove(entry);
        }

        if (recovered)
        {
            Log.Info($"{source.Name} is being recorded again.");
        }
    }

    /// <summary>Waits before the device is opened again: a check interval at first, then twice as long each time. Called holding _lock.</summary>
    private void RetryLaterLocked(string id)
    {
        TimeSpan delay = _retries.TryGetValue(id, out Retry previous)
            ? TimeSpan.FromTicks(Math.Min(previous.Delay.Ticks * 2, _maxRetryDelay.Ticks))
            : CheckInterval;
        _retries[id] = new Retry(Now + delay, delay);
    }

    /// <summary>Logs a problem once rather than at every check. Called holding _lock.</summary>
    private void ReportProblem(string key, string message)
    {
        if (_reported.TryGetValue(key, out string? last) && last == message)
        {
            return;
        }

        _reported[key] = message;
        Log.Warn(message);
    }

    /// <summary>The device an entry stands for, and why it cannot be recorded if it cannot.</summary>
    private readonly record struct Resolution(AudioDeviceInfo? Device, string? Problem);

    /// <summary>When to try opening a device that failed again, and how long the last wait was.</summary>
    private readonly record struct Retry(DateTime At, TimeSpan Delay);
}
