using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// Encodes the 48 kHz 16-bit PCM of a recording (<see cref="PcmFormat"/>: the mono mix, or two
/// channels when the recordings are split) to AAC-LC with the Microsoft AAC encoder MFT: raw AAC
/// frames of <see cref="SamplesPerFrame"/> samples each, as an MP4 file stores them (no ADTS headers).
/// <para>Not thread-safe: one caller at a time.</para>
/// </summary>
internal sealed unsafe class AacEncoder : IDisposable
{
    /// <summary>Samples in each AAC frame (of each channel).</summary>
    public const int SamplesPerFrame = 1024;

    private const int ProfileLevel = 0x29; // AAC-LC

    // The least room given each encoded frame, in bytes, should the encoder ask for less (or say 0): an
    // AAC-LC frame takes at most 768 bytes a channel.
    private const uint MinOutputBytes = 8192;

    private static readonly Guid AacEncoderClsid = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");

    private readonly IMFTransform* _transform;
    private readonly int _channels;
    private readonly int _outputSize;
    private long _inputSamples;
    private bool _disposed;

    /// <summary>Creates and sets up the Microsoft AAC encoder; throws an <see cref="MfException"/> if Windows does not have it, or it refuses the format.</summary>
    /// <param name="channels">The PCM's channels, 1 or 2; the AAC has as many.</param>
    public AacEncoder(int channels)
    {
        CheckChannels(channels);
        _channels = channels;
        _transform = Mf.CreateTransform(AacEncoderClsid, "AAC encoder");
        IMFMediaType* aac = null;
        IMFMediaType* pcm = null;
        try
        {
            // The Microsoft AAC encoder wants its output type before its input type.
            aac = CreateOutputType(channels);
            Mf.Check(_transform->SetOutputType(0, aac, 0), "AAC encoder SetOutputType");

            pcm = Mf.CreatePcmType(PcmFormat.SampleRate, channels);
            Mf.Check(_transform->SetInputType(0, pcm, 0), "AAC encoder SetInputType");

            MFT_OUTPUT_STREAM_INFO info = default;
            Mf.Check(_transform->GetOutputStreamInfo(0, &info), "AAC encoder GetOutputStreamInfo");
            _outputSize = (int)Math.Max(info.cbSize, MinOutputBytes);

            Mf.StartStreaming(_transform, "AAC encoder");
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
    /// The bit rate for this many channels, in bytes a second: 96 kbit/s for mono, the lowest rate
    /// the Microsoft AAC encoder offers, and 192 kbit/s, as much again for each channel, for two.
    /// The encoder takes only 12000, 16000, 20000 and 24000.
    /// </summary>
    public static int BytesPerSecond(int channels)
    {
        CheckChannels(channels);
        return channels == 1 ? 12000 : 24000;
    }

    /// <summary>
    /// The AudioSpecificConfig of a stream of this many channels, which an MP4 file's audio track
    /// carries: AAC-LC, 48 kHz, and the channel configuration (1 is mono, 2 is left and right).
    /// </summary>
    public static byte[] AudioSpecificConfig(int channels)
    {
        CheckChannels(channels);
        const int objectType = 2;

        // The MPEG-4 sampling frequency index of the mix's rate, of the two the AAC encoder takes.
        int frequencyIndex = PcmFormat.SampleRate switch
        {
            48000 => 3,
            44100 => 4,
            _ => throw new NotSupportedException($"AAC at {PcmFormat.SampleRate} Hz"),
        };

        // 5 bits of object type, 4 of frequency index, 4 of channel configuration, 3 of zeros: for
        // mono 00010 0011 0001 000.
        int bits = (objectType << 11) | (frequencyIndex << 7) | (channels << 3);
        return [(byte)(bits >> 8), (byte)bits];
    }

    /// <summary>
    /// The AAC this encoder makes, as a media type: AAC-LC at <see cref="BytesPerSecond"/>, raw
    /// frames, the rate of <see cref="PcmFormat"/> and this many channels. Media Foundation's MP4
    /// writer (<see cref="Output.Mp4FileWriter"/>) is given the same type for its audio stream.
    /// </summary>
    public static IMFMediaType* CreateOutputType(int channels)
    {
        CheckChannels(channels);
        IMFMediaType* aac = Mf.CreateMediaType();
        try
        {
            Mf.Set(aac, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            Mf.Set(aac, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_AAC);
            Mf.Set(aac, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            Mf.Set(aac, MF_MT_AUDIO_SAMPLES_PER_SECOND, PcmFormat.SampleRate);
            Mf.Set(aac, MF_MT_AUDIO_NUM_CHANNELS, (uint)channels);
            Mf.Set(aac, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)BytesPerSecond(channels));
            Mf.Set(aac, MF_MT_AAC_PAYLOAD_TYPE, 0); // raw frames
            Mf.Set(aac, MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, ProfileLevel);
            return aac;
        }
        catch
        {
            Com.Release(aac);
            throw;
        }
    }

    /// <summary>
    /// Encodes a block of PCM, its channels' samples in turn (left, right, ...) when it has two; each
    /// AAC frame that is ready is passed to <paramref name="frame"/>.
    /// </summary>
    public void Encode(ReadOnlySpan<byte> pcm, Action<byte[]> frame)
    {
        int samples = pcm.Length / (PcmFormat.BytesPerSample * _channels);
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

    /// <summary>Ends streaming and releases the encoder. Does not drain it: what it holds is lost (<see cref="Drain"/> first).</summary>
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

    private static void CheckChannels(int channels)
    {
        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "AAC is recorded in one channel or two.");
        }
    }

    private void Collect(Action<byte[]> frame)
    {
        while (true)
        {
            IMFSample* output = Mf.CreateOutputSample(_outputSize);
            try
            {
                HRESULT hr = Mf.ProcessOutput(_transform, output, out _);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    return;
                }

                Mf.Check(hr, "AAC encoder ProcessOutput");
                byte[] data = Mf.Read(output, (bytes, length) => new ReadOnlySpan<byte>(bytes, length).ToArray());
                if (data.Length > 0)
                {
                    frame(data);
                }
            }
            finally
            {
                Com.Release(output);
            }
        }
    }
}
