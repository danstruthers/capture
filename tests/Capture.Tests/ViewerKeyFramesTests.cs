using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// Key frames viewers ask of a stream's encoders (<see cref="ViewerKeyFrames"/>): at most one
/// every two seconds of the stream's own encoder, whose key frames go into the recording, and one
/// every half second of each encoder that serves only viewers, however many viewers ask.
/// </summary>
public sealed class ViewerKeyFramesTests
{
    [Fact]
    public void However_many_viewers_ask_the_recordings_encoder_makes_one_key_frame_every_two_seconds()
    {
        var time = new ManualClock();
        var keyFrames = new ViewerKeyFrames(time);

        // Six viewers on poor networks, asking every 100 ms for 4 s: two key frames, not 240.
        int allowed = 0;
        for (int step = 0; step < 40; step++)
        {
            for (int viewer = 0; viewer < 6; viewer++)
            {
                allowed += keyFrames.Allow("screen1", VideoEncoding.Full) ? 1 : 0;
            }

            time.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(2, allowed);
    }

    [Fact]
    public void Each_encoder_of_each_stream_is_held_to_its_own_interval()
    {
        var time = new ManualClock();
        var keyFrames = new ViewerKeyFrames(time);
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Full));
        Assert.True(keyFrames.Allow("screen2", VideoEncoding.Full));
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Reduced));
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Vp8));
        Assert.False(keyFrames.Allow("screen1", VideoEncoding.Vp8));

        // Half a second on, the encoders for viewers only may make another; the stream's own not yet.
        time.Advance(ViewerKeyFrames.LiveInterval);
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Reduced));
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Vp8));
        Assert.False(keyFrames.Allow("screen1", VideoEncoding.Full));

        time.Advance(ViewerKeyFrames.FullInterval - ViewerKeyFrames.LiveInterval);
        Assert.True(keyFrames.Allow("screen1", VideoEncoding.Full));
    }
}
