using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MF_SOURCE_READER_FLAG;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>Copies a picture from the camera into <paramref name="destination"/>: top-down BGRX, of the size the reader was started at, rows packed.</summary>
internal unsafe delegate void CameraPicture(byte* destination);

/// <summary>How soon <see cref="CameraCapturer"/> opens a camera again, and closes one nobody wants.</summary>
/// <param name="Retry">After the camera could not be opened, or stopped with an error.</param>
/// <param name="Stall">How long an open camera may go without a picture (counting from when it was opened) before it is opened again.</param>
/// <param name="KeepOpen">How long a camera nobody wants pictures of for now (<see cref="CameraCapturer.SetIdle"/>) stays open, in case it is wanted again; zero closes it at once.</param>
internal sealed record CameraTimings(TimeSpan Retry, TimeSpan Stall, TimeSpan KeepOpen = default)
{
    /// <summary>
    /// Opened again two seconds after a failure; reopened after five seconds without a picture; kept
    /// open three seconds after it is last wanted: a viewer's window moving it to a pop-out and back
    /// leaves it unwanted for well under a second.
    /// </summary>
    public static CameraTimings Default { get; } = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3));
}

/// <summary>One opening of a camera, as <see cref="CameraCapturer"/> reads it: disposing it lets go of the camera.</summary>
internal interface ICameraReader : IDisposable
{
    /// <summary>The modes the camera offers.</summary>
    IReadOnlyList<CameraMode> ListModes();

    /// <summary>Sets the camera to <paramref name="mode"/>, delivering pictures of <paramref name="width"/> by <paramref name="height"/>.</summary>
    void Start(CameraMode mode, int width, int height);

    /// <summary>
    /// Waits for the camera's next picture and hands it to <paramref name="store"/>, on this thread.
    /// False when there was none to give (a gap in the stream); throws when the camera stopped.
    /// </summary>
    bool Read(Action<CameraPicture> store);

    /// <summary>From another thread: makes a read blocked in the camera return, with an error.</summary>
    void Abort();
}

/// <summary>
/// One opening of a camera: its media source, and a Media Foundation source reader on it, which
/// decodes MJPG and converts NV12 or YUY2 to RGB32.
/// </summary>
internal sealed unsafe class CameraReader : ICameraReader
{
    private const uint FirstVideoStream = unchecked((uint)MF_SOURCE_READER_FIRST_VIDEO_STREAM);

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

    /// <summary>Opens the camera; throws if it cannot be (unplugged, or another program has it to itself).</summary>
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

    /// <summary>The modes the camera offers natively, each once, leaving out those smaller than <see cref="VideoSize.MinSide"/> or without a frame rate.</summary>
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
    /// Reads the format the reader delivers, which must be RGB32 at the size asked for: the
    /// pictures handed on are of that size. Also learns its row stride.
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

    /// <inheritdoc/>
    public bool Read(Action<CameraPicture> store)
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
                // pictures still have the size and layout asked for. If not, this throws, and
                // the camera is opened again in its mode.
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
                IMFMediaBuffer* picture = buffer; // buffer's address was taken above, so a lambda cannot use it
                int stride = _defaultStride, width = _width, height = _height;
                store(destination => CopyRows(picture, stride, width, height, destination));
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

    /// <inheritdoc/>
    public void Abort() => _source->Shutdown();

    /// <summary>Releases the reader and shuts the camera's source down, which lets go of the camera (its light goes off).</summary>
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
}
