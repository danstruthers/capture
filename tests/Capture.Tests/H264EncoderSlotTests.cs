using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The rules for replacing a stream's H.264 encoder, without a pipeline: the slot is driven
/// directly, with simulated hardware encoders (<see cref="AsyncTransformSimulator"/>) and the real
/// software encoder.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class H264EncoderSlotTests
{
    private static readonly EncodingRequest At15 = new(15, null);

    [FactNeeding(Needs.MediaFoundation)]
    public void A_new_frame_rate_or_bit_rate_gets_a_new_encoder_and_the_same_settings_do_not()
    {
        var made = new List<H264EncoderConfig>();
        using H264EncoderSlot slot = NewSlot(EncoderPreference.Hardware, (config, _) =>
        {
            made.Add(config);
            return AsyncTransformSimulator.CreateEncoder(config);
        });

        slot.Follow();
        Assert.Single(made);

        slot.SetFrameRate(5);
        Assert.Equal(5, slot.Requested.Fps);
        Assert.Equal(15, slot.Config.Fps); // not until the encoding thread follows
        slot.Follow();
        Assert.Equal(5, slot.Config.Fps);

        // The automatic rate at 5 fps, asked for as that number: the same settings, so the same encoder.
        slot.SetBitrate(slot.Config.BitrateBps);
        slot.Follow();
        Assert.Equal(2, made.Count);

        slot.SetBitrate(2_000_000);
        slot.Follow();
        Assert.Equal([15, 5, 5], made.Select(config => config.Fps));
        Assert.Equal(2_000_000, slot.Config.BitrateBps);
        Assert.True(slot.IsHardware);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void When_no_hardware_encoder_takes_new_settings_the_software_encoder_does_and_hardware_is_not_searched_again()
    {
        var asked = new List<EncoderPreference>();
        using H264EncoderSlot slot = NewSlot(EncoderPreference.Auto, (config, preference) =>
        {
            asked.Add(preference);
            return preference == EncoderPreference.Software ? H264Encoders.CreateSoftware(config)
                : asked.Count == 1 ? AsyncTransformSimulator.CreateEncoder(config)
                : throw new InvalidOperationException("No encoder session left");
        });

        slot.SetFrameRate(5);
        slot.Follow();
        Assert.False(slot.IsHardware);
        Assert.Equal(H264Encoders.SoftwareEncoderName, slot.EncoderName);
        Assert.Equal(5, slot.Config.Fps);

        slot.SetFrameRate(10);
        slot.Follow();
        Assert.Equal([EncoderPreference.Auto, EncoderPreference.Auto, EncoderPreference.Software], asked);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void When_the_only_allowed_hardware_encoder_refuses_the_request_is_taken_back_and_an_automatic_bit_rate_stays_automatic()
    {
        int made = 0;
        using H264EncoderSlot slot = NewSlot(EncoderPreference.Hardware, (config, _) =>
            ++made == 2 ? throw new InvalidOperationException("Not at that frame rate") : AsyncTransformSimulator.CreateEncoder(config));

        slot.SetFrameRate(5);
        slot.Follow();
        Assert.Equal(3, made); // the refused one, then the old settings again
        Assert.Equal(At15, slot.Requested);
        Assert.Equal(15, slot.Config.Fps);
        Assert.True(slot.IsHardware);

        // Taken back, it is not tried again.
        slot.Follow();
        Assert.Equal(3, made);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_request_made_while_another_is_refused_is_not_taken_back()
    {
        H264EncoderSlot? slot = null;
        int made = 0;
        slot = NewSlot(EncoderPreference.Hardware, (config, _) =>
        {
            if (++made == 2)
            {
                slot!.SetBitrate(3_000_000); // asked for while the encoder for 5 fps is being made
                throw new InvalidOperationException("Not at that frame rate");
            }

            return AsyncTransformSimulator.CreateEncoder(config);
        });
        using (slot)
        {
            slot.SetFrameRate(5);
            slot.Follow();
            Assert.Equal(new EncodingRequest(5, 3_000_000), slot.Requested);
            Assert.Equal(15, slot.Config.Fps);

            slot.Follow(); // tried next
            Assert.Equal((5, 3_000_000), (slot.Config.Fps, slot.Config.BitrateBps));
        }
    }

    private static H264EncoderSlot NewSlot(EncoderPreference allowed, Func<H264EncoderConfig, EncoderPreference, H264Encoder> create) =>
        new(At15, ConfigFor, allowed, "test stream", _ => { }, create);

    private static H264EncoderConfig ConfigFor(EncodingRequest request) =>
        new(640, 360, request.Fps, request.BitrateBps ?? 100_000 * request.Fps, request.Fps * 2, H264Profile.Baseline);
}
