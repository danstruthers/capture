using Capture.Output;
using Capture.Video;

namespace Capture;

/// <summary>
/// One camera's side of a <see cref="CaptureSession"/>, in its place among the cameras
/// (<see cref="CameraStreams"/>): which camera it captures, if any, at what frame rate, and why
/// there is none when one was wanted.
/// <para>
/// A new camera, or a frame rate the camera's mode does not cover, gets a new pipeline, built
/// before the old one is taken down: a camera that cannot be used is refused, and the one before
/// carries on. A pipeline that fails is dropped, and the screens and the other cameras carry on
/// without it.
/// </para>
/// <para>
/// Threads: <see cref="OnFaulted"/> runs on the failed pipeline's thread; everything else that
/// changes the camera runs under the session's layout lock. <see cref="Pipeline"/>,
/// <see cref="Describe(IReadOnlyList{CameraDevice})"/> and <see cref="DescribeStream"/> can be
/// read from any thread.
/// </para>
/// </summary>
/// <param name="slot">Its place among the cameras, which gives its stream id and number.</param>
/// <param name="frameRate">The camera's frame rate to begin with (--camera-fps).</param>
/// <param name="createPipeline">
/// Makes a pipeline for a camera at a frame rate, in this place, wired to the outputs but neither
/// published nor started. Given the camera's modes (known from its current pipeline), it does not
/// open the camera.
/// </param>
/// <param name="listCameras">The cameras connected now.</param>
/// <param name="publish">Makes the current pipelines, this one's included, the streams the outputs see.</param>
/// <param name="started">Whether the session has started, so that a new pipeline starts at once.</param>
internal sealed class CameraStream(
    CameraSlot slot,
    int frameRate,
    Func<CameraDevice, int, IReadOnlyList<CameraMode>?, VideoPipeline> createPipeline,
    Func<IReadOnlyList<CameraDevice>> listCameras,
    Action publish,
    Func<bool> started)
{
    private volatile VideoPipeline? _pipeline;
    private volatile int _frameRate = frameRate;
    private volatile string? _problem; // why there is no camera, when one was wanted
    private Failure? _failed;

    /// <summary>Its place among the cameras: "camera", "camera2" and so on.</summary>
    public CameraSlot Slot { get; } = slot;

    /// <summary>The camera's pipeline, or null when no camera is captured here.</summary>
    public VideoPipeline? Pipeline => _pipeline;

    /// <summary>The camera being captured, if any.</summary>
    public CameraDevice? Device => (_pipeline?.Source as ICameraSource)?.Device;

    /// <summary>
    /// Captures <paramref name="device"/> from the start. If it cannot be used, the capture starts
    /// without it, and viewers are told why. Before the session is shared with other threads.
    /// </summary>
    public void Open(CameraDevice device)
    {
        try
        {
            _pipeline = createPipeline(device, _frameRate, null);
        }
        catch (Exception ex)
        {
            _problem = $"{device.Name} cannot be used: {ex.Message}";
            Log.Warn($"{_problem} Starting without {Slot.Label}.");
        }
    }

    /// <summary>
    /// Captures the camera with this id, or (null) no camera; at <paramref name="fps"/>, when given.
    /// Throws <see cref="RefusedException"/> if that camera is not connected or cannot be used.
    /// </summary>
    public void Set(string? id, int? fps)
    {
        if (id is null)
        {
            _problem = null;
            if (_pipeline is { } pipeline)
            {
                Log.Info($"No longer capturing {pipeline.Source.Name}{Also()}.");
                pipeline.Dispose();
                _pipeline = null;
                publish();
            }
        }
        else if (Device?.Id != id)
        {
            CameraDevice device = listCameras().FirstOrDefault(camera => camera.Id == id)
                ?? throw new RefusedException($"{Slot}: that camera is not connected (any more).");
            int opened = fps ?? _frameRate;
            Replace(device, opened);
            if (opened != _frameRate)
            {
                _frameRate = opened;
                Log.Info($"{Slot.LabelAtStart}'s frame rate is now {opened} fps.");
            }

            return;
        }

        // No camera now, or the same one: the rate applies as it would on its own.
        if (fps is { } rate)
        {
            SetFrameRate(rate);
        }
    }

    /// <summary>
    /// Changes the camera's frame rate. If the camera has a better mode for the new rate (a faster
    /// one, or a larger picture at a slower rate), its stream is set up again in that mode;
    /// otherwise only the encoder follows, as it does for the screens. If that is refused, the
    /// camera and its rate stay as they were.
    /// </summary>
    public void SetFrameRate(int fps)
    {
        if (fps == _frameRate)
        {
            return;
        }

        if (_pipeline?.Source is ICameraSource capturer && capturer.ModeFor(fps) != capturer.Mode)
        {
            Replace(capturer.Device, fps, capturer.Modes);
        }
        else
        {
            _pipeline?.SetFrameRate(fps);
        }

        _frameRate = fps;
        Log.Info($"{Slot.LabelAtStart}'s frame rate is now {fps} fps.");
    }

    /// <summary>
    /// The camera's pipeline failed, on one of its threads. It cannot be disposed from there, so
    /// the update thread drops it (<see cref="DropIfFailed"/>).
    /// </summary>
    public void OnFaulted(VideoPipeline pipeline, Exception exception)
    {
        Log.Debug($"The video of {Slot.Label} failed: {exception}");
        Interlocked.Exchange(ref _failed, new Failure(pipeline, exception));
    }

    /// <summary>Whether a failure is waiting for <see cref="DropIfFailed"/>; read without the layout lock.</summary>
    public bool HasFailed => Volatile.Read(ref _failed) is not null;

    /// <summary>Takes down the camera's pipeline if it failed, saying why.</summary>
    public void DropIfFailed()
    {
        // It may have been switched off or replaced since.
        if (Interlocked.Exchange(ref _failed, null) is not { } failure || _pipeline != failure.Pipeline)
        {
            return;
        }

        _problem = $"{failure.Pipeline.Source.Name} stopped: {failure.Error.Message}";
        Log.Warn($"{_problem} Carrying on without {Slot.Label}.");
        failure.Pipeline.Dispose();
        _pipeline = null;
        publish();
    }

    /// <summary>The "camera" part of the state, for the first camera, given the cameras connected now.</summary>
    public CameraState Describe(IReadOnlyList<CameraDevice> connected) =>
        Describe(_pipeline?.Source as ICameraSource, _frameRate, _problem, connected);

    /// <summary>This camera's entry in the "cameras" part of the state: what it captures, its mode, and the problem with it, or why there is none.</summary>
    public CameraStreamState DescribeStream()
    {
        var capturer = _pipeline?.Source as ICameraSource;
        return new CameraStreamState(Slot.StreamId, capturer?.Device.Id, _frameRate, capturer?.Mode.ToString(), capturer is null ? _problem : capturer.Problem);
    }

    /// <summary>
    /// The "camera" part of the state: the camera captured (listed even once unplugged, since it is
    /// still the one chosen), its mode, and the problem with it, or why there is none.
    /// </summary>
    internal static CameraState Describe(ICameraSource? capturer, int frameRate, string? problem, IReadOnlyList<CameraDevice> connected)
    {
        var devices = connected.Select(camera => new CameraEntry(camera.Id, camera.Name, camera.Id == capturer?.Device.Id)).ToList();
        if (capturer is not null && !devices.Any(entry => entry.Selected))
        {
            devices.Add(new CameraEntry(capturer.Device.Id, capturer.Device.Name, true));
        }

        return new CameraState(
            capturer?.Device.Id,
            frameRate,
            capturer?.Mode.ToString(),
            capturer is null ? problem : capturer.Problem,
            devices);
    }

    /// <summary>" as camera 2", after a camera's name in the log, for every camera but the first.</summary>
    private string Also() => Slot == CameraSlot.First ? string.Empty : $" as {Slot.Label}";

    /// <summary>
    /// Makes <paramref name="device"/>, at <paramref name="fps"/>, the camera's stream. That works
    /// for the same camera too, given its <paramref name="modes"/>: the new pipeline only opens it
    /// once the old one has let go of it.
    /// </summary>
    private void Replace(CameraDevice device, int fps, IReadOnlyList<CameraMode>? modes = null)
    {
        VideoPipeline created;
        try
        {
            created = createPipeline(device, fps, modes);
        }
        catch (Exception ex)
        {
            string problem = $"{device.Name} cannot be used: {ex.Message}";
            Log.Warn(problem);
            if (_pipeline is null)
            {
                _problem = problem;
            }

            throw new RefusedException($"{Slot}: {problem}", ex);
        }

        _pipeline?.Dispose();
        if (started())
        {
            created.Start();
        }

        _pipeline = created;
        _problem = null;
        publish();
    }

    /// <summary>The camera's pipeline, and why it failed.</summary>
    private sealed record Failure(VideoPipeline Pipeline, Exception Error);
}
