using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// Encodes the 48 kHz mono 16-bit PCM of the mix (<see cref="PcmFormat"/>) to AAC-LC with the
/// Microsoft AAC encoder MFT: raw AAC frames of <see cref="SamplesPerFrame"/> samples each, as an
/// MP4 file stores them (no ADTS headers).
/// <para>Not thread-safe: one caller at a time.</para>
/// </summary>
internal sealed unsafe class AacEncoder : IDisposable
{
    /// <summary>Samples in each AAC frame.</summary>
    public const int SamplesPerFrame = 1024;

    /// <summary>96 kbit/s, the lowest rate the Microsoft AAC encoder offers.</summary>
    public const int BytesPerSecond = 12000;

    private const int ProfileLevel = 0x29; // AAC-LC

    private static readonly Guid AacEncoderClsid = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");

    private readonly IMFTransform* _transform;
    private readonly int _outputSize;
    private long _inputSamples;
    private bool _disposed;

    public AacEncoder()
    {
        _transform = Mf.CreateTransform(AacEncoderClsid, "AAC encoder");
        IMFMediaType* aac = null;
        IMFMediaType* pcm = null;
        try
        {
            // The Microsoft AAC encoder wants its output type before its input type.
            aac = CreateOutputType();
            Mf.Check(_transform->SetOutputType(0, aac, 0), "AAC encoder SetOutputType");

            pcm = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);
            Mf.Check(_transform->SetInputType(0, pcm, 0), "AAC encoder SetInputType");

            MFT_OUTPUT_STREAM_INFO info = default;
            Mf.Check(_transform->GetOutputStreamInfo(0, &info), "AAC encoder GetOutputStreamInfo");
            _outputSize = (int)Math.Max(info.cbSize, 8192);

            Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "AAC encoder begin streaming");
            Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "AAC encoder start of stream");
        }
        catch
        {
            Com.Release(_transform);
            throw;
        }
        finally
        {
            Com.Release(aac);
            Com.Release(pcm);
        }
    }

    /// <summary>
    /// The AudioSpecificConfig of the stream, which an MP4 file's audio track carries: AAC-LC,
    /// 48 kHz, one channel.
    /// </summary>
    public static byte[] AudioSpecificConfig { get; } = BuildAudioSpecificConfig();

    /// <summary>
    /// The AAC this encoder makes, as a media type: AAC-LC at <see cref="BytesPerSecond"/>, raw
    /// frames, the rate and channels of <see cref="PcmFormat"/>. Media Foundation's MP4 writer
    /// (<see cref="Output.Mp4FileWriter"/>) is given the same type for its audio stream.
    /// </summary>
    public static IMFMediaType* CreateOutputType()
    {
        IMFMediaType* aac = Mf.CreateMediaType();
        try
        {
            Mf.Check(Mf.SetGuid(aac, MF_MT_MAJOR_TYPE, MFMediaType_Audio), "Set MF_MT_MAJOR_TYPE");
            Mf.Check(Mf.SetGuid(aac, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_AAC), "Set MF_MT_SUBTYPE");
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AUDIO_BITS_PER_SAMPLE, 16), "Set MF_MT_AUDIO_BITS_PER_SAMPLE");
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AUDIO_SAMPLES_PER_SECOND, PcmFormat.SampleRate), "Set MF_MT_AUDIO_SAMPLES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AUDIO_NUM_CHANNELS, PcmFormat.Channels), "Set MF_MT_AUDIO_NUM_CHANNELS");
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, BytesPerSecond), "Set MF_MT_AUDIO_AVG_BYTES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AAC_PAYLOAD_TYPE, 0), "Set MF_MT_AAC_PAYLOAD_TYPE"); // raw frames
            Mf.Check(Mf.SetUInt32(aac, MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, ProfileLevel), "Set MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION");
            return aac;
        }
        catch
        {
            Com.Release(aac);
            throw;
        }
    }

    /// <summary>Encodes a block of PCM; each AAC frame that is ready is passed to <paramref name="frame"/>.</summary>
    public void Encode(ReadOnlySpan<byte> pcm, Action<byte[]> frame)
    {
        int samples = pcm.Length / PcmFormat.BytesPerSample;
        long time = PcmFormat.SampleToTime(_inputSamples);
        long duration = PcmFormat.SampleToTime(samples);
        _inputSamples += samples;

        IMFSample* input = Mf.CreateSample(pcm, time, duration);
        try
        {
            Mf.Check(_transform->ProcessInput(0, input, 0), "AAC encoder ProcessInput");
        }
        finally
        {
            Com.Release(input);
        }

        Collect(frame);
    }

    /// <summary>Encodes what the encoder still holds (the last part frame, padded with silence) and passes it on.</summary>
    public void Drain(Action<byte[]> frame)
    {
        Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0), "AAC encoder end of stream");
        Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0), "AAC encoder drain");
        Collect(frame);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        Com.Release(_transform);
    }

    /// <summary>AAC-LC (object type 2), 48 kHz (sampling index 3), one channel: 00010 0011 0001 000.</summary>
    private static byte[] BuildAudioSpecificConfig()
    {
        const int objectType = 2;
        const int channels = PcmFormat.Channels;

        // The MPEG-4 sampling frequency index of the mix's rate, of the two the AAC encoder takes.
        int frequencyIndex = PcmFormat.SampleRate switch
        {
            48000 => 3,
            44100 => 4,
            _ => throw new NotSupportedException($"AAC at {PcmFormat.SampleRate} Hz"),
        };
        int bits = (objectType << 11) | (frequencyIndex << 7) | (channels << 3);
        return [(byte)(bits >> 8), (byte)bits];
    }

    private void Collect(Action<byte[]> frame)
    {
        while (true)
        {
            IMFMediaBuffer* buffer = Mf.CreateBuffer(_outputSize);
            IMFSample* output = Mf.CreateSample(buffer);
            Com.Release(buffer);
            try
            {
                HRESULT hr = Mf.ProcessOutput(_transform, output, out _);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    return;
                }

                Mf.Check(hr, "AAC encoder ProcessOutput");
                IMFMediaBuffer* contiguous = null;
                Mf.Check(output->ConvertToContiguousBuffer(&contiguous), "AAC encoder output buffer");
                try
                {
                    byte* pointer = null;
                    uint length = 0;
                    Mf.Check(contiguous->Lock(&pointer, null, &length), "IMFMediaBuffer.Lock");
                    try
                    {
                        if (length > 0)
                        {
                            frame(new ReadOnlySpan<byte>(pointer, (int)length).ToArray());
                        }
                    }
                    finally
                    {
                        contiguous->Unlock();
                    }
                }
                finally
                {
                    Com.Release(contiguous);
                }
            }
            finally
            {
                Com.Release(output);
            }
        }
    }
}
