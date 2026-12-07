namespace Capture.Video;

/// <summary>
/// How a live encoder (<see cref="LiveEncoder"/>) encodes a stream for viewers on slow networks, at
/// a bit rate lower than the stream's own: at the stream's size and frame rate while the bit rate
/// still gives each pixel enough (<see cref="MinBitsPerPixel"/> a frame); below that at half the
/// width and height, then a quarter; and below that at half the frame rate, and so on down to
/// <see cref="MinFps"/>. Sides stay even and at least <see cref="VideoSize.MinSide"/>.
/// </summary>
internal static class LiveEncoding
{
    /// <summary>
    /// The fewest bits a pixel a frame before the picture is made smaller: half of what a stream
    /// works out for itself (0.07), below which text smears.
    /// </summary>
    public const double MinBitsPerPixel = 0.035;

    /// <summary>How many times the width and height may be halved.</summary>
    public const int MaxHalvings = 2;

    /// <summary>The lowest frame rate the frame rate is halved down to.</summary>
    public const int MinFps = 5;

    /// <summary>The encoder settings for <paramref name="full"/> (the stream's own) at <paramref name="bitrateBps"/>, which is kept between <see cref="VideoSettings.MinBitrateKbps"/> and the stream's own.</summary>
    public static H264EncoderConfig Choose(H264EncoderConfig full, int bitrateBps)
    {
        int bitrate = Math.Clamp(bitrateBps, VideoSettings.MinBitrateKbps * 1000, Math.Max(full.BitrateBps, VideoSettings.MinBitrateKbps * 1000));
        int width = full.Width;
        int height = full.Height;
        for (int halvings = 0; halvings < MaxHalvings && BitsPerPixel(bitrate, width, height, full.Fps) < MinBitsPerPixel; halvings++)
        {
            int smallerWidth = VideoSize.Even(full.Width / (double)(2 << halvings));
            int smallerHeight = VideoSize.Even(full.Height / (double)(2 << halvings));
            if (smallerWidth == width && smallerHeight == height)
            {
                break; // as small as it goes
            }

            (width, height) = (smallerWidth, smallerHeight);
        }

        int fps = full.Fps;
        while (fps / 2 >= MinFps && BitsPerPixel(bitrate, width, height, fps) < MinBitsPerPixel)
        {
            fps /= 2;
        }

        // A key frame as often, in seconds, as the stream's own.
        int gopFrames = Math.Max(1, (int)Math.Round(full.GopFrames * (double)fps / full.Fps));
        return new H264EncoderConfig(width, height, fps, bitrate, gopFrames, full.Profile);
    }

    private static double BitsPerPixel(int bitrate, int width, int height, int fps) => bitrate / ((double)width * height * fps);
}
