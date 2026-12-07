using Capture.Audio;
using Capture.Video;

namespace Capture;

/// <summary>
/// What a <see cref="CaptureSession"/> takes from the machine: its screens, cameras and audio
/// devices, the H.264 encoder, and the console window and power settings (<see cref="ConsolePresence"/>).
/// <see cref="Real"/> is the machine itself; a test puts stand-ins in their place, so that the
/// session's own logic (layouts, the cameras, audio, failures, shutdown) can be tested without
/// screens, cameras or devices.
/// </summary>
/// <param name="SelectDisplays">The screens the options name (none: all), in order; throws <see cref="ArgumentException"/> for one that is not there, and <see cref="InvalidOperationException"/> when Windows lists none at all (for a moment, while the screens change).</param>
/// <param name="OpenScreen">A source for a screen, the desktop, a region or a window: the area, whether to draw the mouse pointer, the method, what becomes of HDR highlights, and whether its pictures may stay on the GPU (--gpu-path not off).</param>
/// <param name="OpenCamera">A source for a camera: the device, its place among the cameras captured, the frame rate, the largest video size, and its modes when they are known already (then it opens only once pictures are wanted).</param>
/// <param name="ListCameras">The cameras connected now.</param>
/// <param name="AudioEndpoints">The audio devices.</param>
/// <param name="CreateEncoder">An H.264 encoder for a stream; null for the usual choice of hardware or software.</param>
/// <param name="KeepAwake">Keeps Windows awake, or lets it sleep again (<see cref="ConsolePresence.KeepSystemAwake"/>); null to leave it alone.</param>
/// <param name="ShowTitle">Shows the console window's title (<see cref="ConsolePresence.SetConsoleTitle"/>); null to show nothing.</param>
/// <param name="Windows">The desktop's windows, for the privacy rules (<see cref="DesktopWindows"/>); null when there are none to watch.</param>
internal sealed record SessionHost(
    Func<IReadOnlyCollection<int>?, IReadOnlyList<DisplayInfo>> SelectDisplays,
    Func<CaptureArea, bool, CaptureMethod, HdrHighlights, bool, IScreenSource> OpenScreen,
    Func<CameraDevice, CameraSlot, int, (int Width, int Height)?, IReadOnlyList<CameraMode>?, ICameraSource> OpenCamera,
    Func<IReadOnlyList<CameraDevice>> ListCameras,
    IAudioEndpoints AudioEndpoints,
    Func<H264EncoderConfig, EncoderPreference, H264Encoder>? CreateEncoder = null,
    Action<bool>? KeepAwake = null,
    Action<string>? ShowTitle = null,
    IWindowSource? Windows = null)
{
    /// <summary>This machine's screens, cameras, audio devices and encoders, its console window, and its power settings.</summary>
    public static SessionHost Real { get; } = new(
        DisplayInfo.Select,
        OpenScreenOrWindow,
        (device, slot, fps, maxSize, modes) => new CameraCapturer(device, fps, maxSize, modes, slot: slot),
        CameraDevices.Enumerate,
        AudioDevices.System,
        KeepAwake: ConsolePresence.KeepSystemAwake,
        ShowTitle: ConsolePresence.SetConsoleTitle,
        Windows: DesktopWindows.Instance);

    /// <summary>
    /// A capture of a screen, the desktop or a region; for a window, a capture of every screen it
    /// can be on, cut to the window wherever it is, or (--window-source window) of the window's own
    /// picture (<see cref="WindowCapturer"/>). A window's picture is scaled on the CPU, so it never
    /// takes the GPU path.
    /// </summary>
    private static IScreenSource OpenScreenOrWindow(CaptureArea area, bool drawCursor, CaptureMethod method, HdrHighlights highlights, bool gpu) =>
        area.Kind != SourceKind.Window ? new ScreenCapturer(area, drawCursor, method, highlights, gpu)
        : area.WindowSource == WindowSource.Window ? new WindowCapturer(area, new GraphicsCaptureWindow(drawCursor), DesktopWindows.Instance)
        : new WindowCapturer(area, new ScreenCapturer(CaptureArea.ForDesktop(area.Displays), drawCursor, method, highlights), DesktopWindows.Instance);
}
