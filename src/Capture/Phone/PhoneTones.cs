using Capture.Audio;

namespace Capture.Phone;

/// <summary>A tone the phone plays at this PC.</summary>
internal enum PhoneTone
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>
    /// A call is ringing, and no other call is answered: 784 and 988 Hz in turns of 50 ms, 2 s on and
    /// 4 s off. A phone's bell warbles; what a caller hears of a call ringing at the far end is
    /// <see cref="Ringback"/>, which this must never be taken for.
    /// </summary>
    Ring,

    /// <summary>A second call is ringing over one answered: a short 440 Hz beep every 10 s, under the conversation.</summary>
    CallWaiting,

    /// <summary>A call placed from this PC rings at the far end, which sends no sound of its own: 440 and 480 Hz, softly, 2 s on and 4 s off.</summary>
    Ringback,
}

/// <summary>
/// The phone's tones, the ones heard in a call as North American phones have them, 20 ms at a time in <see cref="PcmFormat"/>
/// (48 kHz mono), counted from the start of the tone: each frame is the same whenever it is made.
/// </summary>
internal static class PhoneTones
{
    private const int CycleFrames = 300;                                   // a ring's 2 s on and 4 s off
    private const int RingSamples = 2 * PcmFormat.SampleRate;              // how long it sounds
    private const int TurnSamples = PcmFormat.SampleRate / 20;             // each of its notes, 50 ms
    private const int FadeSamples = PcmFormat.SampleRate / 100;            // it starts and stops over 10 ms, or it would click
    private const double LowNote = 784, HighNote = 988, RingLevel = 0.5;

    /// <summary>Frame <paramref name="index"/> (20 ms each, from 0) of <paramref name="tone"/>: silence between its bursts, and for <see cref="PhoneTone.None"/>.</summary>
    public static short[] Frame(PhoneTone tone, long index)
    {
        if (tone == PhoneTone.Ring)
        {
            return RingFrame(index % CycleFrames);
        }

        var samples = new short[PcmFormat.SamplesPerFrame];
        (double first, double second, double level, int onFrames, int cycleFrames) = tone switch
        {
            PhoneTone.Ringback => (440.0, 480.0, 0.1, 100, CycleFrames),
            PhoneTone.CallWaiting => (440.0, 0.0, 0.15, 15, 500),
            _ => (0, 0, 0, 0, 1),
        };

        if (onFrames == 0 || index % cycleFrames >= onFrames)
        {
            return samples;
        }

        long start = index * PcmFormat.SamplesPerFrame;
        for (int i = 0; i < samples.Length; i++)
        {
            double t = (double)(start + i) / PcmFormat.SampleRate;
            double value = Math.Sin(2 * Math.PI * first * t) + (second > 0 ? Math.Sin(2 * Math.PI * second * t) : 0);
            samples[i] = (short)(value / (second > 0 ? 2 : 1) * level * short.MaxValue);
        }

        return samples;
    }

    /// <summary>A frame of the ring, by its place in the 6 s cycle.</summary>
    private static short[] RingFrame(long frame)
    {
        var samples = new short[PcmFormat.SamplesPerFrame];
        long start = frame * PcmFormat.SamplesPerFrame;
        if (start >= RingSamples)
        {
            return samples;
        }

        for (int i = 0; i < samples.Length; i++)
        {
            // Each note goes on from where the other left the wave, so that changing them makes no click.
            long at = start + i;
            long turn = at / TurnSamples;
            double cycles = (((turn + 1) / 2 * LowNote) + (turn / 2 * HighNote)) * TurnSamples / PcmFormat.SampleRate;
            cycles += (turn % 2 == 0 ? LowNote : HighNote) * (at % TurnSamples) / PcmFormat.SampleRate;
            double fade = Math.Min(1.0, Math.Min(at, RingSamples - 1 - at) / (double)FadeSamples);
            samples[i] = (short)(Math.Sin(2 * Math.PI * cycles) * fade * RingLevel * short.MaxValue);
        }

        return samples;
    }
}
