using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

[Collection(MediaFoundationCollection.Name)]
public unsafe class H264EncoderTests
{
    private const string SimulatedName = "simulated hardware encoder";

    private static H264Encoder CreateSimulated(out AsyncTransformSimulator simulator, bool producesOutput = true, Action<AsyncTransformSimulator>? configure = null)
    {
        simulator = new AsyncTransformSimulator { ProducesOutput = producesOutput };
        configure?.Invoke(simulator);
        return new H264Encoder(simulator.AsTransform(), activate: null, SimulatedName, isHardware: true, TestFrames.Config);
    }

    /// <summary>A synthetic frame converted to NV12, as the pipeline hands it to the encoder.</summary>
    private static IMFSample* Frame(VideoConverter converter, int index)
    {
        IMFSample* screen = TestFrames.Create(index);
        IMFSample* nv12 = converter.Convert(screen, TestFrames.TimeOf(index), TestFrames.Config.FrameDuration);
        Com.Release(screen);
        return nv12;
    }

    private static VideoConverter Converter() =>
        VideoConverter.ToNv12(TestFrames.Width, TestFrames.Height, TestFrames.Width, TestFrames.Height, bt709: false);

    /// <summary>Encodes frames until the encoder refuses one, as it does once it has failed; returns what it threw.</summary>
    private static Exception EncodeUntilRefused(H264Encoder encoder, int atMost = 60)
    {
        using VideoConverter converter = Converter();
        for (int i = 0; i < atMost; i++)
        {
            if (Record.Exception(() => encoder.Encode(Frame(converter, i))) is { } refused)
            {
                return refused;
            }

            Thread.Sleep(20); // the failure arrives on the encoder's event thread
        }

        throw new Xunit.Sdk.XunitException($"the encoder took {atMost} frames without failing");
    }

    /// <summary>Converts and encodes synthetic frames 0..count-1; returns the frames the encoder delivered, including those flushed on dispose.</summary>
    private static List<EncodedVideoFrame> Encode(H264Encoder encoder, int count, Action<int>? beforeFrame = null)
    {
        var delivered = new List<EncodedVideoFrame>();
        encoder.FrameEncoded += frame =>
        {
            lock (delivered)
            {
                delivered.Add(frame);
            }
        };

        using (var converter = VideoConverter.ToNv12(TestFrames.Width, TestFrames.Height, TestFrames.Width, TestFrames.Height, bt709: false))
        {
            for (int i = 0; i < count; i++)
            {
                beforeFrame?.Invoke(i);

                IMFSample* screen = TestFrames.Create(i);
                IMFSample* nv12 = converter.Convert(screen, TestFrames.TimeOf(i), TestFrames.Config.FrameDuration);
                Com.Release(screen);
                encoder.Encode(nv12);

                if (encoder.IsAsync)
                {
                    // Feed at the pace the encoder works at, as live capture does, so no frame is dropped.
                    int expected = i + 1;
                    Assert.True(SpinWait.SpinUntil(() => CountOf(delivered) >= expected, TimeSpan.FromSeconds(5)), $"frame {i} was never delivered");
                }
            }
        }

        encoder.Dispose();
        return delivered;
    }

    private static int CountOf(List<EncodedVideoFrame> frames)
    {
        lock (frames)
        {
            return frames.Count;
        }
    }

    private static void AssertWellFormedStream(List<EncodedVideoFrame> frames, int expectedCount)
    {
        Assert.Equal(expectedCount, frames.Count);

        EncodedVideoFrame first = frames[0];
        Assert.True(first.IsKeyFrame, "the stream has to start with a key frame");
        Assert.NotNull(first.SequenceHeader);

        // A key frame carries its SPS and PPS ahead of the picture, so a decoder can start there.
        List<int> types = AnnexB.FindNals(first.Data).ConvertAll(nal => nal.Type);
        int picture = types.IndexOf(AnnexB.NalIdrSlice);
        Assert.True(picture > 0, "the key frame has no IDR slice");
        Assert.InRange(types.IndexOf(AnnexB.NalSps), 0, picture - 1);
        Assert.InRange(types.IndexOf(AnnexB.NalPps), 0, picture - 1);

        Assert.Equal(Enumerable.Range(0, expectedCount).Select(TestFrames.TimeOf), frames.Select(f => f.Timestamp));
        Assert.All(frames.Where(frame => !frame.IsKeyFrame), frame => Assert.Null(frame.SequenceHeader));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Software_encoder_delivers_every_frame_in_order_starting_with_a_key_frame()
    {
        H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config);
        Assert.False(encoder.IsAsync);
        Assert.False(encoder.IsHardware);

        List<EncodedVideoFrame> frames = Encode(encoder, 20);

        AssertWellFormedStream(frames, 20);
        Assert.Single(frames, frame => frame.IsKeyFrame); // 20 frames is less than one GOP
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Software_encoder_makes_a_key_frame_on_request()
    {
        H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config);

        List<EncodedVideoFrame> frames = Encode(encoder, 20, beforeFrame: i =>
        {
            if (i == 12)
            {
                encoder.RequestKeyFrame();
            }
        });

        Assert.Equal([0, 12], Enumerable.Range(0, frames.Count).Where(i => frames[i].IsKeyFrame));
        Assert.NotNull(frames[12].SequenceHeader);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Asynchronous_encoder_is_unlocked_and_delivers_every_frame_in_order()
    {
        H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator);
        Assert.True(encoder.IsAsync);
        Assert.True(simulator.WasUnlocked);

        List<EncodedVideoFrame> frames = Encode(encoder, 20);

        AssertWellFormedStream(frames, 20);
        Assert.Equal(20, simulator.InputsAccepted);
        Assert.Equal(0, encoder.DroppedInputs);
        Assert.True(simulator.WasShutDown, "disposing has to shut the transform down so its event thread ends");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Asynchronous_encoder_makes_a_key_frame_on_request()
    {
        H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator);

        List<EncodedVideoFrame> frames = Encode(encoder, 20, beforeFrame: i =>
        {
            if (i == 7)
            {
                encoder.RequestKeyFrame();
            }
        });

        Assert.Equal(1, simulator.KeyFrameRequests);
        Assert.Equal([0, 7], Enumerable.Range(0, frames.Count).Where(i => frames[i].IsKeyFrame));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void With_several_inputs_asked_for_at_once_every_frame_comes_out_in_order()
    {
        H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator, configure: s => s.InputRequestsAtStart = 3);

        List<EncodedVideoFrame> frames = Encode(encoder, 20);

        AssertWellFormedStream(frames, 20);
        Assert.Equal(20, simulator.InputsAccepted);
        Assert.Equal(0, encoder.DroppedInputs);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Frames_an_encoder_has_not_asked_for_wait_and_the_oldest_are_dropped()
    {
        H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator, configure: s => s.StopRequestingInputAfter = 5);
        var delivered = new List<EncodedVideoFrame>();
        encoder.FrameEncoded += frame =>
        {
            lock (delivered)
            {
                delivered.Add(frame);
            }
        };

        using (VideoConverter converter = Converter())
        {
            for (int i = 0; i < 5; i++)
            {
                encoder.Encode(Frame(converter, i));
                int expected = i + 1;
                Assert.True(SpinWait.SpinUntil(() => CountOf(delivered) >= expected, TimeSpan.FromSeconds(5)), $"frame {i} was never delivered");
            }

            // The encoder asks for nothing more: two frames wait, and each newer one pushes out the oldest.
            for (int i = 5; i < 10; i++)
            {
                encoder.Encode(Frame(converter, i));
            }
        }

        Assert.Equal(3, encoder.DroppedInputs);
        Assert.Equal(5, simulator.InputsAccepted);
        encoder.Dispose();
        Assert.Equal(Enumerable.Range(0, 5).Select(TestFrames.TimeOf), delivered.Select(frame => frame.Timestamp));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void An_error_event_fails_the_encoder_for_good()
    {
        using H264Encoder encoder = CreateSimulated(out _, configure: s => s.ErrorEventAfter = 5);

        Exception refused = EncodeUntilRefused(encoder);

        Assert.IsType<InvalidOperationException>(refused);
        MfException cause = Assert.IsType<MfException>(refused.InnerException);
        Assert.Contains("Encoder error event", cause.Message);

        using VideoConverter converter = Converter();
        Assert.Throws<InvalidOperationException>(() => encoder.Encode(Frame(converter, 99)));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void An_input_the_encoder_will_not_take_fails_it_for_good()
    {
        using H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator, configure: s => s.FailProcessInputAfter = 5);

        Exception refused = EncodeUntilRefused(encoder);

        Assert.IsType<InvalidOperationException>(refused);
        Assert.Contains("ProcessInput", Assert.IsType<MfException>(refused.InnerException).Message);
        Assert.Equal(5, simulator.InputsAccepted);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_change_of_output_type_mid_stream_is_followed_and_no_frame_is_lost()
    {
        H264Encoder encoder = CreateSimulated(out AsyncTransformSimulator simulator, configure: s => s.StreamChangeBeforeOutput = 5);

        List<EncodedVideoFrame> frames = Encode(encoder, 20);

        Assert.Equal(1, simulator.OutputTypeChanges);
        AssertWellFormedStream(frames, 20);
    }

    [FactNeeding(Needs.HardwareEncoder | Needs.MediaFoundation)]
    public void This_machines_hardware_encoder_makes_a_well_formed_stream_and_key_frames_on_request()
    {
        H264Encoder encoder = H264Encoders.Create(TestFrames.Config, EncoderPreference.Hardware);
        Assert.True(encoder.IsHardware, $"{encoder.Name} is not a hardware encoder");

        List<EncodedVideoFrame> frames = Encode(encoder, 30, beforeFrame: i =>
        {
            if (i == 15)
            {
                encoder.RequestKeyFrame();
            }
        });

        AssertWellFormedStream(frames, 30);
        Assert.True(frames[15].IsKeyFrame, "no key frame where one was asked for");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Self_test_passes_on_a_working_asynchronous_encoder()
    {
        using H264Encoder encoder = CreateSimulated(out _);

        encoder.SelfTest();
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Self_test_fails_when_the_encoder_never_produces_output()
    {
        using H264Encoder encoder = CreateSimulated(out _, producesOutput: false);

        // Either the self-test's own deadline or the encoder's stall detection ends it; both mean "no output".
        Exception failure = Assert.ThrowsAny<Exception>(encoder.SelfTest);
        Assert.IsType<TimeoutException>(failure.InnerException ?? failure);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void An_encoder_that_stops_producing_output_is_reported_as_failed()
    {
        using H264Encoder encoder = CreateSimulated(out _, producesOutput: false);
        using var converter = VideoConverter.ToNv12(TestFrames.Width, TestFrames.Height, TestFrames.Width, TestFrames.Height, bt709: false);

        IMFSample* NextFrame(int i)
        {
            IMFSample* screen = TestFrames.Create(i);
            IMFSample* nv12 = converter.Convert(screen, TestFrames.TimeOf(i), TestFrames.Config.FrameDuration);
            Com.Release(screen);
            return nv12;
        }

        // Three seconds' worth of frames with nothing coming back is the limit.
        int limit = TestFrames.Fps * 3;
        Exception? failure = null;
        int submitted = 0;
        while (failure is null && submitted < limit * 2)
        {
            failure = Record.Exception(() => encoder.Encode(NextFrame(submitted)));
            submitted++;
        }

        Assert.IsType<InvalidOperationException>(failure);
        Assert.InRange(submitted, limit, limit + 2);

        // Once failed it stays failed, which is what lets the pipeline swap in the software encoder.
        Assert.Throws<InvalidOperationException>(() => encoder.Encode(NextFrame(submitted)));
    }
}
