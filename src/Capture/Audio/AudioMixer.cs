
namespace Capture.Audio;

/// <summary>
/// Produces the application's audio: a steady stream of 20 ms frames of 48 kHz mono 16-bit PCM,
/// mixed from the open audio devices (recording devices, and playback devices by loopback), or
/// silence when none is open. When the recordings are split (<see cref="AudioChannels.Split"/>),
/// each frame also carries them in two channels: the recording devices' mix on the left and the
/// playback devices' on the right.
/// <para>
/// Each mix is the sum of its devices, brought into 16 bits by a <see cref="PeakLimiter"/> of its
/// own rather than clipped; the limiter looks a millisecond past the frame, so the mixer waits that
/// much longer before it mixes a window.
/// </para>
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
    // A frame's samples and the ones after it that the limiters look ahead to.
    private const int ReadLength = PcmFormat.SamplesPerFrame + PeakLimiter.Lookahead;

    private static readonly long LookaheadTime = PcmFormat.SampleToTime(PeakLimiter.Lookahead);

    /// <summary>
    /// How many frames (2 s) the mix may fall behind what is due before it gives up the gap and
    /// begins again at the present. The mixer thus asks the pauses and the redactions about times
    /// at most this much, plus the slowest device's latency and the look-ahead, behind real time:
    /// <see cref="PauseTimeline"/> keeps its pauses (a minute) for well longer than that, and must.
    /// </summary>
    internal const int MaxFramesBehind = 100;

    // How long the mixer thread sleeps between looks at the clock, in ms.
    private const int PollIntervalMs = 5;

    // The system timer resolution asked for while mixing, in ms: without it a 5 ms sleep takes ~15 ms.
    private const uint TimerResolutionMs = 1;

    // How long Dispose waits for the mixer thread to end before it closes the devices regardless.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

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

    // The mixer thread's, under _lock: one device's samples, the sums of the recording devices, of
    // the playback devices and of both (over a frame and what follows it), and the channels made
    // from them.
    private readonly short[] _read = new short[ReadLength];
    private readonly int[] _microphones = new int[ReadLength];
    private readonly int[] _speakers = new int[ReadLength];
    private readonly int[] _both = new int[ReadLength];
    private readonly Channel _mix = new();
    private readonly Channel _left = new();
    private readonly Channel _right = new();
    private readonly short[] _leftSamples = new short[PcmFormat.SamplesPerFrame];
    private readonly short[] _rightSamples = new short[PcmFormat.SamplesPerFrame];

    private long _framesProduced;
    private volatile bool _stopping;
    private bool _disposed;

    /// <param name="devices">The devices to mix from; the mixer owns them from here on.</param>
    /// <param name="pauses">When the recording is paused: audio captured then is replaced by silence.</param>
    /// <param name="privacy">
    /// What else is kept out: audio captured while a redaction mutes the sound is silence too, and
    /// so is the microphones' or the speakers' while they are paused on their own; while a
    /// redaction garbles the sound, the mix is garbled (<see cref="SpeechGarbler"/>). Each holds for
    /// both channels of split recordings.
    /// </param>
    /// <param name="channels">Whether the recordings are mono or split; viewers get the mono mix either way.</param>
    public AudioMixer(MediaClock clock, AudioDeviceSupervisor devices, PauseTimeline? pauses = null, Privacy? privacy = null, AudioChannels channels = AudioChannels.Mono)
    {
        _clock = clock;
        _pauses = pauses;
        _privacy = privacy;
        Channels = channels;
        Devices = devices;
        _thread = new Thread(MixLoop) { IsBackground = true, Name = "audio-mixer" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Raised for every 20 ms frame, in order, on the mixer thread.</summary>
    public event Action<AudioFrame>? FrameMixed;

    /// <summary>What is recorded: the selection, and how each selected device is doing.</summary>
    public AudioDeviceSupervisor Devices { get; }

    /// <summary>Whether the recordings are mono or split: what <see cref="AudioFrame.Recorded"/> holds.</summary>
    public AudioChannels Channels { get; }

    /// <summary>How many frames have been mixed and handed to <see cref="FrameMixed"/> so far. Threads: any.</summary>
    public long FramesProduced => Interlocked.Read(ref _framesProduced);

    /// <summary>
    /// Starts the mixer thread; call it once. Nothing is mixed, and no device opened, until
    /// <see cref="SetActive"/> turns it on.
    /// </summary>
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

    /// <summary>
    /// Stops the mixer thread, waiting up to 2 s for it, and then closes the devices (<see cref="Devices"/>)
    /// whether it stopped or not. Blocks; no <see cref="FrameMixed"/> is raised once it has returned,
    /// unless the thread did not stop in time.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _wake.Set();
        bool stopped = Threads.Stop(_thread, StopTimeout, "closing the audio devices all the same");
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
                    _ = active ? TerraFX.Interop.Windows.Windows.timeBeginPeriod(TimerResolutionMs) : TerraFX.Interop.Windows.Windows.timeEndPeriod(TimerResolutionMs);
                    highResolutionTimer = active;
                }

                if (!active)
                {
                    _wake.Wait();
                    _wake.Reset();
                    continue;
                }

                while (TryMixNextFrame() is { } frame)
                {
                    Interlocked.Increment(ref _framesProduced);
                    _handlers.Invoke(FrameMixed, frame); // a handler that throws must not end the mixing
                }

                Thread.Sleep(PollIntervalMs);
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
                TerraFX.Interop.Windows.Windows.timeEndPeriod(TimerResolutionMs);
            }
        }
    }

    /// <summary>
    /// For tests, with the mixer not started: mixes the next frame as the mixer thread would, if it
    /// is due by the clock; null if it is not (or the mixer is not active).
    /// </summary>
    internal AudioFrame? MixNext() => TryMixNextFrame();

    /// <summary>Mixes the next 20 ms window if it is far enough in the past to be complete.</summary>
    private AudioFrame? TryMixNextFrame()
    {
        OpenAudioSources open = Devices.Current;
        lock (_lock)
        {
            if (!_active)
            {
                return null;
            }

            // A window is complete once the slowest open device has delivered it, and the
            // millisecond after it that the limiters look ahead to.
            long due = (_clock.Now - open.Latency - LookaheadTime) / PcmFormat.FrameDuration;
            if (_nextFrame < 0 || due - _nextFrame > MaxFramesBehind)
            {
                // Just (re)started, or stalled for more than two seconds: begin at the present,
                // with nothing before it to follow on from.
                _nextFrame = due;
                _mix.Restart();
                _left.Restart();
                _right.Restart();
            }

            if (_nextFrame >= due)
            {
                return null;
            }

            long firstSample = _nextFrame * PcmFormat.SamplesPerFrame;
            long start = _nextFrame * PcmFormat.FrameDuration;
            long end = start + PcmFormat.FrameDuration;

            // What the limiters look ahead to is the next frame's sound, kept out as it will be.
            Heard now = WhatIsHeard(start, end);
            Heard next = WhatIsHeard(end, end + PcmFormat.FrameDuration);
            _microphones.AsSpan().Clear();
            _speakers.AsSpan().Clear();
            foreach (IAudioSource source in open.Sources)
            {
                if (source.Failure is not null)
                {
                    continue; // failed: it is replaced at the next check
                }

                bool input = source.Kind == AudioDeviceKind.Input;
                int from = (input ? now.Microphones : now.Speakers) ? 0 : PcmFormat.SamplesPerFrame;
                int to = (input ? next.Microphones : next.Speakers) ? ReadLength : PcmFormat.SamplesPerFrame;
                if (from >= to)
                {
                    continue; // paused, now and next
                }

                // A source closed since the snapshot was taken still reads: its timeline is only memory.
                source.Timeline.Read(firstSample, _read);
                int[] sum = input ? _microphones : _speakers;
                for (int i = from; i < to; i++)
                {
                    sum[i] += _read[i];
                }
            }

            for (int i = 0; i < ReadLength; i++)
            {
                _both[i] = _microphones[i] + _speakers[i];
            }

            short[] samples = new short[PcmFormat.SamplesPerFrame];
            _mix.Make(_both, now.Garbled, samples);
            short[] recorded = samples;
            if (Channels == AudioChannels.Split)
            {
                _left.Make(_microphones, now.Garbled, _leftSamples);
                _right.Make(_speakers, now.Garbled, _rightSamples);
                recorded = new short[2 * PcmFormat.SamplesPerFrame];
                for (int i = 0; i < PcmFormat.SamplesPerFrame; i++)
                {
                    recorded[2 * i] = _leftSamples[i];
                    recorded[2 * i + 1] = _rightSamples[i];
                }
            }

            var frame = new AudioFrame { Samples = samples, Recorded = recorded, Timestamp = start };
            _nextFrame++;
            return frame;
        }
    }

    /// <summary>
    /// What of the sound is kept from <paramref name="start"/> to <paramref name="end"/>. Nothing said
    /// during a pause, or while a redaction mutes the sound, is kept: not even the part of a frame
    /// that runs into one; nor what the microphones or the speakers recorded while they were paused
    /// on their own. The frame is still made, as silence where it has to be. While a redaction
    /// garbles the sound (and none mutes it), it is garbled.
    /// </summary>
    private Heard WhatIsHeard(long start, long end)
    {
        bool silenced = (_pauses?.Overlaps(start, end) ?? false) || (_privacy?.MutedDuring(start, end) ?? false);
        return new Heard(
            Microphones: !silenced && !(_privacy?.Microphone.Overlaps(start, end) ?? false),
            Speakers: !silenced && !(_privacy?.Speakers.Overlaps(start, end) ?? false),
            Garbled: !silenced && (_privacy?.GarbledDuring(start, end) ?? false));
    }

    /// <summary>Whether the recording devices and the playback devices are heard in a window, and whether the sound is garbled.</summary>
    private readonly record struct Heard(bool Microphones, bool Speakers, bool Garbled);

    /// <summary>
    /// One channel the mixer makes (the mix, or one side of split recordings): its sum limited to
    /// 16 bits and, while a redaction garbles the sound, turned into a "wah-wah". Each has its own
    /// limiter and garbler, which carry on from one frame to the next.
    /// </summary>
    private sealed class Channel
    {
        private readonly PeakLimiter _limiter = new();
        private readonly SpeechGarbler _garbler = new();
        private bool _garbling;

        /// <summary>The frame's samples, from the sum over the frame and the look-ahead that follows it.</summary>
        public void Make(int[] sum, bool garbled, Span<short> output)
        {
            _limiter.Process(sum.AsSpan(0, PcmFormat.SamplesPerFrame), sum.AsSpan(PcmFormat.SamplesPerFrame), output);
            if (garbled)
            {
                _garbler.Process(output);
            }
            else if (_garbling)
            {
                _garbler.Reset();
            }

            _garbling = garbled;
        }

        /// <summary>The next frame does not follow on from the last.</summary>
        public void Restart() => _limiter.Reset();
    }
}
