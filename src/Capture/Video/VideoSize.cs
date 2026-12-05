namespace Capture.Video;

/// <summary>
/// The rules every video size keeps: even sides (4:2:0 video needs them), at least
/// <see cref="MinSide"/> pixels, and at most what H.264 encoders accept.
/// </summary>
internal static class VideoSize
{
    /// <summary>The smallest side a video may have: the smallest the encoders take.</summary>
    public const int MinSide = 64;

    /// <summary>The widest video encoded: what the Microsoft software H.264 encoder accepts, as it must always be able to take over.</summary>
    public const int MaxEncodeWidth = 4096;

    /// <summary>The tallest video encoded, for the same reason.</summary>
    public const int MaxEncodeHeight = 2304;

    /// <summary>A side rounded to even, and at least <see cref="MinSide"/>.</summary>
    public static int Even(double side) => Math.Max(MinSide, (int)Math.Round(side) & ~1);

    /// <summary>How much a picture is scaled to fit within a size, keeping its shape: never up, so at most 1.</summary>
    public static double FitScale(int width, int height, int maxWidth, int maxHeight) =>
        Math.Min(1, Math.Min(maxWidth / (double)width, maxHeight / (double)height));
}
