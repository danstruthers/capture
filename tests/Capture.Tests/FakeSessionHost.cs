using System.Collections.Concurrent;
using Capture.Video;

namespace Capture.Tests;

/// <summary>A screen or the desktop for <see cref="CaptureSession"/> tests: a <see cref="FakeFrameSource"/> of the area's size.</summary>
internal sealed class FakeScreen(CaptureArea area) : FakeFrameSource(area.Id, area.Width, area.Height, area.Number, area.Kind), IScreenSource
{
    public CaptureArea Area { get; } = area;

    /// <summary>All of the area, one to one, unless a test says the picture shows another part of the desktop.</summary>
    public DesktopView? View { get; set; } = DesktopView.OneToOne(area.Rect);

    /// <summary>What the stream last asked for; the whole picture is captured all the same.</summary>
    public DesktopRect? Limit { get; set; }
}

/// <summary>A camera for <see cref="CaptureSession"/> tests, with one mode, in its place among the cameras (the first unless said).</summary>
internal sealed class FakeCamera(CameraDevice device, (int Width, int Height) maxVideoSize, CameraSlot slot = default) : FakeFrameSource(slot.StreamId, TestFrames.Width, TestFrames.Height, slot.StreamNumber, SourceKind.Camera), ICameraSource
{
    public static readonly CameraMode OnlyMode = new(Guid.Empty, TestFrames.Width, TestFrames.Height, 30);

    public CameraDevice Device { get; } = device;

    /// <summary>The largest video the session said it would encode it as.</summary>
    public (int Width, int Height) MaxVideoSize { get; } = maxVideoSize;

    public IReadOnlyList<CameraMode> Modes { get; } = [OnlyMode];

    public CameraMode Mode => OnlyMode;

    public CameraMode? ModeFor(int fps) => OnlyMode;
}

/// <summary>
/// A machine for <see cref="CaptureSession"/> tests: screens of the test frames' size side by side,
/// cameras that exist only in name, the stand-in audio devices, and the real software encoder.
/// Keeps every source it opened, and every title and keep-awake request the session made.
/// </summary>
internal sealed class FakeSessionHost
{
    public FakeSessionHost(int screens = 2, params string[] cameras)
    {
        Displays = [.. Enumerable.Range(0, screens).Select(i => new DisplayInfo(i, $@"\\.\DISPLAY{i + 1}", i * TestFrames.Width, 0, TestFrames.Width, TestFrames.Height, i == 0))];
        Cameras = [.. cameras.Select((name, i) => new CameraDevice($"camera-id-{i}", name, i + 1))];
        Host = new SessionHost(
            SelectDisplays,
            OpenScreen,
            (device, slot, _, maxSize, _) => OpenCamera(device, slot, maxSize),
            () => Cameras,
            AudioDevices,
            (config, _) => H264Encoders.CreateSoftware(config),
            KeepAwake: awake => AwakeRequests.Enqueue(awake),
            ShowTitle: title => Titles.Enqueue(title),
            Windows: Windows);
    }

    /// <summary>The desktop's windows, for the privacy rules; a test says which there are.</summary>
    public FakeWindows Windows { get; } = new();

    /// <summary>The windows' own pictures, for a window's stream with --window-source window; a test gives them.</summary>
    public FakeWindowContent WindowContent { get; } = new();

    /// <summary>The stand-in audio devices, to which a test adds the ones it needs.</summary>
    public FakeAudioEndpoints AudioDevices { get; } = new();

    /// <summary>The console titles the session showed, in order.</summary>
    public ConcurrentQueue<string> Titles { get; } = new();

    /// <summary>The session's requests to keep Windows awake (true) or let it sleep (false), in order.</summary>
    public ConcurrentQueue<bool> AwakeRequests { get; } = new();

    /// <summary>The host to give the session under test.</summary>
    public SessionHost Host { get; }

    /// <summary>The screens Windows lists, which a test may change as if one were plugged in or out.</summary>
    public IReadOnlyList<DisplayInfo> Displays { get; set; }

    /// <summary>The cameras Windows lists, which a test may change likewise.</summary>
    public IReadOnlyList<CameraDevice> Cameras { get; set; }

    /// <summary>When set, looking up the screens fails with this, as when a screen named in the options was unplugged.</summary>
    public string? ScreensMissing { get; set; }

    /// <summary>Every source opened, in order.</summary>
    public ConcurrentQueue<FakeFrameSource> Opened { get; } = new();

    /// <summary>The screen sources opened, in order: the screens and the desktop the session captured.</summary>
    public IEnumerable<FakeScreen> Screens => Opened.OfType<FakeScreen>();

    public IEnumerable<FakeCamera> CamerasOpened => Opened.OfType<FakeCamera>();

    /// <summary>Cameras that cannot be opened, by id, with why (as when another program has one); a test adds them.</summary>
    public ConcurrentDictionary<string, string> Unusable { get; } = new();

    /// <summary>Called as each camera is opened, before it is: a test can hold an opening up.</summary>
    public Action<CameraDevice>? OpeningCamera { get; set; }

    /// <summary>When set, looking up the screens fails as when Windows lists none at all for a moment.</summary>
    public bool NoScreensForAMoment { get; set; }

    /// <summary>
    /// A stand-in screen for an area; for a window, the real <see cref="WindowCapturer"/> over a
    /// stand-in of the whole desktop (which is what <see cref="Screens"/> lists), or with
    /// --window-source window over <see cref="WindowContent"/>, following <see cref="Windows"/>.
    /// </summary>
    private IScreenSource OpenScreen(CaptureArea area, bool drawCursor, CaptureMethod method, HdrHighlights highlights, bool gpu) =>
        area.Kind != SourceKind.Window ? Keep(new FakeScreen(area))
        : area.WindowSource == WindowSource.Window ? new WindowCapturer(area, WindowContent, Windows, new WindowFollower(Windows, area.Window!, TimeSpan.Zero))
        : new WindowCapturer(area, Keep(new FakeScreen(CaptureArea.ForDesktop(area.Displays))), Windows, new WindowFollower(Windows, area.Window!, TimeSpan.Zero));

    /// <summary>A stand-in camera, in its place among the cameras; one <see cref="Unusable"/> fails as the real one would.</summary>
    private FakeCamera OpenCamera(CameraDevice device, CameraSlot slot, (int Width, int Height)? maxSize)
    {
        OpeningCamera?.Invoke(device);
        return Unusable.TryGetValue(device.Id, out string? why)
            ? throw new InvalidOperationException(why)
            : Keep(new FakeCamera(device, maxSize ?? (int.MaxValue, int.MaxValue), slot));
    }

    private IReadOnlyList<DisplayInfo> SelectDisplays(IReadOnlyCollection<int>? numbers) =>
        ScreensMissing is { } missing ? throw new ArgumentException(missing)
        : NoScreensForAMoment ? throw new InvalidOperationException("No screen is attached to the desktop.")
        : Displays;

    private T Keep<T>(T source)
        where T : FakeFrameSource
    {
        Opened.Enqueue(source);
        return source;
    }
}
