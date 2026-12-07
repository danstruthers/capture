using System.Collections.Concurrent;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// A second H.264 encoder for a stream, for viewers whose network cannot take the stream as it is
/// recorded: the same pictures (the NV12 the stream's own encoder gets, with the same redactions and
/// PAUSED card), at a lower bit rate, and at a smaller size or frame rate when the bit rate is low
/// (<see cref="LiveEncoding"/>). Its output goes to those viewers only, never to the recording, and
/// it never touches the stream's own encoder.
/// <list type="bullet">
/// <item>It is fed by the pipeline's H.264 thread, which never waits for it: a frame it has no room
/// for (one waits at most) is dropped.</item>
/// <item>A new bit rate (<see cref="SetTarget"/>) is taken at most every two seconds when lower,
/// every five seconds when higher, and only when it differs by a fifth or more; each takes a new encoder,
/// which starts with a key frame.</item>
/// <item>When it is no longer wanted (a target of null) it stops by itself after
/// <see cref="StopDelay"/>, unless it is wanted again meanwhile; then <see cref="Finished"/>.</item>
/// <item>The encoder is chosen as the stream's own is (<see cref="H264EncoderSlot"/>): hardware if
/// one works, else software, with the same fallback. If it fails, it logs that once and stops
/// (<see cref="Failed"/>): its viewers stay on the stream as it is.</item>
/// </list>
/// <para>
/// A picture the stream's encoder was handed as a Direct3D surface (--gpu-path) is read back on
/// the live encoder's own thread before it is scaled or encoded, so the GPU path's pictures are
/// read back only while a live encoder runs.
/// </para>
/// <para>
/// Threads: <see cref="Offer"/> from the pipeline's H.264 thread; <see cref="SetTarget"/>,
/// <see cref="RequestKeyFrame"/> and the properties from any thread. It encodes on a thread of its
/// own, and its frames come out there or on a hardware encoder's event thread.
/// </para>
/// </summary>
internal sealed unsafe class LiveEncoder : IDisposable
{
    /// <summary>How long it runs on after it is no longer wanted, in case it is wanted again.</summary>
    public static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(10);

    /// <summary>A new bit rate has to differ from the one in use by at least this share to be taken.</summary>
    internal const double RetuneShare = 0.2;

    /// <summary>The least time between two changes of bit rate, down...</summary>
    internal static readonly TimeSpan RetuneDown = TimeSpan.FromSeconds(2);

    /// <summary>... and up.</summary>
    internal static readonly TimeSpan RetuneUp = TimeSpan.FromSeconds(5);

    /// <summary>How often the thread looks at the time when no frames come.</summary>
    private const int IdleCheckMs = 250;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Func<H264EncoderConfig> _full;
    private readonly EncoderPreference _allowed;
    private readonly Func<H264EncoderConfig, EncoderPreference, H264Encoder>? _create;
    private readonly TimeProvider _time;
    private readonly Action<EncodedVideoFrame> _onFrame;
    private readonly BlockingCollection<(ComPtr<IMFSample> Sample, long Timestamp)> _queue = new(boundedCapacity: 1);
    private readonly Thread _thread;
    private readonly object _targetLock = new();

    private int? _target;           // under _targetLock
    private DateTimeOffset? _unwantedSince; // under _targetLock
    private int _applied;           // the encoding thread's: the bit rate in use
    private DateTimeOffset _appliedAt;
    private volatile H264EncoderSlot? _slot; // made and replaced by the encoding thread; asked for key frames from any
    private VideoConverter? _scaler;
    private (int Width, int Height) _scalerSize;
    private long _nextDue = long.MinValue;
    private long _dropped;
    private volatile H264EncoderConfig? _config;
    private volatile bool _stopping;
    private volatile bool _finished;
    private volatile bool _failed;
    private bool _started;

    /// <param name="name">The stream's name, for the log.</param>
    /// <param name="full">The stream's own encoder settings now: the size of the pictures it is given, and the most it may be.</param>
    /// <param name="allowed">Which encoders may be used (--encoder), as for the stream's own.</param>
    /// <param name="create">Makes an encoder: <see cref="H264Encoders.Create"/>, unless a test says otherwise.</param>
    /// <param name="time">Decides when to change the bit rate and when to stop.</param>
    /// <param name="targetBps">The bit rate to begin with.</param>
    /// <param name="onFrame">Gets every encoded frame.</param>
    public LiveEncoder(
        string name,
        Func<H264EncoderConfig> full,
        EncoderPreference allowed,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? create,
        TimeProvider time,
        int targetBps,
        Action<EncodedVideoFrame> onFrame)
    {
        _name = name;
        _full = full;
        _allowed = allowed;
        _create = create;
        _time = time;
        _onFrame = onFrame;
        _target = targetBps;
        _thread = new Thread(Run) { IsBackground = true, Name = $"{name}-live" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>The settings of the encoder running now; null before the first frame and once it has stopped.</summary>
    public H264EncoderConfig? Config => _finished ? null : _config;

    /// <summary>Whether it has stopped: no longer wanted for <see cref="StopDelay"/>, or failed.</summary>
    public bool Finished => _finished;

    /// <summary>Whether it stopped because its encoder failed.</summary>
    public bool Failed => _failed;

    /// <summary>Whether it would take a frame now: running, with no frame waiting.</summary>
    public bool WantsFrame => !_finished && _queue.Count == 0;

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

    /// <summary>Asks the encoder running now for a key frame next.</summary>
    public void RequestKeyFrame() => _slot?.RequestKeyFrame();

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
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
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
        if (_started && !Threads.Stop(_thread, StopTimeout, $"leaving {_name}'s live encoder behind"))
        {
            return;
        }

        ReleaseQueued();
        _queue.Dispose();
    }

    private void Run()
    {
        try
        {
            while (!_stopping)
            {
                if (!_queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) item, IdleCheckMs))
                {
                    if (Unwanted() || _queue.IsCompleted)
                    {
                        return;
                    }

                    continue;
                }

                using ComPtr<IMFSample> sample = item.Sample;
                if (Unwanted())
                {
                    return;
                }

                // A picture of the GPU path is read back here, for the live encoder only: its own
                // encoder and scaler take pictures in memory, whichever they are.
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
                Log.Warn($"{_name}: the encoder for viewers on slow networks failed ({ex.Message}); they get the stream as it is, paced to their network.", ex);
            }
        }
        finally
        {
            _finished = true;
            try
            {
                _slot?.Dispose();
                _scaler?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug($"{_name}: stopping the encoder for slow networks: {ex.Message}");
            }

            _slot = null;
            _scaler = null;
            ReleaseQueued();
        }
    }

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
        int bitrate = Retune();
        if (_slot is null)
        {
            _slot = new H264EncoderSlot(new EncodingRequest(full.Fps, bitrate), request => LiveEncoding.Choose(_full(), request.BitrateBps ?? full.BitrateBps), _allowed, $"{_name} (for slow networks)", _onFrame, _create);
        }
        else
        {
            _slot.SetFrameRate(full.Fps);
            _slot.SetBitrate(bitrate);
            _slot.Follow();
        }

        H264EncoderConfig config = _slot.Config;
        _config = config;

        // A lower frame rate: only the pictures due at it.
        long fullInterval = full.FrameDuration;
        if (config.Fps < full.Fps && timestamp + (fullInterval / 2) < _nextDue)
        {
            return;
        }

        _nextDue = timestamp + config.FrameDuration;

        IMFSample* input;
        if (config.Width == full.Width && config.Height == full.Height)
        {
            input = Mf.ShareBuffer(picture, timestamp, config.FrameDuration);
        }
        else
        {
            if (_scaler is null || _scalerSize != (config.Width, config.Height))
            {
                _scaler?.Dispose();
                _scaler = null;
                _scaler = VideoConverter.Nv12Scaler(full.Width, full.Height, config.Width, config.Height, full.Bt709, config.Bt709);
                _scalerSize = (config.Width, config.Height);
            }

            input = _scaler.Convert(picture, timestamp, config.FrameDuration);
        }

        _slot.Encode(input);
    }

    /// <summary>The bit rate to encode at now: the target, when it is far enough from the one in use and the last change long enough ago.</summary>
    private int Retune()
    {
        int target;
        lock (_targetLock)
        {
            target = _target ?? _applied;
        }

        DateTimeOffset now = _time.GetUtcNow();
        if (_applied == 0)
        {
            (_applied, _appliedAt) = (target, now);
        }
        else if (Math.Abs(target - _applied) >= RetuneShare * _applied && now - _appliedAt >= (target < _applied ? RetuneDown : RetuneUp))
        {
            (_applied, _appliedAt) = (target, now);
        }

        return _applied;
    }

    private void ReleaseQueued()
    {
        try
        {
            while (_queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) left))
            {
                left.Sample.Dispose();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
