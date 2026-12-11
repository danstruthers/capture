using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The encoders the pipeline's H.264 thread feeds besides the stream's own (<see cref="LiveEncoder"/>,
/// <see cref="Vp8LiveEncoder"/>): the update thread lets one go once it has finished, while the
/// H.264 thread may be about to ask it for a picture. Asked after that, it says it wants none and
/// takes none, and never throws, which would fail the stream and its recording.
/// </summary>
public sealed unsafe class LiveEncoderDisposalTests
{
    private static readonly H264EncoderConfig Config = new(640, 360, 30, 2_000_000, 60, H264Profile.Baseline);

    [Fact]
    public void A_live_encoder_let_go_wants_no_picture_and_takes_none()
    {
        var live = new LiveEncoder("screen1", () => Config, EncoderPreference.Software, null, TimeProvider.System, 1_000_000, _ => { });
        live.Dispose();
        AssertLetGo(() => live.WantsFrame, () => live.Offer(null, 0), live.Skipped, () => live.FramesDropped);
    }

    [Fact]
    public void A_vp8_encoder_let_go_wants_no_picture_and_takes_none()
    {
        var vp8 = new Vp8LiveEncoder("screen1", () => Config, TimeProvider.System, 1_000_000, _ => { });
        vp8.Dispose();
        AssertLetGo(() => vp8.WantsFrame, () => vp8.Offer(null, 0), vp8.Skipped, () => vp8.FramesDropped);
    }

    private static void AssertLetGo(Func<bool> wantsFrame, Action offer, Action skipped, Func<long> dropped)
    {
        // Never started, so not finished either: it is the queue that has to answer.
        Assert.False(wantsFrame());
        offer();
        skipped();
        Assert.Equal(2, dropped());
    }
}
