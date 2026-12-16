using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// A stream's VP8 encoder, for the viewers that get VP8 over WebRTC rather than H.264 (--video-mode
/// vp8, or a browser that cannot play H.264): the same pictures as the stream's H.264 encoder (the
/// NV12 it is handed, with the same redactions and PAUSED card), encoded with libvpx
/// (<see cref="Vp8Encoder"/>). Its frames go to those viewers only, never to the recording, which
/// stays H.264, and it never touches the stream's H.264 encoder. A stream has one, however many VP8
/// viewers watch it: the second, reduced encoder of H.264 viewers on slow networks
/// (<see cref="LiveEncoder"/>) has no VP8 counterpart.
/// <list type="bullet">
/// <item>How it is fed, follows its target and stops is <see cref="SecondaryEncoder"/>'s.</item>
/// <item>It converts each picture to I420 on its own thread (<see cref="Nv12ToI420"/>), from BT.709
/// to BT.601 where the stream's is BT.709.</item>
/// <item>Its bit rate is what the slowest of its viewers' networks takes of the stream
/// (<see cref="SecondaryEncoder.SetTarget"/>), never more than the stream's own. A new bit rate is
/// taken by the encoder running, without a key frame; a new size or frame rate takes a new encoder,
/// which starts with one.</item>
/// <item>It encodes on as many threads as <see cref="Vp8Encoder.ThreadsFor"/> says, until they are
/// seen to be starved of the processor by a busy PC (<see cref="Vp8ThreadWatch"/>): then on one,
/// with a new encoder, which starts with a key frame, until the rest of the PC is calm again
/// (<see cref="Vp8ThreadHold"/>), when it goes back to them the same way.</item>
/// <item>It makes a key frame when asked (<see cref="RequestKeyFrame"/>): a viewer's PLI or FIR, a
/// new viewer, a frame a viewer's pacer had to leave out.</item>
/// <item>If it fails, viewers that get VP8 get no more of the stream until it is set up again.</item>
/// </list>
/// <para>
/// Its frames come out on its own thread.
/// </para>
/// </summary>
internal sealed unsafe class Vp8LiveEncoder : SecondaryEncoder
{
    private readonly Vp8ThreadWatch _threadWatch = new(); // the encoding thread's
    private readonly Vp8ThreadHold _threadHold = new(); // the encoding thread's: whether it is on one thread, and until when

    private Vp8Encoder? _encoder;           // the encoding thread's, as are the rest
    private int _encoderFps;
    private byte[] _y = [];
    private byte[] _u = [];
    private byte[] _v = [];
    private int _keyFrameWanted;

    /// <param name="name">The stream's name, for the log.</param>
    /// <param name="full">The stream's own (H.264) encoder settings now: the size of the pictures it is given, and the most it may be.</param>
    /// <param name="time">Decides when to change the bit rate and when to stop.</param>
    /// <param name="targetBps">The bit rate to begin with.</param>
    /// <param name="onFrame">Gets every VP8 frame, on its thread.</param>
    public Vp8LiveEncoder(string name, Func<H264EncoderConfig> full, TimeProvider time, int targetBps, Action<EncodedVideoFrame> onFrame)
        : base(name, "VP8 encoder", "vp8", full, time, targetBps, onFrame)
    {
    }

    /// <summary>
    /// The share of the processors' time other programs took since it was last asked (null when
    /// unknown), which says when an encoder put on one thread may go back (<see cref="Vp8ThreadHold"/>):
    /// <see cref="OtherProgramsLoad"/>, unless a test says otherwise. Asked on the encoding thread.
    /// </summary>
    internal Func<double?> OthersBusy { get; init; } = new OtherProgramsLoad().Sample;

    /// <inheritdoc/>
    protected override string? UnwantedMessage => $"its VP8 encoder stops, as no viewer has wanted VP8 of it for {StopDelay.TotalSeconds:0} s.";

    /// <summary>The time now, in 100-ns ticks, on the encoder's clock.</summary>
    private long Now => (long)(Time.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / Time.TimestampFrequency));

    /// <summary>Makes the next frame a key frame.</summary>
    public override void RequestKeyFrame() => Interlocked.Exchange(ref _keyFrameWanted, 1);

    /// <inheritdoc/>
    protected override string FailureMessage(string error) =>
        $"the VP8 encoder failed ({error}); viewers that get VP8 get no more of this stream until it is set up again.";

    /// <inheritdoc/>
    protected override void Encode(IMFSample* picture, long timestamp)
    {
        H264EncoderConfig full = Full();
        H264EncoderConfig config = LiveEncoding.Choose(full, Retune());
        if (!Due(full, config, timestamp))
        {
            return;
        }

        // On one thread since a busy PC starved its threads: back to them once the PC is calm again.
        if (_threadHold.OnOne && _threadHold.GoesBack(Now, OthersBusy) && _encoder is not null && Vp8Encoder.ThreadsFor(config.Width, config.Height) > 1)
        {
            Log.Info($"{Name}: the rest of the PC is quieter, so its VP8 encoder goes back to {Vp8Encoder.ThreadsFor(config.Width, config.Height)} threads.");
            _encoder.Dispose();
            _encoder = null;
        }

        if (_encoder is null || _encoder.Width != config.Width || _encoder.Height != config.Height || _encoderFps != config.Fps)
        {
            // Another size or frame rate: a new encoder, which begins with a key frame.
            _encoder?.Dispose();
            _encoder = null;
            _encoder = new Vp8Encoder(config.Width, config.Height, config.BitrateBps, config.GopFrames, _threadHold.OnOne ? 1 : null);
            _encoderFps = config.Fps;
            _threadWatch.Reset();
            Interlocked.Exchange(ref _keyFrameWanted, 0);
            int chroma = config.Width / 2 * (config.Height / 2);
            (_y, _u, _v) = (new byte[config.Width * config.Height], new byte[chroma], new byte[chroma]);
            Log.Debug($"{Name}: VP8 for viewers at {config.Width}x{config.Height}, {config.Fps} fps, {config.BitrateBps / 1000} kbit/s, on {_encoder.Threads} thread{(_encoder.Threads == 1 ? string.Empty : "s")}.");
        }
        else
        {
            _encoder.SetBitrate(config.BitrateBps);
        }

        Encoding(config);

        // A smaller picture is scaled, and made BT.601 on the way, by the video processor; one of the
        // stream's own size is converted from BT.709 (if it is that) with the rest.
        IMFSample* scaled = null;
        try
        {
            if (config.Width != full.Width || config.Height != full.Height)
            {
                scaled = Scale(picture, full, config, outputBt709: false, timestamp);
            }

            bool fromBt709 = scaled is null && full.Bt709;
            bool keyFrame = Interlocked.Exchange(ref _keyFrameWanted, 0) != 0;
            Vp8Encoder encoder = _encoder;
            (byte[] Data, bool IsKeyFrame)? frame = Mf.Read(scaled is null ? picture : scaled, (data, length) =>
            {
                Nv12ToI420.Convert(new ReadOnlySpan<byte>(data, length), encoder.Width, encoder.Height, _y, _u, _v, fromBt709);
                fixed (byte* y = _y)
                fixed (byte* u = _u)
                fixed (byte* v = _v)
                {
                    long start = Stopwatch.GetTimestamp();
                    TimeSpan cpu = Threads.CurrentCpuTime();
                    (byte[] Data, bool IsKeyFrame)? result = encoder.Encode(y, u, v, encoder.Width, encoder.Width / 2, timestamp, config.FrameDuration, keyFrame);
                    Watch(encoder, config.FrameDuration, Stopwatch.GetElapsedTime(start), Threads.CurrentCpuTime() - cpu);
                    return result;
                }
            });

            if (frame is { } encoded)
            {
                OnFrame(new EncodedVideoFrame { Data = encoded.Data, Timestamp = timestamp, Duration = config.FrameDuration, IsKeyFrame = encoded.IsKeyFrame });
            }

            if (_threadHold.OnOne && _encoder.Threads > 1)
            {
                // The next picture gets a new encoder, on one thread.
                _encoder.Dispose();
                _encoder = null;
            }
        }
        finally
        {
            Com.Release(scaled);
        }
    }

    /// <inheritdoc/>
    protected override void DisposeEncoder()
    {
        Vp8Encoder? encoder = _encoder;
        _encoder = null;
        encoder?.Dispose();
    }

    /// <summary>
    /// Counts how long <paramref name="encoder"/> took over a frame against this thread's processor
    /// time (<see cref="Vp8ThreadWatch"/>) if it is on more than one thread: once its threads are
    /// seen to be starved, the encoders are on one until <see cref="Vp8ThreadHold"/> lets them go back.
    /// </summary>
    private void Watch(Vp8Encoder encoder, long frameDuration, TimeSpan wall, TimeSpan cpu)
    {
        if (encoder.Threads > 1 && !_threadHold.OnOne && _threadWatch.Add(wall, cpu, TimeSpan.FromTicks(frameDuration)))
        {
            _threadHold.Starved(Now);
            Log.Info($"{Name}: its VP8 encoder's {encoder.Threads} threads are kept waiting by the rest of the PC, so it goes on with one, which keeps up better, for {_threadHold.Hold.TotalSeconds:0} s at least.");
        }
    }
}
