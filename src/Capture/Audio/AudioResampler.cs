using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;

namespace Capture.Audio;

/// <summary>Takes converted audio, in the output format the resampler was given; the span is valid only during the call.</summary>
internal delegate void PcmHandler(ReadOnlySpan<byte> pcm);

/// <summary>
/// Converts uncompressed audio between sample rates, channel counts and sample formats with the
/// Media Foundation audio resampler MFT.
/// </summary>
internal sealed unsafe class AudioResampler : IDisposable
{
    private readonly IMFTransform* _transform;
    private readonly IMFMediaBuffer* _outputBuffer;
    private readonly int _inputBytesPerSecond;
    private long _inputBytes;
    private bool _disposed;

    /// <summary>The media types are read during construction and remain owned by the caller.</summary>
    public AudioResampler(IMFMediaType* inputType, IMFMediaType* outputType)
    {
        _transform = Mf.CreateTransform(CLSID.CLSID_AudioResamplerMediaObject, "audio resampler");
        try
        {
            Mf.Check(_transform->SetInputType(0, inputType, 0), "Resampler SetInputType");
            Mf.Check(_transform->SetOutputType(0, outputType, 0), "Resampler SetOutputType");

            Mf.Check(Mf.GetUInt32(inputType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, out uint inputBytesPerSecond), "Read input byte rate");
            Mf.Check(Mf.GetUInt32(outputType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, out uint outputBytesPerSecond), "Read output byte rate");
            Mf.Check(Mf.GetUInt32(outputType, MF_MT_AUDIO_BLOCK_ALIGNMENT, out uint blockAlign), "Read output block alignment");
            _inputBytesPerSecond = (int)inputBytesPerSecond;

            // Room for a quarter of a second per call; ProcessOutput is simply called again if there is more.
            int size = (int)Math.Max(blockAlign, outputBytesPerSecond / 4 / blockAlign * blockAlign);
            _outputBuffer = Mf.CreateBuffer(size);

            Mf.StartStreaming(_transform, "Resampler");
        }
        catch
        {
            Com.Release(_outputBuffer);
            Com.Release(_transform);
            throw;
        }
    }

    /// <summary>Resamples one input sample; converted audio is passed to <paramref name="handler"/> as it is produced.</summary>
    public void Process(IMFSample* input, PcmHandler handler)
    {
        Mf.Check(_transform->ProcessInput(0, input, 0), "Resampler ProcessInput");

        while (true)
        {
            Mf.Check(_outputBuffer->SetCurrentLength(0), "Reset resampler output buffer");
            IMFSample* output = Mf.CreateSample(_outputBuffer);
            try
            {
                HRESULT hr = Mf.ProcessOutput(_transform, output, out _);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    return;
                }

                Mf.Check(hr, "Resampler ProcessOutput");

                byte* pointer = null;
                uint length = 0;
                Mf.Check(_outputBuffer->Lock(&pointer, null, &length), "IMFMediaBuffer.Lock");
                try
                {
                    if (length == 0)
                    {
                        return;
                    }

                    handler(new ReadOnlySpan<byte>(pointer, (int)length));
                }
                finally
                {
                    _outputBuffer->Unlock();
                }
            }
            finally
            {
                Com.Release(output);
            }
        }
    }

    /// <summary>Resamples a block of raw audio in the input format.</summary>
    public void Process(ReadOnlySpan<byte> input, PcmHandler handler)
    {
        long time = _inputBytes * MediaClock.TicksPerSecond / _inputBytesPerSecond;
        long duration = (long)input.Length * MediaClock.TicksPerSecond / _inputBytesPerSecond;
        _inputBytes += input.Length;

        IMFSample* sample = Mf.CreateSample(input, time, duration);
        try
        {
            Process(sample, handler);
        }
        finally
        {
            Com.Release(sample);
        }
    }

    /// <summary>Ends streaming and releases the resampler and its buffer; what it still holds is dropped.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        Com.Release(_outputBuffer);
        Com.Release(_transform);
    }
}
