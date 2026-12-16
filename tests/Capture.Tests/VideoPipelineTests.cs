using System.Collections.Concurrent;
using Capture.Video;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// A video pipeline reading a stand-in frame source (<see cref="FakeFrameSource"/>) with the real
/// converter and encoders: how it follows demand and its source, how it replaces its H.264 encoder
/// while running, and that the video goes on from a key frame each time.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class VideoPipelineTests
{
    [FactNeeding(Needs.MediaFoundation)]
    public void A_hardware_encoder_that_fails_is_replaced_by_the_software_encoder()
    {
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(
            new FakeFrameSource(),
            frames,
            EncoderPreference.Auto,
            (config, _) => AsyncTransformSimulator.CreateEncoder(config, s => s.ProducesOutput = false));
        Assert.True(pipeline.EncoderIsHardware);

        // The encoder takes frames and gives nothing back; after three seconds of that it counts as failed.
        Assert.True(SpinWait.SpinUntil(() => !pipeline.EncoderIsHardware, Patience), "the failed encoder was not replaced");
        Assert.Equal(H264Encoders.SoftwareEncoderName, pipeline.EncoderName);

        Assert.True(frames.TryTake(out EncodedVideoFrame? first, Patience), "no video after the switch");
        Assert.True(first!.IsKeyFrame, "the video after the switch has to begin with a key frame");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_hardware_encoder_that_fails_mid_stream_is_replaced_and_the_video_goes_on_from_a_key_frame()
    {
        int faults = 0;
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(
            new FakeFrameSource(),
            frames,
            EncoderPreference.Auto,
            (config, _) => AsyncTransformSimulator.CreateEncoder(config, s => s.ErrorEventAfter = 20));
        pipeline.Faulted += _ => Interlocked.Increment(ref faults);

        // It works for a while (the device is lost after 20 frames), then the software encoder takes over.
        for (int i = 0; i < 10; i++)
        {
            Assert.True(frames.TryTake(out _, Patience), "no video from the hardware encoder");
        }

        Assert.True(SpinWait.SpinUntil(() => !pipeline.EncoderIsHardware, Patience), "the failed encoder was not replaced");
        Assert.Equal(H264Encoders.SoftwareEncoderName, pipeline.EncoderName);

        // Frames the old encoder delivered before it failed may still be queued; then the new one's begin with a key frame.
        EncodedVideoFrame? frame;
        do
        {
            Assert.True(frames.TryTake(out frame, Patience), "no video after the switch");
        }
        while (!frame!.IsKeyFrame);

        Assert.True(frames.TryTake(out _, Patience), "the video stopped after the switch");
        Assert.Equal(0, faults);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_new_frame_rate_gets_a_new_encoder_whose_video_begins_with_a_key_frame()
    {
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(new FakeFrameSource(), frames, EncoderPreference.Software);
        Assert.True(frames.TryTake(out _, Patience), "no video");

        pipeline.SetFrameRate(5);
        Assert.Equal(5, pipeline.FrameRate);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Config.Fps == 5, Patience), "the encoder was not replaced");

        // Frames the old encoder still held come out first; the new encoder's are a fifth of a second long.
        long fifth = MediaClock.TicksPerSecond / 5;
        EncodedVideoFrame? frame;
        int taken = 0;
        do
        {
            Assert.True(frames.TryTake(out frame, Patience), "no video at the new frame rate");
            Assert.True(++taken < 100, "no frame at the new frame rate among the first 100");
        }
        while (frame!.Duration != fifth);

        Assert.True(frame.IsKeyFrame, "the video at the new frame rate has to begin with a key frame");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void When_no_hardware_encoder_takes_a_new_frame_rate_the_software_encoder_does()
    {
        int created = 0;
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(
            new FakeFrameSource(),
            frames,
            EncoderPreference.Auto,
            (config, _) => Interlocked.Increment(ref created) == 1
                ? AsyncTransformSimulator.CreateEncoder(config)
                : throw new InvalidOperationException("No encoder session left"));
        Assert.True(frames.TryTake(out _, Patience), "no video");

        pipeline.SetFrameRate(5);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Config.Fps == 5, Patience), "the encoder was not replaced");
        Assert.Equal(H264Encoders.SoftwareEncoderName, pipeline.EncoderName);
        AssertVideoGoesOnAt(frames, fps: 5);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void When_the_only_allowed_hardware_encoder_refuses_a_new_frame_rate_the_old_rate_stays()
    {
        int created = 0;
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(
            new FakeFrameSource(),
            frames,
            EncoderPreference.Hardware,
            (config, _) => Interlocked.Increment(ref created) == 2
                ? throw new InvalidOperationException("Not at that frame rate")
                : AsyncTransformSimulator.CreateEncoder(config));
        Assert.True(frames.TryTake(out _, Patience), "no video");

        pipeline.SetFrameRate(5);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref created) == 3, Patience), "no encoder was made after the refusal");
        Assert.Equal(15, pipeline.FrameRate);
        Assert.Equal(15, pipeline.Config.Fps);
        Assert.True(pipeline.EncoderIsHardware);
        AssertVideoGoesOnAt(frames, fps: 15);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void After_a_refused_frame_rate_an_automatic_bit_rate_still_follows_the_frame_rate()
    {
        int created = 0;
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(
            new FakeFrameSource(width: 1920, height: 1080), // big enough that the automatic rate is not its minimum
            frames,
            EncoderPreference.Hardware,
            (config, _) => Interlocked.Increment(ref created) == 2
                ? throw new InvalidOperationException("Not at that frame rate")
                : AsyncTransformSimulator.CreateEncoder(config));
        Assert.True(frames.TryTake(out _, Patience), "no video");
        int at15 = pipeline.Config.BitrateBps;

        pipeline.SetFrameRate(5);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref created) == 3, Patience), "no encoder was made after the refusal");
        Assert.Equal(at15, pipeline.Config.BitrateBps);

        // The refusal did not turn the automatic rate into a fixed one: at 10 fps it is two thirds.
        pipeline.SetFrameRate(10);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Config.Fps == 10, Patience), "the new frame rate was not taken");
        Assert.InRange(pipeline.Config.BitrateBps, at15 * 2 / 3 - 1000, at15 * 2 / 3 + 1000);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_JPEG_picture_that_fails_is_skipped_and_the_stream_goes_on()
    {
        var source = new FakeFrameSource();
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        int delivered = 0;
        pipeline.JpegEncoded += picture =>
        {
            if (Interlocked.Increment(ref delivered) <= 2)
            {
                throw new IOException("The viewer went away");
            }

            pictures.Add(picture);
        };
        Exception? fault = null;
        pipeline.Faulted += ex => fault = ex;
        pipeline.Start();
        pipeline.SetDemand(h264: false, jpeg: true);

        Assert.True(pictures.TryTake(out _, Patience), "no JPEG picture after the failures");
        Assert.Null(fault);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Nothing_is_sent_until_the_source_has_a_picture_and_then_it_begins_with_a_key_frame()
    {
        var source = new FakeFrameSource { HasPicture = false };
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(source, frames, EncoderPreference.Software);

        Assert.True(SpinWait.SpinUntil(() => source.Captures >= 10, Patience), "the source was not read");
        Assert.False(frames.TryTake(out _, TimeSpan.FromMilliseconds(300)), "video was sent before there was a picture");
        Assert.Equal(0, pipeline.GetStats().FramesCaptured);

        source.HasPicture = true;
        Assert.True(frames.TryTake(out EncodedVideoFrame? first, Patience), "no video once there was a picture");
        Assert.True(first!.IsKeyFrame, "the video has to begin with a key frame");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_source_that_cannot_be_captured_for_a_while_repeats_its_last_picture()
    {
        var source = new FakeFrameSource();
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(source, frames, EncoderPreference.Software);
        Assert.True(frames.TryTake(out _, Patience), "no video");

        source.Available = false;
        int capturesBefore = source.Captures;
        long encodedBefore = pipeline.GetStats().FramesEncoded;

        Assert.True(
            SpinWait.SpinUntil(() => source.Captures >= capturesBefore + 10 && pipeline.GetStats().FramesEncoded >= encodedBefore + 10, Patience),
            "the video stopped while the source could not be captured");
        Assert.Equal("unavailable", pipeline.Problem);

        source.Available = true;
        Assert.True(SpinWait.SpinUntil(() => pipeline.Problem is null, Patience), "the problem stayed after capture worked again");

        source.Problem = "it is in HDR mode";
        Assert.Equal("it is in HDR mode", pipeline.Problem);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_source_is_opened_and_closed_with_demand_and_left_alone_while_nobody_wants_it()
    {
        var source = new FakeFrameSource();
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        pipeline.Start();

        Thread.Sleep(200);
        Assert.Equal(0, source.Captures);
        Assert.Empty(source.ActiveChanges);

        pipeline.SetDemand(h264: true, jpeg: false);
        Assert.True(frames.TryTake(out _, Patience), "no video");
        Assert.Equal(["on"], source.ActiveChanges);

        pipeline.SetDemand(h264: false, jpeg: false);
        Assert.True(SpinWait.SpinUntil(() => source.ActiveChanges.Count == 2, Patience), "the source was not let go");
        Assert.Equal(["on", "idle"], source.ActiveChanges); // a camera may stay open a moment, in case it is wanted again

        // The capture thread may finish the frame it was taking; after that it waits.
        Thread.Sleep(200);
        int captures = source.Captures;
        Thread.Sleep(300);
        Assert.Equal(captures, source.Captures);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void JPEG_viewers_get_pictures_without_any_H264_being_made()
    {
        var source = new FakeFrameSource();
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: false, jpeg: true);

        Assert.True(pictures.TryTake(out JpegFrame? picture, Patience), "no JPEG picture");
        Assert.Equal([0xFF, 0xD8], picture!.Data[..2]);
        Assert.Equal(0, pipeline.GetStats().FramesEncoded);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_still_picture_is_encoded_at_the_full_frame_rate_without_being_copied_and_converted_again()
    {
        var source = new FakeFrameSource();
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(source, frames, EncoderPreference.Software);
        Assert.True(frames.TryTake(out _, Patience), "no video");

        source.Still = true;
        Thread.Sleep(200); // frames on their way before it stood still
        VideoStats before = pipeline.GetStats();
        Thread.Sleep(1000);
        VideoStats after = pipeline.GetStats();

        // Recordings and viewers still get every frame: the frame rate does not drop. Every one of
        // them was the same picture, so none was copied or converted again.
        long encoded = after.FramesEncoded - before.FramesEncoded;
        Assert.InRange(encoded, 10, 20); // 15 fps
        Assert.Equal(after.FramesCaptured - before.FramesCaptured, after.FramesUnchanged - before.FramesUnchanged);

        // When it moves again, every picture is new again.
        source.Still = false;
        Thread.Sleep(100);
        long unchanged = pipeline.GetStats().FramesUnchanged;
        Thread.Sleep(500);
        Assert.Equal(unchanged, pipeline.GetStats().FramesUnchanged);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void JPEG_viewers_of_a_still_picture_get_it_again_once_a_second_and_a_change_at_once()
    {
        var source = new FakeFrameSource { Still = false };
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: false, jpeg: true);
        Assert.True(pictures.TryTake(out _, Patience), "no JPEG picture");

        source.Still = true;
        Thread.Sleep(300);
        while (pictures.TryTake(out _))
        {
        }

        // Two and a half seconds of a still picture: two or three refreshes, not the 37 pictures of 15 fps.
        Thread.Sleep(2500);
        Assert.InRange(pictures.Count, 2, 4);

        while (pictures.TryTake(out _))
        {
        }

        source.Still = false;
        Assert.True(pictures.TryTake(out _, TimeSpan.FromMilliseconds(500)), "the changed picture was not sent at once");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_JPEG_viewer_of_a_picture_that_was_still_from_the_start_gets_it_at_once_and_then_once_a_second()
    {
        var source = new FakeFrameSource { Still = true };
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: false, jpeg: true);

        Assert.True(pictures.TryTake(out _, TimeSpan.FromSeconds(2)), "no picture of a still source");
        Assert.True(pictures.TryTake(out _, TimeSpan.FromSeconds(2)), "the still picture was not sent again a second later");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_new_bit_rate_gets_a_new_encoder_whose_video_begins_with_a_key_frame()
    {
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using VideoPipeline pipeline = StartPipeline(new FakeFrameSource(), frames, EncoderPreference.Software);
        Assert.True(frames.TryTake(out _, Patience), "no video");
        int automatic = pipeline.Config.BitrateBps;

        pipeline.SetBitrate(300_000);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Config.BitrateBps == 300_000, Patience), "the encoder was not replaced");
        Assert.Equal(15, pipeline.Config.Fps);
        AssertVideoGoesOnAt(frames, fps: 15);

        // Back to automatic: the bit rate worked out from the size and frame rate.
        pipeline.SetBitrate(null);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Config.BitrateBps == automatic, Patience), "the bit rate did not go back to automatic");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_lower_JPEG_quality_makes_smaller_pictures_from_the_next_one_on()
    {
        var source = new FakeFrameSource();
        new Random(1).NextBytes(new Span<byte>((void*)source.Pixels, source.SizeInBytes)); // detail, which a lower quality keeps less of
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using VideoPipeline pipeline = NewPipeline(source, frames, EncoderPreference.Software);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: false, jpeg: true);
        Assert.True(pictures.TryTake(out JpegFrame? sharp, Patience), "no JPEG picture");

        pipeline.SetJpegQuality(5);
        Thread.Sleep(300);
        while (pictures.TryTake(out _))
        {
        }

        Assert.True(pictures.TryTake(out JpegFrame? rough, Patience), "no JPEG picture after the change");
        Assert.True(rough!.Data.Length < sharp!.Data.Length * 0.8, $"{rough.Data.Length} bytes at quality 5 against {sharp.Data.Length} at 70");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_pipeline_disposes_its_source_even_when_it_cannot_be_built()
    {
        var used = new FakeFrameSource();
        using (var frames = new BlockingCollection<EncodedVideoFrame>())
        using (StartPipeline(used, frames, EncoderPreference.Software))
        {
        }

        Assert.True(used.IsDisposed);

        var refused = new FakeFrameSource();
        Assert.Throws<InvalidOperationException>(() => new VideoPipeline(
            refused,
            TestFrames.Fps,
            Settings(EncoderPreference.Hardware),
            new MediaClock(),
            (_, _) => throw new InvalidOperationException("No hardware encoder")));
        Assert.True(refused.IsDisposed);
    }

    /// <summary>Waits for a key frame at the given rate (frames the previous encoder still held may come first).</summary>
    private static void AssertVideoGoesOnAt(BlockingCollection<EncodedVideoFrame> frames, int fps)
    {
        long duration = MediaClock.TicksPerSecond / fps;
        for (int taken = 0; taken < 200; taken++)
        {
            Assert.True(frames.TryTake(out EncodedVideoFrame? frame, Patience), $"no video at {fps} fps");
            if (frame!.Duration == duration && frame.IsKeyFrame)
            {
                return;
            }
        }

        Assert.Fail($"no key frame at {fps} fps among the first 200 frames");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void While_paused_the_stream_shows_the_card_and_the_source_is_left_alone()
    {
        var source = new FakeFrameSource();
        var clock = new MediaClock();
        var pauses = new PauseTimeline(clock);
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pictures = new BlockingCollection<JpegFrame>();
        using var pipeline = new VideoPipeline(source, TestFrames.Fps, Settings(EncoderPreference.Software), clock, pauses: pauses);
        pipeline.FrameEncoded += frames.Add;
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: true);
        Assert.True(pictures.TryTake(out JpegFrame? live, Patience), "no picture");

        pauses.Begin(PauseReason.Pci);
        long began = clock.Now;
        JpegFrame? card;
        do
        {
            Assert.True(pictures.TryTake(out card, Patience), "no PAUSED card");
        }
        while (card!.Timestamp < began);

        // Nothing captured during the pause gets anywhere: the source is not even read. The
        // H.264 stream goes on, with the card.
        Assert.NotEqual(live!.Data, card.Data);
        int reads = source.Captures;
        while (frames.TryTake(out _))
        {
        }

        Assert.True(frames.TryTake(out _, Patience), "the H.264 stream stopped");
        Thread.Sleep(300);
        Assert.Equal(reads, source.Captures);
        Assert.Equal(["on", "off"], source.ActiveChanges); // and it is closed: a camera's light goes off

        pauses.End();
        Assert.True(SpinWait.SpinUntil(() => source.Captures > reads, Patience), "the source was not read again after the pause");
        Assert.Equal(["on", "off", "on"], source.ActiveChanges);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_paused_on_its_own_is_closed_and_a_viewer_arriving_meanwhile_does_not_open_it()
    {
        var source = new FakeFrameSource("camera", kind: SourceKind.Camera);
        var clock = new MediaClock();
        var privacy = new Privacy(clock);
        using var pictures = new BlockingCollection<JpegFrame>();
        using var pipeline = new VideoPipeline(source, TestFrames.Fps, Settings(EncoderPreference.Software), clock, privacy: privacy);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();

        // Paused before anyone watches: a viewer arriving gets the card, and the camera stays shut.
        privacy.PauseCamera(PauseReason.Privacy);
        pipeline.SetDemand(h264: false, jpeg: true);
        Assert.True(pictures.TryTake(out _, Patience), "no PAUSED card");
        Thread.Sleep(200);
        Assert.Empty(source.ActiveChanges);
        Assert.Equal(0, source.Captures);

        privacy.PauseCamera(null);
        Assert.True(SpinWait.SpinUntil(() => source.Captures > 0, Patience), "the camera was not read after its pause");
        Assert.Equal(["on"], source.ActiveChanges);

        privacy.PauseCamera(PauseReason.Break);
        Assert.True(SpinWait.SpinUntil(() => source.ActiveChanges.Count == 2, Patience), "the camera was not closed for its pause");
        Assert.Equal(["on", "off"], source.ActiveChanges);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_wanted_only_for_the_insets_is_read_without_encoding_and_hides_them_when_no_longer_wanted()
    {
        var source = new FakeFrameSource("camera", kind: SourceKind.Camera);
        var inset = new CameraInset(new InsetPlacement(InsetCorner.BottomRight, 25));
        using var frames = new BlockingCollection<EncodedVideoFrame>();
        using var pipeline = new VideoPipeline(source, TestFrames.Fps, Settings(EncoderPreference.Software), new MediaClock(), inset: inset);
        pipeline.FrameEncoded += frames.Add;
        pipeline.Start();

        pipeline.SetDemand(h264: false, jpeg: false, inset: true);
        Assert.True(pipeline.IsCapturing); // the camera is on, for the person at the PC to know
        Assert.True(SpinWait.SpinUntil(() => inset.Showing && source.Captures > 5, Patience), "the camera's pictures did not reach the insets");
        int version = inset.Version;
        Assert.True(SpinWait.SpinUntil(() => inset.Version > version, Patience), "new pictures do not reach the insets");
        Assert.Empty(frames); // nothing is encoded for nobody

        pipeline.SetDemand(h264: false, jpeg: false, inset: false);
        Assert.True(SpinWait.SpinUntil(() => !inset.Showing, Patience), "the insets still show the camera");
        Assert.True(SpinWait.SpinUntil(() => source.ActiveChanges.LastOrDefault() == "idle", Patience), "the camera was not let go");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_let_go_and_then_paused_is_closed_at_once()
    {
        // Nobody watches it (it may stay open a moment), then it is paused: its light goes off now.
        var source = new FakeFrameSource("camera", kind: SourceKind.Camera);
        var clock = new MediaClock();
        var privacy = new Privacy(clock);
        using var pictures = new BlockingCollection<JpegFrame>();
        using var pipeline = new VideoPipeline(source, TestFrames.Fps, Settings(EncoderPreference.Software), clock, privacy: privacy);
        pipeline.JpegEncoded += pictures.Add;
        pipeline.Start();

        pipeline.SetDemand(h264: false, jpeg: true);
        Assert.True(pictures.TryTake(out _, Patience), "no picture");
        pipeline.SetDemand(h264: false, jpeg: false);
        Assert.True(SpinWait.SpinUntil(() => source.ActiveChanges.Count == 2, Patience), "the camera was not let go");

        privacy.PauseCamera(PauseReason.Privacy);
        Assert.True(SpinWait.SpinUntil(() => source.ActiveChanges.Count == 3, Patience), "the camera was not closed for its pause");
        Assert.Equal(["on", "idle", "off"], source.ActiveChanges);
    }

    private static VideoPipeline StartPipeline(
        FakeFrameSource source,
        BlockingCollection<EncodedVideoFrame> frames,
        EncoderPreference encoder,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? createEncoder = null)
    {
        VideoPipeline pipeline = NewPipeline(source, frames, encoder, createEncoder);
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false);
        return pipeline;
    }

    private static VideoPipeline NewPipeline(
        FakeFrameSource source,
        BlockingCollection<EncodedVideoFrame> frames,
        EncoderPreference encoder,
        Func<H264EncoderConfig, EncoderPreference, H264Encoder>? createEncoder = null)
    {
        var pipeline = new VideoPipeline(source, TestFrames.Fps, Settings(encoder), new MediaClock(), createEncoder);
        pipeline.FrameEncoded += frames.Add;
        return pipeline;
    }

    private static VideoSettings Settings(EncoderPreference encoder) => new(
        BitrateBps: null,
        GopSeconds: 2,
        H264Profile.Baseline,
        encoder,
        MaxWidth: null,
        MaxHeight: null,
        JpegQuality: 70);
}
