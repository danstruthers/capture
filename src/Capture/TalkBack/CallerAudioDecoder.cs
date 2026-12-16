using Capture.Audio;
using Capture.Output;
using Concentus.Structs;
using SIPSorcery.Media;

namespace Capture.TalkBack;

/// <summary>
/// Decodes the sound one caller sends back, a packet at a time, to 48 kHz mono 16-bit PCM, as the
/// speakers play it (<see cref="CallerMix"/>): Opus from a browser or a phone; G.711 (mu-law or
/// A-law) at 8 kHz, or G.722 at 16 kHz, from a phone. Sound at 8 or 16 kHz is made six or three
/// times as many samples by drawing straight lines between them, from the last sample of the
/// packet before, which is plenty for speech that has nothing above 4 or 7 kHz.
/// <para>
/// A packet that cannot be decoded gives nothing, and the next one is decoded as if it had not
/// come. Opus is Concentus's managed decoder, as <see cref="OpusStreamEncoder"/> is its encoder.
/// Not thread-safe: one caller's packets come one at a time.
/// </para>
/// </summary>
internal sealed class CallerAudioDecoder : IDisposable
{
    /// <summary>The most samples one Opus packet holds: 120 ms at 48 kHz (RFC 6716).</summary>
    private const int MaxOpusSamples = PcmFormat.SampleRate * 120 / 1000;

    private readonly short[] _opusBuffer = new short[MaxOpusSamples];
    private readonly G722Codec _g722 = new();
    private OpusDecoder? _opus;
    private G722CodecState? _g722State;
    private short _last; // the last sample made, which the next packet's lines start from

    /// <summary>The packet's sound at 48 kHz, or null if it cannot be decoded (or is in no codec this knows).</summary>
    public short[]? Decode(WebRtcAudioCodec codec, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            return codec switch
            {
                WebRtcAudioCodec.Opus => DecodeOpus(payload),
                WebRtcAudioCodec.G711 => Upsample(MuLaw(payload), PcmFormat.SampleRate / 8000),
                WebRtcAudioCodec.G711ALaw => Upsample(ALaw(payload), PcmFormat.SampleRate / 8000),
                WebRtcAudioCodec.G722 => Upsample(DecodeG722(payload), PcmFormat.SampleRate / 16000),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Concentus throws on a packet it cannot read; so may the G.722 decoder on one too short.
            Log.Debug($"A packet of a caller's sound ({codec}) could not be decoded: {ex.Message}");
            return null;
        }
    }

    public void Dispose() => _opus?.Dispose();

    private short[]? DecodeOpus(ReadOnlySpan<byte> payload)
    {
        // Concentus marks its managed decoder's constructor obsolete, as it does the encoder's (see OpusStreamEncoder).
#pragma warning disable CS0618
        _opus ??= new OpusDecoder(PcmFormat.SampleRate, PcmFormat.Channels);
#pragma warning restore CS0618
        int count = _opus.Decode(payload, _opusBuffer, MaxOpusSamples, false);
        if (count <= 0)
        {
            return null;
        }

        short[] samples = _opusBuffer[..count];
        _last = samples[^1];
        return samples;
    }

    private short[] DecodeG722(ReadOnlySpan<byte> payload)
    {
        _g722State ??= new G722CodecState(64000, G722Flags.None);
        short[] samples = new short[payload.Length * 2]; // two samples a byte, at 64 kbit/s
        int count = _g722.Decode(_g722State, samples, payload.ToArray(), payload.Length);
        return samples[..count];
    }

    private static short[] MuLaw(ReadOnlySpan<byte> payload)
    {
        short[] samples = new short[payload.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = MuLawDecoder.MuLawToLinearSample(payload[i]);
        }

        return samples;
    }

    private static short[] ALaw(ReadOnlySpan<byte> payload)
    {
        short[] samples = new short[payload.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = ALawDecoder.ALawToLinearSample(payload[i]);
        }

        return samples;
    }

    /// <summary>
    /// <paramref name="factor"/> samples for each one: straight lines from each sample to the next,
    /// the first from the last sample of the packet before, so that packets run on into each other.
    /// </summary>
    private short[]? Upsample(short[] samples, int factor)
    {
        if (samples.Length == 0)
        {
            return null;
        }

        short[] output = new short[samples.Length * factor];
        int from = _last;
        for (int i = 0; i < samples.Length; i++)
        {
            int to = samples[i];
            for (int step = 1; step <= factor; step++)
            {
                output[(i * factor) + step - 1] = (short)(from + ((to - from) * step / factor));
            }

            from = to;
        }

        _last = samples[^1];
        return output;
    }
}
