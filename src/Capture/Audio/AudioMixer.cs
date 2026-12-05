
namespace Capture.Audio;

/// <summary>
/// Produces the application's audio: a steady stream of 20 ms frames of 48 kHz mono 16-bit PCM,
/// mixed from the open audio devices (recording devices, and playback devices by loopback), or
/// silence when none is open.
/// <para>
/// The mixer runs off the session clock, a little behind real time. Each frame covers a fixed
/// window on that clock and is filled from whatever the devices recorded for that window, so the
/// devices stay aligned with each other and with the video, and devices can come and go while
/// running without a break in the output. Which devices are open is up to <see cref="Devices"/>;
/// the mixer takes whatever is open when it mixes a frame.
/// </para>
/// <para>
/// Threads: frames are mixed, and <see cref="FrameMixed"/> raised, on the mixer thread.
/// <see cref="SetActive"/> is called from the capture session's update thread.
/// </para>
/// </summary>
internal sealed class AudioMixer : IDisposable
{
    private readonly MediaClock _clock;
    private readonly PauseTimeline? _pauses;
    private readonly Privacy? _privacy;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly HandlerGuard _handlers = new("The audio frame handler");
    private readonly Thread _thread;

    // Guards _active and _nextFrame, which the mixer thread works from and SetActive resets.
    private readonly object _lock = new();
    private bool _active;
    private long _nextFrame = -1;

    private readonly SpeechGarbler _garbler = new(); // the mixer thread's (under _lock)
    private bool _garbling;
    private long _framesProduced;
    private volatile bool _stopping;
    private bool _disposed;

    /// <param name="devices">The devices to mix from; the mixer owns them from here on.</param>
    /// <param name="pauses">When the recording is paused: audio captured then is replaced by silence.</param>
    /// <param name="privacy">
    /// What else is kept out: audio captured while a redaction mutes the sound is silence too, and
    /// so is the microphones' or the speakers' while they are paused on their own; while a
    /// redaction garbles the sound, the mix is garbled (<see cref="SpeechGarbler"/>).
    /// </param>
    public AudioMixer(MediaClock clock, AudioDeviceSupervisor devices, PauseTimeline? pauses = null, Privacy? privacy = null)
    {
        _clock = clock;
        _pauses = pauses;
        _privacy = privacy;
        Devices = devices;
        _thread = new Thread(MixLoop) { IsBackground = true, Name = "audio-mixer" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Raised for every 20 ms frame, in order, on the mixer thread.</summary>
    public event Action<AudioFrame>? FrameMixed;

    /// <summary>What is recorded: the selection, and how each selected device is doing.</summary>
    public AudioDeviceSupervisor Devices { get; }

    public long FramesProduced => Interlocked.Read(ref _framesProduced);

    public void Start()
    {
        _thread.Start();
    }

    /// <summary>
    /// Starts mixing and opening the selected devices, or stops mixing and closes them. Returns at
    /// once: devices open in the background, and join the mix when they are ready.
    /// </summary>
    public void SetActive(bool active)
    {
        Devices.SetActive(active);
        lock (_lock)
        {
            if (active == _active)
            {
                return;
            }

            _active = active;
            _nextFrame = -1;
        }

        if (active)
        {
            _wake.Set();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _wake.Set();
        bool stopped = Threads.Stop(_thread, TimeSpan.FromSeconds(2), "closing the audio devices all the same");
        Devices.Dispose(); // the mixer reads a closed device as silence
        if (stopped)
        {
            _wake.Dispose();
        }
    }

    private void MixLoop()
    {
        bool highResolutionTimer = false;
        try
        {
            Span<short> scratch = stackalloc short[PcmFormat.SamplesPerFrame];
            Span<int> sum = stackalloc int[PcmFormat.SamplesPerFrame];

            while (!_stopping)
            {
                bool active;
                lock (_lock)
                {
                    active = _active;
                }

                // Sleeping in 5 ms steps needs the 1 ms system timer; only ask for it while mixing.
                if (active != highResolutionTimer)
                {
                    _ = active ? TerraFX.Interop.Windows.Windows.timeBeginPeriod(1) : TerraFX.Interop.Windows.Windows.timeEndPeriod(1);
                    highResolutionTimer = active;
                }

                if (!active)
                {
                    _wake.Wait();
                    _wake.Reset();
                    continue;
                }

                while (TryMixNextFrame(scratch, sum) is { } frame)
                {
                    Interlocked.Increment(ref _framesProduced);
                    _handlers.Invoke(FrameMixed, frame); // a handler that throws must not end the mixing
                }

                Thread.Sleep(5);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Audio mixing stopped: {ex.Message}");
        }
        finally
        {
            if (highResolutionTimer)
            {
                TerraFX.Interop.Windows.Windows.timeEndPeriod(1);
            }
        }
    }

    /// <summary>
    /// For tests, with the mixer not started: mixes the next frame as the mixer thread would, if it
    /// is due by the clock; null if it is not (or the mixer is not active).
    /// </summary>
    internal AudioFrame? MixNext()
    {
        Span<short> scratch = stackalloc short[PcmFormat.SamplesPerFrame];
        Span<int> sum = stackalloc int[PcmFormat.SamplesPerFrame];
        return TryMixNextFrame(scratch, sum);
    }

    /// <summary>Mixes the next 20 ms window if it is far enough in the past to be complete.</summary>
    private AudioFrame? TryMixNextFrame(Span<short> scratch, Span<int> sum)
    {
        OpenAudioSources open = Devices.Current;
        lock (_lock)
        {
            if (!_active)
            {
                return null;
            }

            // A window is complete once the slowest open device has delivered it.
            long due = (_clock.Now - open.Latency) / PcmFormat.FrameDuration;
            if (_nextFrame < 0 || due - _nextFrame > 100)
            {
                // Just (re)started, or stalled for more than two seconds: begin at the present.
                _nextFrame = due;
            }

            if (_nextFrame >= due)
            {
                return null;
            }

            long firstSample = _nextFrame * PcmFormat.SamplesPerFrame;
            long start = _nextFrame * PcmFormat.FrameDuration;
            sum.Clear();

            // Nothing said during a pause, or while a redaction mutes the sound, is kept: not even the
            // part of a frame that runs into one; nor what the microphones or the speakers recorded while
            // they were paused on their own. The frame is still made, as silence where it has to be.
            long end = start + PcmFormat.FrameDuration;
            bool silenced = (_pauses?.Overlaps(start, end) ?? false) || (_privacy?.MutedDuring(start, end) ?? false);
            bool microphones = !silenced && !(_privacy?.Microphone.Overlaps(start, end) ?? false);
            bool speakers = !silenced && !(_privacy?.Speakers.Overlaps(start, end) ?? false);
            foreach (IAudioSource source in open.Sources)
            {
                if (source.Failure is not null || !(source.Kind == AudioDeviceKind.Input ? microphones : speakers))
                {
                    continue; // paused, or failed (it is replaced at the next check)
                }

                // A source closed since the snapshot was taken still reads: its timeline is only memory.
                source.Timeline.Read(firstSample, scratch);
                for (int i = 0; i < sum.Length; i++)
                {
                    sum[i] += scratch[i];
                }
            }

            short[] samples = new short[PcmFormat.SamplesPerFrame];
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = (short)Math.Clamp(sum[i], short.MinValue, short.MaxValue);
            }

            // While a redaction garbles the sound (and none mutes it), the mix is turned into a "wah-wah".
            bool garbled = !silenced && (_privacy?.GarbledDuring(start, end) ?? false);
            if (garbled)
            {
                _garbler.Process(samples);
            }
            else if (_garbling)
            {
                _garbler.Reset();
            }

            _garbling = garbled;
            var frame = new AudioFrame { Samples = samples, Timestamp = start };
            _nextFrame++;
            return frame;
        }
    }
}
