using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MF_SOURCE_READER_FLAG;
using static TerraFX.Interop.Windows.Windows;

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
/// light is off and other programs can use it the rest of the time. If it cannot be read (it was
/// unplugged, another program has it, it stopped delivering), <see cref="Capture"/> says so, the
/// reader thread tries to open it again every two seconds, and the pictures continue when it can.
/// A camera that stops delivering without saying so is noticed by <see cref="Capture"/> after
/// <see cref="StallTimeout"/>, which aborts the read the reader thread is stuck in.
/// </para>
/// </summary>
internal sealed unsafe class CameraCapturer : ICameraSource
{
    private const uint FirstVideoStream = unchecked((uint)MF_SOURCE_READER_FIRST_VIDEO_STREAM);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long an open camera may go without a picture (counting from when it was opened) before it is opened again.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(5);

    private readonly object _frameLock = new();
    private readonly object _readerLock = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private readonly IntPtr _pixels;
    private readonly IntPtr _latest;

    // The open reader, so that another thread can abort a read that does not return. Guarded by _readerLock.
    private CameraReader? _reader;

    // When the open camera last gave a picture, or was opened (Environment.TickCount64); 0 while closed.
    private long _lastSign;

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
    public CameraCapturer(CameraDevice device, int fps, (int Width, int Height)? maxVideoSize = null, IReadOnlyList<CameraMode>? modes = null)
    {
        Device = device;
        MaxVideoSize = maxVideoSize ?? (int.MaxValue, int.MaxValue);
        if (modes is null)
        {
            using CameraReader reader = CameraReader.Open(device);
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
        using CameraReader reader = CameraReader.Open(device);
        return reader.ListModes();
    }

    public CameraDevice Device { get; }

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

    public string Id => CameraDevices.StreamId;

    public int Number => CameraDevices.StreamNumber;

    public SourceKind Kind => SourceKind.Camera;

    public string Name => Device.Name;

    public int Width { get; }

    public int Height { get; }

    public int SizeInBytes => Width * Height * 4;

    public IntPtr Pixels => _pixels;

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

    public bool Capture(out string? problem)
    {
        long lastSign = Volatile.Read(ref _lastSign);
        if (lastSign != 0 && Environment.TickCount64 - lastSign > StallTimeout.TotalMilliseconds)
        {
            // Open, but silent: the reader thread is stuck in a read that will not return.
            Volatile.Write(ref _lastSign, 0);
            Log.Warn($"{Name} has given no picture for {StallTimeout.TotalSeconds:0} s; opening it again.");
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

    public void SetActive(bool active)
    {
        if (_active == active || _disposed)
        {
            return;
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
        bool stopped = _thread.Join(TimeSpan.FromSeconds(1));
        if (!stopped)
        {
            Abort();
            stopped = Threads.Stop(_thread, TimeSpan.FromSeconds(2), $"leaving {Name} to Windows");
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
        var retry = new Backoff(RetryInterval, RetryInterval);
        try
        {
            while (!_stopping)
            {
                if (!_active)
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
                        _wake.Wait(TimeSpan.FromTicks(Math.Min((retry.DueAt - now).Ticks, TimeSpan.FromMilliseconds(200).Ticks)));
                        _wake.Reset();
                        continue;
                    }

                    try
                    {
                        reader = CameraReader.Open(Device);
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
                    if (reader.Read(this))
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
    /// Copies a picture the source reader delivered into the latest picture; drops it if the
    /// camera is no longer wanted (<see cref="SetActive"/> forgets under the same lock).
    /// </summary>
    private void Store(IMFMediaBuffer* buffer, int defaultStride)
    {
        lock (_frameLock)
        {
            if (!_active)
            {
                return;
            }

            CopyRows(buffer, defaultStride, Width, Height, (byte*)_latest);
            _fresh = true;
        }

        Volatile.Write(ref _lastSign, Environment.TickCount64);
        Interlocked.Increment(ref _framesReceived);
    }

    /// <summary>
    /// Copies a <paramref name="width"/> x <paramref name="height"/> BGRX picture from a camera's
    /// buffer to <paramref name="destination"/>, top row first, rows packed. The rows are read
    /// through IMF2DBuffer where the buffer has it, as it knows which way up they are; otherwise
    /// <paramref name="defaultStride"/> says (negative: the bottom row comes first). Throws, copying
    /// nothing, when the buffer is too short or its rows too narrow for the picture: reading on
    /// would go past its end.
    /// </summary>
    internal static void CopyRows(IMFMediaBuffer* buffer, int defaultStride, int width, int height, byte* destination)
    {
        int rowBytes = width * 4;
        byte* scan0 = null;
        int pitch = 0;
        IMF2DBuffer* buffer2D = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);
        try
        {
            if (buffer2D is not null)
            {
                uint length = 0;
                Mf.Check(buffer2D->GetContiguousLength(&length), "IMF2DBuffer.GetContiguousLength");
                if (length < rowBytes * height)
                {
                    throw new InvalidOperationException($"The camera delivered a picture of {length} bytes where {rowBytes * height} were expected.");
                }

                Mf.Check(buffer2D->Lock2D(&scan0, &pitch), "IMF2DBuffer.Lock2D");
            }
            else
            {
                byte* start = null;
                uint length = 0;
                Mf.Check(buffer->Lock(&start, null, &length), "IMFMediaBuffer.Lock");
                pitch = defaultStride;
                int rows = Math.Abs(pitch) * height;
                if (length < rows)
                {
                    buffer->Unlock();
                    throw new InvalidOperationException($"The camera delivered {length} bytes where {rows} were expected.");
                }

                scan0 = pitch >= 0 ? start : start + (height - 1) * -pitch; // a negative stride: bottom-up rows
            }

            try
            {
                // Rows narrower than the picture would mean reading past each one.
                if (Math.Abs(pitch) < rowBytes)
                {
                    throw new InvalidOperationException($"The camera delivered rows of {Math.Abs(pitch)} bytes where {rowBytes} were expected.");
                }

                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(scan0 + y * pitch, destination + y * rowBytes, rowBytes, rowBytes);
                }
            }
            finally
            {
                if (buffer2D is not null)
                {
                    buffer2D->Unlock2D();
                }
                else
                {
                    buffer->Unlock();
                }
            }
        }
        finally
        {
            Com.Release(buffer2D);
        }
    }

    /// <summary>One opening of the camera: its media source and a source reader on it.</summary>
    private sealed class CameraReader : IDisposable
    {
        private readonly IMFMediaSource* _source;
        private readonly IMFSourceReader* _reader;
        private int _defaultStride;
        private int _width;
        private int _height;

        private CameraReader(IMFMediaSource* source, IMFSourceReader* reader)
        {
            _source = source;
            _reader = reader;
        }

        public static CameraReader Open(CameraDevice device)
        {
            IMFAttributes* attributes = Mf.CreateAttributes(2);
            IMFMediaSource* source = null;
            try
            {
                Mf.Set(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
                Mf.Set(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, device.Id);
                Mf.Check(MFCreateDeviceSource(attributes, &source), "MFCreateDeviceSource");

                IMFAttributes* readerAttributes = Mf.CreateAttributes(1);
                try
                {
                    // Lets the reader decode MJPG and convert the camera's YUV to RGB32, at any size.
                    Mf.Set(readerAttributes, MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
                    IMFSourceReader* reader = null;
                    Mf.Check(MFCreateSourceReaderFromMediaSource(source, readerAttributes, &reader), "MFCreateSourceReaderFromMediaSource");
                    return new CameraReader(source, reader);
                }
                finally
                {
                    Com.Release(readerAttributes);
                }
            }
            catch
            {
                if (source is not null)
                {
                    source->Shutdown();
                    Com.Release(source);
                }

                throw;
            }
            finally
            {
                Com.Release(attributes);
            }
        }

        public IReadOnlyList<CameraMode> ListModes()
        {
            var modes = new List<CameraMode>();
            for (uint index = 0; ; index++)
            {
                IMFMediaType* type = null;
                if (_reader->GetNativeMediaType(FirstVideoStream, index, &type).FAILED || type is null)
                {
                    break; // MF_E_NO_MORE_TYPES
                }

                try
                {
                    if (Describe(type) is { } mode && !modes.Contains(mode))
                    {
                        modes.Add(mode);
                    }
                }
                finally
                {
                    Com.Release(type);
                }
            }

            return modes;
        }

        /// <summary>Sets the camera to <paramref name="mode"/> and the reader to deliver RGB32 of the given size.</summary>
        public void Start(CameraMode mode, int width, int height)
        {
            // The camera's own mode first; if it no longer offers it, the reader picks one and scales.
            for (uint index = 0; ; index++)
            {
                IMFMediaType* native = null;
                if (_reader->GetNativeMediaType(FirstVideoStream, index, &native).FAILED || native is null)
                {
                    break;
                }

                try
                {
                    if (Describe(native) == mode)
                    {
                        Mf.Check(_reader->SetCurrentMediaType(FirstVideoStream, null, native), "Setting the camera's mode");
                        break;
                    }
                }
                finally
                {
                    Com.Release(native);
                }
            }

            IMFMediaType* rgb = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_RGB32, width, height, Math.Max(1, (int)Math.Round(mode.Fps)));
            try
            {
                Mf.Check(_reader->SetCurrentMediaType(FirstVideoStream, null, rgb), "Asking the camera for RGB32 pictures");
            }
            finally
            {
                Com.Release(rgb);
            }

            _width = width;
            _height = height;
            ReadFormat();
        }

        /// <summary>
        /// Reads the format the reader delivers, which must be RGB32 at the size asked for: Store
        /// copies pictures of that size. Also learns its row stride.
        /// </summary>
        private void ReadFormat()
        {
            IMFMediaType* current = null;
            Mf.Check(_reader->GetCurrentMediaType(FirstVideoStream, &current), "Reading the camera's picture format");
            try
            {
                Mf.Check(Mf.GetGuid(current, MF_MT_SUBTYPE, out Guid subtype), "Reading the camera's picture type");
                Mf.Check(Mf.GetSize(current, MF_MT_FRAME_SIZE, out int width, out int height), "Reading the camera's picture size");
                if (subtype != MFVideoFormat.MFVideoFormat_RGB32 || width != _width || height != _height)
                {
                    throw new InvalidOperationException($"the camera's pictures changed to {width}x{height}");
                }

                _defaultStride = Mf.GetUInt32(current, MF_MT_DEFAULT_STRIDE, out uint stride).FAILED ? width * 4 : (int)stride;
            }
            finally
            {
                Com.Release(current);
            }
        }

        /// <summary>Waits for the camera's next picture and stores it. False when the reader had none to give (a gap in the stream).</summary>
        public bool Read(CameraCapturer capturer)
        {
            uint flags = 0;
            IMFSample* sample = null;
            Mf.Check(_reader->ReadSample(FirstVideoStream, 0, null, &flags, null, &sample), "Reading from the camera");
            try
            {
                if ((flags & (uint)(MF_SOURCE_READERF_ERROR | MF_SOURCE_READERF_ENDOFSTREAM)) != 0)
                {
                    throw new InvalidOperationException("the camera ended its stream");
                }

                if ((flags & (uint)(MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED | MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)) != 0)
                {
                    // The reader converts whatever the camera now sends; what matters is that its
                    // pictures still have the size and layout Store expects. If not, this throws,
                    // and the camera is opened again in its mode.
                    ReadFormat();
                }

                if (sample is null)
                {
                    return false;
                }

                IMFMediaBuffer* buffer = null;
                Mf.Check(sample->ConvertToContiguousBuffer(&buffer), "IMFSample.ConvertToContiguousBuffer");
                try
                {
                    capturer.Store(buffer, _defaultStride);
                }
                finally
                {
                    Com.Release(buffer);
                }

                return true;
            }
            finally
            {
                Com.Release(sample);
            }
        }

        /// <summary>Shuts the camera's source down, from another thread: a read blocked in it returns with an error.</summary>
        public void Abort() => _source->Shutdown();

        public void Dispose()
        {
            Com.Release(_reader);
            _source->Shutdown(); // lets go of the camera
            Com.Release(_source);
        }

        private static CameraMode? Describe(IMFMediaType* type)
        {
            if (Mf.GetGuid(type, MF_MT_SUBTYPE, out Guid subtype).FAILED
                || Mf.GetSize(type, MF_MT_FRAME_SIZE, out int width, out int height).FAILED
                || Mf.GetRatio(type, MF_MT_FRAME_RATE, out int numerator, out int denominator).FAILED
                || width < VideoSize.MinSide || height < VideoSize.MinSide || numerator <= 0 || denominator <= 0)
            {
                return null;
            }

            return new CameraMode(subtype, width, height, Math.Round(numerator / (double)denominator, 2));
        }
    }
}
