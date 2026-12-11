using System.Runtime.InteropServices;
using Capture.Interop;

namespace Capture.Video;

/// <summary>
/// One libvpx VP8 encoder (<see cref="Vpx"/>) for a live view of a screen or a camera: I420 pictures
/// of one size in, a VP8 frame out for each (libvpx may still give none for one, though it is not
/// asked to leave any out). Set up for live viewers, not for keeping:
/// <list type="bullet">
/// <item>Real time: each picture is encoded as it comes (no look-ahead), at <see cref="Speed"/>,
/// on <see cref="ThreadsFor"/> threads.</item>
/// <item>Constant bit rate, with WebRTC's buffer settings and a key frame at most about
/// <see cref="MaxKeyFramePercent"/> percent of a frame's share of the bit rate. No picture is left
/// out to keep to the rate: on a busy screen (scrolling, say) leaving pictures out makes the motion
/// between the ones encoded larger than the encoder looks for, so that each costs as much as a key
/// frame, and the stream fell to two pictures a second in a test; the quality drops instead.</item>
/// <item>Screen content: blocks that barely changed are kept as they were
/// (<see cref="StaticThreshold"/>), and rate control knows that a screen is mostly still and then
/// changes a lot at once.</item>
/// <item>Error resilient: a frame's entropy coding does not lean on the frames before it, so a
/// lost packet spoils only what refers to the picture it carried. The pictures after it still do:
/// a viewer that lost one asks for a key frame (PLI) to go on cleanly.</item>
/// </list>
/// <para>
/// A new bit rate is taken by the running encoder (<see cref="SetBitrate"/>), without a key frame. A
/// new size takes a new encoder: neither the size nor the number of threads of a running VP8
/// encoder is ever changed, the least tried of what it does (where CVE-2023-5217 was, fixed in
/// libvpx 1.13.1).
/// </para>
/// <para>Not thread-safe: one thread uses it.</para>
/// </summary>
internal sealed unsafe class Vp8Encoder : IDisposable
{
    /// <summary>
    /// libvpx's speed for VP8 in real time (VP8E_SET_CPUUSED): a negative value is a fixed speed
    /// (12 of 16 here; higher is faster and worse), where a positive one would have libvpx change
    /// speed to fit each picture into a share of a frame's time, which costs whatever the PC has to
    /// give. Measured on busy 1080p and 1440p screens at 30 fps: 12 costs a few percent less CPU
    /// than 8 for much the same picture; 16 a tenth less again, and loses detail on text (see
    /// docs/architecture.md).
    /// </summary>
    internal const int Speed = -12;

    /// <summary>The largest a key frame may be, in percent of a frame's share of the bit rate: WebRTC's, for 30 fps.</summary>
    internal const int MaxKeyFramePercent = 900;

    /// <summary>How little a 16x16 block may change and be kept as it was: WebRTC's for screens.</summary>
    internal const int StaticThreshold = 100;

    /// <summary>The 1/s timebase pictures' times are in: 100-ns ticks, as the session clock's.</summary>
    private const int TicksPerSecond = 10_000_000;

    private readonly Vpx.CodecContext* _context;
    private Vpx.EncoderConfig _config;
    private Vpx.Image _image;
    private bool _disposed;

    /// <param name="width">The pictures' width: even.</param>
    /// <param name="height">The pictures' height: even.</param>
    /// <param name="bitrateBps">The bit rate to begin with.</param>
    /// <param name="keyFrameInterval">The most frames from one key frame to the next.</param>
    /// <param name="threads">The threads it encodes on; <see cref="ThreadsFor"/> unless a test says otherwise.</param>
    /// <param name="speed">VP8E_SET_CPUUSED; <see cref="Speed"/> unless a test says otherwise.</param>
    /// <exception cref="InvalidOperationException">libvpx refused the settings.</exception>
    /// <exception cref="DllNotFoundException">vpx.dll is missing.</exception>
    public Vp8Encoder(int width, int height, int bitrateBps, int keyFrameInterval, int? threads = null, int speed = Speed)
    {
        Width = width;
        Height = height;
        BitrateBps = bitrateBps;
        Threads = threads ?? ThreadsFor(width, height);

        nint iface = Vpx.vpx_codec_vp8_cx();
        Vpx.EncoderConfig config;
        Vpx.Check(Vpx.vpx_codec_enc_config_default(iface, &config, 0), "Setting up a VP8 encoder");
        config.g_threads = (uint)Threads;
        config.g_w = (uint)width;
        config.g_h = (uint)height;
        config.g_timebase_num = 1;
        config.g_timebase_den = TicksPerSecond;
        config.g_error_resilient = Vpx.ErrorResilientDefault;
        config.g_pass = 0;
        config.g_lag_in_frames = 0;
        config.rc_dropframe_thresh = 0;
        config.rc_resize_allowed = 0;
        config.rc_end_usage = Vpx.ConstantBitrate;
        config.rc_target_bitrate = Kbps(bitrateBps);
        config.rc_min_quantizer = 2;
        config.rc_max_quantizer = 56;
        config.rc_undershoot_pct = 100;
        config.rc_overshoot_pct = 15;
        config.rc_buf_initial_sz = 500;
        config.rc_buf_optimal_sz = 600;
        config.rc_buf_sz = 1000;
        config.kf_mode = Vpx.KeyFramesAuto;
        config.kf_min_dist = 0;
        config.kf_max_dist = (uint)Math.Max(1, keyFrameInterval);
        _config = config;

        _context = (Vpx.CodecContext*)NativeMemory.AllocZeroed((nuint)sizeof(Vpx.CodecContext));
        int error;
        fixed (Vpx.EncoderConfig* settings = &_config)
        {
            error = Vpx.vpx_codec_enc_init_ver(_context, iface, settings, 0, Vpx.EncoderAbiVersion);
        }

        if (error != Vpx.Ok)
        {
            string why = Vpx.Describe(error, _context);
            NativeMemory.Free(_context);
            throw new InvalidOperationException($"A VP8 encoder for {width}x{height} could not be made: {why}.");
        }

        try
        {
            Control(Vpx.Control.CpuUsed, speed);
            Control(Vpx.Control.NoiseSensitivity, 0);
            Control(Vpx.Control.StaticThreshold, StaticThreshold);
            Control(Vpx.Control.ScreenContentMode, 1);
            Control(Vpx.Control.MaxIntraBitratePercent, MaxKeyFramePercent);
        }
        catch
        {
            Dispose();
            throw;
        }

        _image = new Vpx.Image
        {
            fmt = Vpx.ImageFormatI420,
            w = (uint)width,
            h = (uint)height,
            d_w = (uint)width,
            d_h = (uint)height,
            bit_depth = 8,
            x_chroma_shift = 1,
            y_chroma_shift = 1,
            bps = 12,
        };
    }

    /// <summary>The pictures' width.</summary>
    public int Width { get; }

    /// <summary>The pictures' height.</summary>
    public int Height { get; }

    /// <summary>The bit rate it encodes at now.</summary>
    public int BitrateBps { get; private set; }

    /// <summary>The threads it encodes on.</summary>
    public int Threads { get; }

    /// <summary>
    /// How many threads an encoder for pictures this large is given: one below 640x480, two up to
    /// 2560x1440, four above, and never more than half the processors, so that a busy stream leaves
    /// the rest of the PC (and the recording's encoder) room. Measured: VP8's threads split each
    /// picture into rows, and two take half the time of one at 1080p and 1440p for a little more
    /// CPU time in all, while four take little less time than two for a good deal more.
    /// </summary>
    public static int ThreadsFor(int width, int height)
    {
        long pixels = (long)width * height;
        int wanted = pixels > 2560 * 1440 ? 4 : pixels >= 640 * 480 ? 2 : 1;
        return Math.Clamp(Math.Min(wanted, Environment.ProcessorCount / 2), 1, wanted);
    }

    /// <summary>Takes another bit rate from the next frame on, without a key frame.</summary>
    public void SetBitrate(int bitrateBps)
    {
        if (Kbps(bitrateBps) == _config.rc_target_bitrate)
        {
            BitrateBps = bitrateBps;
            return;
        }

        _config.rc_target_bitrate = Kbps(bitrateBps);
        fixed (Vpx.EncoderConfig* settings = &_config)
        {
            Vpx.Check(Vpx.vpx_codec_enc_config_set(_context, settings), "Changing the VP8 bit rate", _context);
        }

        BitrateBps = bitrateBps;
    }

    /// <summary>
    /// Encodes a picture: its three planes, Y at <paramref name="strideY"/> bytes a row and U and V
    /// at <paramref name="strideUv"/>, captured at <paramref name="timestamp"/> (100-ns ticks, rising).
    /// Returns the frame, or null when libvpx gave none for the picture (it is not asked to leave
    /// pictures out, but may).
    /// </summary>
    public (byte[] Data, bool IsKeyFrame)? Encode(byte* y, byte* u, byte* v, int strideY, int strideUv, long timestamp, long duration, bool keyFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _image.planeY = y;
        _image.planeU = u;
        _image.planeV = v;
        _image.strideY = strideY;
        _image.strideU = strideUv;
        _image.strideV = strideUv;

        int error;
        fixed (Vpx.Image* image = &_image)
        {
            error = Vpx.vpx_codec_encode(_context, image, timestamp, (uint)Math.Clamp(duration, 1, uint.MaxValue), keyFrame ? Vpx.ForceKeyFrame : 0, Vpx.DeadlineRealtime);
        }

        Vpx.Check(error, "Encoding a VP8 frame", _context);

        // One frame at most comes out of a real-time encoder without look-ahead, in one packet
        // unless it was asked for its partitions apart (it is not).
        (byte[] Data, bool IsKeyFrame)? frame = null;
        nint iterator = 0;
        for (Vpx.Packet* packet; (packet = Vpx.vpx_codec_get_cx_data(_context, &iterator)) is not null;)
        {
            if (packet->kind != Vpx.FramePacket)
            {
                continue;
            }

            byte[] data = new byte[(int)packet->sz];
            new ReadOnlySpan<byte>(packet->buf, data.Length).CopyTo(data);
            frame = (data, (packet->flags & Vpx.FrameIsKey) != 0);
        }

        return frame;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Vpx.vpx_codec_destroy(_context);
        NativeMemory.Free(_context);
    }

    private static uint Kbps(int bitrateBps) => (uint)Math.Max(1, (bitrateBps + 500) / 1000);

    private void Control(Vpx.Control id, int value) => Vpx.Check(Vpx.vpx_codec_control_(_context, id, value), $"Setting the VP8 encoder's {id}", _context);
}
