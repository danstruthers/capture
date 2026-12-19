using Capture.Audio;

namespace Capture.Phone;

/// <summary>
/// The microphone the phone's calls send: the one chosen in the phone window, or Windows' default
/// communications recording device (a headset's, often), or else its default recording device,
/// read as the recordings read a
/// microphone (<see cref="RecordingDeviceSource"/>), a little behind real time, and handed on in
/// frames of 20 ms on a thread of its own. It is its own reading of the device, beside any the
/// recording has: what the recording does with the microphone is unchanged.
/// <para>
/// Windows' echo cancelling is not asked for: what the speakers play of the other side may be heard
/// back by them unless a headset is used.
/// </para>
/// </summary>
internal sealed class PhoneMicrophone : IPhoneMicrophone
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);
    private const int MaxFramesBehind = 25; // half a second: later than that, it starts again at the present

    private readonly MediaClock _clock = new();
    private readonly RecordingDeviceSource _source;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new(false);

    private PhoneMicrophone(AudioDeviceInfo device)
    {
        Name = device.Name;
        _source = new RecordingDeviceSource(device, _clock);
        _thread = new Thread(Run) { IsBackground = true, Name = "phone-microphone" };
        _thread.Start();
    }

    /// <inheritdoc/>
    public event Action<AudioFrame>? Captured;

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>The microphones connected (recording devices), by id and name.</summary>
    public static IReadOnlyList<(string Id, string Name)> List() =>
        [.. AudioDevices.Enumerate().Where(device => device.Kind == AudioDeviceKind.Input).Select(device => (device.Id, device.Name))];

    /// <summary>Opens the microphone with this id, or (null) the default one; throws why it cannot (there is none, it is not connected, or it would not open).</summary>
    public static IPhoneMicrophone Open(string? chosen)
    {
        string id = chosen
            ?? AudioDevices.GetDefaultCommunicationsId(AudioDeviceKind.Input)
            ?? AudioDevices.GetDefaultId(AudioDeviceKind.Input)
            ?? throw new InvalidOperationException("there is no recording device");
        AudioDeviceInfo device = AudioDevices.Get(id) ?? throw new InvalidOperationException("Windows no longer knows it");
        if (!device.IsConnected)
        {
            throw new InvalidOperationException($"{device.Name} is not connected");
        }

        var microphone = new PhoneMicrophone(device);
        Log.Info($"Phone: the microphone is {device.Name} ({microphone._source.Format}).");
        return microphone;
    }

    /// <summary>Stops reading, and lets go of the device.</summary>
    public void Dispose()
    {
        _stop.Set();
        Threads.Stop(_thread, TimeSpan.FromSeconds(1), "the phone's microphone may still be read");
        _source.Dispose();
    }

    /// <summary>Hands on each 20 ms of the device once it is in, as the mixer takes a device's (<see cref="AudioMixer"/>).</summary>
    private void Run()
    {
        long next = -1;
        bool toldFailure = false;
        while (!_stop.Wait(Tick))
        {
            if (_source.Failure is { } failure)
            {
                if (!toldFailure)
                {
                    toldFailure = true;
                    Log.Warn($"Phone: the microphone ({Name}) stopped: {failure.Message}. The other side hears nothing until the next call.");
                }

                continue;
            }

            long due = (_clock.Now - _source.Latency) / PcmFormat.FrameDuration;
            if (next < 0 || due - next > MaxFramesBehind)
            {
                next = due;
            }

            for (; next < due; next++)
            {
                var samples = new short[PcmFormat.SamplesPerFrame];
                _source.Timeline.Read(next * PcmFormat.SamplesPerFrame, samples);
                try
                {
                    Captured?.Invoke(new AudioFrame { Samples = samples, Timestamp = next * PcmFormat.FrameDuration });
                }
                catch (Exception ex)
                {
                    Log.Warn($"Phone: sending what the microphone heard failed: {ex.Message}", ex);
                }
            }
        }
    }
}
