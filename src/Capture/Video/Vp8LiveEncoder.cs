using System.Collections.Concurrent;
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
/// <item>It is fed by the pipeline's H.264 thread, which never waits for it: a picture it has no room
/// for (one waits at most) is dropped, and counted.</item>
/// <item>It converts each picture to I420 on its own thread (<see cref="Nv12ToI420"/>), from BT.709
/// to BT.601 where the stream's is BT.709. A picture the stream's encoder was handed as a Direct3D
/// surface (--gpu-path) is read back there first, so the GPU path's pictures are read back only
/// while it runs.</item>
/// <item>Its bit rate is what the slowest of its viewers' networks takes of the stream
/// (<see cref="SetTarget"/>), never more than the stream's own, followed as <see cref="LiveBitrate"/>
/// says. At a low bit rate it encodes a smaller picture, or fewer of them (<see cref="LiveEncoding"/>),
/// scaled by the video processor. A new bit rate is taken by the encoder running, without a key
/// frame; a new size or frame rate takes a new encoder, which starts with one.</item>
/// <item>It encodes on as many threads as <see cref="Vp8Encoder.ThreadsFor"/> says, until they are
/// seen to be starved of the processor by a busy PC (<see cref="Vp8ThreadWatch"/>): then on one,
/// with a new encoder, which starts with a key frame, until the rest of the PC is calm again
/// (<see cref="Vp8ThreadHold"/>), when it goes back to them the same way.</item>
/// <item>It makes a key frame when asked (<see cref="RequestKeyFrame"/>): a viewer's PLI or FIR, a
/// new viewer, a frame a viewer's pacer had to leave out.</item>
/// <item>When it is no longer wanted (a target of null) it stops by itself after
/// <see cref="StopDelay"/>, unless it is wanted again meanwhile; then <see cref="Finished"/>. If it
/// fails, it logs that once and stops (<see cref="Failed"/>).</item>
/// </list>
/// <para>
/// Threads: <see cref="Offer"/> from the pipeline's H.264 thread; <see cref="SetTarget"/>,
/// <see cref="RequestKeyFrame"/> and the properties from any thread. It encodes on a thread of its
/// own, and its frames come out there.
/// </para>
/// </summary>
internal sealed unsafe class Vp8LiveEncoder : IDisposable
{
    /// <summary>How long it runs on after it is no longer wanted, in case it is wanted again: as long as a live encoder.</summary>
    public static readonly TimeSpan StopDelay = LiveEncoder.StopDelay;

    /// <summary>How often the thread looks at the time when no frames come.</summary>
    private const int IdleCheckMs = 250;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Func<H264EncoderConfig> _full;
    private readonly TimeProvider _time;
    private readonly Action<EncodedVideoFrame> _onFrame;
    private readonly BlockingCollection<(ComPtr<IMFSample> Sample, long Timestamp)> _queue = new(boundedCapacity: 1);
    private readonly Thread _thread;
    private readonly object _targetLock = new();
    private readonly LiveBitrate _bitrate; // the encoding thread's: the bit rate in use
    private readonly Vp8ThreadWatch _threadWatch = new(); // the encoding thread's
    private readonly Vp8ThreadHold _threadHold = new(); // the encoding thread's: whether it is on one thread, and until when

    private int? _target;                   // under _targetLock
    private DateTimeOffset? _unwantedSince; // under _targetLock
    private Vp8Encoder? _encoder;           // the encoding thread's, as are the rest
    private int _encoderFps;
    private VideoConverter? _scaler;
    private (int Width, int Height) _scalerSize;
    private byte[] _y = [];
    private byte[] _u = [];
    private byte[] _v = [];
    private long _nextDue = long.MinValue;
    private long _dropped;
    private int _keyFrameWanted;
    private volatile H264EncoderConfig? _config;
    private volatile bool _stopping;
    private volatile bool _finished;
    private volatile bool _failed;
    private bool _started;

    /// <param name="name">The stream's name, for the log.</param>
    /// <param name="full">The stream's own (H.264) encoder settings now: the size of the pictures it is given, and the most it may be.</param>
    /// <param name="time">Decides when to change the bit rate and when to stop.</param>
    /// <param name="targetBps">The bit rate to begin with.</param>
    /// <param name="onFrame">Gets every VP8 frame, on its thread.</param>
    public Vp8LiveEncoder(string name, Func<H264EncoderConfig> full, TimeProvider time, int targetBps, Action<EncodedVideoFrame> onFrame)
    {
        _name = name;
        _full = full;
        _time = time;
        _onFrame = onFrame;
        _target = targetBps;
        _bitrate = new LiveBitrate(time);
        _thread = new Thread(Run) { IsBackground = true, Name = $"{name}-vp8" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>
    /// The size, frame rate and bit rate it encodes at now (as <see cref="LiveEncoding.Choose"/> works
    /// them out: the profile does not apply); null before the first picture and once it has stopped.
    /// </summary>
    public H264EncoderConfig? Config => _finished ? null : _config;

    /// <summary>Whether it has stopped: no longer wanted for <see cref="StopDelay"/>, or failed.</summary>
    public bool Finished => _finished;

    /// <summary>Whether it stopped because it failed.</summary>
    public bool Failed => _failed;

    /// <summary>Whether it would take a picture now: running, with none waiting.</summary>
    public bool WantsFrame => !_finished && !_queue.IsAddingCompleted && _queue.Count == 0;

    /// <summary>Pictures it had no room for (not those left out for a lower frame rate).</summary>
    public long FramesDropped => Interlocked.Read(ref _dropped);

    /// <summary>Starts its thread. Once.</summary>
    public void Start()
    {
        _started = true;
        _thread.Start();
    }

    /// <summary>The bit rate it should encode at; null when it is no longer wanted, so that it stops after <see cref="StopDelay"/>.</summary>
    public void SetTarget(int? bitrateBps)
    {
        lock (_targetLock)
        {
            if (bitrateBps is null)
            {
                _unwantedSince ??= _time.GetUtcNow();
            }
            else
            {
                _target = bitrateBps;
                _unwantedSince = null;
            }
        }
    }

    /// <summary>Makes the next frame a key frame.</summary>
    public void RequestKeyFrame() => Interlocked.Exchange(ref _keyFrameWanted, 1);

    /// <summary>
    /// Hands it a picture, NV12 at the stream's size, which it takes ownership of: it waits if
    /// nothing else does, and is dropped otherwise. Never blocks.
    /// </summary>
    public void Offer(IMFSample* sample, long timestamp)
    {
        var item = (Com.Own(sample), timestamp);
        try
        {
            if (!_finished && _queue.TryAdd(item))
            {
                return;
            }
        }
        catch (InvalidOperationException)
        {
            // Stopped meanwhile: its queue takes nothing more.
        }

        item.Item1.Dispose();
        Interlocked.Increment(ref _dropped);
    }

    /// <summary>Counts a picture it was not offered, as it had one waiting still (<see cref="WantsFrame"/>).</summary>
    public void Skipped() => Interlocked.Increment(ref _dropped);

    /// <summary>Stops its thread (waiting up to 5 s) and lets go of the encoder.</summary>
    public void Dispose()
    {
        _stopping = true;
        _queue.CompleteAdding();
        if (_started && !Threads.Stop(_thread, StopTimeout, $"leaving {_name}'s VP8 encoder behind"))
        {
            return;
        }

        // The queue is not disposed: the pipeline's H.264 thread may still ask WantsFrame, or Offer, of
        // an encoder the update thread has just let go, and a disposed queue would throw there, failing
        // the stream and its recording. Completed, it takes nothing more and holds no picture.
        ReleaseQueued();
    }

    private void Run()
    {
        // Whether it stops for want of viewers, which the log says: decided here, as the update
        // thread may let it go (Dispose, _stopping) as soon as it has finished.
        bool unwanted = false;
        try
        {
            while (!_stopping)
            {
                if (!_queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) item, IdleCheckMs))
                {
                    if (Unwanted())
                    {
                        unwanted = true;
                        return;
                    }

                    if (_queue.IsCompleted)
                    {
                        return;
                    }

                    continue;
                }

                using ComPtr<IMFSample> sample = item.Sample;
                if (Unwanted())
                {
                    unwanted = true;
                    return;
                }

                // A picture of the GPU path is read back here, for the VP8 encoder only.
                if (Mf.IsSurface(sample.Get()))
                {
                    using ComPtr<IMFSample> inMemory = Com.Own(Mf.CopyToMemory(sample.Get()));
                    Encode(inMemory.Get(), item.Timestamp);
                    continue;
                }

                Encode(sample.Get(), item.Timestamp);
            }
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                _failed = true;
                Log.Warn($"{_name}: the VP8 encoder failed ({ex.Message}); viewers that get VP8 get no more of this stream until it is set up again.", ex);
            }
        }
        finally
        {
            _finished = true;
            try
            {
                _encoder?.Dispose();
                _scaler?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug($"{_name}: stopping the VP8 encoder: {ex.Message}");
            }

            _encoder = null;
            _scaler = null;
            ReleaseQueued();
            if (unwanted)
            {
                Log.Info($"{_name}: its VP8 encoder stops, as no viewer has wanted VP8 of it for {StopDelay.TotalSeconds:0} s.");
            }
        }
    }

    /// <summary>
    /// The share of the processors' time other programs took since it was last asked (null when
    /// unknown), which says when an encoder put on one thread may go back (<see cref="Vp8ThreadHold"/>):
    /// <see cref="OtherProgramsLoad"/>, unless a test says otherwise. Asked on the encoding thread.
    /// </summary>
    internal Func<double?> OthersBusy { get; init; } = new OtherProgramsLoad().Sample;

    /// <summary>The time now, in 100-ns ticks, on the encoder's clock.</summary>
    private long Now => (long)(_time.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / _time.TimestampFrequency));

    /// <summary>Whether it has been unwanted for <see cref="StopDelay"/>.</summary>
    private bool Unwanted()
    {
        lock (_targetLock)
        {
            return _unwantedSince is { } since && _time.GetUtcNow() - since >= StopDelay;
        }
    }

    /// <summary>Encodes a picture (borrowed) at the bit rate in force, its size and frame rate made to fit it.</summary>
    private void Encode(IMFSample* picture, long timestamp)
    {
        H264EncoderConfig full = _full();
        H264EncoderConfig config = LiveEncoding.Choose(full, Retune());

        // A lower frame rate: only the pictures due at it.
        if (config.Fps < full.Fps && timestamp + (full.FrameDuration / 2) < _nextDue)
        {
            return;
        }

        _nextDue = timestamp + config.FrameDuration;

        // On one thread since a busy PC starved its threads: back to them once the PC is calm again.
        if (_threadHold.OnOne && _threadHold.GoesBack(Now, OthersBusy) && _encoder is not null && Vp8Encoder.ThreadsFor(config.Width, config.Height) > 1)
        {
            Log.Info($"{_name}: the rest of the PC is quieter, so its VP8 encoder goes back to {Vp8Encoder.ThreadsFor(config.Width, config.Height)} threads.");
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
            Log.Debug($"{_name}: VP8 for viewers at {config.Width}x{config.Height}, {config.Fps} fps, {config.BitrateBps / 1000} kbit/s, on {_encoder.Threads} thread{(_encoder.Threads == 1 ? string.Empty : "s")}.");
        }
        else
        {
            _encoder.SetBitrate(config.BitrateBps);
        }

        _config = config;

        // A smaller picture is scaled, and made BT.601 on the way, by the video processor; one of the
        // stream's own size is converted from BT.709 (if it is that) with the rest.
        IMFSample* scaled = null;
        try
        {
            if (config.Width != full.Width || config.Height != full.Height)
            {
                if (_scaler is null || _scalerSize != (config.Width, config.Height))
                {
                    _scaler?.Dispose();
                    _scaler = null;
                    _scaler = VideoConverter.Nv12Scaler(full.Width, full.Height, config.Width, config.Height, full.Bt709, outputBt709: false);
                    _scalerSize = (config.Width, config.Height);
                }

                scaled = _scaler.Convert(picture, timestamp, config.FrameDuration);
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
                _onFrame(new EncodedVideoFrame { Data = encoded.Data, Timestamp = timestamp, Duration = config.FrameDuration, IsKeyFrame = encoded.IsKeyFrame });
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
            Log.Info($"{_name}: its VP8 encoder's {encoder.Threads} threads are kept waiting by the rest of the PC, so it goes on with one, which keeps up better, for {_threadHold.Hold.TotalSeconds:0} s at least.");
        }
    }

    /// <summary>The bit rate to encode at now: the target, when it is far enough from the one in use and the last change long enough ago (<see cref="LiveBitrate"/>).</summary>
    private int Retune()
    {
        int target;
        lock (_targetLock)
        {
            target = _target ?? _bitrate.Applied;
        }

        return _bitrate.Follow(target);
    }

    private void ReleaseQueued()
    {
        while (_queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) left))
        {
            left.Sample.Dispose();
        }
    }
}
