using Capture.Audio;

namespace Capture.Tests;

/// <summary>Speech turned into a "wah-wah" that follows its loudness and pitch, and nothing else.</summary>
public sealed class SpeechGarblerTests
{
    private const int Rate = PcmFormat.SampleRate;

    [Fact]
    public void Silence_stays_silence()
    {
        short[] output = Garble(new short[Rate]);
        Assert.All(output, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void A_voice_wahs_and_when_it_stops_so_does_the_wah()
    {
        // A second of voice, then half a second of silence.
        short[] input = [.. Voice(frequency: 180, seconds: 1, Sine), .. new short[Rate / 2]];
        short[] output = Garble(input);

        Assert.True(Rms(output, 0.3, 1.0) > 1000, $"only {Rms(output, 0.3, 1.0):0} while the voice is on");
        Assert.True(Rms(output, 1.3, 1.5) < 50, $"still {Rms(output, 1.3, 1.5):0} once it has stopped");
    }

    [Fact]
    public void The_wah_follows_the_pitch_of_the_voice()
    {
        double low = Crossings(Garble(Voice(frequency: 120, seconds: 1, Sine)), 0.3, 1.0);
        double high = Crossings(Garble(Voice(frequency: 260, seconds: 1, Sine)), 0.3, 1.0);

        Assert.True(high > low * 1.6, $"{low:0} crossings a second at 120 Hz, {high:0} at 260 Hz");
    }

    [Fact]
    public void Nothing_of_the_sound_itself_comes_through_only_its_loudness_and_pitch()
    {
        // Two voices at the same pitch and level that sound nothing alike (as two vowels differ):
        // a pure tone and one rich in overtones. What comes out is the same wah.
        short[] pure = Garble(Voice(frequency: 180, seconds: 1, Sine));
        short[] rich = Garble(Voice(frequency: 180, seconds: 1, Buzz));

        double pureRms = Rms(pure, 0.3, 1.0);
        double richRms = Rms(rich, 0.3, 1.0);
        Assert.InRange(richRms / pureRms, 0.75, 1.33);
        Assert.InRange(Crossings(rich, 0.3, 1.0) / Crossings(pure, 0.3, 1.0), 0.9, 1.1);
    }

    [Fact]
    public void The_room_between_words_hiss_hum_and_the_microphone_offset_is_silence()
    {
        short[] output = Garble(Room(seconds: 4));
        Assert.True(Rms(output, 0.2, 4.0) < 5, $"{Rms(output, 0.2, 4.0):0.0} from the room alone");
    }

    [Fact]
    public void A_voice_over_the_room_wahs_and_the_room_after_it_is_silence_again()
    {
        short[] input = Room(seconds: 4);
        short[] voice = Voice(frequency: 180, seconds: 1, Sine);
        for (int i = 0; i < voice.Length; i++)
        {
            input[Rate * 2 + i] = (short)Math.Clamp(input[Rate * 2 + i] + voice[i], short.MinValue, short.MaxValue);
        }

        short[] output = Garble(input);
        Assert.True(Rms(output, 2.3, 3.0) > 1000, $"only {Rms(output, 2.3, 3.0):0} while the voice is on");
        Assert.True(Rms(output, 0.5, 2.0) < 5, $"{Rms(output, 0.5, 2.0):0.0} from the room before it");
        Assert.True(Rms(output, 3.4, 4.0) < 5, $"{Rms(output, 3.4, 4.0):0.0} from the room after it");
    }

    private static short[] Garble(short[] input)
    {
        var garbler = new SpeechGarbler();
        short[] output = (short[])input.Clone();
        for (int at = 0; at < output.Length; at += PcmFormat.SamplesPerFrame)
        {
            garbler.Process(output.AsSpan(at, Math.Min(PcmFormat.SamplesPerFrame, output.Length - at)));
        }

        return output;
    }

    /// <summary>A room heard through a cheap microphone: hiss, mains hum (and its harmonic) and a DC offset.</summary>
    private static short[] Room(double seconds)
    {
        var random = new Random(7);
        short[] samples = new short[(int)(Rate * seconds)];
        for (int i = 0; i < samples.Length; i++)
        {
            double hiss = (random.NextDouble() - 0.5) * 600;
            double hum = 150 * Math.Sin(2 * Math.PI * 50 * i / Rate) + 80 * Math.Sin(2 * Math.PI * 100 * i / Rate);
            samples[i] = (short)(800 + hiss + hum);
        }

        return samples;
    }

    private static double Sine(double phase) => Math.Sin(2 * Math.PI * phase);

    /// <summary>The first eight harmonics: the same mean level as the sine, a quite different sound.</summary>
    private static double Buzz(double phase)
    {
        double sum = 0;
        for (int harmonic = 1; harmonic <= 8; harmonic++)
        {
            sum += Math.Sin(2 * Math.PI * phase * harmonic) / harmonic;
        }

        return sum * 0.75;
    }

    /// <summary>A voice at one pitch, about a third of full scale, rising over 50 ms as a syllable does.</summary>
    private static short[] Voice(double frequency, double seconds, Func<double, double> wave)
    {
        short[] samples = new short[(int)(Rate * seconds)];
        for (int i = 0; i < samples.Length; i++)
        {
            double rise = Math.Min(1, i / (Rate * 0.05));
            samples[i] = (short)(10_000 * rise * wave(frequency * i / Rate));
        }

        return samples;
    }

    private static double Rms(short[] samples, double from, double to)
    {
        double sum = 0;
        int first = (int)(from * Rate);
        int last = (int)(to * Rate);
        for (int i = first; i < last; i++)
        {
            sum += (double)samples[i] * samples[i];
        }

        return Math.Sqrt(sum / (last - first));
    }

    /// <summary>How many times a second the sound goes from below zero to zero or above: about its pitch.</summary>
    private static double Crossings(short[] samples, double from, double to)
    {
        int count = 0;
        for (int i = (int)(from * Rate) + 1; i < (int)(to * Rate); i++)
        {
            if (samples[i - 1] < 0 && samples[i] >= 0)
            {
                count++;
            }
        }

        return count / (to - from);
    }
}
