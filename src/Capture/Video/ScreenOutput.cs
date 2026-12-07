using TerraFX.Interop.DirectX;

namespace Capture.Video;

/// <summary>
/// A screen's image on the GPU (--gpu-path): a texture of the screen's size on <see cref="Device"/>,
/// B8G8R8A8; or, made by an HDR screen's conversion (<see cref="HdrToSdrConverter.Picture"/>),
/// R8G8B8A8 holding its bytes in BGRA order (<see cref="BgraInRgba"/>). Valid until the next update.
/// </summary>
internal readonly unsafe struct GpuImage(GpuDevice device, ID3D11Texture2D* texture, bool bgraInRgba)
{
    /// <summary>The device the texture is on.</summary>
    public GpuDevice Device { get; } = device;

    /// <summary>The image.</summary>
    public ID3D11Texture2D* Texture { get; } = texture;

    /// <summary>Whether the texture is R8G8B8A8 holding BGRA bytes, rather than B8G8R8A8.</summary>
    public bool BgraInRgba { get; } = bgraInRgba;
}

/// <summary>One screen's desktop duplication, as <see cref="ScreenOutput"/> uses it: <see cref="DesktopDuplication"/>, unless a test puts a stand-in in its place.</summary>
internal interface IScreenDuplication : IDisposable
{
    /// <summary>The image the last <see cref="Update"/> took, on the GPU, when the screen is duplicated on its stream's device (--gpu-path); null otherwise.</summary>
    GpuImage? Image => null;

    /// <summary>Takes the screen's newest image, if there is one: whether it can be read, or duplication was lost.</summary>
    DuplicationStatus Update();

    /// <summary>Whether the image taken by the last <see cref="Update"/> differs from the one before.</summary>
    bool ImageChanged { get; }

    /// <summary>
    /// Reads <paramref name="part"/> of the image (in the screen's own pixels) into
    /// <paramref name="destination"/>, where the part's top-left pixel goes; false if there is no
    /// image yet (no <see cref="Update"/> has taken one) or it could not be read. Either way the
    /// caller counts duplication as lost.
    /// </summary>
    bool Read(IntPtr destination, int destinationStride, DesktopRect part);

    /// <summary>Whether the screen is in HDR mode and its picture is converted to SDR.</summary>
    bool ConvertsHdr { get; }

    /// <summary>Why the screen's HDR picture cannot be converted to SDR; null when it is not in HDR mode, or can be.</summary>
    string? HdrProblem { get; }

    /// <summary>Windows' SDR content brightness, in nits, which white is converted to.</summary>
    double SdrWhiteLevel { get; }
}

/// <summary>Sets up desktop duplication of a screen: null, with why, when it cannot be; <paramref name="lasting"/> when trying again will not help until the screens are set up again.</summary>
internal delegate IScreenDuplication? ScreenDuplicationFactory(DisplayInfo display, out string reason, out bool lasting);

/// <summary>
/// One screen of a <see cref="ScreenCapturer"/>'s area: where its picture goes in the area's
/// bitmap, and its desktop duplication. Duplication is lost whenever the desktop changes under it
/// (the lock screen, a UAC prompt, a display mode change); this keeps trying to get it back, after
/// 1 s, 2 s, 4 s, ... up to 30 s, unless it failed in a way that will not pass (then only setting
/// the streams up again helps). While it has none, the capturer copies the screen with GDI. It says
/// in the log when duplication fails (once for each reason), when it is back, and when the
/// screen's HDR mode starts or stops mattering.
/// <para>
/// Times are on any clock that only goes forward (the capturer uses <see cref="System.Diagnostics.Stopwatch"/>'s).
/// Threads: the capture thread, but for <see cref="HdrProblem"/>.
/// </para>
/// </summary>
internal sealed class ScreenOutput : IDisposable
{
    // Each try makes a Direct3D device on the capture thread, so they are spaced out; soon at
    // first, as the lock screen passes quickly.
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly bool _useDuplication;
    private readonly ScreenDuplicationFactory _create;
    private Backoff _retry = new(FirstRetryDelay, MaxRetryDelay);
    private IScreenDuplication? _duplication;
    private bool _tried;        // whether duplication has been tried (not yet when another capturer had the screen as this one was made)
    private bool _giveUp;       // it failed in a way that will not pass
    private bool _hdr;          // whether the screen was in HDR mode when last duplicated, to report changes
    private string? _lastFailure;
    private volatile string? _hdrProblem;

    /// <param name="x">Where the screen's top-left pixel goes in the area's bitmap, from its left: below 0 when the area (a region) begins inside the screen.</param>
    /// <param name="y">Likewise from its top.</param>
    /// <param name="useDuplication">False for --capture gdi: the screen is always copied with GDI.</param>
    /// <param name="create">Sets up duplication: <see cref="DesktopDuplication.TryCreate"/>, unless a test says otherwise.</param>
    /// <param name="highlights">What becomes of light brighter than SDR white while the screen is in HDR mode (--hdr-highlights), for <see cref="DesktopDuplication.TryCreate"/>.</param>
    /// <param name="devices">With --gpu-path, the stream's device, which the screen is duplicated on if its adapter has it.</param>
    public ScreenOutput(DisplayInfo display, int x, int y, bool useDuplication, ScreenDuplicationFactory? create = null, HdrHighlights highlights = HdrHighlights.Compress, GpuDeviceSlot? devices = null)
    {
        Display = display;
        X = x;
        Y = y;
        _useDuplication = useDuplication;
        _create = create ?? ((DisplayInfo screen, out string reason, out bool lasting) => DesktopDuplication.TryCreate(screen, highlights, out reason, out lasting, devices));
    }

    /// <summary>The screen.</summary>
    public DisplayInfo Display { get; }

    /// <summary>Where the screen's left edge falls in the area's bitmap, in pixels from its left; below 0 when the area begins inside the screen.</summary>
    public int X { get; }

    /// <summary>Where the screen's top edge falls in the area's bitmap, in pixels from its top.</summary>
    public int Y { get; }

    /// <summary>Whether the last <see cref="Update"/> found a duplicated image ready to read.</summary>
    public bool Ready { get; private set; }

    /// <summary>Whether <see cref="Ready"/> and the image differs from the one before.</summary>
    public bool ImageChanged => Ready && _duplication!.ImageChanged;

    /// <summary>While <see cref="Ready"/>, the image on the GPU, when the screen is duplicated on its stream's device; null otherwise.</summary>
    public GpuImage? Image => Ready ? _duplication!.Image : null;

    /// <summary>Whether the screen is read through desktop duplication, or will be once it is taken over from the capturer this one replaces.</summary>
    public bool IsDuplicated => _duplication is not null || (_useDuplication && !_tried);

    /// <summary>Why the screen's HDR picture cannot be converted, while it is duplicated. Read from other threads.</summary>
    public string? HdrProblem => _hdrProblem;

    /// <summary>
    /// Sets up duplication when the capturer is made. With <paramref name="required"/> (--capture
    /// dxgi) it has to work, or this throws; if it is lost later, GDI covers until it is back.
    /// </summary>
    public void Start(TimeSpan now, bool required)
    {
        if (_useDuplication)
        {
            TryDuplicate(now, required);
        }
    }

    /// <summary>Takes the screen's newest duplicated image, getting duplication back first if it is due; sets <see cref="Ready"/>.</summary>
    public bool Update(TimeSpan now)
    {
        Ready = false;
        if (!_useDuplication || (_duplication is null && (_giveUp || _retry.IsWaiting(now) || !TryDuplicate(now, required: false))))
        {
            return false;
        }

        switch (_duplication!.Update())
        {
            case DuplicationStatus.Ready:
                Ready = true;
                break;
            case DuplicationStatus.NotReady:
                break;
            default:
                Lose(now);
                break;
        }

        return Ready;
    }

    /// <summary>Reads the image <see cref="Update"/> found into the bitmap; false when there is none, or it could not be read (then duplication is lost, and GDI has to copy the screen).</summary>
    public bool Read(IntPtr bitmap, int stride, TimeSpan now) => Read(bitmap, stride, now, new DesktopRect(0, 0, Display.Width, Display.Height));

    /// <summary>
    /// As <see cref="Read(IntPtr, int, TimeSpan)"/>, but only <paramref name="part"/> of the image,
    /// in the screen's own pixels, which goes where it lies in the area's bitmap.
    /// </summary>
    public bool Read(IntPtr bitmap, int stride, TimeSpan now, DesktopRect part)
    {
        if (!Ready)
        {
            return false;
        }

        if (_duplication!.Read(bitmap + (Y + part.Top) * (nint)stride + (X + part.Left) * 4, stride, part))
        {
            return true;
        }

        Lose(now);
        return false;
    }

    /// <summary>Gives up the screen's duplication, so that another capturer can take the screen over.</summary>
    public void Dispose()
    {
        _duplication?.Dispose();
        _duplication = null;
    }

    /// <summary>
    /// The one way the screen gets desktop duplication: when the capturer is made, when taking the
    /// screen over from the capturer this one replaces, and when trying again after it was lost.
    /// Says whether it works the first time, and later that it works again.
    /// </summary>
    private bool TryDuplicate(TimeSpan now, bool required)
    {
        bool first = !_tried;
        _tried = true;
        int number = Display.Number;

        _duplication = _create(Display, out string reason, out bool lasting);
        if (_duplication is null)
        {
            if (required)
            {
                throw new InvalidOperationException($"Desktop duplication is not available for screen {number}: {reason}.");
            }

            // Said the first time, and whenever the reason changes, not at every attempt.
            if (reason != _lastFailure)
            {
                _lastFailure = reason;
                Log.Info(lasting
                    ? $"Desktop duplication is not available for screen {number} ({reason}); capturing it with GDI until the screens are set up again."
                    : $"Desktop duplication is not available for screen {number} ({reason}); capturing it with GDI until it is.");
            }

            _giveUp = lasting;
            _retry.Failed(now);
            return false;
        }

        if (!first)
        {
            Log.Info($"Desktop duplication of screen {number} is available again.");
        }

        _lastFailure = null;
        _retry.Succeeded();
        ReportHdr(_duplication);
        return true;
    }

    /// <summary>Says when the screen's HDR mode starts or stops mattering to its capture (HDR is switched in Windows' display settings).</summary>
    private void ReportHdr(IScreenDuplication duplication)
    {
        _hdrProblem = duplication.HdrProblem;
        bool hdr = duplication.ConvertsHdr || duplication.HdrProblem is not null;
        if (hdr == _hdr)
        {
            return;
        }

        _hdr = hdr;
        int number = Display.Number;
        if (duplication.ConvertsHdr)
        {
            Log.Info($"Screen {number} is in HDR mode; its picture is converted to SDR, with white at Windows' SDR content brightness ({duplication.SdrWhiteLevel:0} nits).");
        }
        else if (duplication.HdrProblem is not null)
        {
            Log.Warn($"Screen {number} is in HDR mode, but its picture cannot be converted to SDR ({duplication.HdrProblem}); it will look too bright and pale. --capture gdi avoids that, at a higher CPU cost.");
        }
        else
        {
            Log.Info($"Screen {number} is no longer in HDR mode.");
        }
    }

    private void Lose(TimeSpan now)
    {
        Log.Info($"Desktop duplication of screen {Display.Number} was interrupted; capturing it with GDI until it is back.");
        Ready = false;
        _duplication?.Dispose();
        _duplication = null;
        _hdrProblem = null;  // GDI copies show the screen as Windows draws it for SDR
        _retry.Succeeded();  // lost after working: the first attempt to get it back comes soon
        _retry.Failed(now);
    }
}
