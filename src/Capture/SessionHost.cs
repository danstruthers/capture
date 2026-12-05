using Capture.Audio;
using Capture.Video;

namespace Capture;

/// <summary>
/// What a <see cref="CaptureSession"/> takes from the machine: its screens, cameras and audio
/// devices, and the H.264 encoder. <see cref="Real"/> is the machine itself; a test puts stand-ins
/// in their place, so that the session's own logic (layouts, the camera, failures, shutdown) can
/// be tested without screens, cameras or devices.
/// </summary>
/// <param name="SelectDisplays">The screens the options name (none: all), in order; throws <see cref="ArgumentException"/> for one that is not there, and <see cref="InvalidOperationException"/> when Windows lists none at all (for a moment, while the screens change).</param>
/// <param name="OpenScreen">A source for a screen or the desktop: the area, whether to draw the mouse pointer, and the method.</param>
/// <param name="OpenCamera">A source for a camera: the device, the frame rate, the largest video size, and its modes when they are known already (then it opens only once pictures are wanted).</param>
/// <param name="ListCameras">The cameras connected now.</param>
/// <param name="AudioEndpoints">The audio devices.</param>
/// <param name="CreateEncoder">An H.264 encoder for a stream; null for the usual choice of hardware or software.</param>
internal sealed record SessionHost(
    Func<IReadOnlyCollection<int>?, IReadOnlyList<DisplayInfo>> SelectDisplays,
    Func<CaptureArea, bool, CaptureMethod, IScreenSource> OpenScreen,
    Func<CameraDevice, int, (int Width, int Height)?, IReadOnlyList<CameraMode>?, ICameraSource> OpenCamera,
    Func<IReadOnlyList<CameraDevice>> ListCameras,
    IAudioEndpoints AudioEndpoints,
    Func<H264EncoderConfig, EncoderPreference, H264Encoder>? CreateEncoder = null)
{
    /// <summary>This machine's screens, cameras, audio devices and encoders.</summary>
    public static SessionHost Real { get; } = new(
        DisplayInfo.Select,
        (area, drawCursor, method) => new ScreenCapturer(area, drawCursor, method),
        (device, fps, maxSize, modes) => new CameraCapturer(device, fps, maxSize, modes),
        CameraDevices.Enumerate,
        AudioDevices.System);
}
