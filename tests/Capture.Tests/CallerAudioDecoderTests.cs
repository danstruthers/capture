using Capture.Audio;
using Capture.Output;
using Capture.TalkBack;
using SIPSorcery.Media;

namespace Capture.Tests;

/// <summary>
/// The sound a caller sends back (<see cref="CallerAudioDecoder"/>): Opus from a browser or a phone,
/// G.711 (mu-law or A-law) or G.722 from a phone, each decoded to 48 kHz mono, as it is played.
/// </summary>
public sealed class CallerAudioDecoderTests
{
    private const double ToneHz = 440;

    [Fact]
    public void Opus_decodes_to_the_tone_it_was_at_48_kHz()
    {
        var encoder = new OpusStreamEncoder();
        using var decoder = new CallerAudioDecoder();
        var decoded = new List<short>();
        for (int i = 0; i < 10; i++)
        {
            short[] tone = Tone(PcmFormat.SampleRate, PcmFormat.SamplesPerFrame, i * PcmFormat.SamplesPerFrame);
            byte[] packet = encoder.Encode(new AudioFrame { Samples = tone, Timestamp = i * PcmFormat.FrameDuration });
            short[] samples = decoder.Decode(WebRtcAudioCodec.Opus, packet) ?? throw new Xunit.Sdk.XunitException("a packet did not decode");
            Assert.Equal(PcmFormat.SamplesPerFrame, samples.Length);
            decoded.AddRange(samples);
        }

        AssertTone(decoded.Skip(5 * PcmFormat.SamplesPerFrame).ToArray()); // once the codec has settled
    }

    [Fact]
    public void Mu_law_and_A_law_decode_to_the_tone_they_were_at_8_kHz_made_six_times_as_many_samples()
    {
        using var muLaw = new CallerAudioDecoder();
        using var aLaw = new CallerAudioDecoder();
        var fromMuLaw = new List<short>();
        var fromALaw = new List<short>();
        for (int i = 0; i < 5; i++)
        {
            short[] tone = Tone(8000, 160, i * 160);
            short[] a = aLaw.Decode(WebRtcAudioCodec.G711ALaw, [.. tone.Select(ALawEncoder.LinearToALawSample)])!;
            short[] mu = muLaw.Decode(WebRtcAudioCodec.G711, [.. tone.Select(MuLawEncoder.LinearToMuLawSample)])!;
            Assert.Equal(PcmFormat.SamplesPerFrame, mu.Length);
            Assert.Equal(PcmFormat.SamplesPerFrame, a.Length);
            fromMuLaw.AddRange(mu);
            fromALaw.AddRange(a);
        }

        AssertTone([.. fromMuLaw]);
        AssertTone([.. fromALaw]);
    }

    [Fact]
    public void G722_decodes_to_the_tone_it_was_at_16_kHz()
    {
        var codec = new G722Codec();
        var encoderState = new G722CodecState(64000, G722Flags.None);
        using var decoder = new CallerAudioDecoder();
        var decoded = new List<short>();
        for (int i = 0; i < 10; i++)
        {
            short[] tone = Tone(16000, 320, i * 320);
            byte[] packet = new byte[160];
            Assert.Equal(160, codec.Encode(encoderState, packet, tone, tone.Length));
            short[] samples = decoder.Decode(WebRtcAudioCodec.G722, packet) ?? throw new Xunit.Sdk.XunitException("a packet did not decode");
            Assert.Equal(PcmFormat.SamplesPerFrame, samples.Length);
            decoded.AddRange(samples);
        }

        AssertTone(decoded.Skip(2 * PcmFormat.SamplesPerFrame).ToArray());
    }

    [Fact]
    public void What_cannot_be_decoded_is_left_out_without_harm_to_what_follows()
    {
        using var decoder = new CallerAudioDecoder();
        Assert.Null(decoder.Decode(WebRtcAudioCodec.Opus, []));
        Assert.Null(decoder.Decode(WebRtcAudioCodec.Opus, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF]));
        Assert.Null(decoder.Decode(WebRtcAudioCodec.None, [1, 2, 3]));
        Assert.Null(decoder.Decode(WebRtcAudioCodec.G711, []));

        var encoder = new OpusStreamEncoder();
        byte[] packet = encoder.Encode(new AudioFrame { Samples = Tone(PcmFormat.SampleRate, PcmFormat.SamplesPerFrame, 0), Timestamp = 0 });
        Assert.Equal(PcmFormat.SamplesPerFrame, decoder.Decode(WebRtcAudioCodec.Opus, packet)?.Length);
    }

    [Fact]
    public void Samples_made_from_8_kHz_run_on_smoothly_from_one_packet_to_the_next()
    {
        using var decoder = new CallerAudioDecoder();
        short[] first = decoder.Decode(WebRtcAudioCodec.G711, [.. Enumerable.Repeat(MuLawEncoder.LinearToMuLawSample(0), 160)])!;
        short[] second = decoder.Decode(WebRtcAudioCodec.G711, [.. Enumerable.Repeat(MuLawEncoder.LinearToMuLawSample(6000), 160)])!;

        Assert.All(first, sample => Assert.InRange(sample, -10, 10));

        // From the last sample before to the first of this packet in even steps, not in one jump.
        Assert.InRange(second[0], 500, 1500);
        Assert.InRange(second[5], 5500, 6500);
        Assert.All(second.Skip(6), sample => Assert.InRange(sample, 5500, 6500));
    }

    /// <summary>A 440 Hz sine at half of full scale, from sample <paramref name="start"/> on.</summary>
    private static short[] Tone(int sampleRate, int count, int start) =>
        [.. Enumerable.Range(start, count).Select(n => (short)(16000 * Math.Sin(2 * Math.PI * ToneHz * n / sampleRate)))];

    /// <summary>The samples, at 48 kHz, are that tone: as loud, give or take, and crossing zero as often.</summary>
    private static void AssertTone(short[] samples)
    {
        double rms = Math.Sqrt(samples.Average(sample => (double)sample * sample));
        Assert.InRange(rms, 16000 / Math.Sqrt(2) * 0.7, 16000 / Math.Sqrt(2) * 1.3);

        int crossings = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            if ((samples[i - 1] < 0) != (samples[i] < 0))
            {
                crossings++;
            }
        }

        double seconds = samples.Length / (double)PcmFormat.SampleRate;
        Assert.InRange(crossings / seconds / 2, ToneHz * 0.9, ToneHz * 1.1);
    }
}
