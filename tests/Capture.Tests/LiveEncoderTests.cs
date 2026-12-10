using System.Collections.Concurrent;
using Capture.Output;
using Capture.Video;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// The live encoder a stream runs for viewers on slow networks (<see cref="LiveEncoder"/>, through
/// <see cref="VideoPipeline.SetLiveTarget"/>): the size and frame rate it chooses for a bit rate;
/// that it starts when wanted, follows the bit rate, and stops a while after it is no longer
/// wanted; that the stream's own encoder and its output stay as they are; that it shows the same
/// redactions and PAUSED card; and that when it falls behind it drops pictures and holds up
/// nothing. With the real converter and software encoder; the live encoder's time is moved by the
/// test.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class LiveEncoderTests
{
    private static readonly DisplayInfo Screen1 = new(0, @"\.\DISPLAY1", 0, 0, TestFrames.Width, TestFrames.Height, true);

    [Fact]
    public void A_bit_rate_the_picture_takes_keeps_its_size_and_frame_rate()
    {
        var full = new H264EncoderConfig(1920, 1080, 30, 6_000_000, 60, H264Profile.Main);
        Assert.Equal(full with { BitrateBps = 3_000_000 }, LiveEncoding.Choose(full, 3_000_000));
        Assert.Equal(full, LiveEncoding.Choose(full, 9_000_000)); // never more than the stream's own
    }

    [Fact]
    public void A_low_bit_rate_halves_the_width_and_height_then_halves_them_again()
    {
        var full = new H264EncoderConfig(1920, 1080, 30, 6_000_000, 60, H264Profile.Baseline);
        Assert.Equal(new H264EncoderConfig(960, 540, 30, 1_000_000, 60, H264Profile.Baseline), LiveEncoding.Choose(full, 1_000_000));
        Assert.Equal(new H264EncoderConfig(480, 270, 30, 200_000, 60, H264Profile.Baseline), LiveEncoding.Choose(full, 200_000));
    }

    [Fact]
    public void Below_that_the_frame_rate_is_halved_and_the_sides_stay_even()
    {
        var desktop = new H264EncoderConfig(4096, 1316, 30, 8_000_000, 60, H264Profile.Baseline);
        H264EncoderConfig low = LiveEncoding.Choose(desktop, 150_000);
        Assert.Equal((1024, 328, 7, 14), (low.Width, low.Height, low.Fps, low.GopFrames)); // a key frame every 2 s still

        var odd = new H264EncoderConfig(1366, 768, 30, 3_000_000, 60, H264Profile.Baseline);
        H264EncoderConfig half = LiveEncoding.Choose(odd, 600_000);
        Assert.Equal((682, 384), (half.Width, half.Height));

        Assert.Equal(VideoSettings.MinBitrateKbps * 1000, LiveEncoding.Choose(odd, 10_000).BitrateBps);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void It_starts_when_wanted_follows_the_bit_rate_and_stops_after_the_delay_while_the_streams_own_encoder_goes_on_as_it_was()
    {
        var time = new ManualClock();
        using var main = new BlockingCollection<EncodedVideoFrame>();
        using var live = new BlockingCollection<EncodedVideoFrame>();
        using var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock(), time: time);
        pipeline.FrameEncoded += main.Add;
        pipeline.LiveFrameEncoded += live.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false);
        Assert.True(main.TryTake(out _, Patience), "no video");
        H264EncoderConfig own = pipeline.Config;
        Assert.Null(pipeline.LiveConfig);

        // Wanted at a bit rate the picture takes at its size.
        pipeline.SetLiveTarget(300_000);
        EncodedVideoFrame first = Take(live, "no video from the live encoder");
        Assert.True(first.IsKeyFrame, "the live encoder's video has to begin with a key frame");
        Assert.Equal(own with { BitrateBps = 300_000 }, pipeline.LiveConfig);
        Assert.True(pipeline.IsLiveEncoding);

        // A lower one is taken a second after the last change, not before: then half the size.
        pipeline.SetLiveTarget(100_000);
        Thread.Sleep(300);
        Assert.Equal(300_000, pipeline.LiveConfig?.BitrateBps);
        time.Advance(LiveBitrate.Down);
        Assert.True(SpinWait.SpinUntil(() => pipeline.LiveConfig?.BitrateBps == 100_000, Patience), "the live encoder did not follow the lower bit rate");
        Assert.Equal((TestFrames.Width / 2, TestFrames.Height / 2), (pipeline.LiveConfig!.Width, pipeline.LiveConfig.Height));
        AssertDecodesAt(live, TestFrames.Width / 2, TestFrames.Height / 2);

        // A small change is not worth a new encoder.
        time.Advance(LiveBitrate.Up);
        pipeline.SetLiveTarget(110_000);
        Thread.Sleep(300);
        Assert.Equal(100_000, pipeline.LiveConfig?.BitrateBps);

        // No longer wanted: it runs on for the delay, in case it is wanted again, then stops.
        pipeline.SetLiveTarget(null);
        time.Advance(LiveEncoder.StopDelay - TimeSpan.FromSeconds(1));
        Thread.Sleep(600);
        Assert.True(pipeline.IsLiveEncoding);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(SpinWait.SpinUntil(() => !pipeline.IsLiveEncoding, Patience), "the live encoder did not stop");
        pipeline.SetLiveTarget(null);
        Assert.Null(pipeline.LiveConfig);

        // Throughout, the stream's own encoder kept its settings, and its video went on at its size, unbroken.
        Assert.Equal(own, pipeline.Config);
        AssertDecodesAt(main, TestFrames.Width, TestFrames.Height);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void While_a_live_encoder_runs_the_recording_has_the_streams_own_frames_and_nothing_else()
    {
        string folder = Directory.CreateTempSubdirectory("capture-live-").FullName;
        try
        {
            string path = Path.Combine(folder, "live.mp4");
            int ownFrames = 0;
            int keyFrames = 0;
            int liveFrames = 0;
            using (var recorder = new Mp4Recorder(folder, path, null, overwrite: false, hasAudio: false))
            using (var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock()))
            {
                // Wired as the capture session wires them: the live encoder's frames go to viewers only.
                pipeline.FrameEncoded += frame =>
                {
                    // A file begins at a key frame: count from the first one recorded.
                    if (recorder.State == RecordingState.Recording && (ownFrames > 0 || frame.IsKeyFrame))
                    {
                        Interlocked.Increment(ref ownFrames);
                        keyFrames += frame.IsKeyFrame ? 1 : 0;
                    }

                    recorder.WriteVideo(pipeline.Id, frame);
                };
                pipeline.LiveFrameEncoded += _ => Interlocked.Increment(ref liveFrames);
                recorder.SetSources([pipeline.Stream]);
                pipeline.Start();
                pipeline.SetDemand(h264: true, jpeg: false);
                recorder.Start();
                pipeline.SetLiveTarget(100_000);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref liveFrames) > 2 * TestFrames.Fps, Patience), "the live encoder did not run");
                recorder.Stop();
            }

            Mp4File file = Mp4File.Read(path);
            Assert.Equal((TestFrames.Width, TestFrames.Height), (file.Width, file.Height));
            Assert.InRange(file.VideoFrames, ownFrames - 2, ownFrames + 1); // the last may come after it stopped, or count before it did
            Assert.True(keyFrames <= 3, $"{keyFrames} key frames in about two seconds: the live encoder's are not the recording's, nor asked of its encoder");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_live_encoder_shows_the_redactions_and_the_PAUSED_card_as_the_streams_own_does()
    {
        var clock = new MediaClock();
        var pauses = new PauseTimeline(clock);
        var privacy = new Privacy(clock);
        privacy.Add(new DesktopRect(0, 0, TestFrames.Width / 2, TestFrames.Height), RedactionKind.Display); // the left half, black
        using var main = new BlockingCollection<EncodedVideoFrame>();
        using var live = new BlockingCollection<EncodedVideoFrame>();
        using var pipeline = new VideoPipeline(new FakeScreen(CaptureArea.ForScreen(Screen1)), TestFrames.Fps, Settings(), clock, pauses: pauses, privacy: privacy);
        pipeline.FrameEncoded += main.Add;
        pipeline.LiveFrameEncoded += live.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false);
        pipeline.SetLiveTarget(100_000); // half the size: what it shows is scaled, too

        using var decoder = new TestDecoder();
        DecodeUntil(live, decoder, clock.Now);
        Assert.Equal((TestFrames.Width / 2, TestFrames.Height / 2), (decoder.Width, decoder.Height));
        double redacted = decoder.AverageLuma(8, 8, 32, 32); // in the box, away from its label
        double shown = decoder.AverageLuma(240, 140, 32, 32);
        Assert.True(redacted < 40, $"the redaction does not reach the live stream: luma {redacted:0} in the box");
        Assert.True(shown > 100, $"the picture is missing beside the box: luma {shown:0}");

        pauses.Begin(PauseReason.Pci);
        DecodeUntil(live, decoder, clock.Now);
        double card = decoder.AverageLuma(240, 140, 32, 32);
        Assert.True(card < shown - 40, $"the PAUSED card does not reach the live stream: luma {card:0}, {shown:0} before the pause");

        // The same as the stream's own shows there, at its size.
        using var mainDecoder = new TestDecoder();
        DecodeUntil(main, mainDecoder, clock.Now);
        Assert.InRange(card, mainDecoder.AverageLuma(480, 280, 64, 64) - 15, mainDecoder.AverageLuma(480, 280, 64, 64) + 15);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_live_encoder_that_falls_behind_drops_pictures_and_holds_up_neither_the_capture_nor_the_streams_own_encoder()
    {
        using var gate = new ManualResetEventSlim(false);
        using var main = new BlockingCollection<EncodedVideoFrame>();
        int liveFrames = 0;
        using var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock());
        pipeline.FrameEncoded += main.Add;
        pipeline.LiveFrameEncoded += _ =>
        {
            Interlocked.Increment(ref liveFrames);
            gate.Wait(); // a slow live encoder: its thread is stuck here
        };
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false);
        pipeline.SetLiveTarget(200_000);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref liveFrames) > 0, Patience), "no video from the live encoder");

        // A second's worth of the stream: its own encoder goes on, with its own pictures only, and
        // the live encoder's are dropped. (On a busy PC more slowly, and its own encoder may drop
        // some too; but a stuck live encoder that held up the capture or that encoder would stop it.)
        VideoStats before = pipeline.GetStats();
        Assert.True(SpinWait.SpinUntil(() => pipeline.GetStats().FramesEncoded - before.FramesEncoded >= TestFrames.Fps, Patience), "the stream's own encoder stopped");
        VideoStats after = pipeline.GetStats();
        Assert.InRange(after.FramesEncoded - before.FramesEncoded, TestFrames.Fps, after.FramesCaptured - before.FramesCaptured + 3); // and those in its queue then
        Assert.True(pipeline.LiveFramesDropped >= TestFrames.Fps / 2, $"only {pipeline.LiveFramesDropped} pictures were dropped for the live encoder");
        Assert.Equal(1, Volatile.Read(ref liveFrames));

        gate.Set();
        int had = Volatile.Read(ref liveFrames);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref liveFrames) > had + 5, Patience), "the live encoder did not go on once it could");
    }

    /// <summary>The next frame, or fails saying <paramref name="why"/>.</summary>
    private static EncodedVideoFrame Take(BlockingCollection<EncodedVideoFrame> frames, string why) =>
        frames.TryTake(out EncodedVideoFrame? frame, Patience) ? frame : throw new Xunit.Sdk.XunitException(why);

    /// <summary>Decodes the frames as they come, from the first key frame, until one captured after <paramref name="since"/> has been decoded.</summary>
    private static void DecodeUntil(BlockingCollection<EncodedVideoFrame> frames, TestDecoder decoder, long since)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            Assert.True(DateTime.UtcNow < deadline, "no picture decoded");
            EncodedVideoFrame frame = Take(frames, "the video stopped");
            if (decoder.Pictures == 0 && !frame.IsKeyFrame)
            {
                continue;
            }

            if (decoder.Decode(frame) && frame.Timestamp > since)
            {
                return;
            }
        }
    }

    /// <summary>The video comes to decode at this size, from a key frame (frames from before may come first), and goes on at it.</summary>
    private static void AssertDecodesAt(BlockingCollection<EncodedVideoFrame> frames, int width, int height)
    {
        TestDecoder? decoder = null;
        try
        {
            for (int decoded = 0, taken = 0; decoded < 5; taken++)
            {
                Assert.True(taken < 200, $"the video did not come to decode at {width}x{height}");
                EncodedVideoFrame frame = Take(frames, "the video stopped");
                if (frame.IsKeyFrame && decoded == 0)
                {
                    decoder?.Dispose();
                    decoder = new TestDecoder();
                }

                if (decoder is null || !decoder.Decode(frame))
                {
                    continue;
                }

                if (decoded > 0)
                {
                    Assert.Equal((width, height), (decoder.Width, decoder.Height));
                }

                decoded = (decoder.Width, decoder.Height) == (width, height) ? decoded + 1 : 0;
            }
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    private static VideoSettings Settings() => new(
        BitrateBps: null,
        GopSeconds: 2,
        H264Profile.Baseline,
        EncoderPreference.Software,
        MaxWidth: null,
        MaxHeight: null,
        JpegQuality: 70);
}
