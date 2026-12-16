using System.Runtime.InteropServices;

namespace Capture.Video;

/// <summary>
/// A camera as a <see cref="IFrameSource"/>: the newest picture it delivered, as top-down BGRX of
/// a fixed size.
/// <para>
/// The camera runs at its own pace, so a thread of its own reads it with the Media Foundation
/// source reader (which decodes MJPG and converts NV12 or YUY2 to RGB32) and keeps the latest
/// picture; <see cref="Capture"/>, on the pipeline's capture thread, copies that out at the
/// pipeline's frame rate. <c>_frameLock</c> guards the latest picture and the problem.
/// </para>
/// <para>
/// The camera is only open while the pipeline wants pictures (<see cref="SetActive"/>), so its
/// light is off and other programs can use it the rest of the time; when nobody records or watches
/// it, it stays open a moment longer (<see cref="SetIdle"/>), in case it is wanted again straight
/// away, but nothing it sees meanwhile is used. If it cannot be read (it was
/// unplugged, another program has it, it stopped delivering), <see cref="Capture"/> says so, the
/// reader thread tries to open it again every two seconds, and the pictures continue when it can.
/// A camera that stops delivering without saying so is noticed by <see cref="Capture"/> after
/// <see cref="CameraTimings.Stall"/>, which aborts the read the reader thread is stuck in.
/// </para>
/// <para>
/// Each opening of the camera is an <see cref="ICameraReader"/>: <see cref="CameraReader"/>, unless
/// a test puts a stand-in in its place.
/// </para>
/// </summary>
internal sealed unsafe class CameraCapturer : ICameraSource
{
    /// <summary>How long <see cref="Dispose"/> waits for the reader thread before aborting its read: a read returns within a frame.</summary>
    private static readonly TimeSpan ReadEndTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long <see cref="Dispose"/> then waits for the aborted reader thread, before leaving the camera to Windows.</summary>
    private static readonly TimeSpan AbortedReadTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The longest the reader thread waits at a time before opening the camera again, so that being closed or disposed is noticed soon.</summary>
    private static readonly TimeSpan RetryWaitStep = TimeSpan.FromMilliseconds(200);

    private readonly Func<CameraDevice, ICameraReader> _open;
    private readonly CameraTimings _timings;
    private readonly object _frameLock = new();
    private readonly object _readerLock = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private readonly IntPtr _pixels;
    private readonly IntPtr _latest;

    // The open reader, so that another thread can abort a read that does not return. Guarded by _readerLock.
    private ICameraReader? _reader;

    // When the open camera last gave a picture, or was opened (Environment.TickCount64); 0 while closed.
    private long _lastSign;

    // While pictures are not wanted: until when the open camera stays open (Environment.TickCount64; SetIdle), or 0 to close it now.
    private long _closeAt;

    private bool _fresh;
    private bool _hasPicture;
    private long _framesReceived;
    private int _timesOpened;
    private string? _problem;
    private volatile bool _active;
    private volatile bool _stopping;
    private volatile bool _disposed;

    /// <summary>
    /// Opens the camera once to learn its modes, unless they are given; it is opened again
    /// whenever pictures are wanted.
    /// </summary>
    /// <param name="fps">The frame rate the pipeline will read it at, which with <paramref name="maxVideoSize"/> decides the mode (<see cref="CameraDevices.ChooseMode"/>).</param>
    /// <param name="maxVideoSize">The largest video it will be encoded as; no limit when null.</param>
    /// <param name="modes">Its modes, as an earlier capturer of the same camera found them: then it is not opened until pictures are wanted.</param>
    /// <param name="open">Opens the camera: <see cref="CameraReader.Open"/>, unless a test says otherwise.</param>
    /// <param name="timings">How soon it is opened again: <see cref="CameraTimings.Default"/>, unless a test says otherwise.</param>
    /// <param name="slot">Its place among the cameras captured, which gives its stream id and number: the first unless said.</param>
    public CameraCapturer(
        CameraDevice device,
        int fps,
        (int Width, int Height)? maxVideoSize = null,
        IReadOnlyList<CameraMode>? modes = null,
        Func<CameraDevice, ICameraReader>? open = null,
        CameraTimings? timings = null,
        CameraSlot slot = default)
    {
        Device = device;
        MaxVideoSize = maxVideoSize ?? (int.MaxValue, int.MaxValue);
        _open = open ?? CameraReader.Open;
        _timings = timings ?? CameraTimings.Default;
        Slot = slot;
        if (modes is null)
        {
            using ICameraReader reader = _open(device);
            _timesOpened++;
            modes = reader.ListModes();
        }

        Modes = modes;
        Mode = ModeFor(fps) ?? throw new InvalidOperationException($"{device.Name} offers no video format.");
        Width = VideoSize.Even(Mode.Width);
        Height = VideoSize.Even(Mode.Height);

        _pixels = (IntPtr)NativeMemory.AllocZeroed((nuint)SizeInBytes);
        _latest = (IntPtr)NativeMemory.AllocZeroed((nuint)SizeInBytes);
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "camera-reader" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>The modes <paramref name="device"/> offers, read by opening it briefly (for --list-devices).</summary>
    public static IReadOnlyList<CameraMode> ReadModes(CameraDevice device)
    {
        using ICameraReader reader = CameraReader.Open(device);
        return reader.ListModes();
    }

    /// <inheritdoc/>
    public CameraDevice Device { get; }

    /// <summary>Its place among the cameras captured, which gives its stream id and number.</summary>
    public CameraSlot Slot { get; }

    /// <summary>Every mode the camera offers.</summary>
    public IReadOnlyList<CameraMode> Modes { get; }

    /// <summary>The mode it runs in.</summary>
    public CameraMode Mode { get; }

    /// <summary>The largest video it will be encoded as.</summary>
    public (int Width, int Height) MaxVideoSize { get; }

    /// <summary>
    /// Whether <see cref="Pixels"/> holds a picture from the camera as it is now opened: false from
    /// the moment it is opened until its first picture arrives, so that neither black nor a picture
    /// left from the last time it was open is sent as live.
    /// </summary>
    public bool HasPicture
    {
        get
        {
            lock (_frameLock)
            {
                return _hasPicture;
            }
        }
    }

    /// <inheritdoc/>
    public string Id => Slot.StreamId;

    /// <inheritdoc/>
    public int Number => Slot.StreamNumber;

    /// <inheritdoc/>
    public SourceKind Kind => SourceKind.Camera;

    /// <inheritdoc/>
    public string Name => Device.Name;

    /// <summary>The picture's width in pixels: the mode's, made even for the encoder.</summary>
    public int Width { get; }

    /// <summary>The picture's height in pixels: the mode's, made even for the encoder.</summary>
    public int Height { get; }

    /// <inheritdoc/>
    public int SizeInBytes => Width * Height * 4;

    /// <inheritdoc/>
    public IntPtr Pixels => _pixels;

    /// <inheritdoc/>
    public string Method => $"camera, {Mode}";

    /// <summary>How many pictures the camera has delivered.</summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>For tests: how many times the camera has been opened, to list its modes or to read from it.</summary>
    internal int TimesOpened => Volatile.Read(ref _timesOpened);

    /// <summary>Why the camera is not delivering pictures right now, or null.</summary>
    public string? Problem
    {
        get
        {
            lock (_frameLock)
            {
                return _problem;
            }
        }
    }

    /// <inheritdoc/>
    public bool Changed { get; private set; } = true;

    /// <summary>
    /// Copies the newest picture the camera delivered into <see cref="Pixels"/>, if there is a new
    /// one. Returns false while the camera cannot be read, with <paramref name="problem"/> saying
    /// why. A camera that has been silent for <see cref="CameraTimings.Stall"/> is reopened from
    /// here: the read the reader thread is stuck in is aborted. Called on the pipeline's capture thread.
    /// </summary>
    public bool Capture(out string? problem)
    {
        long lastSign = Volatile.Read(ref _lastSign);
        if (lastSign != 0 && Environment.TickCount64 - lastSign > _timings.Stall.TotalMilliseconds)
        {
            // Open, but silent: the reader thread is stuck in a read that will not return.
            Volatile.Write(ref _lastSign, 0);
            Log.Warn($"{Name} has given no picture for {_timings.Stall.TotalSeconds:0.#} s; opening it again.");
            SetProblem("the camera stopped delivering pictures");
            Abort();
        }

        lock (_frameLock)
        {
            problem = _problem;
            if (problem is not null)
            {
                return false;
            }

            // A camera slower than the frame rate delivers nothing new at some ticks: the picture is repeated.
            Changed = _fresh;
            if (_fresh)
            {
                Buffer.MemoryCopy((void*)_latest, (void*)_pixels, SizeInBytes, SizeInBytes);
                _fresh = false;
                _hasPicture = true;
            }

            return true;
        }
    }

    /// <summary>The mode this camera would run in for <paramref name="fps"/>, within <see cref="MaxVideoSize"/>.</summary>
    public CameraMode? ModeFor(int fps) => CameraDevices.ChooseMode(Modes, fps, MaxVideoSize.Width, MaxVideoSize.Height);

    /// <summary>
    /// Opens the camera (on the reader thread, soon after) when pictures are wanted, and closes it
    /// when not. From the moment they are not, nothing the camera delivers is used, and
    /// <see cref="HasPicture"/> is false until it delivers again.
    /// </summary>
    public void SetActive(bool active) => Want(active, closeAt: 0);

    /// <summary>
    /// Nobody wants pictures for now: as <c>SetActive(false)</c>, but an open camera stays open for
    /// <see cref="CameraTimings.KeepOpen"/>, and goes on as it was if it is wanted again by then.
    /// Nothing it sees meanwhile is used. A closed camera is not opened, and one already closing
    /// keeps its time.
    /// </summary>
    public void SetIdle() => Want(false, closeAt: Environment.TickCount64 + (long)_timings.KeepOpen.TotalMilliseconds);

    private void Want(bool active, long closeAt)
    {
        if (_disposed)
        {
            return;
        }

        if (active)
        {
            if (_active)
            {
                return;
            }
        }
        else
        {
            if (!_active && closeAt != 0)
            {
                return; // already not wanted
            }

            // Before _active, which the reader thread reads first.
            Volatile.Write(ref _closeAt, closeAt);
        }

        _active = active;
        if (!active)
        {
            // From now on nothing read is used, not even a picture the reader thread is taking as
            // this is called: a stream paused now must never show what the camera sees after it.
            Forget();
        }

        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check above and here: the camera is being replaced or switched off.
        }
    }

    /// <summary>
    /// Stops the reader thread and closes the camera. Blocks for up to three seconds when a read
    /// does not return; if the thread does not stop even then, its buffers are not freed.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _wake.Set();

        // A read returns within a frame. One that does not is aborted; a camera that hangs even so
        // keeps its buffers rather than have them freed under it.
        bool stopped = _thread.Join(ReadEndTimeout);
        if (!stopped)
        {
            Abort();
            stopped = Threads.Stop(_thread, AbortedReadTimeout, $"leaving {Name} to Windows");
        }

        if (stopped)
        {
            NativeMemory.Free((void*)_pixels);
            NativeMemory.Free((void*)_latest);
            _wake.Dispose();
        }
    }

    /// <summary>Makes a read the reader thread is blocked in return (with an error), by shutting the camera's source down.</summary>
    private void Abort()
    {
        lock (_readerLock)
        {
            _reader?.Abort();
        }
    }

    private void ReadLoop()
    {
        var retry = new Backoff(_timings.Retry, _timings.Retry);
        try
        {
            while (!_stopping)
            {
                // Kept open a moment while nobody wants it (SetIdle): read on, so that the camera's
                // pictures do not queue up and it is seen to be working, but Store drops them all.
                bool keptOpen = _reader is not null && Environment.TickCount64 < Volatile.Read(ref _closeAt);
                if (!_active && !keptOpen)
                {
                    if (_reader is not null)
                    {
                        CloseReader();
                        Log.Info($"{Name} is closed: nothing needs its pictures.");
                    }

                    // Whatever went wrong while it was wanted is no longer true of it, and its last
                    // picture is no longer live: it starts afresh the next time it is wanted.
                    retry.Succeeded();
                    Forget();

                    _wake.Wait();
                    _wake.Reset();
                    continue;
                }

                if (_reader is not { } reader)
                {
                    TimeSpan now = TimeSpan.FromMilliseconds(Environment.TickCount64);
                    if (retry.IsWaiting(now))
                    {
                        // In short steps, so that being closed or disposed is noticed soon.
                        _wake.Wait(TimeSpan.FromTicks(Math.Min((retry.DueAt - now).Ticks, RetryWaitStep.Ticks)));
                        _wake.Reset();
                        continue;
                    }

                    try
                    {
                        reader = _open(Device);
                        Interlocked.Increment(ref _timesOpened);
                        lock (_readerLock)
                        {
                            _reader = reader;
                        }

                        reader.Start(Mode, Width, Height);
                        Volatile.Write(ref _lastSign, Environment.TickCount64);
                        Log.Info($"{Name} is open: {Mode}.");
                    }
                    catch (Exception ex)
                    {
                        CloseReader();
                        SetProblem($"the camera cannot be opened: {ex.Message}");
                        retry.Failed(TimeSpan.FromMilliseconds(Environment.TickCount64));
                        continue;
                    }
                }

                try
                {
                    if (reader.Read(Store))
                    {
                        SetProblem(null);
                    }
                }
                catch (Exception ex)
                {
                    CloseReader();
                    SetProblem($"the camera stopped delivering pictures: {ex.Message}");
                    retry.Failed(TimeSpan.FromMilliseconds(Environment.TickCount64));
                }
            }
        }
        catch (Exception ex)
        {
            SetProblem(ex.Message);
            Log.Debug($"{Name}: the reader thread ended: {ex}");
        }
        finally
        {
            CloseReader();
        }
    }

    /// <summary>Closes the open reader, if any. Only the reader thread calls this.</summary>
    private void CloseReader()
    {
        Volatile.Write(ref _lastSign, 0);
        lock (_readerLock)
        {
            _reader?.Dispose();
            _reader = null;
        }
    }

    private void SetProblem(string? problem)
    {
        lock (_frameLock)
        {
            _problem = problem;
        }
    }

    /// <summary>Drops the problem and the pictures: there is none until the camera delivers one again.</summary>
    private void Forget()
    {
        lock (_frameLock)
        {
            _problem = null;
            _fresh = false;
            _hasPicture = false;
        }
    }

    /// <summary>
    /// Copies a picture the reader delivered into the latest picture; drops it if the camera is no
    /// longer wanted (<see cref="SetActive"/> forgets under the same lock). Either way the camera is
    /// working: a camera kept open while nobody wants it is not taken for stalled once it is wanted again.
    /// </summary>
    private void Store(CameraPicture copy)
    {
        Volatile.Write(ref _lastSign, Environment.TickCount64);
        lock (_frameLock)
        {
            if (!_active)
            {
                return;
            }

            copy((byte*)_latest);
            _fresh = true;
        }

        Interlocked.Increment(ref _framesReceived);
    }
}
