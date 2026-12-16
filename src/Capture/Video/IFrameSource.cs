namespace Capture.Video;

/// <summary>
/// What a <see cref="VideoPipeline"/> takes its pictures from: a screen area (<see cref="ScreenCapturer"/>)
/// or a camera (<see cref="CameraCapturer"/>). Either way a picture is a top-down 32-bit BGRX bitmap
/// of a fixed size, which the pipeline reads at its own frame rate.
/// </summary>
internal interface IFrameSource : IDisposable
{
    /// <summary>The stream id: "screen1", "desktop", "camera", "camera2".</summary>
    string Id { get; }

    /// <summary>Identifies the stream in binary messages (0-255): the screen number, 0 for the desktop, 100 for the first camera, 103 to 105 for the others.</summary>
    int Number { get; }

    /// <summary>What the stream shows: a screen, the desktop, a region, a window or a camera.</summary>
    SourceKind Kind { get; }

    /// <summary>For people: "Screen 1", or the camera's name.</summary>
    string Name { get; }

    /// <summary>The picture's width in pixels; fixed for the source's lifetime.</summary>
    int Width { get; }

    /// <summary>The picture's height in pixels; fixed for the source's lifetime.</summary>
    int Height { get; }

    /// <summary>The picture: top-down BGRX, <c>Width * 4</c> bytes per row. Valid until the next <see cref="Capture"/>.</summary>
    IntPtr Pixels { get; }

    /// <summary>The size of the picture at <see cref="Pixels"/> in bytes: <c>Width * 4 * Height</c>.</summary>
    int SizeInBytes { get; }

    /// <summary>How the pictures are read, for people: "DXGI desktop duplication", "camera, NV12 1920x1080 at 30 fps".</summary>
    string Method { get; }

    /// <summary>
    /// Whether <see cref="Pixels"/> holds a picture worth sending. A camera has none from the moment
    /// it is opened until its first picture arrives; the pipeline sends nothing until then.
    /// </summary>
    bool HasPicture { get; }

    /// <summary>
    /// A problem that lasts even while pictures are captured (a screen in HDR mode whose picture
    /// cannot be converted), or why there are none (a camera that cannot be opened); null if none.
    /// Read from any thread.
    /// </summary>
    string? Problem { get; }

    /// <summary>
    /// Whether the picture the last successful <see cref="Capture"/> left in <see cref="Pixels"/>
    /// differs from the one before: false only when the source knows it is the same (a still
    /// screen, with the pointer where it was; a camera that has delivered nothing new). Then the
    /// pipeline need not copy, convert or encode it again. True when unsure.
    /// </summary>
    bool Changed { get; }

    /// <summary>
    /// Puts the newest picture in <see cref="Pixels"/>. Returns false when there is none to be had
    /// right now (the lock screen, a camera that was unplugged), with <paramref name="problem"/> saying
    /// why; the previous picture then stays in place.
    /// </summary>
    bool Capture(out string? problem);

    /// <summary>
    /// Whether pictures are wanted. The pipeline says so whenever that changes; a camera is only
    /// open (and its light on) while they are.
    /// </summary>
    void SetActive(bool active);

    /// <summary>
    /// Nobody records or watches the stream for now: as <c>SetActive(false)</c>, except that a camera
    /// stays open for a moment (<see cref="CameraTimings.KeepOpen"/>), in case it is wanted again
    /// straight away (a viewer moving it to a window of its own, a viewer's session starting over),
    /// so that it is not closed and opened again. Nothing it sees meanwhile is used. A source that
    /// is closed stays closed.
    /// </summary>
    void SetIdle() => SetActive(false);
}

/// <summary>
/// A part of the desktop: a screen, the whole desktop or a region (<see cref="ScreenCapturer"/>),
/// a window followed as it moves (<see cref="WindowCapturer"/>), or a stand-in in tests.
/// </summary>
internal interface IScreenSource : IFrameSource
{
    /// <summary>The part of the desktop it shows; for a window, where the window was when its stream began.</summary>
    CaptureArea Area { get; }

    /// <summary>
    /// The part of the desktop the picture in <see cref="IFrameSource.Pixels"/> shows, and where in
    /// it: all of <see cref="Area"/>, one to one, but for a window (and for a window's own picture,
    /// which window it is: <see cref="DesktopView.Window"/>); null while it shows none of the
    /// desktop (no window to follow). Redactions and paused screens are placed by it. Valid until
    /// the next <see cref="IFrameSource.Capture"/>.
    /// </summary>
    DesktopView? View { get; }

    /// <summary>
    /// The part of <see cref="Area"/>, in desktop pixels, that the next captures need; null for all
    /// of it. The rest of the picture may be left as it was. A window's stream sets it on the
    /// desktop it is cut from, so that only the screens under the window are read.
    /// </summary>
    DesktopRect? Limit { get; set; }
}

/// <summary>
/// A screen, the desktop or a region whose pictures can stay on the GPU (--gpu-path):
/// <see cref="ScreenCapturer"/>, or a stand-in in tests. Its pictures are put together on the GPU
/// when it is asked to and can; <see cref="IFrameSource.Pixels"/> gives each of them all the same,
/// read back from the GPU when it is asked for.
/// </summary>
internal interface IGpuScreenSource : IScreenSource
{
    /// <summary>The device its pictures are put together on; null when there is none (now). Any thread.</summary>
    GpuDevice? Device { get; }

    /// <summary>Whether captures from now on should put the picture together on the GPU when they can, rather than in <see cref="IFrameSource.Pixels"/>. The pipeline says, before each capture.</summary>
    bool ComposeOnGpu { get; set; }

    /// <summary>
    /// The picture the last <see cref="IFrameSource.Capture"/> left, on the GPU (B8G8R8A8, the
    /// source's size, on <see cref="Device"/>), when it is there; null when it is only in
    /// <see cref="IFrameSource.Pixels"/>. Valid until the next capture.
    /// </summary>
    GpuImage? GpuPicture { get; }
}

/// <summary>A camera: <see cref="CameraCapturer"/>, or a stand-in in tests.</summary>
internal interface ICameraSource : IFrameSource
{
    /// <summary>The camera it reads.</summary>
    CameraDevice Device { get; }

    /// <summary>Every mode the camera offers.</summary>
    IReadOnlyList<CameraMode> Modes { get; }

    /// <summary>The mode it runs in.</summary>
    CameraMode Mode { get; }

    /// <summary>The mode it would run in at this frame rate; null if it offers none.</summary>
    CameraMode? ModeFor(int fps);
}

/// <summary>What a stream shows.</summary>
internal enum SourceKind
{
    /// <summary>One screen.</summary>
    Screen,

    /// <summary>Every screen, composed into one picture as they are arranged.</summary>
    Desktop,

    /// <summary>A camera.</summary>
    Camera,

    /// <summary>A rectangle of the desktop (--region).</summary>
    Region,

    /// <summary>A window, followed as it moves (--window).</summary>
    Window,
}
