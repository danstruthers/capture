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
/// <param name="Profile">The H.264 profile to encode in.</param>
/// <param name="Encoder">Which H.264 encoder to use: a hardware one, the software one, or the hardware one if it works.</param>
/// <param name="MaxWidth">The largest video width; null for no limit beyond the encoders'.</param>
/// <param name="MaxHeight">The largest video height; null for no limit beyond the encoders'.</param>
/// <param name="JpegQuality">The JPEG quality to begin with, 1-100.</param>
/// <param name="GpuPath">
/// Whether a screen stream's pictures may go to its H.264 encoder on the GPU (--gpu-path, as
/// <see cref="GpuPathRules.ForSession"/> makes it for the session); off for every other stream.
/// </param>
internal sealed record VideoSettings(
    int? BitrateBps,
    double GopSeconds,
    H264Profile Profile,
    EncoderPreference Encoder,
    int? MaxWidth,
    int? MaxHeight,
    int JpegQuality,
    GpuPath GpuPath = GpuPath.Off)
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

/// <summary>
/// Running totals for the video path since the pipeline started; subtract two snapshots to get
/// rates. The times are summed over every frame, in milliseconds.
/// </summary>
/// <param name="FramesCaptured">Pictures taken at the frame rate: from the source, or the PAUSED card while paused.</param>
/// <param name="FramesEncoded">H.264 frames the encoders delivered.</param>
/// <param name="FramesDropped">Pictures an H.264 encoder had no room for: the capture thread's queue, and the encoders' own.</param>
/// <param name="KeyFrames">Key frames among <see cref="FramesEncoded"/>.</param>
/// <param name="BytesEncoded">The size of the H.264 frames, in bytes.</param>
/// <param name="JpegFrames">JPEG pictures made.</param>
/// <param name="JpegBytes">Their size, in bytes.</param>
/// <param name="CaptureMs">Taking pictures from the source.</param>
/// <param name="ConvertMs">Converting pictures to NV12 for H.264.</param>
/// <param name="EncodeMs">H.264 encoding, without handing frames on (<see cref="DeliverMs"/>).</param>
/// <param name="JpegMs">JPEG encoding.</param>
/// <param name="CopyMs">Copying captured pictures for the encoders, apart from capturing them.</param>
/// <param name="DeliverMs">Handing encoded frames to the recorder and the viewers.</param>
/// <param name="LatencyMs">From capture to encoded frame, on the session clock, summed over <see cref="FramesEncoded"/>.</param>
/// <param name="JpegReplaced">JPEG pictures replaced by a newer one before the encoder took them.</param>
/// <param name="FramesUnchanged">Captures that the source said were the same picture as the one before.</param>
/// <param name="LiveEncoding">Whether a live encoder for viewers on slow networks runs for the stream now (<see cref="VideoPipeline.SetLiveTarget"/>); its frames are not counted above.</param>
/// <param name="GpuFrames">Pictures that went to the H.264 encoder on the GPU path (--gpu-path); <see cref="ConvertMs"/> counts converting only the rest.</param>
/// <param name="GpuPath">Whether the stream's H.264 pictures go the GPU path now: the last one did.</param>
/// <param name="Vp8Encoding">Whether a VP8 encoder runs for the stream now, for viewers that get VP8 (<see cref="VideoPipeline.SetVp8Target"/>); its frames are not counted above.</param>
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
    long FramesUnchanged,
    bool LiveEncoding = false,
    long GpuFrames = 0,
    bool GpuPath = false,
    bool Vp8Encoding = false);

/// <summary>
/// One video stream: a frame source (a screen, the whole desktop or a camera) → BGRX frame → H.264 (and VP8 for viewers) and/or JPEG.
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
/// or bit rate change, or a hardware failure), following the rules of <see cref="H264EncoderSlot"/>.
/// When only VP8 viewers want the stream, it converts the pictures for them and encodes no H.264.</item>
/// <item>The JPEG thread encodes pictures.</item>
/// <item>While a live encoder runs for viewers on slow networks (<see cref="SetLiveTarget"/>), it
/// encodes on a thread of its own the pictures the H.264 thread hands it, never making that thread
/// wait.</item>
/// <item>While viewers get the stream as VP8 (<see cref="SetVp8Target"/>), its VP8 encoder does the
/// same with the same pictures.</item>
/// <item>Callers (the capture session) set the demand, the frame rate and the bit rate from any
/// thread. The capture thread follows a new frame rate at once; the H.264 thread replaces the
/// encoder before the next frame.</item>
/// </list>
/// <see cref="FrameEncoded"/> is raised on whichever thread the encoder delivers on: the H.264
/// thread, a hardware encoder's event thread, or the thread disposing an encoder that is drained.
/// </para>
/// <para>
/// With --gpu-path, a screen stream's H.264 pictures can stay on the GPU (<see cref="GpuFrames"/>):
/// the capture thread asks the source to put the picture together on the GPU, paints the privacy
/// over it there, converts it to NV12 and queues it as a surface, which the H.264 thread hands the
/// encoder as it is. Whether a picture goes that way or the CPU way is decided for each picture,
/// in one place (<see cref="GpuPathRules.TakesGpuPath"/>); an encoder that takes surfaces is handed
/// the CPU path's pictures as surfaces too (<see cref="GpuFrames.Upload"/>), so the stream goes on
/// whichever way each picture takes. If the GPU path fails, it says so once and the stream's
/// pictures go the CPU path from then on.
/// </para>
/// </summary>
internal sealed unsafe class VideoPipeline : IDisposable
{
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The timer resolution the capture thread asks Windows for while it runs, in milliseconds, so that its short sleeps end on time.</summary>
    private const uint TimerResolutionMs = 1;

    /// <summary>A wait for the next frame up to this long (100-ns ticks: 2 ms) is spent yielding, not sleeping, as a sleep could overshoot it.</summary>
    private const long MinSleepTicks = 2 * TimeSpan.TicksPerMillisecond;

    /// <summary>The longest the capture thread sleeps at a time, in milliseconds, so that a change of frame rate or demand is picked up promptly.</summary>
    private const int MaxSleepMs = 50;

    /// <summary>Without a bit rate asked for: about this many bits per pixel per frame, which keeps text sharp at screen-content motion levels.</summary>
    private const double DefaultBitsPerPixel = 0.07;

    /// <summary>The lowest bit rate worked out for a stream without one asked for, in bits per second.</summary>
    private const int MinDefaultBitrateBps = 500_000;

    /// <summary>The highest bit rate worked out for a stream without one asked for, in bits per second.</summary>
    private const int MaxDefaultBitrateBps = 20_000_000;

    /// <summary>After each JPEG failure in a row, the JPEG thread waits this much longer (ms), up to <see cref="MaxJpegFailurePauses"/> times as long, so that a lasting failure does not take a whole core.</summary>
    private const int JpegFailurePauseMs = 100;

    /// <summary>The most failures in a row the JPEG thread's wait grows with.</summary>
    private const int MaxJpegFailurePauses = 10;

    /// <summary>
    /// How often a JPEG picture of an unchanged source is sent all the same (session clock), so
    /// that a viewer who joins, or missed a picture, has the current one within a second.
    /// </summary>
    private const long JpegRefreshInterval = MediaClock.TicksPerSecond;

    // Long enough for an encoder being replaced (a hardware encoder's self-test takes up to three seconds).
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly VideoSettings _settings;
    private readonly MediaClock _clock;
    private readonly IFrameSource _capturer;
    private readonly StreamPrivacy _privacy; // the capture thread's: what the stream may show, the picture or the PAUSED card
    private readonly VideoConverter _converter;
    private readonly H264EncoderSlot _h264;
    private readonly Counters _counts = new();

    // A picture for the H.264 thread: in memory (BGRX, to convert), or already NV12 (the GPU path's); none to repeat the last.
    private readonly BlockingCollection<(ComPtr<IMFSample> Sample, long Timestamp, bool Nv12)> _h264Queue = new(boundedCapacity: 2);
    private readonly ManualResetEventSlim _demand = new(false);
    private readonly AutoResetEvent _jpegSignal = new(false);
    private readonly HandlerGuard _jpegHandlers = new("The JPEG picture handler");
    private readonly Thread _captureThread;
    private readonly Thread _h264Thread;
    private readonly Thread _jpegThread;

    // The size of the video, H.264 and JPEG alike (see ChooseOutputSize).
    private readonly int _width;
    private readonly int _height;

    // The live encoder for viewers on slow networks, while one runs (SetLiveTarget); read by the H.264 thread.
    private readonly object _liveLock = new();
    private readonly Func<H264EncoderConfig, EncoderPreference, H264Encoder>? _createEncoder;
    private readonly TimeProvider _time;
    private volatile LiveEncoder? _live;
    private bool _liveFailed; // under _liveLock: once one has failed, the stream gets no other

    // The VP8 encoder for viewers that get VP8, while one runs (SetVp8Target); read by the H.264 thread.
    private volatile Vp8LiveEncoder? _vp8;
    private bool _vp8Failed; // under _liveLock: once one has failed, the stream gets no other

    // The GPU path (--gpu-path): a screen source that can put its pictures together on the GPU, and
    // what takes them on from there; none for a camera, a window, or with the GPU path off.
    private readonly GpuPath _gpuPath;
    private readonly IGpuScreenSource? _gpuSource;
    private readonly GpuFrames? _gpuFrames;
    private volatile GpuDevice? _surfaces;  // offered to the encoder; null once the GPU path failed
    private volatile bool _gpuFailed;
    private int _gpuFailureLogged;
    private volatile bool _onGpu;           // whether the last H.264 picture took the GPU path
    private volatile bool _h264Lost;        // the H.264 thread dropped a picture: the capture thread sends the next in full
    private bool _gpuSaid;                  // the capture thread's: whether the log said the GPU path is in use
    private bool _surfacesStopped;          // the H.264 thread's: whether the encoder was told to stop taking surfaces

    private PendingFrame? _jpegPending;
    private volatile string? _captureProblem;
    private volatile int _jpegQuality;
    private volatile bool _wantH264;
    private volatile bool _wantJpeg;
    private volatile bool _wantVp8;
    private volatile bool _wantInset; // the camera's, with --camera-inset: the screens' streams paint it
    private bool _sourceActive; // the capture thread's: what the source was last told by SetActive
    private volatile bool _stopping;
    private volatile bool _disposed;
    private bool _started;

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
    /// <param name="inset">
    /// With --camera-inset: for a stream of the screens, the camera picture it paints in a corner;
    /// for the camera, where it puts what it shows for them, while they want it (<see cref="SetDemand"/>).
    /// </param>
    /// <param name="time">When a live encoder changes its bit rate and stops (<see cref="SetLiveTarget"/>): the system's clock unless a test says otherwise.</param>
    public VideoPipeline(
        IFrameSource source,
        int fps,
        VideoSettings settings,
        MediaClock clock,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? createEncoder = null,
        PauseTimeline? pauses = null,
        Privacy? privacy = null,
        CameraInset? inset = null,
        TimeProvider? time = null)
    {
        _settings = settings;
        _clock = clock;
        _capturer = source;
        _jpegQuality = settings.JpegQuality;
        _createEncoder = createEncoder;
        _time = time ?? TimeProvider.System;

        try
        {
            (_width, _height) = ChooseOutputSize(source.Width, source.Height, source.Name, settings);
            _privacy = new StreamPrivacy(source, pauses, privacy, inset);
            _gpuSource = settings.GpuPath != GpuPath.Off ? source as IGpuScreenSource : null;
            _gpuPath = _gpuSource is null ? GpuPath.Off : settings.GpuPath;
            _gpuFrames = StartGpuPath();
            var request = new EncodingRequest(fps, settings.BitrateBps);
            _converter = VideoConverter.ToNv12(_capturer.Width, _capturer.Height, _width, _height, ConfigFor(request).Bt709);
            _h264 = new H264EncoderSlot(request, ConfigFor, settings.Encoder, source.Name, OnFrameEncoded, createEncoder);
        }
        catch
        {
            _converter?.Dispose();
            _gpuFrames?.Dispose();
            _privacy?.Dispose();
            _capturer.Dispose();
            throw;
        }

        Stream = new EncodedStream(source.Id, source.Number, () => _h264.Config, RequestKeyFrame, () => LiveConfig, () => _live?.RequestKeyFrame(), () => Vp8Config, () => _vp8?.RequestKeyFrame());
        _captureThread = NewThread(CaptureLoop, $"{source.Id}-capture");
        _h264Thread = NewThread(H264Loop, $"{source.Id}-h264");
        _jpegThread = NewThread(JpegLoop, $"{source.Id}-jpeg");
    }

    /// <summary>Raised for every H.264 frame, in order.</summary>
    public event Action<EncodedVideoFrame>? FrameEncoded;

    /// <summary>
    /// Raised for every H.264 frame of the live encoder (<see cref="SetLiveTarget"/>), in order, for
    /// viewers on slow networks only: on its thread, or a hardware encoder's event thread.
    /// </summary>
    public event Action<EncodedVideoFrame>? LiveFrameEncoded;

    /// <summary>
    /// Raised for every VP8 frame of the stream's VP8 encoder (<see cref="SetVp8Target"/>), in order,
    /// for viewers that get VP8 only: on that encoder's thread.
    /// </summary>
    public event Action<EncodedVideoFrame>? Vp8FrameEncoded;

    /// <summary>Raised for every JPEG picture, in order, on the JPEG thread.</summary>
    public event Action<JpegFrame>? JpegEncoded;

    /// <summary>
    /// Raised once if the pipeline stops because of an unrecoverable error, on the thread that
    /// failed: the capture, H.264 or JPEG thread.
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>The stream id: "screen1", "desktop", "camera".</summary>
    public string Id => _capturer.Id;

    /// <summary>The stream as the recorder and the viewers see it: the same object for as long as this pipeline lasts.</summary>
    public EncodedStream Stream { get; }

    /// <summary>What the pictures come from: its name, kind and size, and how it is captured.</summary>
    public IFrameSource Source => _capturer;

    /// <summary>Whether anything is using this stream, so that it is being captured.</summary>
    public bool IsCapturing => _wantH264 || _wantVp8 || _wantJpeg || _wantInset;

    /// <summary>The configuration of the H.264 stream being produced.</summary>
    public H264EncoderConfig Config => _h264.Config;

    /// <summary>The capture frame rate, including a change that has been asked for but not yet reached the encoder.</summary>
    public int FrameRate => _h264.Requested.Fps;

    /// <summary>The name of the H.264 encoder running now, for people.</summary>
    public string EncoderName => _h264.EncoderName;

    /// <summary>Whether the H.264 encoder running now is a hardware one.</summary>
    public bool EncoderIsHardware => _h264.IsHardware;

    /// <summary>The settings of the live encoder for viewers on slow networks, while one runs and has had a picture; null otherwise.</summary>
    public H264EncoderConfig? LiveConfig => _live?.Config;

    /// <summary>Whether a live encoder runs for this stream (one no longer wanted runs on for a while).</summary>
    public bool IsLiveEncoding => _live is { Finished: false };

    /// <summary>Pictures the live encoder running now had no room for, being behind.</summary>
    internal long LiveFramesDropped => _live?.FramesDropped ?? 0;

    /// <summary>What the VP8 encoder for viewers that get VP8 encodes now (its size, frame rate and bit rate), while one runs and has had a picture; null otherwise.</summary>
    public H264EncoderConfig? Vp8Config => _vp8?.Config;

    /// <summary>Whether a VP8 encoder runs for this stream (one no longer wanted runs on for a while).</summary>
    public bool IsVp8Encoding => _vp8 is { Finished: false };

    /// <summary>Pictures the VP8 encoder running now had no room for, being behind.</summary>
    internal long Vp8FramesDropped => _vp8?.FramesDropped ?? 0;

    /// <summary>Whether the stream's H.264 pictures go the GPU path now (--gpu-path): the last one did.</summary>
    public bool IsOnGpuPath => _onGpu;

    /// <summary>The GPU path's parts, for tests; null when the stream has none.</summary>
    internal GpuFrames? GpuFrames => _gpuFrames;

    /// <summary>The time between frames at the frame rate asked for, in 100-ns ticks.</summary>
    private long FrameInterval => MediaClock.TicksPerSecond / FrameRate;

    /// <summary>
    /// Why the stream's pictures are not what they should be: the last capture failed (the lock
    /// screen, a camera that stopped), or the source has a lasting problem. Null when all is well.
    /// A failed capture is forgotten while nothing is captured.
    /// </summary>
    public string? Problem => _captureProblem ?? _capturer.Problem;

    /// <summary>
    /// Whether the stream's VP8 encoder failed: it gets no other, so viewers that get VP8 get no
    /// pictures of it, and it is not captured for them.
    /// </summary>
    public bool Vp8Failed
    {
        get
        {
            lock (_liveLock)
            {
                return _vp8Failed || _vp8 is { Failed: true };
            }
        }
    }

    /// <summary>
    /// Starts the capture, H.264 and JPEG threads. Call it once: the threads cannot be started
    /// again. Nothing is captured until <see cref="SetDemand"/> asks for it.
    /// </summary>
    public void Start()
    {
        _started = true;
        _h264Thread.Start();
        _jpegThread.Start();
        _captureThread.Start();
    }

    /// <summary>
    /// Says which outputs currently have someone using them: H.264 (the recording, or viewers),
    /// JPEG, VP8 (viewers that get it, from the VP8 encoder, <see cref="SetVp8Target"/>, which takes
    /// the pictures the H.264 thread converts, so that they are converted, but no H.264 is encoded,
    /// while only VP8 viewers want the stream), and (for the camera, with --camera-inset) whether the
    /// streams of the screens are captured, so that their insets want its pictures. With none of
    /// them, capture stops.
    /// </summary>
    public void SetDemand(bool h264, bool jpeg, bool inset = false, bool vp8 = false)
    {
        if (_disposed)
        {
            return; // a stream being replaced after a layout change
        }

        if (h264 && !_wantH264)
        {
            // Whoever just started consuming needs a picture it can decode from.
            _h264.RequestKeyFrame();
        }

        _wantH264 = h264;
        _wantVp8 = vp8;
        _wantJpeg = jpeg;
        _wantInset = inset;

        try
        {
            // The capture thread opens or closes the source: only it knows whether the stream is paused.
            if (h264 || vp8 || jpeg || inset)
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
    public void SetFrameRate(int fps) => _h264.SetFrameRate(fps);

    /// <summary>
    /// Changes the H.264 bit rate while running (null: worked out from the size and frame rate). As
    /// with the frame rate, the encoder is replaced before the next frame it encodes.
    /// </summary>
    public void SetBitrate(int? bitrateBps) => _h264.SetBitrate(bitrateBps);

    /// <summary>
    /// Says what the stream's viewers on slow networks should get from a live encoder
    /// (<see cref="LiveEncoder"/>): a bit rate, which starts one if none runs, or null when none of
    /// them needs one, after which it stops by itself (<see cref="SecondaryEncoder.StopDelay"/>). It is
    /// fed the pictures the stream's own encoder gets, and never touches that encoder; its frames
    /// come out of <see cref="LiveFrameEncoded"/>. A stream whose live encoder failed gets no
    /// other. Called by the capture session's update thread, about once a second.
    /// </summary>
    public void SetLiveTarget(int? bitrateBps)
    {
        lock (_liveLock)
        {
            if (_disposed)
            {
                return;
            }

            LiveEncoder? live = _live;
            if (live is { Finished: true })
            {
                _liveFailed |= live.Failed;
                _live = null;
                live.Dispose();
                live = null;
            }

            if (bitrateBps is not { } bitrate)
            {
                live?.SetTarget(null);
                return;
            }

            if (live is null)
            {
                if (_liveFailed || !_started)
                {
                    return;
                }

                live = new LiveEncoder(_capturer.Name, () => _h264.Config, _settings.Encoder, _createEncoder, _time, bitrate, frame => LiveFrameEncoded?.Invoke(frame));
                live.Start();
                _live = live;
                Log.Debug($"{_capturer.Name}: a live encoder starts for viewers on slow networks, at {bitrate / 1000} kbit/s.");
            }

            live.SetTarget(bitrate);
        }
    }

    /// <summary>
    /// Says what the stream's VP8 encoder (<see cref="Vp8LiveEncoder"/>), for the viewers that get
    /// VP8, should make: a bit rate (what the slowest of them takes of the stream), which starts one
    /// if none runs, or null when no such viewer watches, after which it stops by itself
    /// (<see cref="SecondaryEncoder.StopDelay"/>). It is fed the pictures the stream's own encoder
    /// gets, and never touches that encoder; its frames come out of <see cref="Vp8FrameEncoded"/>. The
    /// pictures reach it only while the demand says VP8 (<see cref="SetDemand"/>). A stream whose
    /// VP8 encoder failed gets no other. Called by the capture session's update thread, about once a second.
    /// </summary>
    public void SetVp8Target(int? bitrateBps)
    {
        lock (_liveLock)
        {
            if (_disposed)
            {
                return;
            }

            Vp8LiveEncoder? vp8 = _vp8;
            if (vp8 is { Finished: true })
            {
                _vp8Failed |= vp8.Failed;
                _vp8 = null;
                vp8.Dispose();
                vp8 = null;
            }

            if (bitrateBps is not { } bitrate)
            {
                vp8?.SetTarget(null);
                return;
            }

            if (vp8 is null)
            {
                if (_vp8Failed || !_started)
                {
                    return;
                }

                vp8 = new Vp8LiveEncoder(_capturer.Name, () => _h264.Config, _time, bitrate, frame => Vp8FrameEncoded?.Invoke(frame));
                vp8.Start();
                _vp8 = vp8;
                Log.Info($"{_capturer.Name}: a VP8 encoder starts for the viewers that get VP8, at {bitrate / 1000} kbit/s.");
            }

            vp8.SetTarget(bitrate);
        }
    }

    /// <summary>Asks the VP8 encoder, if one runs, to make the next frame a key frame. Any thread.</summary>
    public void RequestVp8KeyFrame() => _vp8?.RequestKeyFrame();

    /// <summary>Changes the JPEG pictures' quality, 1-100, from the next picture on.</summary>
    public void SetJpegQuality(int quality) => _jpegQuality = quality;

    /// <summary>Asks the H.264 encoder to make the next frame a key frame. Any thread.</summary>
    public void RequestKeyFrame() => _h264.RequestKeyFrame();

    /// <summary>The running totals so far. Any thread.</summary>
    public VideoStats GetStats() => _counts.Snapshot(_h264.DroppedInputs) with { LiveEncoding = IsLiveEncoding, GpuPath = _onGpu, Vp8Encoding = IsVp8Encoding };

    /// <summary>
    /// Stops the threads and disposes the encoders and the source. Blocks while each thread stops,
    /// for up to <see cref="StopTimeout"/> apiece; if one does not, what it may still be using is
    /// left undisposed.
    /// </summary>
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
            string leaving = $"leaving {_capturer.Name}'s capture and encoders behind";
            bool stopped = Threads.Stop(_captureThread, StopTimeout, leaving);
            _h264Queue.CompleteAdding();
            stopped &= Threads.Stop(_h264Thread, StopTimeout, leaving);
            stopped &= Threads.Stop(_jpegThread, StopTimeout, leaving);
            if (!stopped)
            {
                return;
            }
        }

        while (_h264Queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp, bool Nv12) item))
        {
            item.Sample.Dispose();
        }

        Interlocked.Exchange(ref _jpegPending, null)?.Release();

        // Nothing feeds the live and VP8 encoders any more; they go before the stream's own, whose
        // last frames then reach the recording without waiting for them.
        LiveEncoder? live;
        Vp8LiveEncoder? vp8;
        lock (_liveLock)
        {
            live = _live;
            _live = null;
            vp8 = _vp8;
            _vp8 = null;
        }

        live?.Dispose();
        vp8?.Dispose();
        _h264.Dispose();
        Com.Release(_lastConverted);
        _lastConverted = null;
        _converter.Dispose();
        _gpuFrames?.Dispose();
        _capturer.Dispose();
        _privacy.Dispose();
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
    /// <see cref="VideoSize"/>, which round each side to even and make it at least
    /// <see cref="VideoSize.MinSide"/>, so a side below that is made larger.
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

    /// <summary>The encoder settings for a frame rate and bit rate asked for.</summary>
    private H264EncoderConfig ConfigFor(EncodingRequest request)
    {
        // Without an explicit bit rate: about 0.07 bits per pixel per frame, which keeps text sharp at
        // screen-content motion levels and scales the bit rate down with the frame rate.
        int fps = request.Fps;
        int bitrate = request.BitrateBps ?? (int)Math.Clamp((double)_width * _height * fps * DefaultBitsPerPixel, MinDefaultBitrateBps, MaxDefaultBitrateBps);
        int gopFrames = Math.Max(1, (int)Math.Round(_settings.GopSeconds * fps));
        return new H264EncoderConfig(_width, _height, fps, bitrate, gopFrames, _settings.Profile, _surfaces);
    }

    /// <summary>
    /// Sets up the GPU path of a screen stream that may have one (--gpu-path); null, saying why
    /// once, when it cannot be had: the stream's pictures then go the CPU path.
    /// </summary>
    private GpuFrames? StartGpuPath()
    {
        if (_gpuSource is null)
        {
            return null;
        }

        GpuDevice? device = _gpuSource.Device;
        string? why = device is null ? "its screens have no graphics device to share"
            : !device.HasVideo ? "the graphics device has no video processor"
            : null;
        if (device is not null && why is null)
        {
            try
            {
                GpuFrames frames = new(device, _capturer.Width, _capturer.Height, _width, _height, bt709: H264EncoderConfig.IsBt709(_height));
                _surfaces = device;
                return frames;
            }
            catch (Exception ex)
            {
                why = ex.Message;
            }
        }

        FailGpu($"{_capturer.Name}: the GPU path cannot be used ({why}); its pictures go the CPU path.", failure: false);
        return null;
    }

    /// <summary>
    /// The GPU path failed, or cannot be had: from now on every picture goes the CPU path, and the
    /// encoder is no longer offered the device (one that takes its surfaces is replaced). Says so once:
    /// as a warning for a <paramref name="failure"/>, otherwise (no device or video processor to be had) as news. Any thread.
    /// </summary>
    private void FailGpu(string message, bool failure = true)
    {
        _gpuFailed = true;
        _surfaces = null;
        _onGpu = false;
        if (Interlocked.Exchange(ref _gpuFailureLogged, 1) == 0)
        {
            if (failure)
            {
                Log.Warn(message);
            }
            else
            {
                Log.Info(message);
            }
        }
    }

    /// <summary>
    /// A picture for the H.264 thread, of what the stream shows now: on the GPU path when
    /// <see cref="GpuPathRules.TakesGpuPath"/> says so (<paramref name="nv12"/>: NV12, a surface),
    /// otherwise in memory (<see cref="CopyFrame"/>). Null when the GPU path has no texture free (the
    /// encoder is behind): the picture is dropped. The capture thread only.
    /// </summary>
    private IMFSample* CopyForH264(long timestamp, long duration, bool encoderTakesSurfaces, out bool nv12)
    {
        nv12 = false;
        if (_gpuFrames is { } frames && !_gpuFailed)
        {
            PrivacyPaint paint = _privacy.PaintFor();
            GpuImage? picture = _gpuSource!.GpuPicture;
            bool onGpu = picture is { } image && image.Device == frames.Device;
            if (GpuPathRules.TakesGpuPath(_gpuPath, encoderTakesSurfaces, _gpuFailed, onGpu, paint))
            {
                try
                {
                    nv12 = true;
                    return frames.Picture(picture!.Value.Texture, paint, _privacy.Mask, _privacy.Inset, timestamp, duration);
                }
                catch (Exception ex)
                {
                    FailGpu($"{_capturer.Name}: the GPU path failed ({ex.Message}); its pictures go the CPU path from now on.");
                    nv12 = false;
                }
            }
        }

        return CopyFrame(timestamp, duration);
    }

    /// <summary>
    /// Before a capture: whether the source is to put the picture together on the GPU, and whether
    /// the encoder takes the GPU path's surfaces. Notices a device that was replaced (the one the
    /// GPU path was made on was lost). The capture thread only.
    /// </summary>
    private bool PrepareGpuCapture(bool wantH264)
    {
        if (_gpuSource is null)
        {
            return false;
        }

        GpuFrames? frames = _gpuFrames;
        if (frames is not null && !_gpuFailed && _gpuSource.Device != frames.Device)
        {
            FailGpu($"{_capturer.Name}: the GPU path failed (the graphics device was lost); its pictures go the CPU path from now on.");
        }

        bool encoderTakesSurfaces = frames is not null && _h264.SurfaceDevice == frames.Device;
        _gpuSource.ComposeOnGpu = frames is not null && wantH264 && GpuPathRules.WantsPictures(_gpuPath, encoderTakesSurfaces, _gpuFailed);
        if (encoderTakesSurfaces && !_gpuFailed)
        {
            frames!.Require(_h264.SurfaceBindFlags);
        }

        return encoderTakesSurfaces;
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
        TerraFX.Interop.Windows.Windows.timeBeginPeriod(TimerResolutionMs);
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
            bool insetHasPicture = false; // the camera's: whether the screens' insets have what it shows now

            while (!_stopping)
            {
                // The H.264 thread wants pictures for H.264 or for the VP8 encoder: it converts them for either.
                bool wantH264 = _wantH264 || _wantVp8;
                bool wantJpeg = _wantJpeg;
                bool wantInset = _wantInset;
                if (!wantInset && insetHasPicture)
                {
                    _privacy.HideInset();
                    insetHasPicture = false;
                }

                if (!wantH264 && !wantJpeg && !wantInset)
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
                long currentInterval = FrameInterval;
                if (wait > currentInterval)
                {
                    // The frame rate just went up: the next frame is due sooner than the old schedule says.
                    next = now + currentInterval;
                    wait = currentInterval;
                }

                if (wait > 0)
                {
                    if (wait > MinSleepTicks)
                    {
                        // Sleep in short steps so that a change of frame rate or demand is picked up
                        // promptly, and a millisecond short of the wait, so as not to oversleep it.
                        Thread.Sleep((int)Math.Min(wait / TimeSpan.TicksPerMillisecond - 1, MaxSleepMs));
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
                bool encoderTakesSurfaces = false;
                if (_h264Lost)
                {
                    // The H.264 thread dropped a picture it was sent: the next has to be sent in full.
                    _h264Lost = false;
                    h264HasPicture = false;
                }

                // What the stream may show now (StreamPrivacy): while paused, the card, never the
                // picture; a change of either means the picture has to be sent again.
                if (_privacy.Decide(now, out changed) is not null)
                {
                    // The source is not even asked for a picture, and is closed now that the card has its last one.
                    SetSourceActive(false);
                    hasPicture = true;
                }
                else
                {
                    SetSourceActive(true);
                    encoderTakesSurfaces = PrepareGpuCapture(wantH264);
                    bool captured = _capturer.Capture(out string? problem);
                    hasPicture = _capturer.HasPicture;
                    changed |= _capturer.Changed;
                    _captureProblem = captured ? null : problem ?? "it cannot be captured right now";
                    if (captured != !unavailable)
                    {
                        unavailable = !captured;
                        if (unavailable)
                        {
                            Log.Warn($"{_capturer.Name} cannot be captured right now ({problem}); {(hasPicture ? "repeating the last frame" : "waiting")} until it can.");
                        }
                        else
                        {
                            Log.Info($"{_capturer.Name} is being captured again.");
                        }
                    }
                }

                long capturedAt = Stopwatch.GetTimestamp();
                long interval = FrameInterval;
                if (!hasPicture)
                {
                    // A camera that is still starting: nothing to send yet, not even black, nor in the insets.
                    if (insetHasPicture)
                    {
                        _privacy.HideInset();
                        insetHasPicture = false;
                    }

                    Interlocked.Add(ref _counts.CaptureTicks, capturedAt - started);
                    next = now + interval;
                    continue;
                }

                if (wantInset && (changed || !insetHasPicture))
                {
                    // The camera, for the screens' insets: what its own stream shows, picture or card.
                    _privacy.ShowInInset();
                    insetHasPicture = true;
                }

                if (!changed)
                {
                    Interlocked.Increment(ref _counts.FramesUnchanged);
                }

                if (!wantH264)
                {
                    h264HasPicture = false;
                }
                else if (!changed && h264HasPicture)
                {
                    // No sample: the H.264 thread encodes the last picture again, at this time.
                    if (!_h264Queue.TryAdd((default, now, false)))
                    {
                        Interlocked.Increment(ref _counts.FramesDropped);
                    }
                }
                else
                {
                    ComPtr<IMFSample> sample = Com.Own(CopyForH264(now, interval, encoderTakesSurfaces, out bool nv12));
                    h264HasPicture = sample.Get() is not null && _h264Queue.TryAdd((sample, now, nv12));
                    if (!h264HasPicture)
                    {
                        // Dropped: the next picture has to be sent in full, even if it is the same.
                        sample.Dispose();
                        Interlocked.Increment(ref _counts.FramesDropped);
                    }
                    else if (nv12)
                    {
                        Interlocked.Increment(ref _counts.GpuFrames);
                        if (!_gpuSaid)
                        {
                            _gpuSaid = true;
                            Log.Info($"{_capturer.Name}: its pictures go to the H.264 encoder on the GPU (--gpu-path {_gpuPath.ToString().ToLowerInvariant()}), painted and converted there.");
                        }
                    }

                    _onGpu = h264HasPicture && nv12;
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
                        Interlocked.Increment(ref _counts.JpegReplaced);
                    }

                    _jpegSignal.Set();
                }

                Interlocked.Add(ref _counts.CaptureTicks, capturedAt - started);
                Interlocked.Add(ref _counts.CopyTicks, Stopwatch.GetTimestamp() - capturedAt);
                Interlocked.Increment(ref _counts.FramesCaptured);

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
            TerraFX.Interop.Windows.Windows.timeEndPeriod(TimerResolutionMs);
        }
    }

    /// <summary>
    /// A new sample around the buffer of an earlier one, with a time of its own. The buffer is only
    /// read from once the converter has filled it, so samples (and encoders) can share it.
    /// </summary>
    private static IMFSample* Repeat(IMFSample* earlier, long timestamp, long duration) => Mf.ShareBuffer(earlier, timestamp, duration);

    /// <summary>
    /// A sample holding a copy of the picture just taken, with the redactions painted over it, or of
    /// the PAUSED card (which has them already): the capturer reuses its buffer for the next one.
    /// </summary>
    private IMFSample* CopyFrame(long timestamp, long duration) => _privacy.Copy(timestamp, duration);

    /// <summary>
    /// For an encoder that takes surfaces (<see cref="H264EncoderSlot.SurfaceDevice"/>), the CPU
    /// path's NV12 picture (released here) in a surface of the GPU path's, so that it is handed
    /// surfaces only; null when every surface is held. Otherwise, and if putting it there fails (the
    /// GPU path then fails for good), the picture as it is. The H.264 thread only.
    /// </summary>
    private IMFSample* ToSurfaceIfTaken(IMFSample* converted)
    {
        if (_gpuFrames is not { } frames || _gpuFailed || _h264.SurfaceDevice != frames.Device)
        {
            return converted;
        }

        try
        {
            IMFSample* surface = frames.Upload(converted);
            Com.Release(converted);
            return surface;
        }
        catch (Exception ex)
        {
            FailGpu($"{_capturer.Name}: the GPU path failed ({ex.Message}); its pictures go the CPU path from now on.");
            return converted;
        }
    }

    /// <summary>
    /// The picture as the encoder running now takes it: a surface is read back for a hardware
    /// encoder that does not take surfaces (the software encoder reads them itself). Takes the
    /// caller's sample, and returns one for the encoder; null if it could not be read back (the
    /// GPU path then fails). The H.264 thread only.
    /// </summary>
    private IMFSample* ForEncoder(IMFSample* converted)
    {
        if (!_h264.IsHardware || _h264.SurfaceDevice is not null || !Mf.IsSurface(converted))
        {
            return converted;
        }

        try
        {
            return ReadBack(converted);
        }
        finally
        {
            Com.Release(converted);
        }
    }

    /// <summary>
    /// A copy in memory of a surface (the caller keeps it); null if it cannot be read back (the
    /// device was lost): the GPU path then fails, and the next picture is sent in full. The H.264 thread only.
    /// </summary>
    private IMFSample* ReadBack(IMFSample* surface)
    {
        try
        {
            return Mf.CopyToMemory(surface);
        }
        catch (Exception ex)
        {
            FailGpu($"{_capturer.Name}: the GPU path failed ({ex.Message}); its pictures go the CPU path from now on.");
            _h264Lost = true;
            return null;
        }
    }

    /// <summary>
    /// A sample of its own for the live encoder or the VP8 encoder, of the picture the stream's
    /// encoder is about to take: around the same buffer, or for a surface, a buffer of its own around
    /// the same texture (each reads it back on its own thread while the stream's encoder may lock
    /// this one). Null if none can be made (the GPU path then fails). The H.264 thread only.
    /// </summary>
    private nint? ForLive(IMFSample* converted, long timestamp)
    {
        long duration = _h264.Config.FrameDuration;
        if (!Mf.IsSurface(converted))
        {
            return (nint)Repeat(converted, timestamp, duration);
        }

        try
        {
            return (nint)Mf.ShareSurface(converted, timestamp, duration);
        }
        catch (Exception ex)
        {
            FailGpu($"{_capturer.Name}: the GPU path failed ({ex.Message}); its pictures go the CPU path from now on.");
            return null;
        }
    }

    private void H264Loop()
    {
        try
        {
            foreach ((ComPtr<IMFSample> sample, long timestamp, bool nv12) in _h264Queue.GetConsumingEnumerable())
            {
                IMFSample* converted;
                long started;
                try
                {
                    if (_gpuFailed && !_surfacesStopped)
                    {
                        // The GPU path failed: an encoder that takes its surfaces is replaced by one that does not.
                        _surfacesStopped = true;
                        _h264.Reconfigure();
                    }

                    _h264.Follow(); // not timed: setting up an encoder is not converting
                    started = Stopwatch.GetTimestamp();
                    if (sample.Get() is null)
                    {
                        // The picture has not changed: the last one is encoded again, at this time.
                        if (_lastConverted is null)
                        {
                            continue;
                        }

                        if (_h264.SurfaceDevice is null && Mf.IsSurface(_lastConverted))
                        {
                            // An encoder that reads surfaces back would read this one back for every
                            // repeat of a still screen: it is read back once, and the repeats share that.
                            IMFSample* inMemory = ReadBack(_lastConverted);
                            Com.Release(_lastConverted);
                            _lastConverted = inMemory;
                            if (inMemory is null)
                            {
                                continue;
                            }
                        }

                        converted = Repeat(_lastConverted, timestamp, _h264.Config.FrameDuration);
                    }
                    else
                    {
                        // The GPU path's picture is NV12 already; the CPU path's is converted here,
                        // and put on the GPU for an encoder that takes surfaces.
                        converted = nv12 ? sample.Detach() : ToSurfaceIfTaken(_converter.Convert(sample.Get(), timestamp, _h264.Config.FrameDuration));
                        Com.Release(_lastConverted);
                        _lastConverted = null;
                        if (converted is null)
                        {
                            // No texture free for it: dropped, and the next one is sent in full.
                            _h264Lost = true;
                            Interlocked.Increment(ref _counts.FramesDropped);
                            continue;
                        }

                        converted->SetSampleTime(timestamp);
                        converted->SetSampleDuration(_h264.Config.FrameDuration);
                        ((IUnknown*)converted)->AddRef(); // one reference kept here, one handed to the encoder
                        _lastConverted = converted;
                    }
                }
                finally
                {
                    sample.Dispose();
                }

                // While only VP8 viewers want the stream, its pictures are converted for the VP8
                // encoder, and no H.264 is encoded: nobody would get it.
                bool encode = _wantH264;
                if (encode)
                {
                    converted = ForEncoder(converted);
                    if (converted is null)
                    {
                        continue;
                    }
                }

                long convertedAt = Stopwatch.GetTimestamp();

                // The live encoder and the VP8 encoder, while they run, get the same picture, each in
                // a sample of its own around the same buffer (a surface's own buffer around the same
                // texture, as they read it back on their own threads while the stream's encoder may
                // lock this one), before the stream's encoder takes this one; neither is waited for.
                if (_live is { Finished: false } live)
                {
                    if (live.WantsFrame && ForLive(converted, timestamp) is { } offered)
                    {
                        live.Offer((IMFSample*)offered, timestamp);
                    }
                    else
                    {
                        live.Skipped();
                    }
                }

                if (_vp8 is { Finished: false } vp8)
                {
                    if (vp8.WantsFrame && ForLive(converted, timestamp) is { } offered)
                    {
                        vp8.Offer((IMFSample*)offered, timestamp);
                    }
                    else
                    {
                        vp8.Skipped();
                    }
                }

                if (!encode)
                {
                    Com.Release(converted);
                    Interlocked.Add(ref _counts.ConvertTicks, convertedAt - started);
                    continue;
                }

                bool surface = Mf.IsSurface(converted);
                try
                {
                    _h264.Encode(converted);
                }
                catch (Exception ex) when (surface && !_h264.IsHardware)
                {
                    // The software encoder could not read the surface back (the device was lost):
                    // the GPU path fails, and the next encoder is one that is not offered the device.
                    FailGpu($"{_capturer.Name}: the GPU path failed ({ex.Message}); its pictures go the CPU path from now on.");
                    _h264Lost = true;
                }

                Interlocked.Add(ref _counts.ConvertTicks, convertedAt - started);
                Interlocked.Add(ref _counts.EncodeTicks, Stopwatch.GetTimestamp() - convertedAt);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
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

                    Interlocked.Add(ref _counts.JpegTicks, Stopwatch.GetTimestamp() - started);
                    Interlocked.Increment(ref _counts.JpegFrames);
                    Interlocked.Add(ref _counts.JpegBytes, frame.Data.Length);

                    if (failures > 0)
                    {
                        Log.Info($"{_capturer.Name}: JPEG pictures are being made again (after {failures} failed).");
                        failures = 0;
                    }
                }
                catch (Exception ex) when (!_stopping)
                {
                    if (failures++ == 0)
                    {
                        Log.Warn($"{_capturer.Name}: a JPEG picture failed ({ex.Message}); skipping it and starting the JPEG encoder afresh.", ex);
                    }

                    encoder?.Dispose();
                    encoder = null;
                    Thread.Sleep(Math.Min(failures, MaxJpegFailurePauses) * JpegFailurePauseMs);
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
        Interlocked.Increment(ref _counts.FramesEncoded);
        Interlocked.Add(ref _counts.BytesEncoded, frame.Data.Length);
        if (frame.IsKeyFrame)
        {
            Interlocked.Increment(ref _counts.KeyFrames);
        }

        Interlocked.Add(ref _counts.LatencyTicks, _clock.Now - frame.Timestamp);

        // Handing the frame on (the recorder, the viewers) is timed apart from encoding. A software
        // encoder delivers on the H.264 thread, inside the encode call: that part is taken out of
        // the encode time. A hardware encoder delivers on a thread of its own.
        long started = Stopwatch.GetTimestamp();
        FrameEncoded?.Invoke(frame);
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref _counts.DeliverTicks, spent);
        if (Thread.CurrentThread == _h264Thread)
        {
            Interlocked.Add(ref _counts.InlineDeliverTicks, spent);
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

    /// <summary>
    /// The running totals behind <see cref="GetStats"/>. Each is added to, with <see cref="Interlocked"/>,
    /// by the thread that counts it, and read the same way. Times are <see cref="Stopwatch"/> ticks,
    /// except the latency, which is in session clock ticks.
    /// </summary>
    private sealed class Counters
    {
        /// <summary>See <see cref="VideoStats.FramesCaptured"/>.</summary>
        public long FramesCaptured;

        /// <summary>See <see cref="VideoStats.FramesEncoded"/>.</summary>
        public long FramesEncoded;

        /// <summary>Dropped by the capture thread; an encoder's own count is added in the snapshot.</summary>
        public long FramesDropped;

        /// <summary>See <see cref="VideoStats.KeyFrames"/>.</summary>
        public long KeyFrames;

        /// <summary>See <see cref="VideoStats.BytesEncoded"/>.</summary>
        public long BytesEncoded;

        /// <summary>See <see cref="VideoStats.JpegFrames"/>.</summary>
        public long JpegFrames;

        /// <summary>See <see cref="VideoStats.JpegBytes"/>.</summary>
        public long JpegBytes;

        /// <summary>Taking pictures from the source.</summary>
        public long CaptureTicks;

        /// <summary>Converting pictures to NV12.</summary>
        public long ConvertTicks;

        /// <summary>H.264 encoding, including <see cref="InlineDeliverTicks"/>.</summary>
        public long EncodeTicks;

        /// <summary>JPEG encoding.</summary>
        public long JpegTicks;

        /// <summary>Copying captured pictures for the encoders, apart from capturing them.</summary>
        public long CopyTicks;

        /// <summary>Handing encoded frames to the recorder and the viewers.</summary>
        public long DeliverTicks;

        /// <summary>The part of <see cref="DeliverTicks"/> on the H.264 thread, which <see cref="EncodeTicks"/> includes.</summary>
        public long InlineDeliverTicks;

        /// <summary>From capture to encoded frame, summed over the frames, in session clock ticks.</summary>
        public long LatencyTicks;

        /// <summary>See <see cref="VideoStats.JpegReplaced"/>.</summary>
        public long JpegReplaced;

        /// <summary>See <see cref="VideoStats.FramesUnchanged"/>.</summary>
        public long FramesUnchanged;

        /// <summary>See <see cref="VideoStats.GpuFrames"/>.</summary>
        public long GpuFrames;

        /// <param name="encoderDrops">Frames the H.264 encoders were not ready for (<see cref="H264EncoderSlot.DroppedInputs"/>).</param>
        public VideoStats Snapshot(long encoderDrops)
        {
            double toMs = 1000.0 / Stopwatch.Frequency;
            return new VideoStats(
                Interlocked.Read(ref FramesCaptured),
                Interlocked.Read(ref FramesEncoded),
                Interlocked.Read(ref FramesDropped) + encoderDrops,
                Interlocked.Read(ref KeyFrames),
                Interlocked.Read(ref BytesEncoded),
                Interlocked.Read(ref JpegFrames),
                Interlocked.Read(ref JpegBytes),
                Interlocked.Read(ref CaptureTicks) * toMs,
                Interlocked.Read(ref ConvertTicks) * toMs,
                (Interlocked.Read(ref EncodeTicks) - Interlocked.Read(ref InlineDeliverTicks)) * toMs,
                Interlocked.Read(ref JpegTicks) * toMs,
                Interlocked.Read(ref CopyTicks) * toMs,
                Interlocked.Read(ref DeliverTicks) * toMs,
                MediaClock.ToMilliseconds(Interlocked.Read(ref LatencyTicks)),
                Interlocked.Read(ref JpegReplaced),
                Interlocked.Read(ref FramesUnchanged),
                GpuFrames: Interlocked.Read(ref GpuFrames));
        }
    }

    /// <summary>A copied frame waiting for the JPEG encoder, which owns the sample until <see cref="Release"/>.</summary>
    private sealed class PendingFrame(IMFSample* sample, long timestamp)
    {
        /// <summary>The copy of the picture, BGRX in a Media Foundation sample.</summary>
        public IMFSample* Sample { get; } = sample;

        /// <summary>When the picture was captured, on the session clock (100-ns ticks).</summary>
        public long Timestamp { get; } = timestamp;

        /// <summary>Releases <see cref="Sample"/>; call it once.</summary>
        public void Release() => Com.Release(Sample);
    }
}
