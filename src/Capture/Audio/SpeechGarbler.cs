namespace Capture.Audio;

/// <summary>
/// Turns speech into a muted horn's "wah-wah": it still sounds like someone talking, with the
/// rhythm and the rise and fall of their voice, but none of the words can be made out.
/// <para>
/// Only two things are taken from the sound: how loud it is (its envelope, a few milliseconds
/// behind) and, while it is voiced, its pitch. A horn-like tone (a sawtooth at that pitch) is then
/// played through a resonant low-pass filter that opens as the speech gets louder, which is the
/// "wah". Words are told apart by their spectrum (vowels by their formants, consonants by noise
/// and silence), and nothing of the spectrum reaches the output: it is made, not filtered, so
/// there is nothing to undo.
/// </para>
/// <para>
/// Between words there is only the room: hiss, hum, a fan. The wah sounds only while the sound is
/// voiced and well above the noise floor (the quietest it has been lately), and only the part above
/// the floor sets how loud it is, so the room is silence.
/// </para>
/// <para>Threads: one at a time (the mixer's).</para>
/// </summary>
internal sealed class SpeechGarbler
{
    private const double Rate = PcmFormat.SampleRate;

    // Pitch is looked for in a 40 ms window of the sound, a quarter of the sample rate (12 kHz): voices are 80-300 Hz.
    private const int Decimation = 4;
    private const int Window = (int)(Rate / Decimation * 0.04);
    private const int ShortestLag = (int)(Rate / Decimation / 300);
    private const int LongestLag = (int)(Rate / Decimation / 80);
    private const double Voiced = 0.5;          // how alike one period and the next have to be (normalized autocorrelation)
    private const double RestingPitch = 140;    // Hz, until a voice is heard

    // Sound counts as speech only this far above the noise floor (3 times, about 10 dB), and never
    // below MinimumLevel (about -47 dBFS): hiss, hum and a fan are left as silence.
    private const double AboveFloor = 3;
    private const double MinimumLevel = 150;

    // A voice keeps the wah going this long after its last voiced window, so that the consonants
    // between vowels do not chop it up.
    private const int VoicedHold = (int)(Rate * 0.15);

    // A window of the decimated sound with less energy than this (its sum of squares) is silence, and has no pitch.
    private const double SilentEnergy = 1e3;

    // Speech is what the envelope has above this many times the noise floor; its loudness is measured
    // against the loudest it has been lately, but never against less than QuietestPeak (about -38 dBFS).
    private const double SpeechAboveFloor = 1.5;
    private const double QuietestPeak = 400;

    // The wah's low-pass opens from LowestCutoff to LowestCutoff + CutoffRange (Hz) as the loudness
    // (0 to 1) rises, along loudness to the power CutoffCurve. It never goes above a sixth of the
    // sample rate, where this filter becomes unstable; Damping sets how much it resonates (less rings more).
    private const double LowestCutoff = 250;
    private const double CutoffRange = 1800;
    private const double CutoffCurve = 0.7;
    private const double HighestCutoff = Rate / 6;
    private const double Damping = 0.45;

    // Brings the filtered tone to about as loud as the speech.
    private const double OutputGain = 1.2;

    // A first-order high-pass at about 40 Hz: a microphone's DC offset and the lowest hum are not sound.
    private static readonly double HighPass = Math.Exp(-2 * Math.PI * 40 / Rate);

    private static readonly double Attack = Coefficient(0.005);
    private static readonly double Release = Coefficient(0.06);
    private static readonly double PeakDecay = Coefficient(2.0);
    private static readonly double Glide = Coefficient(0.015);
    private static readonly double FloorDown = Coefficient(0.05); // the noise floor follows quiet at once,
    private static readonly double FloorUp = Coefficient(3.0);    // and rises only slowly, so speech does not become the floor

    private readonly double[] _history = new double[Window]; // the decimated sound, newest last
    private double[] _clean = new double[PcmFormat.SamplesPerFrame];
    private double _lastIn;
    private double _lastOut;
    private double _envelope;
    private double _floor;
    private double _peak;
    private double _pitch = RestingPitch;
    private double _targetPitch = RestingPitch;
    private int _voicedFor;
    private double _phase;
    private double _low;
    private double _band;
    private double _gate;

    /// <summary>Garbles 16-bit mono PCM at <see cref="PcmFormat.SampleRate"/>, in place, carrying on from the last call.</summary>
    public void Process(Span<short> samples)
    {
        if (_clean.Length < samples.Length)
        {
            _clean = new double[samples.Length];
        }

        Span<double> clean = _clean.AsSpan(0, samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i];
            _lastOut = x - _lastIn + HighPass * _lastOut;
            _lastIn = x;
            clean[i] = _lastOut;
        }

        _voicedFor = FollowPitch(clean) ? VoicedHold : Math.Max(0, _voicedFor - samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            double level = Math.Abs(clean[i]);
            _envelope += (level - _envelope) * (level > _envelope ? Attack : Release);
            _floor += (_envelope - _floor) * (_envelope < _floor ? FloorDown : FloorUp);

            // Only what is above the noise is speech; its loudness is against what this voice has
            // reached lately, so that quiet speech wahs too.
            double speech = Math.Max(0, _envelope - _floor * SpeechAboveFloor);
            _peak = Math.Max(speech, _peak * (1 - PeakDecay));
            double loudness = speech / Math.Max(_peak, QuietestPeak);

            // The wah sounds only while a voice is heard: voiced, and well above the noise.
            bool open = _voicedFor > 0 && _envelope > _floor * AboveFloor + MinimumLevel;
            _gate += ((open ? 1.0 : 0.0) - _gate) * (open ? Attack : Release);

            _pitch += (_targetPitch - _pitch) * Glide;
            _phase += _pitch / Rate;
            _phase -= Math.Floor(_phase);
            double tone = 2 * _phase - 1;

            // A state-variable low-pass, resonant: it opens from about 250 Hz to 2 kHz with the loudness.
            double cutoff = LowestCutoff + CutoffRange * Math.Pow(loudness, CutoffCurve);
            double f = 2 * Math.Sin(Math.PI * Math.Min(cutoff, HighestCutoff) / Rate);
            double high = tone - _low - Damping * _band;
            _band += f * high;
            _low += f * _band;

            double output = _low * speech * _gate * OutputGain;
            samples[i] = (short)Math.Clamp(Math.Round(output), short.MinValue, short.MaxValue);
        }
    }

    /// <summary>Forgets the voice: the next sound starts afresh.</summary>
    public void Reset()
    {
        Array.Clear(_history);
        _lastIn = _lastOut = _envelope = _floor = _peak = _phase = _low = _band = _gate = 0;
        _voicedFor = 0;
        _pitch = _targetPitch = RestingPitch;
    }

    /// <summary>
    /// Adds the samples to the window and, if the window is voiced, takes its pitch: the lag at which
    /// the sound is most like itself one period later. Returns whether it is voiced.
    /// </summary>
    private bool FollowPitch(ReadOnlySpan<double> samples)
    {
        int added = samples.Length / Decimation;
        if (added >= Window)
        {
            added = Window;
        }

        Array.Copy(_history, added, _history, 0, Window - added);
        for (int i = 0; i < added; i++)
        {
            int at = samples.Length - (added - i) * Decimation;
            double sum = 0;
            for (int j = 0; j < Decimation; j++)
            {
                sum += samples[at + j];
            }

            _history[Window - added + i] = sum / Decimation;
        }

        double best = 0;
        int bestLag = 0;
        for (int lag = ShortestLag; lag <= LongestLag; lag++)
        {
            double cross = 0, first = 0, second = 0;
            for (int i = 0; i + lag < Window; i++)
            {
                double a = _history[i];
                double b = _history[i + lag];
                cross += a * b;
                first += a * a;
                second += b * b;
            }

            if (first < SilentEnergy || second < SilentEnergy)
            {
                return false; // silence: keep the pitch there was
            }

            double likeness = cross / Math.Sqrt(first * second);
            if (likeness > best)
            {
                best = likeness;
                bestLag = lag;
            }
        }

        if (best < Voiced)
        {
            return false;
        }

        _targetPitch = Rate / Decimation / bestLag;
        return true;
    }

    /// <summary>The share of the way to move each sample, to get most of the way there in <paramref name="seconds"/>.</summary>
    private static double Coefficient(double seconds) => 1 - Math.Exp(-1 / (seconds * Rate));
}
