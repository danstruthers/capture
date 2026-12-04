using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// The picture a stream shows while the recording is paused: the last picture taken before the
/// pause, darkened, with "PAUSED" and the reason across it; plain black with the text when there
/// was no picture yet. Never anything captured during the pause.
/// <para>Threads: the pipeline's capture thread only.</para>
/// </summary>
internal sealed unsafe class PauseCard : IDisposable
{
    public const string Title = "PAUSED";

    // What is left of the picture's brightness, out of 256: dark enough for white text to stand out.
    private const int Dimmed = 77;

    private readonly int _width;
    private readonly int _height;
    private readonly nuint _size;
    private byte* _background; // the darkened picture, without text
    private byte* _pixels;      // the card
    private bool _warned;

    /// <param name="width">The pictures' width; they are top-down BGRX, <c>width * 4</c> bytes a row.</param>
    public PauseCard(int width, int height)
    {
        _width = width;
        _height = height;
        _size = (nuint)width * (nuint)height * 4;
        _background = (byte*)NativeMemory.Alloc(_size);
        _pixels = (byte*)NativeMemory.Alloc(_size);
    }

    /// <summary>The reason on the card shown now; null when the picture is shown, not the card.</summary>
    public PauseReason? Showing { get; private set; }

    /// <summary>The card: top-down BGRX, the size of the pictures. Valid while <see cref="Showing"/>.</summary>
    public IntPtr Pixels => (IntPtr)_pixels;

    /// <summary>
    /// Shows the card for <paramref name="reason"/>. A pause that has just begun takes the picture
    /// <paramref name="source"/> has now (the last one captured: it is not asked for a new one).
    /// Returns whether the card differs from what was shown before, so that it has to be sent.
    /// </summary>
    public bool Show(PauseReason reason, IFrameSource source)
    {
        if (Showing == reason)
        {
            return false;
        }

        if (Showing is null)
        {
            if (source.HasPicture && (nuint)source.SizeInBytes == _size)
            {
                Darken((byte*)source.Pixels, _background, _size);
            }
            else
            {
                NativeMemory.Clear(_background, _size);
            }
        }

        NativeMemory.Copy(_background, _pixels, _size);
        if (!Write(_pixels, _width, _height, Title, reason.Label()) && !_warned)
        {
            _warned = true;
            Log.Warn($"The PAUSED card's text could not be drawn ({_width}x{_height}); paused streams show the darkened picture without it.");
        }

        Showing = reason;
        return true;
    }

    /// <summary>Goes back to the picture. Returns whether the card was showing, so that the next picture has to be sent in full.</summary>
    public bool Hide()
    {
        bool was = Showing is not null;
        Showing = null;
        return was;
    }

    public void Dispose()
    {
        NativeMemory.Free(_background);
        NativeMemory.Free(_pixels);
        _background = null;
        _pixels = null;
    }

    private static void Darken(byte* from, byte* to, nuint size)
    {
        for (nuint i = 0; i < size; i++)
        {
            to[i] = (byte)(from[i] * Dimmed >> 8);
        }
    }

    /// <summary>
    /// Writes <paramref name="title"/> in large white letters across the middle of the picture,
    /// and <paramref name="detail"/> smaller beneath it. Returns false if GDI could not draw them.
    /// </summary>
    internal static bool Write(byte* pixels, int width, int height, string title, string detail)
    {
        // The text is drawn white on black into a bitmap of its own; its brightness then says how
        // much of each pixel the letters cover (grayscale antialiasing), to blend white by.
        HDC dc = CreateCompatibleDC(HDC.NULL);
        if (dc == HDC.NULL)
        {
            return false;
        }

        HBITMAP bitmap = default;
        HFONT titleFont = default;
        HFONT detailFont = default;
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

            // "PAUSED" is about four letter-heights wide in a bold face: sized to fit narrow pictures too.
            int titleHeight = Math.Max(8, Math.Min(height / 7, width / 5));
            int detailHeight = Math.Max(6, titleHeight / 2);
            titleFont = CreateFont(titleHeight, FW.FW_BOLD);
            detailFont = CreateFont(detailHeight, FW.FW_NORMAL);
            if (titleFont == HFONT.NULL || detailFont == HFONT.NULL)
            {
                return false;
            }

            SelectObject(dc, (HGDIOBJ)bitmap);
            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, (COLORREF)0x00FFFFFF);

            int middle = height / 2;
            var titleBox = new RECT(0, middle - titleHeight * 6 / 5, width, middle);
            var detailBox = new RECT(0, middle, width, middle + detailHeight * 8 / 5);
            const uint format = DT.DT_CENTER | DT.DT_VCENTER | DT.DT_SINGLELINE | DT.DT_NOPREFIX;
            SelectObject(dc, (HGDIOBJ)titleFont);
            fixed (char* text = title)
            {
                DrawTextW(dc, text, title.Length, &titleBox, format);
            }

            SelectObject(dc, (HGDIOBJ)detailFont);
            fixed (char* text = detail)
            {
                DrawTextW(dc, text, detail.Length, &detailBox, format);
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

            if (titleFont != HFONT.NULL)
            {
                DeleteObject((HGDIOBJ)titleFont);
            }

            if (detailFont != HFONT.NULL)
            {
                DeleteObject((HGDIOBJ)detailFont);
            }
        }
    }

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
