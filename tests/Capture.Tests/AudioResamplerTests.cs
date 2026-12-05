using System.Runtime.InteropServices;
using Capture.Audio;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>Converting a device's audio to the mix format with Media Foundation's resampler.</summary>
[Collection(MediaFoundationCollection.Name)]
public unsafe class AudioResamplerTests
{
    [FactNeeding(Needs.MediaFoundation)]
    public void Converts_44_1_kHz_stereo_float_to_the_mix_format()
    {
        const int inputRate = 44100;
        const double amplitude = 0.5;

        IMFMediaType* inputType = Mf.CreateMediaType();
        Mf.SetGuid(inputType, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        Mf.SetGuid(inputType, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_Float);
        Mf.SetUInt32(inputType, MF_MT_AUDIO_NUM_CHANNELS, 2);
        Mf.SetUInt32(inputType, MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)inputRate);
        Mf.SetUInt32(inputType, MF_MT_AUDIO_BITS_PER_SAMPLE, 32);
        Mf.SetUInt32(inputType, MF_MT_AUDIO_BLOCK_ALIGNMENT, 8);
        Mf.SetUInt32(inputType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(inputRate * 8));
        Mf.SetUInt32(inputType, MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
        IMFMediaType* outputType = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);

        var output = new List<short>();
        using (var resampler = new AudioResampler(inputType, outputType))
        {
            // Two seconds of a 440 Hz tone, identical in both channels, in 10 ms blocks.
            float[] block = new float[inputRate / 100 * 2];
            for (int n = 0; n < 200; n++)
            {
                for (int i = 0; i < block.Length / 2; i++)
                {
                    long sample = (long)n * (block.Length / 2) + i;
                    block[i * 2] = block[i * 2 + 1] = (float)(amplitude * Math.Sin(2 * Math.PI * 440 * sample / inputRate));
                }

                resampler.Process(MemoryMarshal.AsBytes(block.AsSpan()), pcm => output.AddRange(MemoryMarshal.Cast<byte, short>(pcm)));
            }
        }

        Com.Release(inputType);
        Com.Release(outputType);

        // Two seconds at 48 kHz, less whatever the filter is still holding.
        Assert.InRange(output.Count, (2 * PcmFormat.SampleRate) - 200, 2 * PcmFormat.SampleRate);

        // The tone comes through at the same level: RMS of a 0.5 sine on a 16-bit scale is about 11585.
        double rms = Math.Sqrt(output.Skip(PcmFormat.SampleRate / 10).Average(sample => (double)sample * sample));
        Assert.InRange(rms, 10500, 12500);
    }
}
