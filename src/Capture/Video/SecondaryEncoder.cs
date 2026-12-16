using System.Collections.Concurrent;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// What a stream's secondary encoders share: those the pipeline's H.264 thread feeds besides the
/// stream's own encoder, whose frames go to viewers only, never to the recording
/// (<see cref="LiveEncoder"/>, <see cref="Vp8LiveEncoder"/>).
/// <list type="bullet">
/// <item>The H.264 thread offers it the stream's pictures (NV12 at the stream's size, with the same
/// redactions and PAUSED card) and never waits for it: a picture it has no room for (one waits at
/// most) is dropped, and counted.</item>
/// <item>It encodes them on a thread of its own. A picture the stream's encoder was handed as a
/// Direct3D surface (--gpu-path) is read back there first, so the GPU path's pictures are read back
/// only while a secondary encoder runs.</item>
/// <item>Its bit rate follows the target it is given (<see cref="SetTarget"/>) as
/// <see cref="LiveBitrate"/> says. At a low bit rate it encodes a smaller picture, or fewer of them
/// (<see cref="LiveEncoding"/>), scaled by the video processor (<see cref="Scale"/>).</item>
/// <item>When it is no longer wanted (a target of null) it stops by itself after
/// <see cref="StopDelay"/>, unless it is wanted again meanwhile; then <see cref="Finished"/>. If it
/// fails, it logs that once and stops (<see cref="Failed"/>).</item>
/// </list>
/// <para>
/// Threads: <see cref="Offer"/> and <see cref="Skipped"/> from the pipeline's H.264 thread;
/// <see cref="SetTarget"/>, <see cref="RequestKeyFrame"/> and the properties from any thread;
/// <see cref="Encode"/>, <see cref="DisposeEncoder"/> and the protected helpers on its own thread.
/// </para>
/// </summary>
internal abstract unsafe class SecondaryEncoder : IDisposable
{
    /// <summary>How long it runs on after it is no longer wanted, in case it is wanted again.</summary>
    public static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(10);

    /// <summary>How often the thread looks at the time when no pictures come.</summary>
    private const int IdleCheckMs = 250;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly string _what;
    private readonly BlockingCollection<(ComPtr<IMFSample> Sample, long Timestamp)> _queue = new(boundedCapacity: 1);
    private readonly Thread _thread;
    private readonly object _targetLock = new();
    private readonly LiveBitrate _bitrate; // the encoding thread's: the bit rate in use

    private int? _target;                   // under _targetLock
    private DateTimeOffset? _unwantedSince; // under _targetLock
    private VideoConverter? _scaler;        // the encoding thread's, as are the next two
    private (int Width, int Height) _scalerSize;
    private long _nextDue = long.MinValue;
    private long _dropped;
    private volatile H264EncoderConfig? _config;
    private volatile bool _stopping;
    private volatile bool _finished;
    private volatile bool _failed;
    private bool _started;

    /// <param name="name">The stream's name, for the log.</param>
    /// <param name="what">What it is, for the log: "live encoder".</param>
    /// <param name="threadSuffix">Its thread's name, after the stream's: "live" for <c>screen1-live</c>.</param>
    /// <param name="full">The stream's own encoder settings now: the size of the pictures it is given, and the most it may be.</param>
    /// <param name="time">Decides when to change the bit rate and when to stop.</param>
    /// <param name="targetBps">The bit rate to begin with.</param>
    /// <param name="onFrame">Gets every encoded frame.</param>
    protected SecondaryEncoder(string name, string what, string threadSuffix, Func<H264EncoderConfig> full, TimeProvider time, int targetBps, Action<EncodedVideoFrame> onFrame)
    {
        Name = name;
        _what = what;
        Full = full;
        Time = time;
        OnFrame = onFrame;
        _target = targetBps;
        _bitrate = new LiveBitrate(time);
        _thread = new Thread(Run) { IsBackground = true, Name = $"{name}-{threadSuffix}" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>The settings it encodes at now; null before the first picture and once it has stopped.</summary>
    public H264EncoderConfig? Config => _finished ? null : _config;

    /// <summary>Whether it has stopped: no longer wanted for <see cref="StopDelay"/>, or failed.</summary>
    public bool Finished => _finished;

    /// <summary>Whether it stopped because it failed.</summary>
    public bool Failed => _failed;

    /// <summary>Whether it would take a picture now: running, with none waiting.</summary>
    public bool WantsFrame => !_finished && !_queue.IsAddingCompleted && _queue.Count == 0;

    /// <summary>Pictures it had no room for (not those left out for a lower frame rate).</summary>
    public long FramesDropped => Interlocked.Read(ref _dropped);

    /// <summary>The stream's name, for the log.</summary>
    protected string Name { get; }

    /// <summary>The stream's own encoder settings now.</summary>
    protected Func<H264EncoderConfig> Full { get; }

    /// <summary>Its clock.</summary>
    protected TimeProvider Time { get; }

    /// <summary>Gets every encoded frame.</summary>
    protected Action<EncodedVideoFrame> OnFrame { get; }

    /// <summary>Said once, as a warning, when it fails with the error given: what its viewers get now.</summary>
    protected abstract string FailureMessage(string error);

    /// <summary>Said when it stops because no viewer wanted it for <see cref="StopDelay"/>; null for nothing.</summary>
    protected virtual string? UnwantedMessage => null;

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
                _unwantedSince ??= Time.GetUtcNow();
            }
            else
            {
                _target = bitrateBps;
                _unwantedSince = null;
            }
        }
    }

    /// <summary>Makes the next frame a key frame.</summary>
    public abstract void RequestKeyFrame();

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
        if (_started && !Threads.Stop(_thread, StopTimeout, $"leaving {Name}'s {_what} behind"))
        {
            return;
        }

        // The queue is not disposed: the pipeline's H.264 thread may still ask WantsFrame, or Offer, of
        // an encoder the update thread has just let go, and a disposed queue would throw there, failing
        // the stream and its recording. Completed, it takes nothing more and holds no picture.
        ReleaseQueued();
    }

    /// <summary>Encodes a picture (borrowed, in memory) at the bit rate <see cref="Retune"/> gives, its size and frame rate made to fit it.</summary>
    protected abstract void Encode(IMFSample* picture, long timestamp);

    /// <summary>Lets go of its encoder, as it stops.</summary>
    protected abstract void DisposeEncoder();

    /// <summary>Notes the settings it encodes at now, for <see cref="Config"/>.</summary>
    protected void Encoding(H264EncoderConfig config) => _config = config;

    /// <summary>The bit rate to encode at now: the target, when it is far enough from the one in use and the last change long enough ago (<see cref="LiveBitrate"/>).</summary>
    protected int Retune()
    {
        int target;
        lock (_targetLock)
        {
            target = _target ?? _bitrate.Applied;
        }

        return _bitrate.Follow(target);
    }

    /// <summary>
    /// Whether the picture at <paramref name="timestamp"/> is encoded: at a lower frame rate than the
    /// stream's (<paramref name="config"/> against <paramref name="full"/>), only those due at it.
    /// </summary>
    protected bool Due(H264EncoderConfig full, H264EncoderConfig config, long timestamp)
    {
        if (config.Fps < full.Fps && timestamp + (full.FrameDuration / 2) < _nextDue)
        {
            return false;
        }

        _nextDue = timestamp + config.FrameDuration;
        return true;
    }

    /// <summary>
    /// The picture (borrowed) scaled from the stream's size to <paramref name="config"/>'s by the video
    /// processor, in BT.709 colours or BT.601 (<paramref name="outputBt709"/>): a new sample the caller owns.
    /// </summary>
    protected IMFSample* Scale(IMFSample* picture, H264EncoderConfig full, H264EncoderConfig config, bool outputBt709, long timestamp)
    {
        if (_scaler is null || _scalerSize != (config.Width, config.Height))
        {
            _scaler?.Dispose();
            _scaler = null;
            _scaler = VideoConverter.Nv12Scaler(full.Width, full.Height, config.Width, config.Height, full.Bt709, outputBt709);
            _scalerSize = (config.Width, config.Height);
        }

        return _scaler.Convert(picture, timestamp, config.FrameDuration);
    }

    private void Run()
    {
        // Whether it stops for want of viewers, which the log may say: decided here, as the update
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

                // A picture of the GPU path is read back here, for this encoder only: it and its
                // scaler take pictures in memory, whichever they are.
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
                Log.Warn($"{Name}: {FailureMessage(ex.Message)}", ex);
            }
        }
        finally
        {
            _finished = true;
            try
            {
                DisposeEncoder();
                _scaler?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug($"{Name}: stopping its {_what}: {ex.Message}");
            }

            _scaler = null;
            ReleaseQueued();
            if (unwanted && UnwantedMessage is { } message)
            {
                Log.Info($"{Name}: {message}");
            }
        }
    }

    /// <summary>Whether it has been unwanted for <see cref="StopDelay"/>.</summary>
    private bool Unwanted()
    {
        lock (_targetLock)
        {
            return _unwantedSince is { } since && Time.GetUtcNow() - since >= StopDelay;
        }
    }

    private void ReleaseQueued()
    {
        while (_queue.TryTake(out (ComPtr<IMFSample> Sample, long Timestamp) left))
        {
            left.Sample.Dispose();
        }
    }
}
