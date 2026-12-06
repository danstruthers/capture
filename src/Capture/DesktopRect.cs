namespace Capture;

/// <summary>A rectangle on the desktop, in desktop pixels (the primary screen's top-left corner is 0, 0).</summary>
internal readonly record struct DesktopRect(int Left, int Top, int Width, int Height)
{
    /// <summary>The first column to the right of the rectangle, in desktop pixels: not inside it.</summary>
    public int Right => Left + Width;

    /// <summary>The first row below the rectangle, in desktop pixels: not inside it.</summary>
    public int Bottom => Top + Height;

    /// <summary>Whether it covers no pixel at all.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The smallest rectangle around all of <paramref name="rects"/> (at least one): the desktop several screens make.</summary>
    public static DesktopRect Bounds(IEnumerable<DesktopRect> rects)
    {
        DesktopRect[] all = [.. rects];
        int left = all.Min(rect => rect.Left);
        int top = all.Min(rect => rect.Top);
        return new DesktopRect(left, top, all.Max(rect => rect.Right) - left, all.Max(rect => rect.Bottom) - top);
    }

    /// <summary>The part of this rectangle inside <paramref name="other"/>; empty if none.</summary>
    public DesktopRect Intersect(DesktopRect other)
    {
        int left = Math.Max(Left, other.Left);
        int top = Math.Max(Top, other.Top);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new DesktopRect(left, top, right - left, bottom - top) : default;
    }

    /// <summary>The same rectangle moved by <paramref name="x"/>, <paramref name="y"/>.</summary>
    public DesktopRect Offset(int x, int y) => this with { Left = Left + x, Top = Top + y };

    public override string ToString() => $"{Width}x{Height} at {Left},{Top}";
}
