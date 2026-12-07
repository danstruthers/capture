using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// A small top-down 32-bit bitmap with a device context, for drawing with GDI over part of a
/// picture that is on the GPU (the mouse pointer, <see cref="ScreenCapturer.DrawIcon"/>): the part
/// is read into it, drawn on, and written back. It grows to the largest part asked for.
/// <para>Threads: the capture thread.</para>
/// </summary>
internal sealed unsafe class GdiPatch : IDisposable
{
    private readonly HDC _dc;
    private HBITMAP _bitmap;
    private HGDIOBJ _previous;
    private byte* _bits;
    private int _width;
    private int _height;

    /// <summary>A device context of its own, compatible with the screen's; no bitmap until the first <see cref="Prepare"/>.</summary>
    public GdiPatch()
    {
        _dc = CreateCompatibleDC(HDC.NULL);
        if (_dc == HDC.NULL)
        {
            throw new InvalidOperationException("Could not create a device context to draw the pointer in.");
        }
    }

    /// <summary>Its device context, with the bitmap selected into it.</summary>
    public HDC Dc => _dc;

    /// <summary>The length of a row of the bitmap, in bytes.</summary>
    public int Stride => _width * 4;

    /// <summary>
    /// Makes it at least <paramref name="width"/> by <paramref name="height"/> and limits drawing to
    /// <paramref name="clip"/> (in its own pixels) and that size; returns its pixels.
    /// </summary>
    public byte* Prepare(int width, int height, IEnumerable<DesktopRect> clip)
    {
        if (width > _width || height > _height)
        {
            Grow(Math.Max(width, _width), Math.Max(height, _height));
        }

        HRGN region = CreateRectRgn(0, 0, 0, 0);
        foreach (DesktopRect part in clip)
        {
            HRGN rectangle = CreateRectRgn(part.Left, part.Top, part.Right, part.Bottom);
            CombineRgn(region, region, rectangle, RGN_OR);
            DeleteObject(rectangle);
        }

        HRGN size = CreateRectRgn(0, 0, width, height);
        CombineRgn(region, region, size, RGN_AND);
        DeleteObject(size);
        SelectClipRgn(_dc, region); // the DC keeps its own copy
        DeleteObject(region);
        return _bits;
    }

    /// <summary>Frees the bitmap and the device context.</summary>
    public void Dispose()
    {
        FreeBitmap();
        DeleteDC(_dc);
    }

    private void Grow(int width, int height)
    {
        FreeBitmap();
        BITMAPINFO header = default;
        header.bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height, // top-down rows
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI.BI_RGB,
        };

        void* bits = null;
        _bitmap = CreateDIBSection(_dc, &header, DIB_RGB_COLORS, &bits, HANDLE.NULL, 0);
        if (_bitmap == HBITMAP.NULL || bits is null)
        {
            throw new InvalidOperationException($"Could not allocate a {width}x{height} bitmap to draw the pointer in.");
        }

        _bits = (byte*)bits;
        _previous = SelectObject(_dc, _bitmap);
        (_width, _height) = (width, height);
    }

    private void FreeBitmap()
    {
        if (_bitmap == HBITMAP.NULL)
        {
            return;
        }

        SelectObject(_dc, _previous);
        DeleteObject(_bitmap);
        _bitmap = HBITMAP.NULL;
        _bits = null;
        (_width, _height) = (0, 0);
    }
}
