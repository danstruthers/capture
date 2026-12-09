using Capture.Video;

namespace Capture.Tests;

/// <summary>What the status line says about a stream, from two readings of its counters.</summary>
public sealed class StatusLineTests
{
    private static readonly VideoStats Start = new(
        FramesCaptured: 100, FramesEncoded: 90, FramesDropped: 1, KeyFrames: 2, BytesEncoded: 500_000,
        JpegFrames: 10, JpegBytes: 100_000, CaptureMs: 300, ConvertMs: 200, EncodeMs: 500, JpegMs: 150,
        CopyMs: 50, DeliverMs: 20, LatencyMs: 4_000, JpegReplaced: 3, FramesUnchanged: 40);

    [Fact]
    public void Each_time_is_an_average_per_frame_over_the_interval()
    {
        // Two seconds: 60 frames captured, 50 encoded, 20 JPEG pictures of which 5 were replaced unencoded.
        VideoStats now = Start with
        {
            FramesCaptured = 160, FramesEncoded = 140, BytesEncoded = 750_000, JpegFrames = 30, JpegBytes = 300_000,
            CaptureMs = 420, CopyMs = 80, ConvertMs = 300, EncodeMs = 750, DeliverMs = 30, LatencyMs = 6_250, JpegMs = 350, JpegReplaced = 8,
        };

        Assert.Equal(
            "screen1 30.0 fps, capture 2.0 ms, copy 0.5 ms, H.264 1000 kbit/s (convert 2.0 ms, encode 5.0 ms, deliver 0.2 ms, 45 ms behind), " +
            "JPEG 10.0 fps 800 kbit/s (10.0 ms, 5 replaced by newer ones before they were encoded)",
            StatusLine.DescribeStream("screen1", now, Start, seconds: 2));
    }

    [Fact]
    public void Outputs_that_made_nothing_are_left_out_and_a_stream_that_captured_nothing_says_nothing()
    {
        VideoStats now = Start with { FramesCaptured = 130, CaptureMs = 330, CopyMs = 53, FramesDropped = 4 };

        Assert.Equal("screen1 30.0 fps, capture 1.0 ms, copy 0.1 ms, dropped 3", StatusLine.DescribeStream("screen1", now, Start, seconds: 1));
        Assert.Null(StatusLine.DescribeStream("screen1", Start, Start, seconds: 1));
    }

    [Fact]
    public void A_stream_with_a_live_encoder_for_slow_networks_says_so()
    {
        VideoStats now = Start with { FramesCaptured = 130, CaptureMs = 330, CopyMs = 53, LiveEncoding = true };

        Assert.Equal("screen1 30.0 fps, capture 1.0 ms, copy 0.1 ms, and a second encoder for slow networks", StatusLine.DescribeStream("screen1", now, Start, seconds: 1));
    }

    [Fact]
    public void A_stream_with_a_vp8_encoder_for_vp8_viewers_says_so()
    {
        VideoStats now = Start with { FramesCaptured = 130, CaptureMs = 330, CopyMs = 53, Vp8Encoding = true };

        Assert.Equal("screen1 30.0 fps, capture 1.0 ms, copy 0.1 ms, and a VP8 encoder for VP8 viewers", StatusLine.DescribeStream("screen1", now, Start, seconds: 1));
    }

    [Fact]
    public void A_stream_whose_pictures_take_the_GPU_path_says_how_many()
    {
        VideoStats now = Start with { FramesCaptured = 130, CaptureMs = 330, CopyMs = 53, GpuFrames = 30, GpuPath = true };

        Assert.Equal("screen1 30.0 fps, capture 1.0 ms, copy 0.1 ms, GPU path 30.0 fps", StatusLine.DescribeStream("screen1", now, Start, seconds: 1));
    }

    [Fact]
    public void A_stream_whose_picture_stood_still_says_how_much_of_the_time()
    {
        VideoStats now = Start with { FramesCaptured = 130, FramesUnchanged = 67, CaptureMs = 330, CopyMs = 53 };

        Assert.StartsWith("screen1 30.0 fps (90% unchanged), capture 1.0 ms", StatusLine.DescribeStream("screen1", now, Start, seconds: 1));
    }
}
