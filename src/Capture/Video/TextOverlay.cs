using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>One line of <see cref="TextOverlay"/> text.</summary>
/// <param name="Height">The letters' height in pixels.</param>
internal readonly record struct TextLine(string Text, int Height, bool Bold);

/// <summary>Text written over a picture, in any grey from black to white: the PAUSED card's and the redactions'.</summary>
internal static unsafe class TextOverlay
{
    /// <summary>
    /// Writes <paramref name="lines"/> in white, centred, one under the other in the middle of a
    /// top-down BGRX picture <paramref name="width"/> by <paramref name="height"/>. Returns false if
    /// GDI could not draw them; the picture is then as it was.
    /// </summary>
    public static bool Write(byte* pixels, int width, int height, params ReadOnlySpan<TextLine> lines) =>
        Write(pixels, width, height, 0xFF, lines);

    /// <summary>As <see cref="Write(byte*, int, int, ReadOnlySpan{TextLine})"/>, in grey level <paramref name="color"/> (0xFF white, 0 black).</summary>
    public static bool Write(byte* pixels, int width, int height, byte color, params ReadOnlySpan<TextLine> lines)
    {
        byte[]? coverage = Coverage(width, height, lines);
        if (coverage is null)
        {
            return false;
        }

        fixed (byte* cover = coverage)
        {
            Blend(cover, pixels, (nuint)width * (nuint)height, color);
        }

        return true;
    }

    /// <summary>
    /// How much the letters of <paramref name="lines"/>, laid out as <see cref="Write(byte*, int, int, ReadOnlySpan{TextLine})"/>
    /// lays them out, cover each pixel, 0-255, a byte a pixel; null if GDI could not draw them.
    /// </summary>
    public static byte[]? Coverage(int width, int height, params ReadOnlySpan<TextLine> lines)
    {
        // The text is drawn white on black into a bitmap of its own; its brightness then says how
        // much of each pixel the letters cover (grayscale antialiasing).
        HDC dc = CreateCompatibleDC(HDC.NULL);
        if (dc == HDC.NULL)
        {
            return null;
        }

        HBITMAP bitmap = default;
        var fonts = new List<HFONT>();
        try
        {
            var info = new BITMAPINFO();
            info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            info.bmiHeader.biWidth = width;
            info.bmiHeader.biHeight = -height; // top-down
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = BI.BI_RGB;
            void* bits = null;
            bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, HANDLE.NULL, 0);
            if (bitmap == HBITMAP.NULL || bits is null)
            {
                return null;
            }

            SelectObject(dc, (HGDIOBJ)bitmap);
            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, (COLORREF)0x00FFFFFF);

            // Each line takes a little more than its letters' height; the lines together are centred.
            int total = 0;
            foreach (TextLine line in lines)
            {
                total += Spacing(line);
            }

            int top = (height - total) / 2;
            const uint format = DT.DT_CENTER | DT.DT_VCENTER | DT.DT_SINGLELINE | DT.DT_NOPREFIX;
            foreach (TextLine line in lines)
            {
                HFONT font = CreateFont(line.Height, line.Bold ? FW.FW_BOLD : FW.FW_NORMAL);
                if (font == HFONT.NULL)
                {
                    return null;
                }

                fonts.Add(font);
                SelectObject(dc, (HGDIOBJ)font);
                var box = new RECT(0, top, width, top + Spacing(line));
                fixed (char* text = line.Text)
                {
                    DrawTextW(dc, text, line.Text.Length, &box, format);
                }

                top += Spacing(line);
            }

            GdiFlush();
            byte* drawn = (byte*)bits;
            byte[] coverage = new byte[width * height];
            for (int i = 0; i < coverage.Length; i++)
            {
                byte* p = drawn + i * 4;
                coverage[i] = Math.Max(p[0], Math.Max(p[1], p[2]));
            }

            return coverage;
        }
        finally
        {
            DeleteDC(dc); // before the objects it had selected
            if (bitmap != HBITMAP.NULL)
            {
                DeleteObject((HGDIOBJ)bitmap);
            }

            foreach (HFONT font in fonts)
            {
                DeleteObject((HGDIOBJ)font);
            }
        }
    }

    private static int Spacing(TextLine line) => line.Height * 7 / 5;

    private static HFONT CreateFont(int height, int weight)
    {
        fixed (char* face = "Segoe UI")
        {
            // A negative height is the letters' height in pixels, rather than the cell's.
            return CreateFontW(-height, 0, 0, 0, weight, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, 0, 0, ANTIALIASED_QUALITY, 0, face);
        }
    }

    /// <summary>Moves each of <paramref name="count"/> BGRX pixels towards grey level <paramref name="color"/> by how much the letters cover it (<see cref="Coverage"/>).</summary>
    public static void Blend(byte* coverage, byte* pixels, nuint count, byte color)
    {
        for (nuint i = 0; i < count; i++)
        {
            int cover = coverage[i];
            if (cover == 0)
            {
                continue;
            }

            byte* p = pixels + i * 4;
            for (int c = 0; c < 3; c++)
            {
                p[c] = (byte)(p[c] + (color - p[c]) * cover / 255);
            }
        }
    }
}
