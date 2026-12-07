using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;

namespace Capture.Video;

/// <summary>Which H.264 encoder a stream uses (--encoder).</summary>
internal enum EncoderPreference
{
    /// <summary>Hardware when a working hardware encoder exists, otherwise software.</summary>
    Auto,

    /// <summary>Only a hardware encoder: without a working one, the stream fails rather than use the software encoder.</summary>
    Hardware,

    /// <summary>The Microsoft software encoder.</summary>
    Software,
}

/// <summary>An H.264 profile; each value is its profile_idc, as MF_MT_MPEG2_PROFILE and the SPS carry it.</summary>
internal enum H264Profile
{
    /// <summary>The simplest (no CABAC, no B-frames): what every H.264 decoder plays.</summary>
    Baseline = 66,

    /// <summary>Adds CABAC entropy coding, among others: smaller for the same quality.</summary>
    Main = 77,

    /// <summary>Adds 8x8 transforms to Main, among others: smaller again.</summary>
    High = 100,
}

/// <summary>How an H.264 encoder is set up; a change of any of it takes a new encoder.</summary>
/// <param name="Width">The picture's width, in pixels.</param>
/// <param name="Height">The picture's height, in pixels; it also decides <see cref="Bt709"/>.</param>
/// <param name="Fps">Frames a second.</param>
/// <param name="BitrateBps">The average bit rate, in bits per second.</param>
/// <param name="GopFrames">Frames from one key frame to the next.</param>
/// <param name="Surfaces">
/// With --gpu-path, the device whose Direct3D 11 surfaces a hardware encoder is offered
/// (<see cref="H264Encoder.SurfaceDevice"/>); null for pictures in memory only. The software encoder
/// never takes it: it is handed surfaces as they are, which Media Foundation reads back for it.
/// </param>
internal sealed record H264EncoderConfig(int Width, int Height, int Fps, int BitrateBps, int GopFrames, H264Profile Profile, GpuDevice? Surfaces = null)
{
    /// <summary>
    /// Whether the video is BT.709 (HD) rather than BT.601 (SD), by its height, as decoders assume
    /// when the stream does not say. <see cref="VideoConverter.ToNv12"/> converts to match.
    /// </summary>
    public bool Bt709 => IsBt709(Height);

    /// <summary>Whether video this tall is BT.709 (<see cref="Bt709"/>).</summary>
    public static bool IsBt709(int height) => height >= 720;

    /// <summary>One frame's length, in ticks (100 ns).</summary>
    public long FrameDuration => MediaClock.TicksPerSecond / Fps;

    /// <summary>The H.264 media type of this video: size, frame rate, bit rate and profile, without its colour description.</summary>
    public unsafe IMFMediaType* CreateMediaType()
    {
        IMFMediaType* type = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_H264, Width, Height, Fps);
        try
        {
            Mf.Set(type, MF_MT_AVG_BITRATE, (uint)BitrateBps);
            Mf.Set(type, MF_MT_MPEG2_PROFILE, (uint)Profile);
            return type;
        }
        catch
        {
            Com.Release(type);
            throw;
        }
    }
}

/// <summary>One encoded H.264 access unit in Annex B format.</summary>
internal sealed class EncodedVideoFrame
{
    /// <summary>The access unit, Annex B. A key frame carries its SPS and PPS ahead of the picture once the encoder has given them (see <see cref="SequenceHeader"/>).</summary>
    public required byte[] Data { get; init; }

    /// <summary>When its picture was captured, on the session clock (<see cref="MediaClock"/>), in 100 ns ticks.</summary>
    public required long Timestamp { get; init; }

    /// <summary>How long it shows, in 100 ns ticks: as the encoder says, or one frame at the configured rate when it does not.</summary>
    public required long Duration { get; init; }

    /// <summary>Whether it is an IDR picture, which a decoder can start from.</summary>
    public required bool IsKeyFrame { get; init; }

    /// <summary>On key frames: start code + SPS + start code + PPS. Null on other frames, and on a key frame that came before the encoder gave its parameter sets.</summary>
    public byte[]? SequenceHeader { get; init; }
}
