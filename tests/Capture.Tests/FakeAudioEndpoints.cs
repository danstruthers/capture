using Capture.Audio;

namespace Capture.Tests;

/// <summary>One stand-in device, and how it behaves when it is opened.</summary>
internal sealed class FakeAudioDevice(string id, AudioDeviceKind kind)
{
    public string Id { get; } = id;

    public AudioDeviceKind Kind { get; } = kind;

    /// <summary>Whether it is plugged in; see <see cref="FakeAudioEndpoints.Unplug"/>.</summary>
    public bool Connected { get; set; } = true;

    /// <summary>Opening it throws, as when another program has it to itself.</summary>
    public bool FailsToOpen { get; set; }

    /// <summary>Opens, then fails at once, like a device whose driver errors on the first read.</summary>
    public bool StopsWhenOpened { get; set; }

    /// <summary>Opening waits until <see cref="FakeAudioEndpoints.OpenAll"/>, like a device that is slow to wake up.</summary>
    public bool HeldBack { get; set; }

    /// <summary>Recorded with this program's own sound even when asked to leave it out, as on a Windows without process loopback.</summary>
    public bool KeepsOwnSound { get; set; }

    /// <summary>The value of every sample it records.</summary>
    public short Level { get; set; }
}

/// <summary>Stand-in audio devices that record a constant level, can be unplugged, and keep count of how often they were opened.</summary>
internal sealed class FakeAudioEndpoints : IAudioEndpoints
{
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _release = new(false);
    private readonly Dictionary<string, FakeAudioDevice> _devices = [];
    private readonly Dictionary<AudioDeviceKind, string> _defaults = [];
    private readonly List<FakeAudioSource> _sources = [];
    private readonly List<string> _attempts = [];

    /// <summary>The devices open right now, by ID in order.</summary>
    public string[] OpenIds
    {
        get
        {
            lock (_lock)
            {
                return [.. _sources.Where(source => !source.Disposed).Select(source => source.Device.Id).Order()];
            }
        }
    }

    /// <summary>Whether the device's open source was asked to leave out this program's own sound; null when it is not open.</summary>
    public bool? OpenWithoutOwnSound(string id)
    {
        lock (_lock)
        {
            return _sources.LastOrDefault(source => !source.Disposed && source.Device.Id == id)?.Device.WithoutOwnSound;
        }
    }

    /// <summary>Adds a device, plugged in, and makes it the default of its kind if asked; returns it, to set how it behaves.</summary>
    public FakeAudioDevice Add(string id, AudioDeviceKind kind, bool isDefault = false)
    {
        lock (_lock)
        {
            var device = new FakeAudioDevice(id, kind);
            _devices[id] = device;
            if (isDefault)
            {
                _defaults[kind] = id;
            }

            return device;
        }
    }

    /// <summary>The device added with this ID.</summary>
    public FakeAudioDevice Device(string id)
    {
        lock (_lock)
        {
            return _devices[id];
        }
    }

    /// <summary>Makes a device the Windows default of a kind, as when the person picks another in the sound settings.</summary>
    public void SetDefault(AudioDeviceKind kind, string id)
    {
        lock (_lock)
        {
            _defaults[kind] = id;
        }
    }

    /// <summary>Disconnects a device; its open sources stop as a real device's would.</summary>
    public void Unplug(string id)
    {
        lock (_lock)
        {
            _devices[id].Connected = false;
            foreach (FakeAudioSource source in _sources.Where(source => source.Device.Id == id))
            {
                source.Failure = new InvalidOperationException("The device was unplugged.");
            }
        }
    }

    /// <summary>Connects a device again after <see cref="Unplug"/>; nothing is opened until the supervisor tries.</summary>
    public void Plug(string id)
    {
        lock (_lock)
        {
            _devices[id].Connected = true;
        }
    }

    /// <summary>Lets the devices that are held back finish opening.</summary>
    public void OpenAll() => _release.Set();

    /// <summary>How often the device was opened: unlike <see cref="TimesTried"/>, attempts that threw are left out.</summary>
    public int TimesOpened(string id)
    {
        lock (_lock)
        {
            return _sources.Count(source => source.Device.Id == id);
        }
    }

    /// <summary>How often opening the device was attempted, whether it worked or not (see <see cref="TimesOpened"/>).</summary>
    public int TimesTried(string id)
    {
        lock (_lock)
        {
            return _attempts.Count(attempt => attempt == id);
        }
    }

    public string? GetDefaultId(AudioDeviceKind kind)
    {
        lock (_lock)
        {
            return _defaults.GetValueOrDefault(kind);
        }
    }

    public AudioDeviceInfo? Get(string id)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(id, out FakeAudioDevice? device)
                ? new AudioDeviceInfo(id, id, device.Kind) { IsConnected = device.Connected }
                : null;
        }
    }

    public IReadOnlyList<AudioDeviceInfo> List()
    {
        lock (_lock)
        {
            return [.. _devices.Values.Where(device => device.Connected).OrderBy(device => device.Kind).Select(device => new AudioDeviceInfo(device.Id, device.Id, device.Kind))];
        }
    }

    public IAudioSource Open(AudioDeviceInfo device, MediaClock clock)
    {
        FakeAudioDevice fake;
        lock (_lock)
        {
            fake = _devices[device.Id];
            _attempts.Add(device.Id);
        }

        // Bounded, so that a regression that waits for a held-back device fails instead of hanging.
        if (fake.HeldBack && !_release.Wait(TestTimeouts.Slow))
        {
            throw new TimeoutException($"{device.Id} was held back and never let open.");
        }

        lock (_lock)
        {
            if (fake.FailsToOpen)
            {
                throw new InvalidOperationException("Another program is using it.");
            }

            var source = new FakeAudioSource(device, fake.Level, clock) { LeavesOutOwnSound = device.WithoutOwnSound && !fake.KeepsOwnSound };
            if (fake.StopsWhenOpened)
            {
                source.Failure = new InvalidOperationException("The recording device stopped delivering data.");
            }

            _sources.Add(source);
            return source;
        }
    }
}

/// <summary>
/// Records its level from half a second before it was opened, and always has a second's more than
/// the clock says: its timeline is filled up whenever it is read, so it never runs dry however
/// slowly a test runs (the timeline holds only four seconds, so one write could not do).
/// </summary>
internal sealed class FakeAudioSource : IAudioSource
{
    private readonly object _lock = new();
    private readonly AudioTimeline _timeline = new();
    private readonly MediaClock _clock;
    private readonly short _level;
    private long _nextSample;

    public FakeAudioSource(AudioDeviceInfo device, short level, MediaClock clock)
    {
        Device = device;
        _clock = clock;
        _level = level;
        _nextSample = Math.Max(0, PcmFormat.TimeToSample(clock.Now - MediaClock.FromSeconds(0.5)));
        FillUp();
    }

    public AudioDeviceInfo Device { get; }

    public string Name => Device.Name;

    public AudioDeviceKind Kind => Device.Kind;

    public string Format => "fake";

    /// <summary>One mixer frame, 20 ms.</summary>
    public long Latency => PcmFormat.FrameDuration;

    public AudioTimeline Timeline
    {
        get
        {
            FillUp();
            return _timeline;
        }
    }

    public Exception? Failure { get; set; }

    public bool LeavesOutOwnSound { get; init; }

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;

    private void FillUp()
    {
        lock (_lock)
        {
            long until = PcmFormat.TimeToSample(_clock.Now + MediaClock.FromSeconds(1));
            _nextSample = Math.Max(_nextSample, until - PcmFormat.SampleRate * 3); // what a slow test skipped has gone by
            if (until <= _nextSample)
            {
                return;
            }

            short[] samples = new short[until - _nextSample];
            Array.Fill(samples, _level);
            _timeline.Write(_nextSample * MediaClock.TicksPerSecond / PcmFormat.SampleRate, samples);
            _nextSample = until;
        }
    }
}
