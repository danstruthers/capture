using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.DirectX;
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
/// <para>
/// With --gpu-path the area's screens on the adapter of its first screen are duplicated on one
/// device (<see cref="GpuDeviceSlot"/>), and while the pipeline asks for it (<see cref="ComposeOnGpu"/>)
/// a picture all of whose screens are duplicated on that device is put together there instead
/// (<see cref="GpuComposer"/>), the pointer included, byte for byte as it would be in memory. Its
/// <see cref="Pixels"/> are then read back only if someone asks for them (the JPEG pictures, the
/// PAUSED card, the CPU path): <see cref="Pixels"/> always gives the picture last captured, wherever it was put together.
/// </para>
/// </summary>
internal sealed unsafe class ScreenCapturer : IGpuScreenSource
{
    private readonly CaptureArea _area;
    private readonly bool _drawCursor;
    private readonly bool _useDuplication;
    private readonly ScreenOutput[] _outputs;
    private readonly HDC _screenDc;
    private readonly HDC _memoryDc;
    private readonly HBITMAP _bitmap;
    private readonly HGDIOBJ _previousBitmap;
    private readonly IntPtr _pixels;
    private readonly GpuDeviceSlot? _devices; // with --gpu-path: the device the screens are duplicated on

    private HCURSOR _hotspotCursor;
    private int _hotspotX;
    private int _hotspotY;
    private int _cursorWidth;
    private int _cursorHeight;
    private Pointer? _drawnPointer; // the pointer as it was drawn into the picture, if it was
    private bool _hasPicture;       // the picture last captured is a whole picture of the area
    private DesktopRect _readPart;  // the part of the area the picture was last read for (Limit)
    private bool _disposed;

    // With --gpu-path: where the picture last captured is. In _pixels, on the GPU, or both (once read back).
    private GpuComposer? _composer;
    private bool _pixelsCurrent = true;
    private bool _gpuCurrent;
    private bool _gpuFailed;
    private GdiPatch? _patch;

    /// <summary>
    /// Opens the area's screens for capture: a GDI bitmap of the area's size, and desktop
    /// duplication of each screen unless <paramref name="method"/> is <see cref="CaptureMethod.Gdi"/>.
    /// Throws <see cref="InvalidOperationException"/> if the bitmap cannot be made, or if
    /// <see cref="CaptureMethod.Dxgi"/> is asked for and a screen cannot be duplicated.
    /// </summary>
    /// <param name="drawCursor">Whether the mouse pointer is drawn into the picture.</param>
    /// <param name="highlights">What becomes of light brighter than SDR white on a screen in HDR mode (--hdr-highlights).</param>
    /// <param name="gpu">With --gpu-path (not off): duplicate the screens on one device, so that pictures can be put together on the GPU (<see cref="ComposeOnGpu"/>).</param>
    public ScreenCapturer(CaptureArea area, bool drawCursor, CaptureMethod method, HdrHighlights highlights = HdrHighlights.Compress, bool gpu = false)
    {
        _area = area;
        _drawCursor = drawCursor;
        _useDuplication = method != CaptureMethod.Gdi;
        Width = area.Width;
        Height = area.Height;
        _devices = gpu && _useDuplication ? GpuDeviceSlot.ForDisplay(area.Displays[0]) : null;
        _outputs = [.. area.Displays.Select(display => new ScreenOutput(display, display.Left - area.Left, display.Top - area.Top, _useDuplication, highlights: highlights, devices: _devices))];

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

        _pixels = (IntPtr)bits;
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

    /// <summary>
    /// The captured pixels: top-down BGRX, <see cref="Stride"/> bytes per row. A picture put
    /// together on the GPU is read back the first time they are asked for.
    /// </summary>
    public IntPtr Pixels
    {
        get
        {
            if (!_pixelsCurrent)
            {
                ReadBack();
            }

            return _pixels;
        }
    }

    /// <inheritdoc/>
    public GpuDevice? Device => _devices?.Current;

    /// <inheritdoc/>
    public bool ComposeOnGpu { get; set; }

    /// <inheritdoc/>
    public GpuImage? GpuPicture => _gpuCurrent ? new GpuImage(_composer!.Device, _composer.Picture, bgraInRgba: false) : null;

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
        // On the stream's device nobody else's calls may come between the duplications' and the
        // composer's (Media Foundation uses it from its own threads).
        using GpuDevice.Held? held = _devices?.Current?.Lock();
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

        // Nothing new on any screen, and the pointer where it was drawn: the picture last captured
        // is still the right one, so it is neither read nor drawn on again. (A screen copied with GDI
        // cannot say whether it changed, so it always counts as changed.)
        Pointer? pointer = _drawCursor ? FindPointer() : null;
        if (_hasPicture && wanted == _readPart && pointer == _drawnPointer
            && _outputs.Where((_, i) => !parts[i].IsEmpty).All(output => output.Ready && !output.ImageChanged))
        {
            Changed = false;
            ScreensDuplicated = parts.Count(part => !part.IsEmpty);
            return true;
        }

        if (ComposeOnGpu && ComposeOnGpuFrom(parts, pointer))
        {
            ScreensDuplicated = parts.Count(part => !part.IsEmpty);
            Changed = true;
            _drawnPointer = pointer;
            _readPart = wanted;
            _hasPicture = true;
            return true;
        }

        // In memory. What is not read now (a screen GDI cannot copy) has to be the picture before,
        // so one put together on the GPU is read back first.
        if (!_pixelsCurrent)
        {
            ReadBack();
        }

        _gpuCurrent = false;
        for (int i = 0; i < _outputs.Length; i++)
        {
            DesktopRect part = parts[i];
            if (part.IsEmpty)
            {
                continue;
            }

            ScreenOutput output = _outputs[i];
            DisplayInfo display = output.Display;
            if (output.Read(_pixels, Stride, now, part.Offset(-display.Left, -display.Top)))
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
        _pixelsCurrent = true;
        return captured;
    }

    /// <summary>
    /// Puts the picture together on the GPU, when every screen wanted is duplicated on the stream's
    /// device and has an image there; false (nothing done) otherwise, or when the GPU fails (it is
    /// not tried again: the stream's pictures are put together in memory from then on).
    /// </summary>
    private bool ComposeOnGpuFrom(DesktopRect[] parts, Pointer? pointer)
    {
        GpuDevice? device = _devices?.Current;
        if (device is null || _gpuFailed)
        {
            return false;
        }

        for (int i = 0; i < _outputs.Length; i++)
        {
            if (!parts[i].IsEmpty && (_outputs[i].Image is not { } image || image.Device != device))
            {
                return false;
            }
        }

        try
        {
            if (_composer is null || _composer.Device != device)
            {
                // Made again on a device that replaced a lost one: it starts black, as the first did.
                // This happens after a driver reset when no picture was put together on the lost
                // device: the screens' duplications, made again, took a new one from the slot
                // (GpuDeviceSlot.For) while their pictures were missing and this was not called.
                _composer?.Dispose();
                _composer = null;
                _gpuCurrent = false;
                _composer = new GpuComposer(device, Width, Height);
            }

            for (int i = 0; i < _outputs.Length; i++)
            {
                DesktopRect part = parts[i];
                if (!part.IsEmpty)
                {
                    DisplayInfo display = _outputs[i].Display;
                    _composer.Copy(_outputs[i].Image!.Value, part.Offset(-display.Left, -display.Top), part.Left - _area.Left, part.Top - _area.Top);
                }
            }

            _composer.Finish();
            if (pointer is { } shown)
            {
                DrawPointerOnGpu(shown);
            }

            if (device.IsLost)
            {
                throw new InvalidOperationException("the graphics device was lost");
            }
        }
        catch (Exception ex)
        {
            _gpuFailed = true;
            _gpuCurrent = false;
            if (!_pixelsCurrent)
            {
                // The last picture was put together on the GPU, and cannot be read back now: what is
                // in memory is an older one. Black instead, as when reading back fails; the CPU path
                // draws over it what it can read.
                NativeMemory.Clear((void*)_pixels, (nuint)SizeInBytes);
                _pixelsCurrent = true;
                _hasPicture = false;
            }

            Log.Warn($"{Name}: its picture cannot be put together on the GPU ({ex.Message}); it is put together in memory from now on, and goes the CPU path.");
            return false;
        }

        _gpuCurrent = true;
        _pixelsCurrent = false;
        return true;
    }

    /// <summary>
    /// Draws the pointer into the picture on the GPU as it is drawn in memory: the part of the
    /// picture under it is read back, drawn on with GDI, clipped to the screens as the whole
    /// bitmap is, and written back. GDI's drawing of a pointer depends only on the pixels under it,
    /// so the result is byte for byte the same.
    /// </summary>
    private void DrawPointerOnGpu(Pointer pointer)
    {
        _patch ??= new GdiPatch();
        DrawIcon(_composer!, _patch, pointer.Handle, new DesktopRect(pointer.X, pointer.Y, Math.Max(1, _cursorWidth), Math.Max(1, _cursorHeight)),
            [.. _outputs.Select(output => new DesktopRect(output.X, output.Y, output.Display.Width, output.Display.Height))]);
    }

    /// <summary>
    /// Draws <paramref name="icon"/> with its top-left corner at <paramref name="at"/>'s (in the
    /// picture's pixels, as large as <paramref name="at"/> says) over the picture on the GPU, clipped
    /// to <paramref name="screens"/> as the bitmap in memory is (<see cref="ClipToScreens"/>).
    /// </summary>
    internal static void DrawIcon(GpuComposer composer, GdiPatch patch, HCURSOR icon, DesktopRect at, IReadOnlyList<DesktopRect> screens)
    {
        DesktopRect under = at.Intersect(new DesktopRect(0, 0, composer.Width, composer.Height));
        if (under.IsEmpty)
        {
            return;
        }

        byte* bits = patch.Prepare(under.Width, under.Height, screens.Select(screen => screen.Offset(-under.Left, -under.Top)));
        composer.Read(under, bits, patch.Stride);
        DrawIconEx(patch.Dc, at.Left - under.Left, at.Top - under.Top, (HICON)icon, 0, 0, 0, HBRUSH.NULL, DI.DI_NORMAL);
        GdiFlush();
        composer.Write(under, bits, patch.Stride);
    }

    /// <summary>Makes <see cref="_pixels"/> the picture last captured, read back from the GPU; all black if it cannot be read (never an older picture).</summary>
    private void ReadBack()
    {
        _pixelsCurrent = true;
        if (!_gpuCurrent || _composer is null)
        {
            return;
        }

        try
        {
            using (_composer.Device.Lock())
            {
                _composer.Read(new DesktopRect(0, 0, Width, Height), (byte*)_pixels, Stride);
            }
        }
        catch (Exception ex)
        {
            NativeMemory.Clear((void*)_pixels, (nuint)SizeInBytes);
            _hasPicture = false;
            if (!_gpuFailed)
            {
                _gpuFailed = true;
                Log.Warn($"{Name}: its picture could not be read back from the GPU ({ex.Message}); it is put together in memory from now on, and goes the CPU path.");
            }
        }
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

        _composer?.Dispose();
        _composer = null;
        _patch?.Dispose();
        _patch = null;
        _devices?.Dispose();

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
            // Only asked when the pointer shape changes: GetIconInfo makes two bitmaps each time.
            if (!DescribeCursor(info.hCursor, out _hotspotX, out _hotspotY, out _cursorWidth, out _cursorHeight))
            {
                return null;
            }

            _hotspotCursor = info.hCursor;
        }

        return new Pointer(info.hCursor, info.ptScreenPos.x - _area.Left - _hotspotX, info.ptScreenPos.y - _area.Top - _hotspotY);
    }

    /// <summary>
    /// Where a pointer shape's hot spot is, from its top-left corner, and how large it is drawn (for
    /// drawing it on the GPU): its colour bitmap's size, or for a monochrome pointer its mask's width
    /// and half its height (the mask holds the AND and XOR halves one above the other). False if
    /// Windows cannot say.
    /// </summary>
    internal static bool DescribeCursor(HCURSOR cursor, out int hotspotX, out int hotspotY, out int width, out int height)
    {
        (hotspotX, hotspotY, width, height) = (0, 0, 0, 0);
        ICONINFO icon = default;
        if (!GetIconInfo((HICON)cursor, &icon))
        {
            return false;
        }

        BITMAP bitmap = default;
        if (icon.hbmColor != HBITMAP.NULL && GetObjectW(icon.hbmColor, sizeof(BITMAP), &bitmap) != 0)
        {
            (width, height) = (bitmap.bmWidth, bitmap.bmHeight);
        }
        else if (icon.hbmMask != HBITMAP.NULL && GetObjectW(icon.hbmMask, sizeof(BITMAP), &bitmap) != 0)
        {
            (width, height) = (bitmap.bmWidth, bitmap.bmHeight / 2);
        }

        // GetIconInfo hands back two bitmaps that must be freed.
        if (icon.hbmMask != HBITMAP.NULL)
        {
            DeleteObject(icon.hbmMask);
        }

        if (icon.hbmColor != HBITMAP.NULL)
        {
            DeleteObject(icon.hbmColor);
        }

        (hotspotX, hotspotY) = ((int)icon.xHotspot, (int)icon.yHotspot);
        return true;
    }

    /// <summary>Now, on the <see cref="Stopwatch"/> clock: what <see cref="ScreenOutput"/> times its retries by.</summary>
    private static TimeSpan Now() => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp());

    /// <summary>The mouse pointer as drawn: its shape, and the area position of its top-left corner.</summary>
    private readonly record struct Pointer(HCURSOR Handle, int X, int Y);
}
