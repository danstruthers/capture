using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// Decodes H.264 access units (Annex B, as encoders hand them on) with the Microsoft H.264 decoder,
/// so that a test can look at what a stream shows: the luma of the last picture decoded.
/// </summary>
internal sealed unsafe class TestDecoder : IDisposable
{
    private readonly IMFTransform* _decoder;
    private bool _providesSamples;
    private int _bufferSize;
    private int _stride;
    private int _paddedHeight;
    private byte[] _picture = [];

    public TestDecoder()
    {
        _decoder = Mf.CreateTransform(CLSID.CLSID_MSH264DecoderMFT, "H.264 decoder");
        IMFAttributes* attributes = null;
        if (_decoder->GetAttributes(&attributes).SUCCEEDED && attributes is not null)
        {
            Mf.SetUInt32(attributes, MF_LOW_LATENCY, 1); // each picture out as soon as it is in
            Com.Release(attributes);
        }

        IMFMediaType* input = Mf.CreateMediaType();
        try
        {
            Mf.Set(input, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            Mf.Set(input, MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_H264);
            Mf.Check(_decoder->SetInputType(0, input, 0), "Decoder SetInputType");
        }
        finally
        {
            Com.Release(input);
        }

        UseNv12Output();
        Mf.StartStreaming(_decoder, "Decoder");
    }

    /// <summary>The size of the pictures decoded so far, as the stream says.</summary>
    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Pictures decoded.</summary>
    public int Pictures { get; private set; }

    /// <summary>The luma (0-255) at a point of the last picture decoded.</summary>
    public int Luma(int x, int y) => _picture[(y * _stride) + x];

    /// <summary>The average luma of a rectangle of the last picture decoded.</summary>
    public double AverageLuma(int left, int top, int width, int height)
    {
        long sum = 0;
        for (int y = top; y < top + height; y++)
        {
            for (int x = left; x < left + width; x++)
            {
                sum += Luma(x, y);
            }
        }

        return sum / (double)(width * height);
    }

    /// <summary>Decodes one access unit; returns whether a picture came out.</summary>
    public bool Decode(EncodedVideoFrame frame)
    {
        IMFSample* sample = Mf.CreateSample(frame.Data, frame.Timestamp, frame.Duration);
        try
        {
            Mf.Check(_decoder->ProcessInput(0, sample, 0), "Decoder ProcessInput");
        }
        finally
        {
            Com.Release(sample);
        }

        bool decoded = false;
        while (true)
        {
            IMFSample* own = _providesSamples ? null : Mf.CreateOutputSample(_bufferSize);
            try
            {
                HRESULT hr = Mf.ProcessOutput(_decoder, own, out IMFSample* provided);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    return decoded;
                }

                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    UseNv12Output(); // a new size
                    continue;
                }

                Mf.Check(hr, "Decoder ProcessOutput");
                IMFSample* output = own is not null ? own : provided;
                _picture = Mf.Read(output, (data, length) => new ReadOnlySpan<byte>(data, Math.Min(length, _stride * _paddedHeight)).ToArray());
                Com.Release(provided);
                Pictures++;
                decoded = true;
            }
            finally
            {
                Com.Release(own);
            }
        }
    }

    public void Dispose()
    {
        _decoder->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        Com.Release(_decoder);
    }

    private void UseNv12Output()
    {
        for (uint index = 0; ; index++)
        {
            IMFMediaType* type = null;
            HRESULT hr = _decoder->GetOutputAvailableType(0, index, &type);
            if (hr.FAILED)
            {
                return; // no input yet to know the size from: asked again at the stream change
            }

            try
            {
                if (Mf.GetGuid(type, MF_MT_SUBTYPE, out Guid subtype).SUCCEEDED && subtype == MFVideoFormat.MFVideoFormat_NV12)
                {
                    Mf.Check(_decoder->SetOutputType(0, type, 0), "Decoder SetOutputType(NV12)");
                    Mf.GetSize(type, MF_MT_FRAME_SIZE, out int width, out int height);
                    _stride = Mf.GetUInt32(type, MF_MT_DEFAULT_STRIDE, out uint stride).SUCCEEDED ? (int)stride : width;
                    _paddedHeight = height;
                    (Width, Height) = (width, height);
                    if (Mf.GetBlob(type, MF_MT_MINIMUM_DISPLAY_APERTURE) is { Length: >= 16 } aperture)
                    {
                        // An MFVideoArea: the offset (two fixed-point numbers), then the size it shows.
                        (Width, Height) = (BitConverter.ToInt32(aperture, 8), BitConverter.ToInt32(aperture, 12));
                    }

                    MFT_OUTPUT_STREAM_INFO info = default;
                    Mf.Check(_decoder->GetOutputStreamInfo(0, &info), "Decoder GetOutputStreamInfo");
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
