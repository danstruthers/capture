using Capture.Video;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace Capture.Tests;

/// <summary>
/// Decodes VP8 frames with the VP8 decoder of SIPSorceryMedia.Encoders (the package whose libvpx the
/// capture client encodes with), so that a test can look at what a VP8 stream shows: the colours of
/// the last picture decoded, which the package hands over as 24-bit BGR (from BT.601, full range).
/// </summary>
internal sealed class TestVp8Decoder : IDisposable
{
    private readonly VpxVideoEncoder _codec = new();
    private byte[] _picture = [];

    /// <summary>The size of the last picture decoded.</summary>
    public int Width { get; private set; }

    /// <summary>The size of the last picture decoded.</summary>
    public int Height { get; private set; }

    /// <summary>Pictures decoded so far.</summary>
    public int Pictures { get; private set; }

    /// <summary>Decodes a frame; true when it gave a picture.</summary>
    public bool Decode(EncodedVideoFrame frame) => Decode(frame.Data);

    /// <summary>Decodes a frame; true when it gave a picture.</summary>
    public bool Decode(byte[] frame)
    {
        bool decoded = false;
        foreach (VideoSample sample in _codec.DecodeVideo(frame, VideoPixelFormatsEnum.Bgr, VideoCodecsEnum.VP8))
        {
            (Width, Height, _picture) = ((int)sample.Width, (int)sample.Height, sample.Sample);
            Pictures++;
            decoded = true;
        }

        return decoded;
    }

    /// <summary>The average of blue, green and red over a rectangle of the last picture.</summary>
    public (double Blue, double Green, double Red) AverageColour(int left, int top, int width, int height)
    {
        double blue = 0;
        double green = 0;
        double red = 0;
        for (int y = top; y < top + height; y++)
        {
            for (int x = left; x < left + width; x++)
            {
                int at = ((y * Width) + x) * 3;
                blue += _picture[at];
                green += _picture[at + 1];
                red += _picture[at + 2];
            }
        }

        double count = (double)width * height;
        return (blue / count, green / count, red / count);
    }

    /// <summary>The average brightness (BT.601 luma, 0-255) over a rectangle of the last picture.</summary>
    public double AverageLuma(int left, int top, int width, int height)
    {
        (double blue, double green, double red) = AverageColour(left, top, width, height);
        return (0.299 * red) + (0.587 * green) + (0.114 * blue);
    }

    public void Dispose() => _codec.Dispose();
}
