using Capture.Audio;

namespace Capture.Phone;

/// <summary>A tone the phone plays at this PC.</summary>
internal enum PhoneTone
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>A call is ringing, and no other call is answered: 440 and 480 Hz, 2 s on and 4 s off.</summary>
    Ring,

    /// <summary>A second call is ringing over one answered: a short 440 Hz beep every 10 s, under the conversation.</summary>
    CallWaiting,

    /// <summary>A call placed from this PC rings at the far end, which sends no sound of its own: as <see cref="Ring"/>, softer.</summary>
    Ringback,
}

/// <summary>
/// The phone's tones, as North American phones have them, 20 ms at a time in <see cref="PcmFormat"/>
/// (48 kHz mono), counted from the start of the tone: each frame is the same whenever it is made.
/// </summary>
internal static class PhoneTones
{
    /// <summary>Frame <paramref name="index"/> (20 ms each, from 0) of <paramref name="tone"/>: silence between its bursts, and for <see cref="PhoneTone.None"/>.</summary>
    public static short[] Frame(PhoneTone tone, long index)
    {
        var samples = new short[PcmFormat.SamplesPerFrame];
        (double first, double second, double level, int onFrames, int cycleFrames) = tone switch
        {
            PhoneTone.Ring => (440.0, 480.0, 0.25, 100, 300),
            PhoneTone.Ringback => (440.0, 480.0, 0.1, 100, 300),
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
}
