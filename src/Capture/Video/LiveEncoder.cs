using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Video;

/// <summary>
/// A second H.264 encoder for a stream, for viewers whose network cannot take the stream as it is
/// recorded: the same pictures at a lower bit rate, and at a smaller size or frame rate when the bit
/// rate is low (<see cref="LiveEncoding"/>). It never touches the stream's own encoder. How it is fed,
/// follows its target and stops is <see cref="SecondaryEncoder"/>'s.
/// <list type="bullet">
/// <item>A new bit rate is taken at most every two seconds when lower, every five seconds when
/// higher, and only when it differs by a fifth or more (<see cref="LiveBitrate"/>); each takes a new
/// encoder, which starts with a key frame.</item>
/// <item>The encoder is chosen as the stream's own is (<see cref="H264EncoderSlot"/>): hardware if
/// one works, else software, with the same fallback. If it fails, its viewers stay on the stream as
/// it is.</item>
/// </list>
/// <para>
/// Its frames come out on its own thread or on a hardware encoder's event thread.
/// </para>
/// </summary>
internal sealed unsafe class LiveEncoder : SecondaryEncoder
{
    private readonly EncoderPreference _allowed;
    private readonly Func<H264EncoderConfig, EncoderPreference, H264Encoder>? _create;

    private volatile H264EncoderSlot? _slot; // made and replaced by the encoding thread; asked for key frames from any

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
        : base(name, "live encoder", "live", full, time, targetBps, onFrame)
    {
        _allowed = allowed;
        _create = create;
    }

    /// <summary>Asks the encoder running now for a key frame next.</summary>
    public override void RequestKeyFrame() => _slot?.RequestKeyFrame();

    /// <inheritdoc/>
    protected override string FailureMessage(string error) =>
        $"the encoder for viewers on slow networks failed ({error}); they get the stream as it is, paced to their network.";

    /// <inheritdoc/>
    protected override void Encode(IMFSample* picture, long timestamp)
    {
        H264EncoderConfig full = Full();
        int bitrate = Retune();
        if (_slot is null)
        {
            _slot = new H264EncoderSlot(new EncodingRequest(full.Fps, bitrate), request => LiveEncoding.Choose(Full(), request.BitrateBps ?? full.BitrateBps), _allowed, $"{Name} (for slow networks)", OnFrame, _create);
        }
        else
        {
            _slot.SetFrameRate(full.Fps);
            _slot.SetBitrate(bitrate);
            _slot.Follow();
        }

        H264EncoderConfig config = _slot.Config;
        Encoding(config);
        if (!Due(full, config, timestamp))
        {
            return;
        }

        IMFSample* input = config.Width == full.Width && config.Height == full.Height
            ? Mf.ShareBuffer(picture, timestamp, config.FrameDuration)
            : Scale(picture, full, config, config.Bt709, timestamp);
        _slot.Encode(input);
    }

    /// <inheritdoc/>
    protected override void DisposeEncoder()
    {
        H264EncoderSlot? slot = _slot;
        _slot = null;
        slot?.Dispose();
    }
}
