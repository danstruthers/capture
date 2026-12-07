namespace Capture.Video;

/// <summary>
/// Where a part of the desktop is in a stream's picture: <see cref="Shown"/>, in desktop pixels, is
/// drawn into <see cref="Picture"/>, in the picture's pixels, scaled the same both ways. A screen,
/// the desktop or a region fills its picture one to one; a window is shown at its own size in the
/// middle of its stream's fixed size, or scaled down to fit it when it is larger, with black
/// around it (<see cref="FitWithin"/>).
/// </summary>
/// <param name="Shown">The part of the desktop shown.</param>
/// <param name="Picture">Where it is drawn in the picture.</param>
/// <param name="Window">
/// The window whose own picture is drawn there, where <see cref="Shown"/> is that window's place on
/// the desktop (--window-source window): not the windows in front of it (but for the dialogs it
/// owns, which Windows 10 draws in while they lie within it); 0 when it is the desktop itself,
/// whatever is on it.
/// </param>
internal readonly record struct DesktopView(DesktopRect Shown, DesktopRect Picture, nint Window = 0)
{
    /// <summary>A part of the desktop that fills a picture of its own size, one to one.</summary>
    public static DesktopView OneToOne(DesktopRect shown) => new(shown, new DesktopRect(0, 0, shown.Width, shown.Height));

    /// <summary>
    /// <paramref name="shown"/> scaled to fit a picture <paramref name="width"/> by
    /// <paramref name="height"/>, up or down, keeping its shape, in the middle of it.
    /// </summary>
    public static DesktopView Fit(DesktopRect shown, int width, int height)
    {
        double scale = Math.Min(width / (double)shown.Width, height / (double)shown.Height);
        int fittedWidth = Math.Clamp((int)Math.Round(shown.Width * scale), 1, width);
        int fittedHeight = Math.Clamp((int)Math.Round(shown.Height * scale), 1, height);
        return new DesktopView(shown, new DesktopRect((width - fittedWidth) / 2, (height - fittedHeight) / 2, fittedWidth, fittedHeight));
    }

    /// <summary>
    /// <paramref name="shown"/> at its own size, pixel for pixel, in the middle of a picture
    /// <paramref name="width"/> by <paramref name="height"/> when it fits in it; otherwise scaled
    /// down to fit, keeping its shape (<see cref="Fit"/>). Never made larger: what that would add
    /// is only blur or blocks, and the viewers can zoom in themselves.
    /// </summary>
    public static DesktopView FitWithin(DesktopRect shown, int width, int height) =>
        shown.Width <= width && shown.Height <= height
            ? new DesktopView(shown, new DesktopRect((width - shown.Width) / 2, (height - shown.Height) / 2, shown.Width, shown.Height))
            : Fit(shown, width, height);

    /// <summary>Whether the picture is the shown part at its own size, so that it needs no scaling.</summary>
    public bool IsOneToOne => Shown.Width == Picture.Width && Shown.Height == Picture.Height;

    /// <summary>
    /// The pixels of the picture that show any of <paramref name="desktop"/>, a rectangle in desktop
    /// pixels; null when none of it is shown. A pixel that shows part of it counts, so that a
    /// redaction placed here covers everything of it that scaling blends in: its edges are mapped
    /// exactly and rounded outwards, which takes in every pixel drawn whose footprint covers any of
    /// it, and those are the only ones that take anything from it (<see cref="PictureScaler"/>).
    /// </summary>
    public DesktopRect? ToPicture(DesktopRect desktop)
    {
        DesktopRect part = desktop.Intersect(Shown);
        if (part.IsEmpty)
        {
            return null;
        }

        int left = Picture.Left + Down(part.Left - Shown.Left, Picture.Width, Shown.Width);
        int right = Picture.Left + Up(part.Right - Shown.Left, Picture.Width, Shown.Width);
        int top = Picture.Top + Down(part.Top - Shown.Top, Picture.Height, Shown.Height);
        int bottom = Picture.Top + Up(part.Bottom - Shown.Top, Picture.Height, Shown.Height);
        return new DesktopRect(left, top, right - left, bottom - top);
    }

    /// <summary><paramref name="value"/> times <paramref name="numerator"/> over <paramref name="denominator"/>, rounded down (all three are at least 0).</summary>
    private static int Down(int value, int numerator, int denominator) => (int)((long)value * numerator / denominator);

    /// <summary>The same, rounded up.</summary>
    private static int Up(int value, int numerator, int denominator) => (int)(((long)value * numerator + denominator - 1) / denominator);
}
