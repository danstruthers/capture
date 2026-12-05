using System.Runtime.InteropServices;
using Capture.Video;

namespace Capture.Tests;

/// <summary>A picture in memory, four bytes a pixel (B, G, R, X) row by row from the top, for tests that paint pictures or look at them.</summary>
internal sealed unsafe class TestPicture
{
    /// <summary>A picture whose every byte is <paramref name="fill"/>: a shade of grey.</summary>
    public TestPicture(int width, int height, byte fill = 0)
    {
        Width = width;
        Height = height;
        Bytes = new byte[width * height * 4];
        Array.Fill(Bytes, fill);
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The pixels' bytes.</summary>
    public byte[] Bytes { get; }

    /// <summary>The blue value of a pixel; setting it makes the pixel that shade of grey.</summary>
    public byte this[int x, int y]
    {
        get => Bytes[(y * Width + x) * 4];
        set => Bytes.AsSpan((y * Width + x) * 4, 3).Fill(value);
    }

    /// <summary>A copy of a picture in native memory, such as a <see cref="PauseCard"/>'s.</summary>
    public static TestPicture Copy(IntPtr pixels, int width, int height)
    {
        var picture = new TestPicture(width, height);
        Marshal.Copy(pixels, picture.Bytes, 0, picture.Bytes.Length);
        return picture;
    }

    /// <summary>The whole width of the picture, from row <paramref name="top"/> up to (not including) row <paramref name="bottom"/>.</summary>
    public DesktopRect Rows(int top, int bottom) => new(0, top, Width, bottom - top);

    /// <summary>Paints a mask's boxes over the picture, which has to be the size of the mask's area.</summary>
    public void Paint(RedactionMask mask)
    {
        fixed (byte* pixels = Bytes)
        {
            mask.Paint(pixels);
        }
    }

    /// <summary>Blurs an area of the picture in blocks of the given size.</summary>
    public void Blur(DesktopRect area, int block)
    {
        fixed (byte* pixels = Bytes)
        {
            RedactionBlur.Apply(pixels, Width * 4, area, block);
        }
    }

    /// <summary>How many pixels in an area have a blue value that matches.</summary>
    public int Count(DesktopRect within, Func<int, bool> match) => CountWhere(within, at => match(Bytes[at]));

    /// <summary>How many pixels in an area are white, or nearly: blue, green and red all above 200.</summary>
    public int WhitePixels(DesktopRect within) => CountWhere(within, at => Bytes[at] > 200 && Bytes[at + 1] > 200 && Bytes[at + 2] > 200);

    /// <summary>How many pixels in an area match, given the index of each one's first byte.</summary>
    private int CountWhere(DesktopRect within, Func<int, bool> match)
    {
        int count = 0;
        for (int y = within.Top; y < within.Bottom; y++)
        {
            for (int x = within.Left; x < within.Right; x++)
            {
                if (match((y * Width + x) * 4))
                {
                    count++;
                }
            }
        }

        return count;
    }
}
