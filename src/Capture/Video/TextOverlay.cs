using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>One line of <see cref="TextOverlay"/> text.</summary>
/// <param name="Height">The letters' height in pixels.</param>
internal readonly record struct TextLine(string Text, int Height, bool Bold);

/// <summary>White text written over a picture: the PAUSED card's and the redactions'.</summary>
internal static unsafe class TextOverlay
{
    /// <summary>
    /// Writes <paramref name="lines"/> in white, centred, one under the other in the middle of a
    /// top-down BGRX picture <paramref name="width"/> by <paramref name="height"/>. Returns false if
    /// GDI could not draw them; the picture is then as it was.
    /// </summary>
    public static bool Write(byte* pixels, int width, int height, params ReadOnlySpan<TextLine> lines)
    {
        // The text is drawn white on black into a bitmap of its own; its brightness then says how
        // much of each pixel the letters cover (grayscale antialiasing), to blend white by.
        HDC dc = CreateCompatibleDC(HDC.NULL);
        if (dc == HDC.NULL)
        {
            return false;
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
                return false;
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
                    return false;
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
            Blend((byte*)bits, pixels, (nuint)width * (nuint)height);
            return true;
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

    /// <summary>Lightens each pixel towards white by how much the letters cover it.</summary>
    private static void Blend(byte* text, byte* pixels, nuint count)
    {
        for (nuint i = 0; i < count; i++)
        {
            byte* t = text + i * 4;
            int cover = Math.Max(t[0], Math.Max(t[1], t[2]));
            if (cover == 0)
            {
                continue;
            }

            byte* p = pixels + i * 4;
            for (int c = 0; c < 3; c++)
            {
                p[c] = (byte)(p[c] + (255 - p[c]) * cover / 255);
            }
        }
    }
}
