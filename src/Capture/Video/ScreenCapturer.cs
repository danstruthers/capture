using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.ERROR;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

internal enum CaptureMethod
{
    /// <summary>Desktop duplication when it works, GDI otherwise.</summary>
    Auto,
    Dxgi,
    Gdi,
}

/// <summary>
/// Captures a <see cref="CaptureArea"/> (one screen, or several composed into one picture) into a
/// top-down 32-bit BGRX bitmap and draws the mouse pointer on top.
/// <para>
/// Media Foundation has no screen source, so the pixels come from the DXGI Desktop Duplication
/// API, one duplication per screen. Where that is unavailable (rotated screens, some remote and
/// virtual sessions, or while the display mode is changing) a GDI screen copy takes over for that
/// screen: slower, but it works everywhere.
/// </para>
/// </summary>
internal sealed unsafe class ScreenCapturer : IScreenSource
{
    // Desktop duplication that failed is tried again after 1 s, 2 s, 4 s, ... up to 30 s: each try
    // makes a Direct3D device on the capture thread.
    private static readonly long FirstRetryInterval = Stopwatch.Frequency;
    private static readonly long MaxRetryInterval = 30 * Stopwatch.Frequency;

    private readonly CaptureArea _area;
    private readonly bool _drawCursor;
    private readonly bool _useDuplication;
    private readonly Output[] _outputs;
    private readonly HDC _screenDc;
    private readonly HDC _memoryDc;
    private readonly HBITMAP _bitmap;
    private readonly HGDIOBJ _previousBitmap;

    private HCURSOR _hotspotCursor;
    private int _hotspotX;
    private int _hotspotY;
    private Pointer? _drawnPointer; // the pointer as it was drawn into Pixels, if it was
    private bool _hasPicture;       // Pixels holds a whole picture of the area
    private bool _disposed;

    public ScreenCapturer(CaptureArea area, bool drawCursor, CaptureMethod method)
    {
        _area = area;
        _drawCursor = drawCursor;
        _useDuplication = method != CaptureMethod.Gdi;
        Width = area.Width;
        Height = area.Height;
        _outputs = [.. area.Displays.Select(display => new Output(display, display.Left - area.Left, display.Top - area.Top))];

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

        if (_useDuplication)
        {
            foreach (Output output in _outputs)
            {
                // A screen the capturer this one replaces still has (after a layout change) is left
                // for the first capture, by which time that capturer has been disposed.
                if (DesktopDuplication.IsHeld(output.Display))
                {
                    continue;
                }

                try
                {
                    TryDuplicate(output, Stopwatch.GetTimestamp(), required: method == CaptureMethod.Dxgi);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }
        }
    }

    public CaptureArea Area => _area;

    public string Id => _area.Id;

    public int Number => _area.Number;

    public SourceKind Kind => _area.Kind;

    public string Name => _area.Name;

    public int Width { get; }

    public int Height { get; }

    public int Stride => Width * 4;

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

    public string Method
    {
        get
        {
            int duplicated = _outputs.Count(output => output.Duplication is not null || (_useDuplication && !output.Tried));
            return duplicated == _outputs.Length ? "DXGI desktop duplication"
                : duplicated == 0 ? "GDI"
                : "DXGI desktop duplication and GDI";
        }
    }

    /// <summary>
    /// Captures the area into <see cref="Pixels"/>. Returns false when a screen that had to be
    /// copied with GDI could not be (the lock screen, a UAC prompt, a session switch): that
    /// screen's previous picture stays in place, and <paramref name="errorCode"/> says why. The
    /// other screens of the area are captured either way.
    /// </summary>
    public bool Capture(out int errorCode)
    {
        errorCode = 0;
        bool captured = true;
        int duplicated = 0;
        long now = Stopwatch.GetTimestamp();

        // Queue the GPU copies of every screen first, then read them back, so the transfers overlap.
        foreach (Output output in _outputs)
        {
            output.Ready = UpdateDuplication(output, now);
        }

        // Nothing new on any screen, and the pointer where it was drawn: the picture in Pixels is
        // still the right one, so it is neither read nor drawn on again. (A screen copied with GDI
        // cannot say whether it changed, so it always counts as changed.)
        Pointer? pointer = _drawCursor ? FindPointer() : null;
        if (_hasPicture && pointer == _drawnPointer && _outputs.All(output => output.Ready && !output.Duplication!.ImageChanged))
        {
            Changed = false;
            ScreensDuplicated = _outputs.Length;
            return true;
        }

        foreach (Output output in _outputs)
        {
            if (output.Ready)
            {
                IntPtr destination = Pixels + output.Y * Stride + output.X * 4;
                if (output.Duplication!.Read(destination, Stride))
                {
                    duplicated++;
                    continue;
                }

                LoseDuplication(output, now);
            }

            const uint rop = SRCCOPY | CAPTUREBLT;
            DisplayInfo display = output.Display;
            if (!Win32.BitBlt(_memoryDc, output.X, output.Y, display.Width, display.Height, _screenDc, display.Left, display.Top, rop))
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
        _outputs.Select(output => output.HdrProblem is { } problem ? $"screen {output.Display.Number} is in HDR mode, but its picture cannot be converted to SDR ({problem}), so it looks paler than on screen" : null)
            .FirstOrDefault(problem => problem is not null);

    /// <summary>Why a GDI copy of the screen failed, for people.</summary>
    public static string DescribeError(int errorCode) => errorCode == ERROR_ACCESS_DENIED
        ? "the PC is locked or showing a secure prompt"
        : new Win32Exception(errorCode).Message;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (Output output in _outputs)
        {
            output.Duplication?.Dispose();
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
        foreach (Output output in _outputs)
        {
            HRGN rectangle = CreateRectRgn(output.X, output.Y, output.X + output.Display.Width, output.Y + output.Display.Height);
            CombineRgn(region, region, rectangle, RGN_OR);
            DeleteObject(rectangle);
        }

        SelectClipRgn(_memoryDc, region); // the DC keeps its own copy
        DeleteObject(region);
    }

    /// <summary>Returns true when the screen's duplicated image is ready to be read.</summary>
    private bool UpdateDuplication(Output output, long now)
    {
        if (!_useDuplication)
        {
            return false;
        }

        // Duplication is lost whenever the desktop changes under it; keep trying to get it back,
        // unless the screen has changed so that it cannot work (the session sets the streams up again then).
        if (output.Duplication is null && (output.GiveUp || now < output.NextAttempt || !TryDuplicate(output, now, required: false)))
        {
            return false;
        }

        switch (output.Duplication!.Update())
        {
            case DuplicationStatus.Ready:
                return true;
            case DuplicationStatus.NotReady:
                return false;
            default:
                LoseDuplication(output, now);
                return false;
        }
    }

    /// <summary>
    /// The one way a screen gets desktop duplication: when the capturer is made, when taking a
    /// screen over from the capturer this one replaces, and when trying again after it was lost.
    /// Says what happened when that matters: whether it works, the first time the screen is tried;
    /// later, that it works again.
    /// </summary>
    /// <param name="required">
    /// --capture dxgi, when the capturer is made: duplication has to work, or this throws. If it is
    /// lost later (the lock screen, a display mode change), GDI covers until it is back, whatever
    /// the setting.
    /// </param>
    private bool TryDuplicate(Output output, long now, bool required)
    {
        bool first = !output.Tried;
        output.Tried = true;
        int number = output.Display.Number;

        output.Duplication = DesktopDuplication.TryCreate(output.Display, out string reason, out bool lasting);
        if (output.Duplication is null)
        {
            if (required)
            {
                throw new InvalidOperationException($"Desktop duplication is not available for screen {number}: {reason}.");
            }

            // Said the first time, and whenever the reason changes, not at every attempt.
            if (reason != output.LastFailure)
            {
                output.LastFailure = reason;
                Log.Info(lasting
                    ? $"Desktop duplication is not available for screen {number} ({reason}); capturing it with GDI until the screens are set up again."
                    : $"Desktop duplication is not available for screen {number} ({reason}); capturing it with GDI until it is.");
            }

            output.GiveUp = lasting;
            RetryLater(output, now);
            return false;
        }

        if (!first)
        {
            Log.Info($"Desktop duplication of screen {number} is available again.");
        }

        output.LastFailure = null;
        output.Failures = 0;
        ReportHdr(output);
        return true;
    }

    /// <summary>The next attempt: soon after a first failure (the lock screen passes quickly), then less and less often, up to <see cref="MaxRetryInterval"/>.</summary>
    private static void RetryLater(Output output, long now)
    {
        long interval = Math.Min(FirstRetryInterval << Math.Min(output.Failures, 8), MaxRetryInterval);
        output.Failures++;
        output.NextAttempt = now + interval;
    }

    /// <summary>Says when a screen's HDR mode starts or stops mattering to its capture (HDR is switched in Windows' display settings).</summary>
    private static void ReportHdr(Output output)
    {
        DesktopDuplication duplication = output.Duplication!;
        output.HdrProblem = duplication.HdrProblem;
        bool hdr = duplication.ConvertsHdr || duplication.HdrProblem is not null;
        if (hdr == output.Hdr)
        {
            return;
        }

        output.Hdr = hdr;
        int number = output.Display.Number;
        if (duplication.ConvertsHdr)
        {
            Log.Info($"Screen {number} is in HDR mode; its picture is converted to SDR, with white at Windows' SDR content brightness ({duplication.SdrWhiteLevel:0} nits).");
        }
        else if (duplication.HdrProblem is not null)
        {
            Log.Warn($"Screen {number} is in HDR mode, but its picture cannot be converted to SDR ({duplication.HdrProblem}); it will look brighter and paler than on screen. --capture gdi avoids that, at a higher CPU cost.");
        }
        else
        {
            Log.Info($"Screen {number} is no longer in HDR mode.");
        }
    }

    private void LoseDuplication(Output output, long now)
    {
        Log.Info($"Desktop duplication of screen {output.Display.Number} was interrupted; capturing it with GDI until it is back.");
        output.Duplication?.Dispose();
        output.Duplication = null;
        output.HdrProblem = null; // GDI copies show the screen as Windows draws it for SDR
        output.Failures = 0;      // lost after working: the first attempt to get it back comes soon
        RetryLater(output, now);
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

    /// <summary>The mouse pointer as drawn: its shape, and the area position of its top-left corner.</summary>
    private readonly record struct Pointer(HCURSOR Handle, int X, int Y);

    /// <summary>One screen of the area and where its picture goes in the bitmap.</summary>
    private sealed class Output(DisplayInfo display, int x, int y)
    {
        public DisplayInfo Display { get; } = display;

        public int X { get; } = x;

        public int Y { get; } = y;

        public DesktopDuplication? Duplication { get; set; }

        /// <summary>
        /// Whether duplication has been tried for this screen. Not yet when another capturer had
        /// the screen as this one was made: the first capture takes it over.
        /// </summary>
        public bool Tried { get; set; }

        /// <summary>Whether the screen was in HDR mode when last duplicated, to report changes.</summary>
        public bool Hdr { get; set; }

        /// <summary>Why the screen's HDR picture cannot be converted, while it is duplicated. Read from other threads.</summary>
        public volatile string? HdrProblem;

        public long NextAttempt { get; set; }

        /// <summary>Failed attempts in a row, for the backoff.</summary>
        public int Failures { get; set; }

        /// <summary>Why the last attempt failed, so that it is logged only when it changes.</summary>
        public string? LastFailure { get; set; }

        /// <summary>Set when the screen has changed so that duplication cannot work: GDI covers it until the streams are set up again.</summary>
        public bool GiveUp { get; set; }

        public bool Ready { get; set; }
    }
}
