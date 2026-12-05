using System.Collections.Concurrent;
using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// How a pipeline encodes, the same for every stream (made by <see cref="Options.ToVideoSettings"/>).
/// A pipeline takes it when it is made; while it runs, the bit rate and the JPEG quality change
/// through <see cref="VideoPipeline.SetBitrate"/> and <see cref="VideoPipeline.SetJpegQuality"/>,
/// not through this. The frame rate is not part of it: each pipeline is given its own, the screens'
/// or the camera's, and follows changes of it (the limits are <see cref="MinFps"/> and <see cref="MaxFps"/>).
/// </summary>
/// <param name="BitrateBps">The H.264 bit rate to begin with, in bits per second; null to work one out from the video's size and frame rate.</param>
/// <param name="GopSeconds">How often a key frame comes, in seconds.</param>
/// <param name="Encoder">Which H.264 encoder to use: a hardware one, the software one, or the hardware one if it works.</param>
/// <param name="MaxWidth">The largest video width; null for no limit beyond the encoders'.</param>
/// <param name="MaxHeight">The largest video height; null for no limit beyond the encoders'.</param>
/// <param name="JpegQuality">The JPEG quality to begin with, 1-100.</param>
internal sealed record VideoSettings(
    int? BitrateBps,
    double GopSeconds,
    H264Profile Profile,
    EncoderPreference Encoder,
    int? MaxWidth,
    int? MaxHeight,
    int JpegQuality)
{
    /// <summary>The lowest frame rate, for --fps, --camera-fps and viewers alike.</summary>
    public const int MinFps = 1;

    /// <summary>The highest frame rate.</summary>
    public const int MaxFps = 60;

    /// <summary>The lowest H.264 bit rate, in kbit/s, for --bitrate and viewers alike.</summary>
    public const int MinBitrateKbps = 100;

    /// <summary>The highest H.264 bit rate, in kbit/s.</summary>
    public const int MaxBitrateKbps = 100_000;

    /// <summary>The lowest JPEG quality, for --jpeg-quality and viewers alike.</summary>
    public const int MinJpegQuality = 1;

    /// <summary>The highest JPEG quality.</summary>
    public const int MaxJpegQuality = 100;
}

/// <summary>Running totals for the video path; subtract two snapshots to get rates.</summary>
internal readonly record struct VideoStats(
    long FramesCaptured,
    long FramesEncoded,
    long FramesDropped,
    long KeyFrames,
    long BytesEncoded,
    long JpegFrames,
    long JpegBytes,
    double CaptureMs,
    double ConvertMs,
    double EncodeMs,
    double JpegMs,
    double CopyMs,
    double DeliverMs,
    double LatencyMs,
    long JpegReplaced,
    long FramesUnchanged);

/// <summary>
/// One video stream: a frame source (a screen, the whole desktop or a camera) → BGRX frame → H.264 and/or JPEG.
/// <para>
/// One thread captures at the frame rate and hands each frame to whichever encoders are wanted at
/// that moment; each encoder has its own thread, so a slow encode never delays the next screen
/// grab. An encoder that cannot keep up drops frames rather than queueing them, which keeps the
/// output live. When neither encoder is wanted, or the stream is paused, nothing is captured at
/// all, and a camera is closed (its light goes off).
/// </para>
/// <para>
/// Threads and what they own:
/// <list type="bullet">
/// <item>The capture thread reads the frame source and queues frames. It alone opens and closes
/// the source (<see cref="IFrameSource.SetActive"/>), from the demand and whether it is paused.</item>
/// <item>The H.264 thread converts and encodes. It alone replaces the encoder (on a frame rate
/// change or a hardware failure), so it alone writes <c>_encoder</c>, <c>_config</c> and
/// <c>_encoderPreference</c>; other threads only read the current values.</item>
/// <item>The JPEG thread encodes pictures.</item>
/// <item>Callers (the capture session) set the demand, the frame rate and the bit rate from any
/// thread. The capture thread follows a new frame rate at once; the H.264 thread notices that the
/// settings differ from its encoder's and replaces the encoder before the next frame. When only a
/// hardware encoder is allowed and it refuses them, the H.264 thread takes the request back, unless
/// another came in meanwhile.</item>
/// </list>
/// <see cref="FrameEncoded"/> is raised on whichever thread the encoder delivers on: the H.264
/// thread, a hardware encoder's event thread, or the thread disposing an encoder that is drained.
/// </para>
/// </summary>
internal sealed unsafe class VideoPipeline : IDisposable
{
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How often a JPEG picture of an unchanged source is sent all the same (session clock), so
    /// that a viewer who joins, or missed a picture, has the current one within a second.
    /// </summary>
    private const long JpegRefreshInterval = MediaClock.TicksPerSecond;

    // Long enough for an encoder being replaced (a hardware encoder's self-test takes up to three seconds).
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly VideoSettings _settings;
    private readonly MediaClock _clock;
    private readonly Func<H264EncoderConfig, EncoderPreference, H264Encoder> _createEncoder;
    private readonly IFrameSource _capturer;
    private readonly PauseTimeline? _pauses;
    private readonly PauseCard _card;
    private readonly Privacy? _privacy;
    private readonly RedactionMask? _mask;   // a screen stream's: the redactions and paused screens over it (a camera has none)
    private readonly Action<IntPtr>? _paint; // paints _mask over a copied picture
    private readonly VideoConverter _converter;
    private readonly BlockingCollection<(ComPtr<IMFSample> Sample, long Timestamp)> _h264Queue = new(boundedCapacity: 2);
    private readonly ManualResetEventSlim _demand = new(false);
    private readonly AutoResetEvent _jpegSignal = new(false);
    private readonly HandlerGuard _jpegHandlers = new("The JPEG picture handler");
    private readonly Thread _captureThread;
    private readonly Thread _h264Thread;
    private readonly Thread _jpegThread;

    // The size of the video, H.264 and JPEG alike (see ChooseOutputSize).
    private readonly int _width;
    private readonly int _height;

    private volatile H264Encoder _encoder;
    private volatile H264EncoderConfig _config;

    // The bit rate asked for (_bitrateBps) that _config was made from: AutomaticBitrate, or a rate.
    // The H.264 thread's.
    private int _configBitrate;

    // Which kind of encoder to create when the frame rate changes. Starts as configured; becomes
    // Software once this stream has had to use the software encoder (no usable hardware encoder, or
    // one that failed while running), so that a change does not search for hardware encoders again.
    private EncoderPreference _encoderPreference;
    private PendingFrame? _jpegPending;
    private volatile string? _captureProblem;
    private volatile int _frameRate;
    private volatile int _bitrateBps;  // AutomaticBitrate: worked out from the size and frame rate
    private volatile int _jpegQuality;

    private const int AutomaticBitrate = -1;
    private volatile bool _wantH264;
    private volatile bool _wantJpeg;
    private bool _sourceActive; // the capture thread's: what the source was last told by SetActive
    private volatile bool _stopping;
    private volatile bool _disposed;
    private bool _started;

    private long _framesCaptured;
    private long _framesEncoded;
    private long _framesDropped;
    private long _keyFrames;
    private long _bytesEncoded;
    private long _jpegFrames;
    private long _jpegBytes;
    private long _captureTicks;
    private long _convertTicks;
    private long _encodeTicks;
    private long _jpegTicks;
    private long _copyTicks;          // copying captured pictures for the encoders, apart from capturing them
    private long _deliverTicks;       // handing encoded frames to the recorder and the viewers
    private long _inlineDeliverTicks; // the part of that on the H.264 thread, which encodeTicks includes
    private long _latencyTicks;       // from capture to encoded frame, summed over the frames (session clock)
    private long _jpegReplaced;       // JPEG pictures replaced by a newer one before the encoder took them
    private long _framesUnchanged;    // captures the source said were the same picture as the one before

    // The last picture converted for H.264, kept so that an unchanged picture can be encoded again
    // without being copied and converted again. Only the H.264 thread uses it.
    private IMFSample* _lastConverted;

    /// <param name="source">What to capture. The pipeline owns it from here on, and disposes it, even if this throws.</param>
    /// <param name="fps">The frame rate to begin with (<see cref="SetFrameRate"/> changes it).</param>
    /// <param name="createEncoder">
    /// Makes the H.264 encoder for a configuration: <see cref="H264Encoders.Create"/>, unless a test
    /// puts a simulated hardware encoder here. The software encoder that takes over from a failed
    /// hardware encoder is always the real one.
    /// </param>
    /// <param name="pauses">When the recording is paused: then the stream shows the PAUSED card instead of the picture.</param>
    /// <param name="privacy">
    /// What else to keep out of the stream: for a screen stream (an <see cref="IScreenSource"/>),
    /// the redactions and the screens paused on their own; for the camera, whether it is paused.
    /// </param>
    public VideoPipeline(
        IFrameSource source,
        int fps,
        VideoSettings settings,
        MediaClock clock,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? createEncoder = null,
        PauseTimeline? pauses = null,
        Privacy? privacy = null)
    {
        _settings = settings;
        _clock = clock;
        _pauses = pauses;
        _privacy = privacy;
        _createEncoder = createEncoder ?? H264Encoders.Create;
        _capturer = source;
        _frameRate = fps;
        _bitrateBps = settings.BitrateBps ?? AutomaticBitrate;
        _jpegQuality = settings.JpegQuality;

        try
        {
            if (privacy is not null && source is IScreenSource screen)
            {
                _mask = new RedactionMask(
                    new DesktopRect(screen.Area.Left, screen.Area.Top, source.Width, source.Height),
                    [.. screen.Area.Displays.Select(display => (display.Number, new DesktopRect(display.Left, display.Top, display.Width, display.Height)))]);
                _paint = pixels => _mask.Paint((byte*)pixels);
            }

            (_width, _height) = ChooseOutputSize(source.Width, source.Height, source.Name, settings);
            _configBitrate = _bitrateBps;
            _config = CreateConfig(fps, _configBitrate);
            _card = new PauseCard(source.Width, source.Height);
            _converter = VideoConverter.ToNv12(_capturer.Width, _capturer.Height, _width, _height, _config.Bt709);
            try
            {
                _encoder = _createEncoder(_config, settings.Encoder);
                _encoder.FrameEncoded += OnFrameEncoded;
                _encoderPreference = _encoder.IsHardware ? settings.Encoder : EncoderPreference.Software;
            }
            catch
            {
                _converter.Dispose();
                throw;
            }
        }
        catch
        {
            _card?.Dispose();
            _capturer.Dispose();
            throw;
        }

        Stream = new EncodedStream(source.Id, source.Number, () => _config, RequestKeyFrame);
        _captureThread = NewThread(CaptureLoop, $"{source.Id}-capture");
        _h264Thread = NewThread(H264Loop, $"{source.Id}-h264");
        _jpegThread = NewThread(JpegLoop, $"{source.Id}-jpeg");
    }

    /// <summary>Raised for every H.264 frame, in order.</summary>
    public event Action<EncodedVideoFrame>? FrameEncoded;

    /// <summary>Raised for every JPEG picture, in order.</summary>
    public event Action<JpegFrame>? JpegEncoded;

    /// <summary>Raised once if the pipeline stops because of an unrecoverable error.</summary>
    public event Action<Exception>? Faulted;

    /// <summary>The stream id: "screen1", "desktop", "camera".</summary>
    public string Id => _capturer.Id;

    /// <summary>The stream as the recorder and the viewers see it: the same object for as long as this pipeline lasts.</summary>
    public EncodedStream Stream { get; }

    public string Name => _capturer.Name;

    /// <summary>What the pictures come from.</summary>
    public IFrameSource Source => _capturer;

    /// <summary>Whether anything is using this stream, so that it is being captured.</summary>
    public bool IsCapturing => _wantH264 || _wantJpeg;

    /// <summary>The configuration of the H.264 stream being produced.</summary>
    public H264EncoderConfig Config => _config;

    /// <summary>The capture frame rate, including a change that has been asked for but not yet reached the encoder.</summary>
    public int FrameRate => _frameRate;

    public string CaptureMethod => _capturer.Method;

    public string EncoderName => _encoder.Name;

    public bool EncoderIsHardware => _encoder.IsHardware;

    /// <summary>
    /// Why the stream's pictures are not what they should be: the last capture failed (the lock
    /// screen, a camera that stopped), or the source has a lasting problem. Null when all is well.
    /// A failed capture is forgotten while nothing is captured.
    /// </summary>
    public string? Problem => _captureProblem ?? _capturer.Problem;

    public void Start()
    {
        _started = true;
        _h264Thread.Start();
        _jpegThread.Start();
        _captureThread.Start();
    }

    /// <summary>Says which outputs currently have someone using them. With neither, capture stops.</summary>
    public void SetDemand(bool h264, bool jpeg)
    {
        if (_disposed)
        {
            return; // a stream being replaced after a layout change
        }

        if (h264 && !_wantH264)
        {
            // Whoever just started consuming needs a picture it can decode from.
            _encoder.RequestKeyFrame();
        }

        _wantH264 = h264;
        _wantJpeg = jpeg;

        try
        {
            // The capture thread opens or closes the source: only it knows whether the stream is paused.
            if (h264 || jpeg)
            {
                _demand.Set();
            }
            else
            {
                _demand.Reset();
            }
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check above and here.
        }
    }

    /// <summary>
    /// Changes the frame rate while running. Capture follows immediately; the H.264 encoder is
    /// replaced by one configured for the new rate before the next frame it encodes.
    /// </summary>
    public void SetFrameRate(int fps) => _frameRate = fps;

    /// <summary>
    /// Changes the H.264 bit rate while running (null: worked out from the size and frame rate). As
    /// with the frame rate, the encoder is replaced before the next frame it encodes.
    /// </summary>
    public void SetBitrate(int? bitrateBps) => _bitrateBps = bitrateBps ?? AutomaticBitrate;

    /// <summary>Changes the JPEG pictures' quality, 1-100, from the next picture on.</summary>
    public void SetJpegQuality(int quality) => _jpegQuality = quality;

    public void RequestKeyFrame() => _encoder.RequestKeyFrame();

    public VideoStats GetStats()
    {
        double toMs = 1000.0 / Stopwatch.Frequency;
        return new VideoStats(
            Interlocked.Read(ref _framesCaptured),
            Interlocked.Read(ref _framesEncoded),
            Interlocked.Read(ref _framesDropped) + (_disposed ? 0 : _encoder.DroppedInputs), // a retired encoder's count is already in
            Interlocked.Read(ref _keyFrames),
            Interlocked.Read(ref _bytesEncoded),
            Interlocked.Read(ref _jpegFrames),
            Interlocked.Read(ref _jpegBytes),
            Interlocked.Read(ref _captureTicks) * toMs,
            Interlocked.Read(ref _convertTicks) * toMs,
            (Interlocked.Read(ref _encodeTicks) - Interlocked.Read(ref _inlineDeliverTicks)) * toMs,
            Interlocked.Read(ref _jpegTicks) * toMs,
            Interlocked.Read(ref _copyTicks) * toMs,
            Interlocked.Read(ref _deliverTicks) * toMs,
            MediaClock.ToMilliseconds(Interlocked.Read(ref _latencyTicks)),
            Interlocked.Read(ref _jpegReplaced),
            Interlocked.Read(ref _framesUnchanged));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _demand.Set();
        _jpegSignal.Set();

        if (_started)
        {
            // What a stuck thread may still be using is left alone (see Threads.Stop).
            string leaving = $"leaving {Name}'s capture and encoders behind";
            bool stopped = Threads.Stop(_captureThread, StopTimeout, leaving);
            _h264Queue.CompleteAdding();
            stopped &= Threads.Stop(_h264Thread, StopTimeout, leaving);
            stopped &= Threads.Stop(_jpegThread, StopTimeout, leaving);
            if (!stopped)
            {
                return;
            }
        }

        while (_h264Queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) item))
        {
            item.Sample.Dispose();
        }

        Interlocked.Exchange(ref _jpegPending, null)?.Release();

        RetireEncoder(drain: true);
        Com.Release(_lastConverted);
        _lastConverted = null;
        _converter.Dispose();
        _capturer.Dispose();
        _card.Dispose();
        _h264Queue.Dispose();
        _demand.Dispose();
        _jpegSignal.Dispose();
    }

    private static Thread NewThread(ThreadStart start, string name)
    {
        var thread = new Thread(start) { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.MTA);
        return thread;
    }

    /// <summary>
    /// The video size: the picture's own size, scaled down (never up, keeping the shape) to fit
    /// within the configured maximums and what H.264 encoders accept, with the rules of
    /// <see cref="VideoSize"/>.
    /// </summary>
    internal static (int Width, int Height) ChooseOutputSize(int width, int height, string name, VideoSettings settings)
    {
        double scale = VideoSize.FitScale(width, height, settings.MaxWidth ?? int.MaxValue, settings.MaxHeight ?? int.MaxValue);
        double encoderLimit = VideoSize.FitScale(width, height, VideoSize.MaxEncodeWidth, VideoSize.MaxEncodeHeight);
        if (encoderLimit < scale)
        {
            scale = encoderLimit;
            Log.Info($"{name} is larger than H.264 encoders accept; its video is scaled to {VideoSize.Even(width * scale)}x{VideoSize.Even(height * scale)}.");
        }

        return (VideoSize.Even(width * scale), VideoSize.Even(height * scale));
    }

    /// <summary>The largest video the settings allow: their maximums, within what H.264 encoders accept (see <see cref="ChooseOutputSize"/>).</summary>
    internal static (int Width, int Height) MaxOutputSize(VideoSettings settings) =>
        (Math.Min(settings.MaxWidth ?? int.MaxValue, VideoSize.MaxEncodeWidth), Math.Min(settings.MaxHeight ?? int.MaxValue, VideoSize.MaxEncodeHeight));

    /// <summary>The encoder settings for <paramref name="fps"/> and a requested bit rate (<see cref="AutomaticBitrate"/>, or bits per second).</summary>
    private H264EncoderConfig CreateConfig(int fps, int chosen)
    {
        // Without an explicit bit rate: about 0.07 bits per pixel per frame, which keeps text sharp at
        // screen-content motion levels and scales the bit rate down with the frame rate.
        int bitrate = chosen != AutomaticBitrate ? chosen : (int)Math.Clamp((double)_width * _height * fps * 0.07, 500_000, 20_000_000);
        int gopFrames = Math.Max(1, (int)Math.Round(_settings.GopSeconds * fps));
        return new H264EncoderConfig(_width, _height, fps, bitrate, gopFrames, _settings.Profile);
    }

    /// <summary>Opens or closes the source (a camera's light goes on or off), when that changes. The capture thread only.</summary>
    private void SetSourceActive(bool active)
    {
        if (active != _sourceActive)
        {
            _sourceActive = active;
            _capturer.SetActive(active);
        }
    }

    private void CaptureLoop()
    {
        TerraFX.Interop.Windows.Windows.timeBeginPeriod(1);
        try
        {
            long next = _clock.Now;
            bool unavailable = false;

            // Whether the encoders have the current picture: then an unchanged one need not be
            // copied again. H.264 re-encodes the picture it has; JPEG viewers keep theirs, with a
            // fresh one at least every JpegRefreshInterval.
            bool h264HasPicture = false;
            bool jpegHasPicture = false;
            long jpegSentAt = 0;

            while (!_stopping)
            {
                bool wantH264 = _wantH264;
                bool wantJpeg = _wantJpeg;
                if (!wantH264 && !wantJpeg)
                {
                    // Nobody is recording or watching: leave the source alone until someone is. The
                    // wait is bounded because SetDemand can reset the event just after Dispose set it.
                    SetSourceActive(false);
                    _demand.Wait(IdleCheckInterval);
                    _captureProblem = null; // nothing is known about pictures nobody takes
                    next = _clock.Now;
                    h264HasPicture = false;
                    jpegHasPicture = false;
                    continue;
                }

                long now = _clock.Now;
                long wait = next - now;
                long currentInterval = MediaClock.TicksPerSecond / _frameRate;
                if (wait > currentInterval)
                {
                    // The frame rate just went up: the next frame is due sooner than the old schedule says.
                    next = now + currentInterval;
                    wait = currentInterval;
                }

                if (wait > 0)
                {
                    if (wait > 20_000)
                    {
                        // Sleep in short steps so that a change of frame rate or demand is picked up promptly.
                        Thread.Sleep((int)Math.Min(wait / 10_000 - 1, 50));
                    }
                    else
                    {
                        Thread.Yield();
                    }

                    continue;
                }

                long started = Stopwatch.GetTimestamp();
                bool hasPicture;
                bool changed;

                // What is kept out of the picture as it is taken; a change means the picture has to be sent again.
                ScreenPrivacy? screens = _mask is not null ? _privacy!.Screens : null;
                bool redactionsChanged = screens is not null && _mask!.Update(screens);
                PauseReason? paused = _pauses?.At(now)
                    ?? (screens is not null ? _mask!.PausedFor(screens) : null)
                    ?? (_capturer.Kind == SourceKind.Camera ? _privacy?.Camera : null);
                if (paused is { } reason)
                {
                    // Paused (the recording, or this stream on its own): the card, never the picture. The
                    // source is not even asked for one, and is closed once the card has its last picture.
                    changed = _card.Show(reason, _capturer, _mask);
                    SetSourceActive(false);
                    hasPicture = true;
                }
                else
                {
                    SetSourceActive(true);
                    bool captured = _capturer.Capture(out string? problem);
                    hasPicture = _capturer.HasPicture;
                    changed = _card.Hide() | _capturer.Changed | redactionsChanged; // after the card, the picture has to be sent again
                    _captureProblem = captured ? null : problem ?? "it cannot be captured right now";
                    if (captured != !unavailable)
                    {
                        unavailable = !captured;
                        if (unavailable)
                        {
                            Log.Warn($"{Name} cannot be captured right now ({problem}); {(hasPicture ? "repeating the last frame" : "waiting")} until it can.");
                        }
                        else
                        {
                            Log.Info($"{Name} is being captured again.");
                        }
                    }
                }

                long capturedAt = Stopwatch.GetTimestamp();
                long interval = MediaClock.TicksPerSecond / _frameRate;
                if (!hasPicture)
                {
                    // A camera that is still starting: nothing to send yet, not even black.
                    Interlocked.Add(ref _captureTicks, capturedAt - started);
                    next = now + interval;
                    continue;
                }

                if (!changed)
                {
                    Interlocked.Increment(ref _framesUnchanged);
                }

                if (!wantH264)
                {
                    h264HasPicture = false;
                }
                else if (!changed && h264HasPicture)
                {
                    // No sample: the H.264 thread encodes the last picture again, at this time.
                    if (!_h264Queue.TryAdd((default, now)))
                    {
                        Interlocked.Increment(ref _framesDropped);
                    }
                }
                else
                {
                    ComPtr<IMFSample> sample = Com.Own(CopyFrame(now, interval));
                    h264HasPicture = _h264Queue.TryAdd((sample, now));
                    if (!h264HasPicture)
                    {
                        // Dropped: the next picture has to be sent in full, even if it is the same.
                        sample.Dispose();
                        Interlocked.Increment(ref _framesDropped);
                    }
                }

                if (!wantJpeg)
                {
                    jpegHasPicture = false;
                }
                else if (changed || !jpegHasPicture || now - jpegSentAt >= JpegRefreshInterval)
                {
                    jpegHasPicture = true;
                    jpegSentAt = now;

                    // One slot, newest frame wins: JPEG viewers get the latest picture the encoder has time for.
                    var pending = new PendingFrame(CopyFrame(now, interval), now);
                    if (Interlocked.Exchange(ref _jpegPending, pending) is { } replaced)
                    {
                        replaced.Release();
                        Interlocked.Increment(ref _jpegReplaced);
                    }

                    _jpegSignal.Set();
                }

                Interlocked.Add(ref _captureTicks, capturedAt - started);
                Interlocked.Add(ref _copyTicks, Stopwatch.GetTimestamp() - capturedAt);
                Interlocked.Increment(ref _framesCaptured);

                next += interval;
                if (now - next > interval)
                {
                    // More than a frame behind schedule (a stall): restart the schedule from here
                    // instead of bursting to catch up.
                    next = now + interval;
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            TerraFX.Interop.Windows.Windows.timeEndPeriod(1);
        }
    }

    /// <summary>
    /// A new sample around the buffer of an earlier one, with a time of its own. The buffer is only
    /// read from once the converter has filled it, so samples can share it.
    /// </summary>
    private static IMFSample* Repeat(IMFSample* earlier, long timestamp, long duration)
    {
        IMFMediaBuffer* buffer = null;
        Mf.Check(earlier->GetBufferByIndex(0, &buffer), "IMFSample.GetBufferByIndex");
        try
        {
            IMFSample* sample = Mf.CreateSample(buffer);
            sample->SetSampleTime(timestamp);
            sample->SetSampleDuration(duration);
            return sample;
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <summary>
    /// A sample holding a copy of the picture just taken, with the redactions painted over it, or of
    /// the PAUSED card (which has them already): the capturer reuses its buffer for the next one.
    /// </summary>
    private IMFSample* CopyFrame(long timestamp, long duration)
    {
        if (_card.Showing is not null)
        {
            return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_card.Pixels, _capturer.SizeInBytes), timestamp, duration);
        }

        Action<IntPtr>? paint = _mask is { IsEmpty: false } ? _paint : null;
        return Mf.CreateSample(new ReadOnlySpan<byte>((void*)_capturer.Pixels, _capturer.SizeInBytes), timestamp, duration, paint);
    }

    private void H264Loop()
    {
        try
        {
            foreach ((ComPtr<IMFSample> sample, long timestamp) in _h264Queue.GetConsumingEnumerable())
            {
                IMFSample* converted;
                long started;
                try
                {
                    FollowSettings(); // not timed: setting up an encoder is not converting
                    started = Stopwatch.GetTimestamp();
                    if (sample.Get() is null)
                    {
                        // The picture has not changed: the last one is encoded again, at this time.
                        if (_lastConverted is null)
                        {
                            continue;
                        }

                        converted = Repeat(_lastConverted, timestamp, _config.FrameDuration);
                    }
                    else
                    {
                        converted = _converter.Convert(sample.Get(), timestamp, _config.FrameDuration);
                        Com.Release(_lastConverted);
                        ((IUnknown*)converted)->AddRef(); // one reference kept here, one handed to the encoder
                        _lastConverted = converted;
                    }
                }
                finally
                {
                    sample.Dispose();
                }

                long convertedAt = Stopwatch.GetTimestamp();
                EncodeWithFallback(converted);

                Interlocked.Add(ref _convertTicks, convertedAt - started);
                Interlocked.Add(ref _encodeTicks, Stopwatch.GetTimestamp() - convertedAt);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    /// <summary>
    /// Switches to an encoder for a newly requested frame rate or bit rate. An encoder's frame rate,
    /// rate control and GOP length are fixed when it is set up, so a change means a new encoder;
    /// its first frame is a key frame, and consumers carry on from there.
    /// </summary>
    private void FollowSettings()
    {
        int fps = _frameRate;
        int chosen = _bitrateBps;
        H264EncoderConfig pending = CreateConfig(fps, chosen);
        if (pending == _config)
        {
            _configBitrate = chosen; // the same rate, now asked for as a number, or as automatic
            return;
        }

        RetireEncoder(drain: true);
        H264Encoder replacement;
        try
        {
            replacement = _createEncoder(pending, _encoderPreference);
        }
        catch (Exception ex) when (_settings.Encoder == EncoderPreference.Auto && _encoderPreference != EncoderPreference.Software)
        {
            Log.Warn($"{Name}: no hardware encoder for {fps} fps at {pending.BitrateBps / 1000} kbit/s ({ex.Message}); switching to the software encoder.");
            replacement = H264Encoders.CreateSoftware(pending);
        }
        catch (Exception ex) when (_settings.Encoder == EncoderPreference.Hardware)
        {
            // Only a hardware encoder is allowed: carry on as it was working, and take back the
            // request, so that it is not tried again at every frame and the state says what runs.
            // Only if nobody has asked for something else meanwhile: that is tried next.
            Log.Warn($"{Name}: the hardware encoder cannot run at {fps} fps and {pending.BitrateBps / 1000} kbit/s ({ex.Message}); staying at {_config.Fps} fps and {_config.BitrateBps / 1000} kbit/s.");
            Interlocked.CompareExchange(ref _frameRate, _config.Fps, fps);
            Interlocked.CompareExchange(ref _bitrateBps, _configBitrate, chosen);
            pending = _config;
            chosen = _configBitrate;
            replacement = _createEncoder(pending, _encoderPreference);
        }

        if (!replacement.IsHardware)
        {
            _encoderPreference = EncoderPreference.Software;
        }

        _config = pending;
        _configBitrate = chosen;
        UseEncoder(replacement);
        Log.Debug($"{Name}: {pending.Fps} fps, {pending.BitrateBps / 1000} kbit/s, {replacement.Name}.");
    }

    /// <summary>
    /// Shuts the current encoder down. With <paramref name="drain"/>, the frames it is still holding
    /// come out first and reach the recorder and the viewers like any other: that is why it is
    /// disposed while still subscribed, and unsubscribed only afterwards. (Unsubscribing first would
    /// silently cut the end off every recording at each frame rate change and at shutdown.)
    /// </summary>
    private void RetireEncoder(bool drain)
    {
        H264Encoder old = _encoder;
        old.Close(drain);
        old.FrameEncoded -= OnFrameEncoded;

        // Its count of dropped frames would otherwise disappear with it.
        Interlocked.Add(ref _framesDropped, old.DroppedInputs);
    }

    /// <summary>Makes <paramref name="encoder"/> the current encoder; called after <see cref="RetireEncoder"/>.</summary>
    private void UseEncoder(H264Encoder encoder)
    {
        encoder.FrameEncoded += OnFrameEncoded;
        _encoder = encoder;
    }

    /// <summary>
    /// Encodes a frame. If a hardware encoder fails while streaming (driver reset, device lost),
    /// the software encoder takes over; the stream continues from its first key frame.
    /// </summary>
    private void EncodeWithFallback(IMFSample* sample)
    {
        try
        {
            _encoder.Encode(sample);
        }
        catch (Exception ex) when (_encoder.IsHardware && _settings.Encoder == EncoderPreference.Auto)
        {
            Log.Warn($"{Name}: hardware encoder '{_encoder.Name}' failed ({ex.Message}); switching to the software encoder.");

            // A failed encoder has nothing worth draining.
            RetireEncoder(drain: false);
            _encoderPreference = EncoderPreference.Software;
            UseEncoder(H264Encoders.CreateSoftware(_config));
        }
    }

    /// <summary>
    /// Encodes the newest picture whenever there is one. A picture that cannot be encoded or
    /// delivered is skipped, and the encoder is made afresh for the next: JPEG only serves viewers,
    /// so its failures must not end the stream (and with it the recording).
    /// </summary>
    private void JpegLoop()
    {
        JpegEncoder? encoder = null;
        int encoderQuality = 0;
        int failures = 0;
        try
        {
            while (!_stopping)
            {
                _jpegSignal.WaitOne();
                PendingFrame? pending = Interlocked.Exchange(ref _jpegPending, null);
                if (pending is null)
                {
                    continue;
                }

                JpegFrame? frame = null;
                try
                {
                    long started = Stopwatch.GetTimestamp();
                    int quality = _jpegQuality;
                    if (encoder is not null && encoderQuality != quality)
                    {
                        encoder.Dispose(); // the quality is set when an encoder is made
                        encoder = null;
                    }

                    encoder ??= new JpegEncoder(_capturer.Width, _capturer.Height, _width, _height, quality);
                    encoderQuality = quality;
                    frame = encoder.Encode(pending.Sample, pending.Timestamp);

                    Interlocked.Add(ref _jpegTicks, Stopwatch.GetTimestamp() - started);
                    Interlocked.Increment(ref _jpegFrames);
                    Interlocked.Add(ref _jpegBytes, frame.Data.Length);

                    if (failures > 0)
                    {
                        Log.Info($"{Name}: JPEG pictures are being made again (after {failures} failed).");
                        failures = 0;
                    }
                }
                catch (Exception ex) when (!_stopping)
                {
                    if (failures++ == 0)
                    {
                        Log.Warn($"{Name}: a JPEG picture failed ({ex.Message}); skipping it and starting the JPEG encoder afresh.", ex);
                    }

                    encoder?.Dispose();
                    encoder = null;
                    Thread.Sleep(Math.Min(failures, 10) * 100); // so that a lasting failure does not take a whole core
                }
                finally
                {
                    pending.Release();
                }

                // Outside the encoder's try: a handler that throws is no reason to start the encoder afresh.
                if (frame is not null)
                {
                    _jpegHandlers.Invoke(JpegEncoded, frame);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex); // nothing to do while stopping; otherwise a defect outside the encoding above
        }
        finally
        {
            encoder?.Dispose();
        }
    }

    private void OnFrameEncoded(EncodedVideoFrame frame)
    {
        Interlocked.Increment(ref _framesEncoded);
        Interlocked.Add(ref _bytesEncoded, frame.Data.Length);
        if (frame.IsKeyFrame)
        {
            Interlocked.Increment(ref _keyFrames);
        }

        Interlocked.Add(ref _latencyTicks, _clock.Now - frame.Timestamp);

        // Handing the frame on (the recorder, the viewers) is timed apart from encoding. A software
        // encoder delivers on the H.264 thread, inside the encode call: that part is taken out of
        // the encode time. A hardware encoder delivers on a thread of its own.
        long started = Stopwatch.GetTimestamp();
        FrameEncoded?.Invoke(frame);
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref _deliverTicks, spent);
        if (Thread.CurrentThread == _h264Thread)
        {
            Interlocked.Add(ref _inlineDeliverTicks, spent);
        }
    }

    private void Fail(Exception exception)
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        _demand.Set();
        _jpegSignal.Set();
        Faulted?.Invoke(exception);
    }

    /// <summary>A copied frame waiting for the JPEG encoder, which owns the sample until <see cref="Release"/>.</summary>
    private sealed class PendingFrame(IMFSample* sample, long timestamp)
    {
        public IMFSample* Sample { get; } = sample;

        public long Timestamp { get; } = timestamp;

        public void Release() => Com.Release(Sample);
    }
}
