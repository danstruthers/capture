using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// Decodes H.264 access units (Annex B, as a browser's camera or a phone sends them, put together
/// from their RTP packets) with the Microsoft H.264 decoder, into BGRA pictures
/// (<see cref="YuvToBgra"/>), each as soon as its frame is in (MF_LOW_LATENCY). The size can
/// change from one key frame to the next. A frame the decoder refuses throws
/// <see cref="InvalidDataException"/>. Not thread-safe: one caller's frames come one at a time.
/// Media Foundation has to have been started (<see cref="Mf.Startup"/>).
/// </summary>
internal sealed unsafe class H264Decoder : IDisposable
{
    private IMFTransform* _decoder;
    private bool _providesSamples;
    private int _bufferSize;
    private int _stride;
    private int _paddedHeight;
    private int _width;
    private int _height;
    private long _time;

    /// <summary>Starts the decoder. Throws <see cref="InvalidOperationException"/> if Windows has none.</summary>
    public H264Decoder()
    {
        _decoder = Mf.CreateTransform(CLSID.CLSID_MSH264DecoderMFT, "H.264 decoder");
        try
        {
            IMFAttributes* attributes = null;
            if (_decoder->GetAttributes(&attributes).SUCCEEDED && attributes is not null)
            {
                Mf.SetUInt32(attributes, MF_LOW_LATENCY, 1);
                Com.Release(attributes);
            }

            IMFMediaType* input = Mf.CreateMediaType();
            try
            {
                Mf.Set(input, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                Mf.Set(input, MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_H264);
                Mf.Check(_decoder->SetInputType(0, input, 0), "H.264 decoder SetInputType");
            }
            finally
            {
                Com.Release(input);
            }

            UseNv12Output();
            Mf.StartStreaming(_decoder, "H.264 decoder");
        }
        catch
        {
            Com.Release(_decoder);
            _decoder = null;
            throw;
        }
    }

    /// <summary>The last picture the access unit made; null if it made none yet (the decoder waits for a key frame).</summary>
    public DecodedPicture? Decode(ReadOnlySpan<byte> frame)
    {
        ObjectDisposedException.ThrowIf(_decoder is null, this);
        if (frame.IsEmpty)
        {
            throw new InvalidDataException("An empty H.264 frame.");
        }

        const long duration = 333_333; // a frame's length means nothing to the decoder, but each wants one
        IMFSample* sample = Mf.CreateSample(frame, _time, duration);
        _time += duration;
        try
        {
            HRESULT hr = _decoder->ProcessInput(0, sample, 0);
            if (hr.FAILED)
            {
                throw new InvalidDataException($"The H.264 decoder refused a frame (0x{hr.Value:X8}).");
            }
        }
        finally
        {
            Com.Release(sample);
        }

        DecodedPicture? picture = null;
        while (true)
        {
            IMFSample* own = _providesSamples ? null : Mf.CreateOutputSample(_bufferSize);
            try
            {
                HRESULT hr = Mf.ProcessOutput(_decoder, own, out IMFSample* provided);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    return picture;
                }

                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    UseNv12Output(); // a new size
                    continue;
                }

                if (hr.FAILED)
                {
                    throw new InvalidDataException($"The H.264 decoder could not decode a frame (0x{hr.Value:X8}).");
                }

                IMFSample* output = own is not null ? own : provided;
                picture = Mf.Read(output, ToBgra);
                Com.Release(provided);
            }
            finally
            {
                Com.Release(own);
            }
        }
    }

    public void Dispose()
    {
        if (_decoder is not null)
        {
            _decoder->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            Com.Release(_decoder);
            _decoder = null;
        }
    }

    private DecodedPicture ToBgra(byte* data, int length)
    {
        if (_width <= 0 || _height <= 0 || length < (_stride * _paddedHeight) + (_stride * ((_height + 1) / 2)))
        {
            throw new InvalidDataException($"The H.264 decoder gave {length} bytes for a {_width}x{_height} picture.");
        }

        byte[] bgra = new byte[_width * _height * 4];
        YuvToBgra.FromNv12(data, _stride, data + (_stride * _paddedHeight), _stride, _width, _height, bgra);
        return new DecodedPicture(_width, _height, bgra);
    }

    /// <summary>Takes NV12 out, once the decoder knows the size (from the first key frame, and again whenever it changes).</summary>
    private void UseNv12Output()
    {
        for (uint index = 0; ; index++)
        {
            IMFMediaType* type = null;
            if (_decoder->GetOutputAvailableType(0, index, &type).FAILED)
            {
                return; // no input yet to know the size from: asked again at the stream change
            }

            try
            {
                if (Mf.GetGuid(type, MF_MT_SUBTYPE, out Guid subtype).SUCCEEDED && subtype == MFVideoFormat.MFVideoFormat_NV12)
                {
                    Mf.Check(_decoder->SetOutputType(0, type, 0), "H.264 decoder SetOutputType(NV12)");
                    Mf.GetSize(type, MF_MT_FRAME_SIZE, out int width, out int height);
                    _stride = Mf.GetUInt32(type, MF_MT_DEFAULT_STRIDE, out uint stride).SUCCEEDED ? (int)stride : width;
                    _paddedHeight = height;
                    (_width, _height) = (width, height);
                    if (Mf.GetBlob(type, MF_MT_MINIMUM_DISPLAY_APERTURE) is { Length: >= 16 } aperture)
                    {
                        // An MFVideoArea: the offset (two fixed-point numbers), then the size it shows.
                        (_width, _height) = (BitConverter.ToInt32(aperture, 8), BitConverter.ToInt32(aperture, 12));
                    }

                    MFT_OUTPUT_STREAM_INFO info = default;
                    Mf.Check(_decoder->GetOutputStreamInfo(0, &info), "H.264 decoder GetOutputStreamInfo");
                    _providesSamples = (info.dwFlags & (uint)(_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                    _bufferSize = Math.Max((int)info.cbSize, _stride * height * 3 / 2);
                    return;
                }
            }
            finally
            {
                Com.Release(type);
            }
        }
    }
}
