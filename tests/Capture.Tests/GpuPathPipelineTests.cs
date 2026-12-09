using System.Collections.Concurrent;
using System.Drawing;
using Capture.Video;
using TerraFX.Interop.DirectX;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// A screen stream's GPU path (--gpu-path) in a running pipeline, with a stand-in screen that puts
/// its picture on the GPU (<see cref="FakeGpuScreen"/>) and the real video processor and encoders:
/// what the encoder is handed, that the video shows the redactions whichever path a picture took,
/// that pictures switch between the paths without upsetting the stream, that a failure sends the
/// stream down the CPU path for good, and that the JPEG pictures, the live encoder and the VP8
/// encoder get the pictures too. The hardware encoder is the simulated one (<see cref="AsyncTransformSimulator"/>):
/// the development PC has none.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class GpuPathPipelineTests
{
    private static readonly DisplayInfo Screen = new(0, @"\.\DISPLAY1", 0, 0, TestFrames.Width, TestFrames.Height, true);

    // A white redaction in the red top-left quadrant of the test frames; inside it, away from its
    // edge and text, a patch that is white in every picture, and beside it one that is red.
    private static readonly DesktopRect Box = new(40, 40, 200, 100);
    private static readonly DesktopRect InBox = new(50, 50, 20, 10);
    private static readonly DesktopRect BesideBox = new(260, 20, 40, 20);

    // Limited-range BT.601 luma (the test frames are 360 high): white, and pure red.
    private const double WhiteLuma = 235;
    private const double RedLuma = 81.5;

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void With_the_GPU_path_on_the_software_encoder_is_handed_surfaces_and_the_video_shows_the_redaction()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));

        run.DecodeAndCheck(20);
        Assert.True(run.Pipeline.IsOnGpuPath, "the pictures do not take the GPU path");
        Assert.True(run.Pipeline.GetStats() is { GpuFrames: > 10, GpuPath: true });
        Assert.True(source.GpuCaptures > 10, "the picture was not put on the GPU");
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void Pictures_switch_between_the_paths_with_what_they_need_painted_and_the_stream_goes_on_without_a_new_key_frame()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));
        run.DecodeAndCheck(10);
        Assert.True(run.Pipeline.IsOnGpuPath);

        // A blurred redaction is painted on the CPU only: the pictures take the CPU path while it is there.
        Redaction blurred = run.Privacy.Add(new DesktopRect(400, 220, 150, 80), RedactionKind.Pci, RedactionLook.Parse("blur"));
        run.DecodeUntil(() => !run.Pipeline.IsOnGpuPath, "the pictures still take the GPU path with a blur on them");
        long onGpu = run.Pipeline.GetStats().GpuFrames;
        run.DecodeAndCheck(15);
        Assert.Equal(onGpu, run.Pipeline.GetStats().GpuFrames);

        run.Privacy.Remove(blurred.Id);
        run.DecodeUntil(() => run.Pipeline.IsOnGpuPath, "the pictures did not go back to the GPU path");
        run.DecodeAndCheck(15);

        // One key frame, the first (the GOP is a minute long): switching paths needed no other.
        Assert.Equal(1, run.KeyFrames);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void A_GPU_path_that_fails_sends_the_pictures_down_the_CPU_path_for_good_saying_so_once()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using var log = new LogLines();
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));
        run.DecodeAndCheck(10);

        run.Pipeline.GpuFrames!.BeforePicture = () => throw new InvalidOperationException("the device was removed (simulated)");
        run.DecodeUntil(() => !run.Pipeline.IsOnGpuPath, "the pictures still take the GPU path");
        long onGpu = run.Pipeline.GetStats().GpuFrames;
        run.DecodeAndCheck(20); // the stream goes on, the redaction on it

        Assert.Equal(onGpu, run.Pipeline.GetStats().GpuFrames);
        Assert.Single(log.Matching("the GPU path failed (the device was removed (simulated))"));
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void A_graphics_device_that_was_replaced_sends_the_pictures_down_the_CPU_path()
    {
        using GpuDevice device = TestGpu.Hardware();
        using GpuDevice replacement = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using var log = new LogLines();
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));
        run.DecodeAndCheck(10);

        source.Device = replacement; // as after the one before was lost
        run.DecodeUntil(() => !run.Pipeline.IsOnGpuPath, "the pictures still take the GPU path");
        run.DecodeAndCheck(15);
        Assert.Single(log.Matching("the GPU path failed (the graphics device was lost)"));
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void A_hardware_encoder_that_takes_surfaces_is_given_the_streams_device_and_only_its_surfaces_whichever_path()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        AsyncTransformSimulator? simulator = null;
        using Run run = Start(source, GpuPath.Auto, (config, _) => AsyncTransformSimulator.CreateEncoder(config, out simulator, s =>
        {
            s.D3D11Aware = true;
            s.RequestedBindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        }));
        run.DecodeAndCheck(10);
        Assert.True(run.Pipeline.EncoderIsHardware);
        Assert.True(simulator!.DeviceManager == (nuint)device.Manager, "the encoder was not given the stream's device");
        Assert.True(run.Pipeline.IsOnGpuPath, "auto: the pictures do not take the GPU path though the encoder takes surfaces");

        // Pictures of the CPU path are put on the GPU for it.
        Redaction blurred = run.Privacy.Add(new DesktopRect(400, 220, 150, 80), RedactionKind.Pci, RedactionLook.Parse("blur"));
        run.DecodeUntil(() => !run.Pipeline.IsOnGpuPath, "the pictures still take the GPU path with a blur on them");
        run.DecodeAndCheck(15);
        run.Privacy.Remove(blurred.Id);
        run.DecodeUntil(() => run.Pipeline.IsOnGpuPath, "the pictures did not go back to the GPU path");
        run.DecodeAndCheck(10);

        Assert.True(simulator.SurfaceInputs > 30, $"{simulator.SurfaceInputs} surfaces");
        Assert.Equal(0, simulator.MemoryInputs);
        Assert.Equal(1, run.KeyFrames);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void Auto_hands_a_hardware_encoder_that_does_not_take_surfaces_its_pictures_in_memory()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        AsyncTransformSimulator? simulator = null;
        using Run run = Start(source, GpuPath.Auto, (config, _) => AsyncTransformSimulator.CreateEncoder(config, out simulator));
        run.DecodeAndCheck(15);

        Assert.True(simulator!.DeviceManager == 0);
        Assert.False(run.Pipeline.IsOnGpuPath);
        Assert.Equal(0, run.Pipeline.GetStats().GpuFrames);
        Assert.Equal(0, source.GpuCaptures);
        Assert.Equal(0, simulator.SurfaceInputs);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void Auto_leaves_the_software_encoder_on_the_CPU_path()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using Run run = Start(source, GpuPath.Auto, (config, _) => H264Encoders.CreateSoftware(config));
        run.DecodeAndCheck(15);

        Assert.Equal(0, run.Pipeline.GetStats().GpuFrames);
        Assert.Equal(0, source.GpuCaptures);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void JPEG_viewers_and_the_live_encoder_get_the_GPU_paths_pictures_with_the_redaction()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));
        using var live = new BlockingCollection<EncodedVideoFrame>();
        using var jpegs = new BlockingCollection<JpegFrame>();
        run.Pipeline.LiveFrameEncoded += live.Add;
        run.Pipeline.JpegEncoded += jpegs.Add;
        run.Pipeline.SetDemand(h264: true, jpeg: true);
        run.Pipeline.SetLiveTarget(300_000);

        run.DecodeAndCheck(20);
        Assert.True(run.Pipeline.IsOnGpuPath, "with JPEG viewers too, H.264 pictures take the GPU path");

        using var decoder = new TestDecoder();
        int decoded = 0;
        while (decoded < 10)
        {
            Assert.True(live.TryTake(out EncodedVideoFrame? frame, Patience), "no video from the live encoder");
            if (decoder.Decode(frame!))
            {
                decoded++;
                Assert.InRange(decoder.AverageLuma(InBox.Left, InBox.Top, InBox.Width, InBox.Height), WhiteLuma - 6, 255);
            }
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.True(jpegs.TryTake(out JpegFrame? jpeg, Patience), "no JPEG pictures");
            using var picture = new Bitmap(new MemoryStream(jpeg!.Data));
            Color inBox = picture.GetPixel(InBox.Left + 5, InBox.Top + 5);
            Assert.True(inBox.R > 240 && inBox.G > 240 && inBox.B > 240, $"the JPEG picture shows {inBox} where the redaction is");
        }

        run.Pipeline.SetLiveTarget(null);
    }

    [FactNeeding(Needs.VideoProcessor | Needs.MediaFoundation)]
    public void The_vp8_encoder_reads_back_its_own_copy_of_the_GPU_paths_pictures_with_the_redaction()
    {
        using GpuDevice device = TestGpu.Hardware();
        var source = new FakeGpuScreen(device, Screen);
        using Run run = Start(source, GpuPath.On, (config, _) => H264Encoders.CreateSoftware(config));
        using var vp8 = new BlockingCollection<EncodedVideoFrame>();
        run.Pipeline.Vp8FrameEncoded += vp8.Add;
        run.Pipeline.SetDemand(h264: true, jpeg: false, vp8: true);
        run.Pipeline.SetVp8Target(500_000);

        run.DecodeAndCheck(20);
        Assert.True(run.Pipeline.IsOnGpuPath, "with VP8 viewers too, H.264 pictures take the GPU path");

        // The VP8 decoder's colours are full range: white in the box, red beside it, as BT.601 luma.
        using var decoder = new TestVp8Decoder();
        int decoded = 0;
        while (decoded < 10)
        {
            Assert.True(vp8.TryTake(out EncodedVideoFrame? frame, Patience), "no video from the VP8 encoder");
            if ((decoder.Pictures > 0 || frame!.IsKeyFrame) && decoder.Decode(frame!))
            {
                decoded++;
                Assert.InRange(decoder.AverageLuma(InBox.Left, InBox.Top, InBox.Width, InBox.Height), WhiteLuma - 10, 255);
                Assert.InRange(decoder.AverageLuma(BesideBox.Left, BesideBox.Top, BesideBox.Width, BesideBox.Height), RedLuma - 12, RedLuma + 12);
            }
        }

        run.Pipeline.SetVp8Target(null);
    }

    private static Run Start(FakeGpuScreen source, GpuPath mode, Func<H264EncoderConfig, EncoderPreference, H264Encoder> createEncoder)
    {
        var clock = new MediaClock();
        var privacy = new Privacy(clock);
        privacy.Add(Box, RedactionKind.Display, RedactionLook.Parse("white"));
        var settings = new VideoSettings(null, GopSeconds: 60, H264Profile.Baseline, EncoderPreference.Auto, null, null, JpegQuality: 90, mode);
        var pipeline = new VideoPipeline(source, TestFrames.Fps, settings, clock, createEncoder, privacy: privacy);
        var run = new Run(pipeline, privacy);
        pipeline.Start();
        pipeline.SetDemand(h264: true, jpeg: false);
        return run;
    }

    /// <summary>A running pipeline, its privacy, and its video decoded as it comes.</summary>
    private sealed class Run : IDisposable
    {
        private readonly BlockingCollection<EncodedVideoFrame> _frames = [];
        private readonly TestDecoder _decoder = new();

        public Run(VideoPipeline pipeline, Privacy privacy)
        {
            Pipeline = pipeline;
            Privacy = privacy;
            pipeline.FrameEncoded += _frames.Add;
        }

        public VideoPipeline Pipeline { get; }

        public Privacy Privacy { get; }

        public int KeyFrames { get; private set; }

        /// <summary>Decodes this many more pictures, each of which has to show the redaction, and the picture beside it.</summary>
        public void DecodeAndCheck(int pictures)
        {
            for (int decoded = 0; decoded < pictures;)
            {
                if (DecodeNext())
                {
                    decoded++;
                }
            }
        }

        /// <summary>Decodes pictures, each checked as above, until <paramref name="condition"/> holds.</summary>
        public void DecodeUntil(Func<bool> condition, string failure)
        {
            DateTime deadline = DateTime.UtcNow + Patience;
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, failure);
                DecodeNext();
            }
        }

        public void Dispose()
        {
            Pipeline.Dispose();
            _decoder.Dispose();
            _frames.Dispose();
        }

        private bool DecodeNext()
        {
            Assert.True(_frames.TryTake(out EncodedVideoFrame? frame, Patience), "no video");
            KeyFrames += frame!.IsKeyFrame ? 1 : 0;
            if (!_decoder.Decode(frame))
            {
                return false;
            }

            double box = _decoder.AverageLuma(InBox.Left, InBox.Top, InBox.Width, InBox.Height);
            double beside = _decoder.AverageLuma(BesideBox.Left, BesideBox.Top, BesideBox.Width, BesideBox.Height);
            Assert.True(box > WhiteLuma - 6, $"picture {_decoder.Pictures}: the redaction is not there (luma {box:0.0})");
            Assert.True(Math.Abs(beside - RedLuma) < 6, $"picture {_decoder.Pictures}: beside the redaction the picture is not right (luma {beside:0.0}, not {RedLuma})");
            return true;
        }
    }
}
