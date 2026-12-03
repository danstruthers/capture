using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;

namespace Capture.Video;

/// <summary>
/// Converts captured BGRX frames to another format and/or size with the Media Foundation Video
/// Processor MFT: to NV12 for the H.264 encoder, or to a smaller BGRX picture for JPEG encoding.
/// </summary>
internal sealed unsafe class VideoConverter : IDisposable
{
    // Frame-rate conversion is off (one frame out for each frame in), so the frame rate the media
    // types carry is only nominal: the frames keep the times and durations they are given.
    private const int NominalFps = 30;

    private readonly IMFTransform* _processor;
    private readonly int _outputBufferSize;
    private bool _disposed;

    /// <param name="outputSubtype"><see cref="MFVideoFormat.MFVideoFormat_NV12"/> or <see cref="MFVideoFormat.MFVideoFormat_RGB32"/>.</param>
    /// <param name="bt709">For NV12: BT.709 colours rather than BT.601.</param>
    private VideoConverter(int inputWidth, int inputHeight, int outputWidth, int outputHeight, Guid outputSubtype, bool bt709)
    {
        bool rgbOutput = outputSubtype == MFVideoFormat.MFVideoFormat_RGB32;
        _processor = Mf.CreateTransform(CLSID.CLSID_VideoProcessorMFT, "video processor");

        try
        {
            IMFAttributes* attributes = null;
            if (_processor->GetAttributes(&attributes).SUCCEEDED && attributes is not null)
            {
                try
                {
                    Mf.Check(Mf.SetUInt32(attributes, MF_XVP_DISABLE_FRC, 1), "Set MF_XVP_DISABLE_FRC");
                }
                finally
                {
                    Com.Release(attributes);
                }
            }

            IMFMediaType* inputType = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_RGB32, inputWidth, inputHeight, NominalFps);
            try
            {
                // A positive stride tells the processor the rows are top-down, as the capturer produces them.
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_DEFAULT_STRIDE, (uint)(inputWidth * 4)), "Set MF_MT_DEFAULT_STRIDE");
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_ALL_SAMPLES_INDEPENDENT, 1), "Set MF_MT_ALL_SAMPLES_INDEPENDENT");
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_FIXED_SIZE_SAMPLES, 1), "Set MF_MT_FIXED_SIZE_SAMPLES");
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_SAMPLE_SIZE, (uint)(inputWidth * inputHeight * 4)), "Set MF_MT_SAMPLE_SIZE");
                Mf.Check(_processor->SetInputType(0, inputType, 0), "Video processor SetInputType(RGB32)");
            }
            finally
            {
                Com.Release(inputType);
            }

            IMFMediaType* outputType = Mf.CreateVideoType(outputSubtype, outputWidth, outputHeight, NominalFps);
            try
            {
                if (rgbOutput)
                {
                    Mf.Check(Mf.SetUInt32(outputType, MF_MT_DEFAULT_STRIDE, (uint)(outputWidth * 4)), "Set MF_MT_DEFAULT_STRIDE");
                }
                else
                {
                    Mf.SetYuvColorInfo(outputType, bt709);
                }

                Mf.Check(_processor->SetOutputType(0, outputType, 0), "Video processor SetOutputType");
            }
            finally
            {
                Com.Release(outputType);
            }

            MFT_OUTPUT_STREAM_INFO info = default;
            Mf.Check(_processor->GetOutputStreamInfo(0, &info), "Video processor GetOutputStreamInfo");
            int minimumSize = rgbOutput ? outputWidth * outputHeight * 4 : outputWidth * outputHeight * 3 / 2;
            _outputBufferSize = Math.Max((int)info.cbSize, minimumSize);

            Mf.Check(_processor->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "Video processor begin streaming");
            Mf.Check(_processor->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "Video processor start of stream");
        }
        catch
        {
            Com.Release(_processor);
            throw;
        }
    }

    /// <summary>To NV12 of the given size, for the H.264 encoder.</summary>
    /// <param name="bt709">BT.709 colours rather than BT.601; it has to match what the encoder is told.</param>
    public static VideoConverter ToNv12(int inputWidth, int inputHeight, int outputWidth, int outputHeight, bool bt709) =>
        new(inputWidth, inputHeight, outputWidth, outputHeight, MFVideoFormat.MFVideoFormat_NV12, bt709);

    /// <summary>To a BGRX picture of another size, for JPEG encoding.</summary>
    public static VideoConverter Scaler(int inputWidth, int inputHeight, int outputWidth, int outputHeight) =>
        new(inputWidth, inputHeight, outputWidth, outputHeight, MFVideoFormat.MFVideoFormat_RGB32, bt709: false);

    /// <summary>Converts one frame. The caller keeps ownership of <paramref name="input"/> and owns the returned sample.</summary>
    public IMFSample* Convert(IMFSample* input, long timestamp, long duration)
    {
        Mf.Check(_processor->ProcessInput(0, input, 0), "Video processor ProcessInput");

        IMFMediaBuffer* buffer = Mf.CreateBuffer(_outputBufferSize);
        IMFSample* output;
        try
        {
            output = Mf.CreateSample(buffer);
        }
        finally
        {
            Com.Release(buffer);
        }

        try
        {
            Mf.Check(Mf.ProcessOutput(_processor, output, out _), "Video processor ProcessOutput");
            output->SetSampleTime(timestamp);
            output->SetSampleDuration(duration);
            return output;
        }
        catch
        {
            Com.Release(output);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _processor->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        _processor->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        Com.Release(_processor);
    }
}
