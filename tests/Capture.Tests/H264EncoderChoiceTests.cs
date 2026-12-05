using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// How the H.264 encoder for a stream is chosen among the hardware encoders and the software one
/// (<see cref="H264Encoders.Choose"/>), with stand-in candidates that make simulated encoders.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class H264EncoderChoiceTests
{
    private static readonly H264EncoderConfig Config = new(640, 360, 15, 1_000_000, 30, H264Profile.Baseline);

    [FactNeeding(Needs.MediaFoundation)]
    public void The_first_hardware_encoder_that_works_is_used_and_every_candidate_is_released()
    {
        Candidate broken = new("Broken", works: false), good = new("Good"), spare = new("Spare");

        using H264Encoder encoder = H264Encoders.Choose(Config, EncoderPreference.Auto, () => [broken, good, spare], NoSoftware);

        Assert.True(encoder.IsHardware);
        Assert.Equal((1, 1, 0), (broken.Tried, good.Tried, spare.Tried));
        Assert.Equal((true, true, true), (broken.Released, good.Released, spare.Released)); // the encoder holds what it needs of its own
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Without_a_hardware_encoder_that_works_auto_takes_the_software_one_and_hardware_only_refuses()
    {
        Candidate broken = new("Broken", works: false);
        int software = 0;
        using (H264Encoder encoder = H264Encoders.Choose(Config, EncoderPreference.Auto, () => [broken], config =>
        {
            software++;
            return H264Encoders.CreateSoftware(config);
        }))
        {
            Assert.False(encoder.IsHardware);
            Assert.Equal(1, software);
            Assert.True(broken.Released);
        }

        Assert.Contains("could be used", Assert.Throws<InvalidOperationException>(() => H264Encoders.Choose(Config, EncoderPreference.Hardware, () => [new Candidate("Broken", works: false)], NoSoftware)).Message);
        Assert.Contains("No hardware", Assert.Throws<InvalidOperationException>(() => H264Encoders.Choose(Config, EncoderPreference.Hardware, () => [], NoSoftware)).Message);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Asked_for_software_the_hardware_encoders_are_not_even_listed()
    {
        using H264Encoder encoder = H264Encoders.Choose(Config, EncoderPreference.Software, () => throw new InvalidOperationException("listed"), H264Encoders.CreateSoftware);
        Assert.False(encoder.IsHardware);
    }

    private static H264Encoder NoSoftware(H264EncoderConfig config) => throw new InvalidOperationException("The software encoder was not to be used.");

    private sealed class Candidate(string name, bool works = true) : IHardwareEncoderCandidate
    {
        public string Name { get; } = name;

        public int Tried { get; private set; }

        public bool Released { get; private set; }

        public H264Encoder Create(H264EncoderConfig config)
        {
            Tried++;
            return works ? AsyncTransformSimulator.CreateEncoder(config) : throw new InvalidOperationException("It failed its self-test.");
        }

        public void Release() => Released = true;
    }
}
