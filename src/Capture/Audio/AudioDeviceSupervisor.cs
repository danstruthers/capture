namespace Capture.Audio;

/// <summary>How one entry of the audio selection is doing, as viewers are told.</summary>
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
    /// <summary>With no device open, mixing (silence) runs this far behind real time: as far as a playback device would.</summary>
    public static OpenAudioSources None { get; } = new([], LoopbackSource.MixLatency);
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
/// device moves over when the default changes. Lasting problems are logged once (<see cref="ProblemLog"/>).
/// </para>
/// <para>
/// Threads: <see cref="SetSelection"/> runs on the thread of the request that asked for it,
/// <see cref="SetActive"/> on the capture session's update thread, <see cref="RefreshDevices"/> on a
/// timer thread, and each device opens and closes on a thread of its own (<see cref="BackgroundWork"/>),
/// reporting back through <c>Opened</c>. <c>_lock</c> guards all of the state, and is held only
/// while deciding, never while a device opens or closes; methods whose names end in <c>Locked</c>
/// are called holding it. The mixer reads <see cref="Current"/> without it.
/// </para>
/// </summary>
internal sealed class AudioDeviceSupervisor : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The wait before a device that would not open is first tried again: a check interval, always
    /// this one, even when a test turns the periodic check off (an infinite checkInterval).
    /// </summary>
    private static readonly TimeSpan FirstRetryDelay = CheckInterval;
    private static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>How long a device has to record before it counts as working again (see MarkProvenLocked).</summary>
    private static readonly TimeSpan ProvenAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long a newly selected device may take to open before the selection is refused.</summary>
    private static readonly TimeSpan DefaultOpenTimeout = TimeSpan.FromSeconds(15);

    private readonly MediaClock _clock;
    private readonly IAudioEndpoints _endpoints;
    private readonly AudioEntryResolver _resolver;
    private readonly TimeSpan _checkInterval;
    private readonly TimeProvider _time;
    private readonly TimeSpan _openTimeout;
    private readonly TimeSpan _maxRetryDelay;
    private readonly Timer _checkTimer;
    private readonly BackgroundWork _work = new(); // devices opening and closing
    private readonly object _lock = new();

    private readonly Dictionary<string, DeviceSlot> _devices = new(AudioDevices.IdComparer); // SlotKey (the device ID) -> how it is doing, while wanted or opening
    private readonly ProblemLog _problems = new();                                           // by device ID or selection entry
    private string[] _selection;
    private Dictionary<string, AudioEntryResolution> _resolved;
    private bool _active;
    private bool _disposed;
    private volatile OpenAudioSources _current = OpenAudioSources.None;

    /// <param name="selection">Device IDs and <see cref="AudioSelection.DefaultInput"/> / <see cref="AudioSelection.DefaultOutput"/>.</param>
    /// <param name="checkInterval">How often the devices are looked at while active; tests turn it off (infinite) and call <see cref="RefreshDevices"/> themselves.</param>
    /// <param name="time">What time it is, for retries and for how long a device has been recording; tests move it on themselves.</param>
    /// <param name="openTimeout">
    /// How long a device may take to open (15 s): a newly selected one is refused after it, and one
    /// opening in the background counts as unavailable, though it is still recorded if it answers.
    /// </param>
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
        _resolver = new AudioEntryResolver(endpoints);
        _checkInterval = checkInterval ?? CheckInterval;
        _time = time ?? TimeProvider.System;
        _openTimeout = openTimeout ?? DefaultOpenTimeout;
        _maxRetryDelay = maxRetryDelay ?? DefaultMaxRetryDelay;
        _selection = AudioSelection.Normalize(selection);
        _resolved = Resolve(_selection);
        _checkTimer = new Timer(_ => RefreshDevices(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The devices open right now; read by the mixer without locking.</summary>
    public OpenAudioSources Current => _current;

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

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The same time, as the retries count it (<see cref="Backoff"/>).</summary>
    private TimeSpan RetryClock => TimeSpan.FromTicks(Now.Ticks);

    private string NotAnsweringReason => $"it has not answered for {_openTimeout.TotalSeconds:0.#} s since it was asked to open";

    /// <summary>
    /// Whether <see cref="SetSelection"/> would take this selection, as far as can be told without
    /// opening anything: throws <see cref="RefusedException"/> as it would if there are too many
    /// entries, or one that is new names no device or one that is not connected. Changes nothing.
    /// </summary>
    public void Check(IEnumerable<string> entries)
    {
        string[] selection = Normalized(entries);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ResolveRefusingAddedLocked(selection, [.. selection.Except(_selection, AudioDevices.IdComparer)]);
        }
    }

    /// <summary>
    /// Selects what to record; returns whether that changed it. Throws <see cref="RefusedException"/>,
    /// leaving the current selection in place, if a newly selected entry cannot be recorded: it names
    /// no device, its device is not connected, or (while active) the device cannot be opened.
    /// </summary>
    public bool SetSelection(IEnumerable<string> entries)
    {
        string[] selection = Normalized(entries);

        // Decided under the lock...
        Dictionary<string, AudioEntryResolution> resolved;
        AudioDeviceInfo[] needed;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string[] added = [.. selection.Except(_selection, AudioDevices.IdComparer)];
            if (added.Length == 0 && selection.Length == _selection.Length)
            {
                return false;
            }

            resolved = ResolveRefusingAddedLocked(selection, added);

            // While active, what was just selected is opened now: if it cannot be, the person is told and nothing changes.
            needed = _active
                ? [.. added.Select(entry => resolved[entry]).Where(resolution => resolution.CanRecord).Select(resolution => resolution.Device!)
                    .DistinctBy(SlotKey, AudioDevices.IdComparer).Where(device => _devices.GetValueOrDefault(SlotKey(device))?.IsOpen != true)]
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
            foreach ((string id, IAudioSource source) in opened)
            {
                DeviceSlot slot = SlotLocked(id);
                if (slot.Source is { } existing)
                {
                    if (existing.Failure is null)
                    {
                        CloseLater(source); // opened in the background meanwhile
                        continue;
                    }

                    CloseLater(slot.TakeSource()!); // stopped by itself; replaced
                }

                MarkOpenedLocked(slot, source);
            }

            ReconcileLocked(); // closes what the new selection no longer needs, opens what it needs besides, and publishes
        }

        return true;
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
                foreach (DeviceSlot slot in _devices.Values)
                {
                    slot.ForgetRetries();
                }

                _resolved = Resolve(_selection);
            }

            _active = active;
            ReconcileLocked();
            TimeSpan interval = active ? _checkInterval : Timeout.InfiniteTimeSpan;
            _checkTimer.Change(interval, interval);
        }
    }

    /// <summary>
    /// The IDs of the playback devices recorded with all they play, this program's own sound
    /// included, so that callers who talk back would be recorded if they were played on one: each
    /// playback device the selection stands for, but the default one's entry recorded without that
    /// sound, unless Windows could not leave it out after all (<see cref="IAudioSource.LeavesOutOwnSound"/>).
    /// Said of the selection whether or not it is being recorded now, as it is as soon as anyone
    /// records or watches.
    /// </summary>
    public IReadOnlyList<string> PlaybackRecordedWithOwnSound()
    {
        lock (_lock)
        {
            var recorded = new List<string>();
            foreach (AudioEntryResolution resolution in _resolved.Values)
            {
                if (resolution.Device is not { Kind: AudioDeviceKind.Output } device || recorded.Contains(device.Id, AudioDevices.IdComparer))
                {
                    continue;
                }

                if (!device.WithoutOwnSound || _devices.GetValueOrDefault(SlotKey(device))?.Source is { LeavesOutOwnSound: false })
                {
                    recorded.Add(device.Id);
                }
            }

            return recorded;
        }
    }

    /// <summary>How each entry of the selection is doing.</summary>
    public IReadOnlyList<AudioEntryStatus> GetEntries()
    {
        lock (_lock)
        {
            return [.. _selection.Select(StatusOfLocked)];
        }
    }

    /// <summary>
    /// Looks the devices up again: opens devices that stopped or were missing once they are back,
    /// and moves the default-device entries to the current defaults. Runs every two seconds while
    /// active.
    /// </summary>
    internal void RefreshDevices()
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

            Dictionary<string, AudioEntryResolution> previous = _resolved;
            _resolved = Resolve(_selection);
            foreach ((string entry, AudioEntryResolution now) in _resolved)
            {
                if (AudioSelection.KindOfDefault(entry) is { } kind
                    && previous.GetValueOrDefault(entry).Device is { } before
                    && now.Device is { } after
                    && !AudioDevices.IdComparer.Equals(before.Id, after.Id))
                {
                    Log.Info($"Windows' default {AudioDevices.Describe(kind)} is now {after.Name}; recording that instead of {before.Name}.");
                }
            }

            ReconcileLocked();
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
    internal bool WaitUntilSettled(TimeSpan timeout) => _work.WaitUntilDone(timeout);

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
            open = [.. _devices.Values.Select(slot => slot.TakeSource()).OfType<IAudioSource>()];
            PublishLocked();
        }

        _checkTimer.Dispose();
        foreach (IAudioSource source in open)
        {
            source.Dispose();
        }

        // Devices still opening close themselves when they are done (see Opened).
        _work.WaitUntilDone(TimeSpan.FromSeconds(5));
    }

    /// <summary>The selection as <see cref="SetSelection"/> keeps it; throws if it has too many entries.</summary>
    private static string[] Normalized(IEnumerable<string> entries)
    {
        string[] selection = AudioSelection.Normalize(entries);
        return selection.Length > AudioSelection.MaxEntries
            ? throw new RefusedException($"At most {AudioSelection.MaxEntries} audio devices can be selected.")
            : selection;
    }

    /// <summary>
    /// The key of a device's slot: its ID, marked for a device recorded without this program's own
    /// sound, which is another stream (process loopback, not the device's own loopback), so that
    /// switching between the two closes one and opens the other.
    /// </summary>
    private static string SlotKey(AudioDeviceInfo device) => device.WithoutOwnSound ? $"{device.Id}|without own sound" : device.Id;

    /// <summary>
    /// Which device each entry of <paramref name="selection"/> stands for. The default playback
    /// device's entry is recorded without this program's own sound (<see cref="AudioDeviceInfo.WithoutOwnSound"/>),
    /// so that callers who talk back are not recorded, unless a playback device is named as well:
    /// then every playback device is recorded with all it plays, as a named one has to be, so that
    /// nothing is recorded twice (the default device named by its ID as well, say).
    /// </summary>
    private Dictionary<string, AudioEntryResolution> Resolve(IReadOnlyCollection<string> selection)
    {
        Dictionary<string, AudioEntryResolution> resolved = _resolver.ResolveAll(selection);
        bool playbackNamed = resolved.Any(pair => AudioSelection.KindOfDefault(pair.Key) is null && pair.Value.Device?.Kind == AudioDeviceKind.Output);
        if (!playbackNamed && resolved.TryGetValue(AudioSelection.DefaultOutput, out AudioEntryResolution entry) && entry.Device is { } device)
        {
            resolved[AudioSelection.DefaultOutput] = entry with { Device = device with { WithoutOwnSound = true } };
        }

        return resolved;
    }

    /// <summary>Resolves the selection; throws if an entry that is new in it cannot be recorded.</summary>
    private Dictionary<string, AudioEntryResolution> ResolveRefusingAddedLocked(string[] selection, string[] added)
    {
        Dictionary<string, AudioEntryResolution> resolved = Resolve(selection);
        foreach (string entry in added)
        {
            if (!resolved[entry].CanRecord)
            {
                throw new RefusedException($"{AudioSelection.Label(entry, resolved[entry].Device, startsSentence: true)} cannot be recorded: {resolved[entry].Problem}.");
            }
        }

        return resolved;
    }

    /// <summary>The device's slot, made if it has none.</summary>
    private DeviceSlot SlotLocked(string id)
    {
        if (!_devices.TryGetValue(id, out DeviceSlot? slot))
        {
            _devices[id] = slot = new DeviceSlot(new Backoff(FirstRetryDelay, _maxRetryDelay));
        }

        return slot;
    }

    private AudioEntryStatus StatusOfLocked(string entry)
    {
        AudioEntryResolution resolved = _resolved.GetValueOrDefault(entry);
        if (!_active)
        {
            return new AudioEntryStatus(entry, resolved.Device, AudioEntryState.Idle);
        }

        if (!resolved.CanRecord)
        {
            return new AudioEntryStatus(entry, resolved.Device, AudioEntryState.Unavailable, resolved.Problem ?? "unknown device");
        }

        AudioDeviceInfo device = resolved.Device;
        DeviceSlot? slot = _devices.GetValueOrDefault(SlotKey(device));
        if (slot?.Source is { } source)
        {
            return source.Failure is { } failure
                ? new AudioEntryStatus(entry, device, AudioEntryState.Unavailable, failure.Message)
                : new AudioEntryStatus(entry, device, AudioEntryState.Capturing, Format: source.Format);
        }

        return slot is { Opening: false, Failure: { } failed } ? new AudioEntryStatus(entry, device, AudioEntryState.Unavailable, failed)
            : slot is not null && slot.NotAnswering(Now, _openTimeout) ? new AudioEntryStatus(entry, device, AudioEntryState.Unavailable, NotAnsweringReason)
            : new AudioEntryStatus(entry, device, AudioEntryState.Starting);
    }

    /// <summary>The devices that should be open: those the selection stands for, while active. A default entry and its device's own entry share one.</summary>
    private Dictionary<string, AudioDeviceInfo> WantedLocked()
    {
        var wanted = new Dictionary<string, AudioDeviceInfo>(AudioDevices.IdComparer);
        if (_active && !_disposed)
        {
            foreach (AudioEntryResolution resolution in _resolved.Values)
            {
                if (resolution.CanRecord)
                {
                    wanted.TryAdd(SlotKey(resolution.Device), resolution.Device);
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
        (AudioDeviceInfo Device, Task<IAudioSource> Task)[] opening = [.. devices.Select(device => (device, _work.Run(() => _endpoints.Open(device, _clock))))];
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
            // Each one that opened, or opens later, is closed on a thread of its own; Dispose waits for them.
            foreach ((_, Task<IAudioSource> task) in opening)
            {
                _work.Then(task, done =>
                {
                    if (done.IsCompletedSuccessfully)
                    {
                        done.Result.Dispose();
                    }
                });
            }

            string reason = failed.Task.IsFaulted
                ? failed.Task.Exception!.InnerException!.Message
                : $"it did not respond within {_openTimeout.TotalSeconds:0.#} s.";
            throw new RefusedException($"{failed.Device.Name} cannot be recorded: {reason}", failed.Task.Exception?.InnerException);
        }

        return opening.ToDictionary(item => SlotKey(item.Device), item => item.Task.Result, AudioDevices.IdComparer);
    }

    /// <summary>
    /// Brings the open devices in line with what is wanted: closes devices that are not wanted or
    /// stopped by themselves, and starts opening wanted ones that are not open (unless a recent
    /// failure says to wait). Logs lasting problems once, and publishes the result.
    /// </summary>
    private void ReconcileLocked()
    {
        Dictionary<string, AudioDeviceInfo> wanted = WantedLocked();
        DateTime now = Now;

        foreach ((string id, DeviceSlot slot) in _devices)
        {
            if (slot.Source is not { } source)
            {
                continue;
            }

            bool proven = now - slot.OpenedAt >= ProvenAfter;
            if (!wanted.ContainsKey(id) || source.Failure is not null)
            {
                slot.TakeSource();
                if (source.Failure is { } failure)
                {
                    _problems.Report(id, $"{source.Name} stopped: {failure.Message.TrimEnd('.')}.");

                    // One that had been recording for a while is opened again at once; one that
                    // failed soon after opening waits, longer each time, as if it had not opened.
                    if (proven)
                    {
                        slot.ForgetRetries();
                    }
                    else
                    {
                        slot.Failed(failure.Message, RetryClock);
                    }
                }

                CloseLater(source);
            }
            else if (proven && (slot.HasFailed || _problems.Any))
            {
                MarkProvenLocked(id, slot, source);
            }
        }

        foreach (AudioDeviceInfo device in wanted.Values)
        {
            DeviceSlot slot = SlotLocked(SlotKey(device));
            if (slot.Source is null && !slot.Opening && !slot.IsWaiting(RetryClock))
            {
                slot.StartOpening(now);
                OpenLater(device);
            }
            else if (slot.NotAnswering(now, _openTimeout))
            {
                // Not tried again alongside: another open would most likely hang as well, and leave
                // another thread stuck in the driver. It is recorded if this one ever returns.
                _problems.Report(SlotKey(device), $"{device.Name} cannot be recorded: {NotAnsweringReason}. It is recorded if it does.");
            }
        }

        if (_active)
        {
            foreach ((string entry, AudioEntryResolution resolution) in _resolved)
            {
                if (resolution.Problem is { } problem)
                {
                    _problems.Report(entry, $"{AudioSelection.Label(entry, resolution.Device, startsSentence: true)} cannot be recorded: {problem}. It is picked up when it is back.");
                }
            }
        }

        // Forget about what is no longer wanted, so that it gets a fresh start if it is wanted again
        // (a device still opening keeps its slot until it is done, but nothing else of it).
        foreach ((string id, DeviceSlot slot) in _devices.Where(pair => !wanted.ContainsKey(pair.Key)).ToArray())
        {
            if (slot.Opening)
            {
                slot.Forget();
            }
            else
            {
                _devices.Remove(id);
            }
        }

        _problems.ForgetAllBut([.. _selection, .. wanted.Keys]);
        PublishLocked();
    }

    /// <summary>Gives the mixer the open devices as they are now.</summary>
    private void PublishLocked()
    {
        IAudioSource[] open = [.. _devices.Values.Select(slot => slot.Source).OfType<IAudioSource>()];
        _current = open.Length == 0 ? OpenAudioSources.None : new OpenAudioSources(open, open.Max(source => source.Latency));
    }

    private void OpenLater(AudioDeviceInfo device) =>
        _work.Run(() =>
        {
            try
            {
                Opened(device, _endpoints.Open(device, _clock), null);
            }
            catch (Exception ex)
            {
                Opened(device, null, ex);
            }
        });

    private void CloseLater(IAudioSource source) => _work.Run(source.Dispose);

    /// <summary>A device opened in the background is ready, or could not be opened.</summary>
    private void Opened(AudioDeviceInfo device, IAudioSource? source, Exception? error)
    {
        IAudioSource? closeNow = null;
        lock (_lock)
        {
            DeviceSlot slot = SlotLocked(SlotKey(device));
            slot.OpeningDone();
            bool wanted = WantedLocked().ContainsKey(SlotKey(device));

            if (source is not null && wanted && slot.Source is null)
            {
                MarkOpenedLocked(slot, source);
                PublishLocked();
            }
            else if (source is not null)
            {
                // No longer wanted (deselected, stopped, or shut down) while it was opening. Once
                // disposed, closed here (below, outside the lock): Dispose is waiting for this thread.
                if (_disposed)
                {
                    closeNow = source;
                }
                else
                {
                    CloseLater(source);
                }
            }
            else if (error is not null && wanted)
            {
                slot.Failed(error.Message, RetryClock);
                _problems.Report(SlotKey(device), $"{device.Name} cannot be recorded: {error.Message.TrimEnd('.')}. It is tried again from time to time.");
            }

            if (!wanted && slot.Source is null)
            {
                _devices.Remove(SlotKey(device));
            }
        }

        closeNow?.Dispose();
    }

    /// <summary>A device is open and recording.</summary>
    private void MarkOpenedLocked(DeviceSlot slot, IAudioSource source)
    {
        slot.Opened(source, Now);
        Log.Debug($"Recording {source.Name} ({source.Format}).");
    }

    /// <summary>
    /// A device has recorded for <see cref="ProvenAfter"/>: whatever went wrong with it before is
    /// over. Only now are its retries forgotten and its recovery logged, so that a device that
    /// opens and fails straight away does not count as recovered every time.
    /// </summary>
    private void MarkProvenLocked(string id, DeviceSlot slot, IAudioSource source)
    {
        slot.ForgetRetries();

        // Problems logged for the device, or for an entry that stands for it, are over.
        bool recovered = _problems.Clear(id);
        foreach ((string entry, AudioEntryResolution resolution) in _resolved)
        {
            recovered |= resolution.Device is { } device && AudioDevices.IdComparer.Equals(SlotKey(device), id) && _problems.Clear(entry);
        }

        if (recovered)
        {
            Log.Info($"{source.Name} is being recorded again.");
        }
    }

    /// <summary>How one wanted device is doing. Kept only while it is wanted, or still opening.</summary>
    private sealed class DeviceSlot(Backoff retry)
    {
        // When to try it again after it failed to open, or stopped soon after opening (on RetryClock).
        private Backoff _retry = retry;

        /// <summary>Its source while open (one that stopped by itself has a <see cref="IAudioSource.Failure"/> until the next check closes it).</summary>
        public IAudioSource? Source { get; private set; }

        /// <summary>When <see cref="Source"/> opened: it counts as working once it has recorded for a while.</summary>
        public DateTime OpenedAt { get; private set; }

        /// <summary>Being opened in the background.</summary>
        public bool Opening { get; private set; }

        /// <summary>Why it is not open: the last attempt failed, or it stopped soon after opening.</summary>
        public string? Failure { get; private set; }

        /// <summary>Whether it is open and recording.</summary>
        public bool IsOpen => Source is { Failure: null };

        /// <summary>Whether it has failed since it last counted as working, so that it waits between tries.</summary>
        public bool HasFailed => _retry.Failures > 0;

        // When the open now under way began.
        private DateTime OpeningSince { get; set; }

        /// <summary>Whether it has to wait before it is tried again.</summary>
        public bool IsWaiting(TimeSpan retryClock) => _retry.IsWaiting(retryClock);

        /// <summary>Whether it has been opening in the background for longer than a new one may take to open.</summary>
        public bool NotAnswering(DateTime now, TimeSpan openTimeout) => Opening && now - OpeningSince >= openTimeout;

        /// <summary>An open of it has begun in the background, at <paramref name="now"/>.</summary>
        public void StartOpening(DateTime now)
        {
            Opening = true;
            OpeningSince = now;
        }

        /// <summary>The background open has ended, whether it opened the device or not.</summary>
        public void OpeningDone() => Opening = false;

        /// <summary>It opened at <paramref name="now"/> as <paramref name="source"/>, which it now holds; the last failure no longer counts.</summary>
        public void Opened(IAudioSource source, DateTime now)
        {
            Source = source;
            OpenedAt = now;
            Failure = null;
        }

        /// <summary>Its source, which it no longer has: to close.</summary>
        public IAudioSource? TakeSource()
        {
            IAudioSource? source = Source;
            Source = null;
            return source;
        }

        /// <summary>It failed to open, or stopped soon after opening: it waits before the next try, longer each time.</summary>
        public void Failed(string reason, TimeSpan retryClock)
        {
            Failure = reason;
            _retry.Failed(retryClock);
        }

        /// <summary>It works (or gets a fresh try): the next try comes at once.</summary>
        public void ForgetRetries() => _retry.Succeeded();

        /// <summary>No longer wanted: nothing that went wrong with it counts if it is wanted again.</summary>
        public void Forget()
        {
            Failure = null;
            _retry.Succeeded();
        }
    }
}
