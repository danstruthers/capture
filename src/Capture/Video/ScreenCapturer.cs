using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.ERROR;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>How the screens are read (--capture).</summary>
internal enum CaptureMethod
{
    /// <summary>Desktop duplication when it works, GDI otherwise.</summary>
    Auto,

    /// <summary>Desktop duplication: the capturer is not made without it; if it is lost later, GDI covers until it is back.</summary>
    Dxgi,

    /// <summary>A GDI screen copy only, never desktop duplication.</summary>
    Gdi,
}

/// <summary>
/// Captures a <see cref="CaptureArea"/> (one screen, several composed into one picture, or a
/// rectangle cut from the screens it overlaps) into a top-down 32-bit BGRX bitmap and draws the
/// mouse pointer on top.
/// <para>
/// Media Foundation has no screen source, so the pixels come from the DXGI Desktop Duplication
/// API, one duplication per screen. Where that is unavailable (rotated screens, some remote and
/// virtual sessions, or while the display mode is changing) a GDI screen copy takes over for that
/// screen: slower, but it works everywhere. Each screen's duplication, and getting it back when it
/// is lost, is a <see cref="ScreenOutput"/>.
/// </para>
/// </summary>
internal sealed unsafe class ScreenCapturer : IScreenSource
{
    private readonly CaptureArea _area;
    private readonly bool _drawCursor;
    private readonly bool _useDuplication;
    private readonly ScreenOutput[] _outputs;
    private readonly HDC _screenDc;
    private readonly HDC _memoryDc;
    private readonly HBITMAP _bitmap;
    private readonly HGDIOBJ _previousBitmap;

    private HCURSOR _hotspotCursor;
    private int _hotspotX;
    private int _hotspotY;
    private Pointer? _drawnPointer; // the pointer as it was drawn into Pixels, if it was
    private bool _hasPicture;       // Pixels holds a whole picture of the area
    private DesktopRect _readPart;  // the part of the area the picture in Pixels was last read for (Limit)
    private bool _disposed;

    /// <summary>
    /// Opens the area's screens for capture: a GDI bitmap of the area's size, and desktop
    /// duplication of each screen unless <paramref name="method"/> is <see cref="CaptureMethod.Gdi"/>.
    /// Throws <see cref="InvalidOperationException"/> if the bitmap cannot be made, or if
    /// <see cref="CaptureMethod.Dxgi"/> is asked for and a screen cannot be duplicated.
    /// </summary>
    /// <param name="drawCursor">Whether the mouse pointer is drawn into the picture.</param>
    /// <param name="highlights">What becomes of light brighter than SDR white on a screen in HDR mode (--hdr-highlights).</param>
    public ScreenCapturer(CaptureArea area, bool drawCursor, CaptureMethod method, HdrHighlights highlights = HdrHighlights.Compress)
    {
        _area = area;
        _drawCursor = drawCursor;
        _useDuplication = method != CaptureMethod.Gdi;
        Width = area.Width;
        Height = area.Height;
        _outputs = [.. area.Displays.Select(display => new ScreenOutput(display, display.Left - area.Left, display.Top - area.Top, _useDuplication, highlights: highlights))];

        _screenDc = GetDC(HWND.NULL);
        if (_screenDc == HDC.NULL)
        {
            throw new InvalidOperationException("Could not open the desktop device context.");
        }

        _memoryDc = CreateCompatibleDC(_screenDc);

        BITMAPINFO header = default;
        header.bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = Width,
            biHeight = -Height, // negative height = top-down rows
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI.BI_RGB,
        };

        // A DIB section is plain memory that also has a device context, which is what lets GDI
        // draw the pointer onto a frame that came from Direct3D. It starts out all black.
        void* bits = null;
        _bitmap = CreateDIBSection(_memoryDc, &header, DIB_RGB_COLORS, &bits, HANDLE.NULL, 0);
        if (_bitmap == HBITMAP.NULL || bits is null)
        {
            Dispose();
            throw new InvalidOperationException($"Could not allocate a {Width}x{Height} capture bitmap.");
        }

        Pixels = (IntPtr)bits;
        _previousBitmap = SelectObject(_memoryDc, _bitmap);
        ClipToScreens();

        foreach (ScreenOutput output in _outputs)
        {
            // A screen the capturer this one replaces still has (after a layout change) is left
            // for the first capture, by which time that capturer has been disposed.
            if (DesktopDuplication.IsHeld(output.Display))
            {
                continue;
            }

            try
            {
                output.Start(Now(), required: method == CaptureMethod.Dxgi);
            }
            catch
            {
                Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc/>
    public CaptureArea Area => _area;

    /// <summary>All of the area, one to one.</summary>
    public DesktopView? View => DesktopView.OneToOne(_area.Rect);

    /// <inheritdoc/>
    public DesktopRect? Limit { get; set; }

    /// <inheritdoc/>
    public string Id => _area.Id;

    /// <inheritdoc/>
    public int Number => _area.Number;

    /// <inheritdoc/>
    public SourceKind Kind => _area.Kind;

    /// <inheritdoc/>
    public string Name => _area.Name;

    /// <inheritdoc/>
    public int Width { get; }

    /// <inheritdoc/>
    public int Height { get; }

    /// <summary>The length of a row of <see cref="Pixels"/> in bytes: four per pixel, no padding.</summary>
    public int Stride => Width * 4;

    /// <inheritdoc/>
    public int SizeInBytes => Stride * Height;

    /// <summary>The captured pixels: top-down BGRX, <see cref="Stride"/> bytes per row.</summary>
    public IntPtr Pixels { get; }

    /// <summary>A screen always has a picture to send, even if only the last one before the lock screen.</summary>
    public bool HasPicture => true;

    /// <summary>For tests: how many of the area's screens the last <see cref="Capture(out int)"/> read through desktop duplication (the rest came from GDI).</summary>
    internal int ScreensDuplicated { get; private set; }

    /// <summary>How many screens the area has.</summary>
    internal int ScreenCount => _outputs.Length;

    /// <inheritdoc/>
    public bool Changed { get; private set; } = true;

    /// <inheritdoc/>
    public string Method
    {
        get
        {
            int duplicated = _outputs.Count(output => output.IsDuplicated);
            return duplicated == _outputs.Length ? "DXGI desktop duplication"
                : duplicated == 0 ? "GDI"
                : "DXGI desktop duplication and GDI";
        }
    }

    /// <summary>
    /// Captures the area into <see cref="Pixels"/>: all of it, or only the part <see cref="Limit"/>
    /// says, reading only the screens under that part. Returns false when a screen that had to be
    /// copied with GDI could not be (the lock screen, a UAC prompt, a session switch): that
    /// screen's previous picture stays in place, and <paramref name="errorCode"/> says why. The
    /// other screens of the area are captured either way.
    /// </summary>
    public bool Capture(out int errorCode)
    {
        errorCode = 0;
        bool captured = true;
        int duplicated = 0;
        TimeSpan now = Now();
        DesktopRect wanted = Limit is { } limit ? limit.Intersect(_area.Rect) : _area.Rect;

        // The part of each screen to read: where it is under the part of the area wanted.
        DesktopRect[] parts = [.. _outputs.Select(output => output.Display.Rect.Intersect(wanted))];

        // Queue the GPU copies of every screen first, then read them back, so the transfers overlap.
        for (int i = 0; i < _outputs.Length; i++)
        {
            if (!parts[i].IsEmpty)
            {
                _outputs[i].Update(now);
            }
        }

        // Nothing new on any screen, and the pointer where it was drawn: the picture in Pixels is
        // still the right one, so it is neither read nor drawn on again. (A screen copied with GDI
        // cannot say whether it changed, so it always counts as changed.)
        Pointer? pointer = _drawCursor ? FindPointer() : null;
        if (_hasPicture && wanted == _readPart && pointer == _drawnPointer
            && _outputs.Where((_, i) => !parts[i].IsEmpty).All(output => output.Ready && !output.ImageChanged))
        {
            Changed = false;
            ScreensDuplicated = parts.Count(part => !part.IsEmpty);
            return true;
        }

        for (int i = 0; i < _outputs.Length; i++)
        {
            DesktopRect part = parts[i];
            if (part.IsEmpty)
            {
                continue;
            }

            ScreenOutput output = _outputs[i];
            DisplayInfo display = output.Display;
            if (output.Read(Pixels, Stride, now, part.Offset(-display.Left, -display.Top)))
            {
                duplicated++;
                continue;
            }

            const uint rop = SRCCOPY | CAPTUREBLT;
            if (!Win32.BitBlt(_memoryDc, part.Left - _area.Left, part.Top - _area.Top, part.Width, part.Height, _screenDc, part.Left, part.Top, rop))
            {
                errorCode = Marshal.GetLastPInvokeError();
                captured = false;
            }
        }

        if (pointer is { } shown)
        {
            // Duplicated frames do not contain the pointer, and neither does a GDI copy.
            DrawIconEx(_memoryDc, shown.X, shown.Y, (HICON)shown.Handle, 0, 0, 0, HBRUSH.NULL, DI.DI_NORMAL);
        }

        // GDI batches drawing calls; flush before the pixels are read directly.
        GdiFlush();
        ScreensDuplicated = duplicated;
        Changed = true;
        _drawnPointer = pointer;
        _readPart = wanted;
        _hasPicture = captured; // a screen GDI could not copy kept an old picture: read everything next time
        return captured;
    }

    bool IFrameSource.Capture(out string? problem)
    {
        bool captured = Capture(out int errorCode);
        problem = captured ? null : DescribeError(errorCode);
        return captured;
    }

    /// <summary>Screens need nothing opened or closed: a capture that is not asked for does nothing.</summary>
    public void SetActive(bool active)
    {
    }

    /// <summary>A screen in HDR mode whose picture cannot be converted to SDR, while desktop duplication is what captures it.</summary>
    public string? Problem =>
        _outputs.Select(output => output.HdrProblem is { } problem ? $"screen {output.Display.Number} is in HDR mode, but its picture cannot be converted to SDR ({problem}), so it looks too bright and pale" : null)
            .FirstOrDefault(problem => problem is not null);

    /// <summary>Why a GDI copy of the screen failed, for people.</summary>
    private static string DescribeError(int errorCode) => errorCode == ERROR_ACCESS_DENIED
        ? "the PC is locked or showing a secure prompt"
        : new Win32Exception(errorCode).Message;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ScreenOutput output in _outputs)
        {
            output.Dispose();
        }

        if (_memoryDc != HDC.NULL)
        {
            if (_previousBitmap != HGDIOBJ.NULL)
            {
                SelectObject(_memoryDc, _previousBitmap);
            }

            DeleteDC(_memoryDc);
        }

        if (_bitmap != HBITMAP.NULL)
        {
            DeleteObject(_bitmap);
        }

        if (_screenDc != HDC.NULL)
        {
            ReleaseDC(HWND.NULL, _screenDc);
        }
    }

    /// <summary>
    /// Limits drawing to where screens are. Only the pointer is ever drawn outside a screen's own
    /// copy, and without this it would leave traces in the black areas no screen covers.
    /// </summary>
    private void ClipToScreens()
    {
        HRGN region = CreateRectRgn(0, 0, 0, 0);
        foreach (ScreenOutput output in _outputs)
        {
            HRGN rectangle = CreateRectRgn(output.X, output.Y, output.X + output.Display.Width, output.Y + output.Display.Height);
            CombineRgn(region, region, rectangle, RGN_OR);
            DeleteObject(rectangle);
        }

        SelectClipRgn(_memoryDc, region); // the DC keeps its own copy
        DeleteObject(region);
    }

    /// <summary>The mouse pointer: its shape, and where its top-left corner is in the area; null when it is hidden.</summary>
    private Pointer? FindPointer()
    {
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        if (!GetCursorInfo(&info) || (info.flags & CURSOR_SHOWING) == 0 || info.hCursor == HCURSOR.NULL)
        {
            return null;
        }

        if (info.hCursor != _hotspotCursor)
        {
            // GetIconInfo hands back two bitmaps that must be freed, so only ask when the pointer shape changes.
            ICONINFO icon = default;
            if (!GetIconInfo((HICON)info.hCursor, &icon))
            {
                return null;
            }

            if (icon.hbmMask != HBITMAP.NULL)
            {
                DeleteObject(icon.hbmMask);
            }

            if (icon.hbmColor != HBITMAP.NULL)
            {
                DeleteObject(icon.hbmColor);
            }

            _hotspotCursor = info.hCursor;
            _hotspotX = (int)icon.xHotspot;
            _hotspotY = (int)icon.yHotspot;
        }

        return new Pointer(info.hCursor, info.ptScreenPos.x - _area.Left - _hotspotX, info.ptScreenPos.y - _area.Top - _hotspotY);
    }

    /// <summary>Now, on the <see cref="Stopwatch"/> clock: what <see cref="ScreenOutput"/> times its retries by.</summary>
    private static TimeSpan Now() => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp());

    /// <summary>The mouse pointer as drawn: its shape, and the area position of its top-left corner.</summary>
    private readonly record struct Pointer(HCURSOR Handle, int X, int Y);
}
