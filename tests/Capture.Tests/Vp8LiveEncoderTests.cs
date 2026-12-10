using System.Collections.Concurrent;
using Capture.Output;
using Capture.Video;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// The VP8 encoder a stream runs for viewers that get VP8 (<see cref="Vp8LiveEncoder"/>, through
/// <see cref="VideoPipeline.SetVp8Target"/>): that it starts when wanted, follows the bit rate it is
/// given (smaller pictures at a low one) by the same rules as the live encoder, makes key frames
/// when asked and never asks them of the H.264 encoder, and stops a while after it is no longer
/// wanted; that while only VP8 viewers want a stream no H.264 is encoded; that it shows the same
/// redactions and PAUSED card as the recording; that the recording stays H.264 at its own size; and
/// that when it falls behind it drops pictures and holds up nothing. With the real converter,
/// software H.264 encoder and libvpx; the VP8 encoder's time is moved by the test.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class Vp8LiveEncoderTests
{
    private static readonly DisplayInfo Screen1 = new(0, @"\.\DISPLAY1", 0, 0, TestFrames.Width, TestFrames.Height, true);

    [FactNeeding(Needs.MediaFoundation)]
    public void It_starts_when_wanted_follows_the_bit_rate_and_stops_after_the_delay_while_no_h264_is_encoded()
    {
        var time = new ManualClock();
        using var vp8 = new BlockingCollection<EncodedVideoFrame>();
        using var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock(), time: time);
        pipeline.Vp8FrameEncoded += vp8.Add;
        pipeline.Start();
        H264EncoderConfig own = pipeline.Config;

        // Only VP8 viewers: the pictures are captured and converted for the VP8 encoder alone.
        pipeline.SetDemand(h264: false, jpeg: false, vp8: true);
        pipeline.SetVp8Target(own.BitrateBps);
        Assert.True(pipeline.IsVp8Encoding);
        EncodedVideoFrame first = Take(vp8, "no video from the VP8 encoder");
        Assert.True(first.IsKeyFrame, "the VP8 encoder's video has to begin with a key frame");
        AssertDecodesAt(vp8, TestFrames.Width, TestFrames.Height);
        Assert.Equal(own with { Surfaces = null }, pipeline.Vp8Config);
        Assert.Equal(0, pipeline.GetStats().FramesEncoded);
        Assert.True(pipeline.GetStats().Vp8Encoding);

        // A lower bit rate is taken two seconds after the last change, not before: then half the size.
        pipeline.SetVp8Target(100_000);
        Thread.Sleep(300);
        Assert.Equal(own.BitrateBps, pipeline.Vp8Config?.BitrateBps);
        time.Advance(LiveBitrate.Down);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Vp8Config?.BitrateBps == 100_000, Patience), "the VP8 encoder did not follow the lower bit rate");
        Assert.Equal((TestFrames.Width / 2, TestFrames.Height / 2), (pipeline.Vp8Config!.Width, pipeline.Vp8Config.Height));
        AssertDecodesAt(vp8, TestFrames.Width / 2, TestFrames.Height / 2);

        // A small change is not taken; a higher one only five seconds after the last.
        time.Advance(LiveBitrate.Up);
        pipeline.SetVp8Target(110_000);
        Thread.Sleep(300);
        Assert.Equal(100_000, pipeline.Vp8Config?.BitrateBps);
        pipeline.SetVp8Target(300_000);
        Assert.True(SpinWait.SpinUntil(() => pipeline.Vp8Config?.BitrateBps == 300_000, Patience), "the VP8 encoder did not follow the higher bit rate");
        Assert.Equal((TestFrames.Width, TestFrames.Height), (pipeline.Vp8Config!.Width, pipeline.Vp8Config.Height));
        AssertDecodesAt(vp8, TestFrames.Width, TestFrames.Height);

        // No longer wanted: it runs on for the delay, in case it is wanted again, then stops.
        pipeline.SetVp8Target(null);
        time.Advance(Vp8LiveEncoder.StopDelay - TimeSpan.FromSeconds(1));
        Thread.Sleep(600);
        Assert.True(pipeline.IsVp8Encoding);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(SpinWait.SpinUntil(() => !pipeline.IsVp8Encoding, Patience), "the VP8 encoder did not stop");
        pipeline.SetVp8Target(null);
        Assert.Null(pipeline.Vp8Config);
        Assert.False(pipeline.GetStats().Vp8Encoding);

        // Throughout, the stream's own encoder kept its settings, and was handed nothing to encode.
        Assert.Equal(own, pipeline.Config);
        Assert.Equal(0, pipeline.GetStats().FramesEncoded);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_viewer_that_asks_for_a_key_frame_gets_one_of_the_vp8_encoder_and_the_h264_encoder_makes_none_for_it()
    {
        using var vp8 = new BlockingCollection<EncodedVideoFrame>();
        int h264KeyFrames = 0;
        int h264Frames = 0;
        using var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(gopSeconds: 60), new MediaClock());
        pipeline.FrameEncoded += frame =>
        {
            Interlocked.Increment(ref h264Frames);
            if (frame.IsKeyFrame)
            {
                Interlocked.Increment(ref h264KeyFrames);
            }
        };
        pipeline.Vp8FrameEncoded += vp8.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false, vp8: true);
        pipeline.SetVp8Target(500_000);
        Assert.True(Take(vp8, "no video from the VP8 encoder").IsKeyFrame);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref h264Frames) > 5, Patience), "no H.264");
        int h264KeyFramesBefore = Volatile.Read(ref h264KeyFrames);

        for (int asked = 0; asked < 3; asked++)
        {
            // Some frames that are not key frames, then one asked for, as a viewer's PLI asks.
            for (int i = 0; i < 3; i++)
            {
                Assert.False(Take(vp8, "the VP8 video stopped").IsKeyFrame, "a key frame nobody asked for");
            }

            pipeline.Stream.RequestVp8KeyFrame();
            Assert.True(TakeUntil(vp8, frame => frame.IsKeyFrame, 5), "no key frame of the VP8 encoder when asked for one");
        }

        Assert.Equal(h264KeyFramesBefore, Volatile.Read(ref h264KeyFrames)); // a GOP of 60 s, and nothing asked of it
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_vp8_encoder_shows_the_redactions_and_the_PAUSED_card_as_the_recording_does()
    {
        var clock = new MediaClock();
        var pauses = new PauseTimeline(clock);
        var privacy = new Privacy(clock);
        privacy.Add(new DesktopRect(0, 0, TestFrames.Width / 2, TestFrames.Height), RedactionKind.Display); // the left half, black
        using var main = new BlockingCollection<EncodedVideoFrame>();
        using var vp8 = new BlockingCollection<EncodedVideoFrame>();
        using var pipeline = new VideoPipeline(new FakeScreen(CaptureArea.ForScreen(Screen1)), TestFrames.Fps, Settings(), clock, pauses: pauses, privacy: privacy);
        pipeline.FrameEncoded += main.Add;
        pipeline.Vp8FrameEncoded += vp8.Add;
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false, vp8: true);
        pipeline.SetVp8Target(500_000);

        using var decoder = new TestVp8Decoder();
        DecodeUntil(vp8, decoder, clock.Now);
        Assert.Equal((TestFrames.Width, TestFrames.Height), (decoder.Width, decoder.Height));
        double redacted = decoder.AverageLuma(16, 16, 64, 64); // in the box, away from its label
        double shown = decoder.AverageLuma(480, 280, 64, 64);
        Assert.True(redacted < 40, $"the redaction does not reach the VP8 stream: luma {redacted:0} in the box");
        Assert.True(shown > 100, $"the picture is missing beside the box: luma {shown:0}");

        pauses.Begin(PauseReason.Pci);
        DecodeUntil(vp8, decoder, clock.Now);
        double card = decoder.AverageLuma(480, 280, 64, 64);
        Assert.True(card < shown - 40, $"the PAUSED card does not reach the VP8 stream: luma {card:0}, {shown:0} before the pause");
        Assert.True(decoder.AverageLuma(16, 16, 64, 64) < 40, "the redaction is not on the PAUSED card of the VP8 stream");

        // The same as the recording's stream shows there.
        using var mainDecoder = new TestDecoder();
        DecodeUntil(main, mainDecoder, clock.Now);
        Assert.InRange(card, mainDecoder.AverageLuma(480, 280, 64, 64) - 15, mainDecoder.AverageLuma(480, 280, 64, 64) + 15);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void While_a_vp8_encoder_runs_the_recording_is_h264_at_its_own_size_with_the_streams_own_frames_and_nothing_else()
    {
        string folder = Directory.CreateTempSubdirectory("capture-vp8-").FullName;
        try
        {
            string path = Path.Combine(folder, "vp8.mp4");
            int ownFrames = 0;
            int keyFrames = 0;
            int vp8Frames = 0;
            using (var recorder = new Mp4Recorder(folder, path, null, overwrite: false, hasAudio: false))
            using (var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock()))
            {
                // Wired as the capture session wires them: the VP8 encoder's frames go to viewers only.
                pipeline.FrameEncoded += frame =>
                {
                    if (recorder.State == RecordingState.Recording && (ownFrames > 0 || frame.IsKeyFrame))
                    {
                        Interlocked.Increment(ref ownFrames);
                        keyFrames += frame.IsKeyFrame ? 1 : 0;
                    }

                    recorder.WriteVideo(pipeline.Id, frame);
                };
                pipeline.Vp8FrameEncoded += _ => Interlocked.Increment(ref vp8Frames);
                recorder.SetSources([pipeline.Stream]);
                pipeline.Start();
                pipeline.SetDemand(h264: true, jpeg: false, vp8: true);
                recorder.Start();
                pipeline.SetVp8Target(100_000); // half the size: the recording keeps its own
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref vp8Frames) > 2 * TestFrames.Fps, Patience), "the VP8 encoder did not run");
                pipeline.Stream.RequestVp8KeyFrame();
                recorder.Stop();
            }

            Mp4File file = Mp4File.Read(path);
            Assert.Equal((TestFrames.Width, TestFrames.Height), (file.Width, file.Height));
            // The stream's own frames and nothing else: the VP8 encoder's would make more.
            Assert.InRange(file.VideoFrames, ownFrames - 2, ownFrames + 1); // the last may come after it stopped, or count before it did
            Assert.True(keyFrames <= 3, $"{keyFrames} key frames in about two seconds: the VP8 encoder's are not the recording's, nor asked of its encoder");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_vp8_encoder_that_falls_behind_drops_pictures_and_holds_up_neither_the_capture_nor_the_h264_encoder()
    {
        using var gate = new ManualResetEventSlim(false);
        using var main = new BlockingCollection<EncodedVideoFrame>();
        int vp8Frames = 0;
        using var pipeline = new VideoPipeline(new FakeFrameSource(), TestFrames.Fps, Settings(), new MediaClock());
        pipeline.FrameEncoded += main.Add;
        pipeline.Vp8FrameEncoded += _ =>
        {
            Interlocked.Increment(ref vp8Frames);
            gate.Wait(); // a slow VP8 encoder: its thread is stuck here
        };
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false, vp8: true);
        pipeline.SetVp8Target(300_000);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref vp8Frames) > 0, Patience), "no video from the VP8 encoder");

        // A second's worth of the stream: its own encoder goes on, with its own pictures only, and
        // the VP8 encoder's are dropped. (On a busy PC more slowly, and its own encoder may drop
        // some too; but a stuck VP8 encoder that held up the capture or that encoder would stop it.)
        VideoStats before = pipeline.GetStats();
        Assert.True(SpinWait.SpinUntil(() => pipeline.GetStats().FramesEncoded - before.FramesEncoded >= TestFrames.Fps, Patience), "the stream's own encoder stopped");
        VideoStats after = pipeline.GetStats();
        Assert.InRange(after.FramesEncoded - before.FramesEncoded, TestFrames.Fps, after.FramesCaptured - before.FramesCaptured + 3); // and those in its queue then
        Assert.True(pipeline.Vp8FramesDropped >= TestFrames.Fps / 2, $"only {pipeline.Vp8FramesDropped} pictures were dropped for the VP8 encoder");
        Assert.Equal(1, Volatile.Read(ref vp8Frames));

        gate.Set();
        int had = Volatile.Read(ref vp8Frames);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref vp8Frames) > had + 5, Patience), "the VP8 encoder did not go on once it could");
    }

    /// <summary>The next frame, or fails saying <paramref name="why"/>.</summary>
    private static EncodedVideoFrame Take(BlockingCollection<EncodedVideoFrame> frames, string why) =>
        frames.TryTake(out EncodedVideoFrame? frame, Patience) ? frame : throw new Xunit.Sdk.XunitException(why);

    /// <summary>Whether one of the next <paramref name="most"/> frames is as wanted.</summary>
    private static bool TakeUntil(BlockingCollection<EncodedVideoFrame> frames, Func<EncodedVideoFrame, bool> wanted, int most)
    {
        for (int i = 0; i < most; i++)
        {
            if (wanted(Take(frames, "the video stopped")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Decodes the VP8 frames as they come, from the first key frame, until one captured after <paramref name="since"/> has been decoded.</summary>
    private static void DecodeUntil(BlockingCollection<EncodedVideoFrame> frames, TestVp8Decoder decoder, long since) =>
        DecodeUntil(frames, decoder.Decode, () => decoder.Pictures, since);

    /// <summary>The same with H.264 frames.</summary>
    private static void DecodeUntil(BlockingCollection<EncodedVideoFrame> frames, TestDecoder decoder, long since) =>
        DecodeUntil(frames, decoder.Decode, () => decoder.Pictures, since);

    private static void DecodeUntil(BlockingCollection<EncodedVideoFrame> frames, Func<EncodedVideoFrame, bool> decode, Func<int> pictures, long since)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            Assert.True(DateTime.UtcNow < deadline, "no picture decoded");
            EncodedVideoFrame frame = Take(frames, "the video stopped");
            if (pictures() == 0 && !frame.IsKeyFrame)
            {
                continue;
            }

            if (decode(frame) && frame.Timestamp > since)
            {
                return;
            }
        }
    }

    /// <summary>The video comes to decode at this size, from a key frame (frames from before may come first), and goes on at it.</summary>
    private static void AssertDecodesAt(BlockingCollection<EncodedVideoFrame> frames, int width, int height)
    {
        TestVp8Decoder? decoder = null;
        try
        {
            for (int decoded = 0, taken = 0; decoded < 5; taken++)
            {
                Assert.True(taken < 200, $"the video did not come to decode at {width}x{height}");
                EncodedVideoFrame frame = Take(frames, "the video stopped");
                if (frame.IsKeyFrame && decoded == 0)
                {
                    decoder?.Dispose();
                    decoder = new TestVp8Decoder();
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

    private static VideoSettings Settings(double gopSeconds = 2) => new(
        BitrateBps: null,
        GopSeconds: gopSeconds,
        H264Profile.Baseline,
        EncoderPreference.Software,
        MaxWidth: null,
        MaxHeight: null,
        JpegQuality: 70);
}
