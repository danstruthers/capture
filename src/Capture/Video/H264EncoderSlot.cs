using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>What a stream's H.264 encoding is asked to be: a frame rate, and a bit rate in bits per second (null: worked out from the video's size and the frame rate).</summary>
internal sealed record EncodingRequest(int Fps, int? BitrateBps);

/// <summary>
/// A stream's H.264 encoder, and the rules for replacing it.
/// <list type="bullet">
/// <item>An encoder's frame rate, rate control and GOP length are fixed when it is set up, so a new
/// frame rate or bit rate means a new encoder (<see cref="Follow"/>). Its first frame is a key frame,
/// and consumers carry on from there.</item>
/// <item>When no hardware encoder takes the new settings, the software encoder does if it is allowed
/// (<see cref="EncoderPreference.Auto"/>). When only a hardware encoder is allowed, the old settings
/// stay and the request is taken back, so that it is not tried again at every frame and the state
/// says what runs; unless another request came in meanwhile, which is tried next.</item>
/// <item>A hardware encoder that fails while encoding is replaced by the software encoder, if it is
/// allowed (<see cref="Encode"/>). Once the stream has had to use the software encoder, a new
/// encoder is a software one too, without searching for hardware encoders again.</item>
/// <item>An encoder being replaced is drained first, so that the frames it still holds are not lost;
/// one that failed is not. Its count of dropped frames is kept (<see cref="DroppedInputs"/>).</item>
/// </list>
/// <para>
/// Threads: <see cref="SetFrameRate"/> and <see cref="SetBitrate"/> from any thread; they change
/// <see cref="Requested"/>, which only they and a taken-back request write. <see cref="Follow"/>,
/// <see cref="Encode"/> and <see cref="Dispose"/> from one encoding thread at a time (the pipeline's
/// H.264 thread, then whoever disposes it): only they replace the encoder and write what is in effect.
/// The rest may be read from any thread.
/// </para>
/// </summary>
internal sealed unsafe class H264EncoderSlot : IDisposable
{
    private readonly object _requestLock = new();
    private readonly Func<EncodingRequest, H264EncoderConfig> _configFor;
    private readonly Func<H264EncoderConfig, EncoderPreference, H264Encoder> _create;
    private readonly Func<H264EncoderConfig, H264Encoder> _createSoftware;
    private readonly EncoderPreference _allowed;
    private readonly string _name;
    private readonly Action<EncodedVideoFrame> _onFrame;

    private volatile EncodingRequest _requested;
    private volatile H264EncoderConfig _config;
    private volatile H264Encoder _encoder;
    private volatile bool _disposed;
    private EncodingRequest _inEffect; // the request _config was made from
    private bool _reconfigure;         // the encoding thread's: work the settings out again (Reconfigure)
    private EncoderPreference _preference; // what to create next: as allowed, until the software encoder has had to take over
    private long _retiredDrops;

    /// <param name="request">The frame rate and bit rate to begin with.</param>
    /// <param name="configFor">The encoder settings for a request.</param>
    /// <param name="allowed">Which encoders may be used (--encoder).</param>
    /// <param name="name">The stream's name, for the log.</param>
    /// <param name="onFrame">Gets every encoded frame, on whichever thread the encoder delivers it (<see cref="H264Encoder.FrameEncoded"/>).</param>
    /// <param name="create">Makes an encoder: <see cref="H264Encoders.Create"/>, unless a test puts a simulated hardware encoder here.</param>
    /// <param name="createSoftware">Makes the software encoder that takes over: <see cref="H264Encoders.CreateSoftware"/> unless a test says otherwise.</param>
    public H264EncoderSlot(
        EncodingRequest request,
        Func<EncodingRequest, H264EncoderConfig> configFor,
        EncoderPreference allowed,
        string name,
        Action<EncodedVideoFrame> onFrame,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? create = null,
        Func<H264EncoderConfig, H264Encoder>? createSoftware = null)
    {
        _configFor = configFor;
        _create = create ?? H264Encoders.Create;
        _createSoftware = createSoftware ?? H264Encoders.CreateSoftware;
        _allowed = allowed;
        _name = name;
        _onFrame = onFrame;
        _requested = _inEffect = request;
        _config = configFor(request);
        _encoder = _create(_config, allowed);
        _encoder.FrameEncoded += onFrame;
        _preference = _encoder.IsHardware ? allowed : EncoderPreference.Software;
    }

    /// <summary>The frame rate and bit rate asked for, including a change that has not yet reached the encoder.</summary>
    public EncodingRequest Requested => _requested;

    /// <summary>The settings of the encoder running now.</summary>
    public H264EncoderConfig Config => _config;

    /// <summary>The name of the encoder running now (<see cref="H264Encoder.Name"/>); it changes when the encoder is replaced.</summary>
    public string EncoderName => _encoder.Name;

    /// <summary>Whether the encoder running now is a hardware one.</summary>
    public bool IsHardware => _encoder.IsHardware;

    /// <summary>The device whose Direct3D 11 surfaces the encoder running now takes (<see cref="H264Encoder.SurfaceDevice"/>); null when it takes pictures in memory.</summary>
    public GpuDevice? SurfaceDevice => _encoder.SurfaceDevice;

    /// <summary>What the encoder running now asks its surfaces to be bound as (<see cref="H264Encoder.SurfaceBindFlags"/>).</summary>
    public uint SurfaceBindFlags => _encoder.SurfaceBindFlags;

    /// <summary>Frames the encoders were not ready for, the ones replaced included.</summary>
    public long DroppedInputs => Interlocked.Read(ref _retiredDrops) + (_disposed ? 0 : _encoder.DroppedInputs);

    /// <summary>Asks for a new frame rate; the encoder is replaced before the next frame it encodes.</summary>
    public void SetFrameRate(int fps)
    {
        lock (_requestLock)
        {
            _requested = _requested with { Fps = fps };
        }
    }

    /// <summary>Asks for a new bit rate (null: worked out from the size and frame rate); the encoder is replaced before the next frame it encodes.</summary>
    public void SetBitrate(int? bitrateBps)
    {
        lock (_requestLock)
        {
            _requested = _requested with { BitrateBps = bitrateBps };
        }
    }

    /// <summary>Asks the encoder running now for a key frame next. Any thread; an encoder that replaces it starts with a key frame anyway.</summary>
    public void RequestKeyFrame() => _encoder.RequestKeyFrame();

    /// <summary>
    /// Has the next <see cref="Follow"/> work out the settings again, even for the frame rate and bit
    /// rate in effect: the encoder is replaced if they come out otherwise (a stream whose GPU path
    /// failed no longer offers its encoder surfaces). The encoding thread.
    /// </summary>
    public void Reconfigure() => _reconfigure = true;

    /// <summary>Replaces the encoder if what is asked for needs another one (see the rules above). The encoding thread, before each frame.</summary>
    public void Follow()
    {
        EncodingRequest request = _requested;
        if (request == _inEffect && !_reconfigure)
        {
            return;
        }

        _reconfigure = false;

        H264EncoderConfig wanted = _configFor(request);
        if (wanted == _config)
        {
            _inEffect = request; // the same settings: an automatic bit rate now asked for as that number, or the other way round
            return;
        }

        Retire(drain: true);
        H264Encoder replacement;
        try
        {
            replacement = _create(wanted, _preference);
        }
        catch (Exception ex) when (_allowed == EncoderPreference.Auto && _preference != EncoderPreference.Software)
        {
            Log.Warn($"{_name}: no hardware encoder for {wanted.Fps} fps at {wanted.BitrateBps / 1000} kbit/s ({ex.Message}); switching to the software encoder.");
            replacement = _createSoftware(wanted);
        }
        catch (Exception ex) when (_allowed == EncoderPreference.Hardware)
        {
            Log.Warn($"{_name}: the hardware encoder cannot run at {wanted.Fps} fps and {wanted.BitrateBps / 1000} kbit/s ({ex.Message}); staying at {_config.Fps} fps and {_config.BitrateBps / 1000} kbit/s.");
            lock (_requestLock)
            {
                if (_requested == request)
                {
                    _requested = _inEffect;
                }
            }

            request = _inEffect;
            wanted = _config;
            replacement = _create(wanted, _preference);
        }

        if (!replacement.IsHardware)
        {
            _preference = EncoderPreference.Software;
        }

        _config = wanted;
        _inEffect = request;
        Use(replacement);
        Log.Debug($"{_name}: {wanted.Fps} fps, {wanted.BitrateBps / 1000} kbit/s, {replacement.Name}.");
    }

    /// <summary>
    /// Encodes a frame, and takes ownership of the sample. If a hardware encoder fails (driver
    /// reset, device lost) and the software encoder is allowed, that takes over; the stream goes on
    /// from its first key frame.
    /// </summary>
    public void Encode(IMFSample* sample)
    {
        try
        {
            _encoder.Encode(sample);
        }
        catch (Exception ex) when (_encoder.IsHardware && _allowed == EncoderPreference.Auto)
        {
            Log.Warn($"{_name}: hardware encoder '{_encoder.Name}' failed ({ex.Message}); switching to the software encoder.");
            Retire(drain: false); // a failed encoder has nothing worth draining
            _preference = EncoderPreference.Software;
            Use(_createSoftware(_config));
        }
    }

    /// <summary>Drains the encoder: the frames it still holds reach <c>onFrame</c> before this returns.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true; // from here its count is in _retiredDrops
        Retire(drain: true);
    }

    /// <summary>
    /// Shuts the current encoder down. With <paramref name="drain"/>, the frames it is still holding
    /// come out first and are handed on like any other: that is why it is closed while still
    /// subscribed, and unsubscribed only afterwards. (Unsubscribing first would silently cut the end
    /// off every recording at each frame rate change and at shutdown.)
    /// </summary>
    private void Retire(bool drain)
    {
        H264Encoder old = _encoder;
        old.Close(drain);
        old.FrameEncoded -= _onFrame;
        Interlocked.Add(ref _retiredDrops, old.DroppedInputs);
    }

    /// <summary>Makes <paramref name="encoder"/> the current one; after <see cref="Retire"/>.</summary>
    private void Use(H264Encoder encoder)
    {
        encoder.FrameEncoded += _onFrame;
        _encoder = encoder;
    }
}
