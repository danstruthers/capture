using System.Collections.Concurrent;
using Capture.Audio;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>
/// Callers talking back (<see cref="TalkBackCallers"/>): what each sends is decoded and goes to this
/// PC's speakers and a window of their own, never anywhere else; the person at the PC can mute a
/// caller or close their window, and the indicators know who is talking back.
/// </summary>
public sealed unsafe class TalkBackCallersTests
{
    private readonly FakeTalkBackOutput _output = new();
    private readonly ManualClock _clock = new(TimeSpan.FromHours(1).Ticks);

    [Fact]
    public void A_callers_sound_is_played_and_makes_them_one_who_is_talking_back()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(7, () => "Ada Admin");
        Assert.Null(callers.StateOf(7));

        feed.Audio(WebRtcAudioCodec.G711, MuLaw(1000, 160));
        (long caller, short[] samples) = _output.NextSound();
        Assert.Equal(7L, caller);
        Assert.Equal(PcmFormat.SamplesPerFrame, samples.Length);

        TalkBackState state = callers.StateOf(7)!;
        Assert.True(state.Sound);
        Assert.False(state.Video);
        Assert.False(state.Muted);

        // Quiet for a while: no longer talking back.
        _clock.Advance(TalkBackCallers.QuietAfter + TimeSpan.FromSeconds(1));
        Assert.Null(callers.StateOf(7));
    }

    [Fact]
    public void Each_time_a_caller_starts_talking_back_again_it_has_a_new_number()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed ada = callers.Join(1, () => "Ada");
        using CallerFeed bob = callers.Join(2, () => "Bob");
        ada.Audio(WebRtcAudioCodec.G711, MuLaw(0, 160));
        long first = callers.StateOf(1)!.Number;
        _clock.Advance(TimeSpan.FromSeconds(1));
        ada.Audio(WebRtcAudioCodec.G711, MuLaw(0, 160));
        Assert.Equal(first, callers.StateOf(1)!.Number);

        bob.Audio(WebRtcAudioCodec.G711, MuLaw(0, 160));
        long second = callers.StateOf(2)!.Number;
        Assert.True(second > first);

        _clock.Advance(TalkBackCallers.QuietAfter + TimeSpan.FromSeconds(1));
        ada.Audio(WebRtcAudioCodec.G711, MuLaw(0, 160));
        Assert.True(callers.StateOf(1)!.Number > second);
    }

    [Fact]
    public void A_muted_caller_is_not_played_until_unmuted_and_what_was_waiting_is_dropped()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(3, () => "Bob");
        feed.Audio(WebRtcAudioCodec.G711, MuLaw(1000, 160));
        _output.NextSound();

        callers.Mute(3, true);
        Assert.Contains(3L, _output.Silenced);
        feed.Audio(WebRtcAudioCodec.G711, MuLaw(1000, 160));
        Assert.False(_output.HasSound);
        Assert.True(callers.StateOf(3)!.Muted);
        Assert.True(callers.StateOf(3)!.Sound); // still talking back, only not heard

        callers.Mute(3, false);
        feed.Audio(WebRtcAudioCodec.G711, MuLaw(1000, 160));
        Assert.Equal(3L, _output.NextSound().Caller);
    }

    [Fact]
    public void A_callers_video_is_shown_in_their_window_named_for_them()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(4, () => "Front desk (400001)");
        foreach (byte[] frame in Vp8Frames(3))
        {
            feed.Video(VideoCodecsEnum.VP8, frame);
        }

        (long caller, string name, DecodedPicture picture) = _output.NextPicture();
        Assert.Equal((4L, "Front desk (400001)"), (caller, name));
        Assert.Equal((64, 48), (picture.Width, picture.Height));
        Assert.True(callers.StateOf(4)!.Video);
    }

    [Fact]
    public void A_frame_that_cannot_be_decoded_asks_the_caller_for_a_key_frame()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(5, () => "Carol");
        using var asked = new SemaphoreSlim(0);
        feed.KeyFrameWanted += () => asked.Release();

        feed.Video(VideoCodecsEnum.VP8, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        Assert.True(asked.Wait(TestTimeouts.Patience), "no key frame was asked for");
    }

    [Fact]
    public void A_window_the_person_closed_stays_closed_until_they_ask_for_it_again()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(6, () => "Dan");
        byte[][] frames = Vp8Frames(4);
        feed.Video(VideoCodecsEnum.VP8, frames[0]);
        _output.NextPicture();

        callers.HideVideo(6);
        Assert.Contains(6L, _output.Closed);
        Assert.True(callers.StateOf(6)!.VideoHidden);
        feed.Video(VideoCodecsEnum.VP8, frames[1]);
        feed.Video(VideoCodecsEnum.VP8, frames[2]);
        Assert.False(_output.HasPicture(TimeSpan.FromMilliseconds(300)));

        callers.ShowVideo(6);
        feed.Video(VideoCodecsEnum.VP8, frames[3]);
        Assert.Equal(6L, _output.NextPicture().Caller);
        Assert.False(callers.StateOf(6)!.VideoHidden);
    }

    [Fact]
    public void A_caller_who_stops_talking_back_or_leaves_has_their_window_closed_and_sound_dropped()
    {
        var callers = new TalkBackCallers(_output, _clock);
        CallerFeed feed = callers.Join(8, () => "Eve");
        feed.Video(VideoCodecsEnum.VP8, Vp8Frames(1)[0]);
        _output.NextPicture();

        feed.Stop();
        Assert.Contains(8L, _output.Closed);
        Assert.Contains(8L, _output.Silenced);
        Assert.Null(callers.StateOf(8));

        _output.Closed.Clear();
        feed.Dispose();
        Assert.Contains(8L, _output.Closed);
    }

    [Fact]
    public void A_window_whose_caller_sent_no_video_for_a_while_is_closed()
    {
        var callers = new TalkBackCallers(_output, _clock);
        using CallerFeed feed = callers.Join(9, () => "Fay");
        feed.Video(VideoCodecsEnum.VP8, Vp8Frames(1)[0]);
        _output.NextPicture();

        callers.Tick();
        Assert.DoesNotContain(9L, _output.Closed);

        _clock.Advance(TalkBackCallers.QuietAfter + TimeSpan.FromSeconds(1));
        callers.Tick();
        Assert.Contains(9L, _output.Closed);
    }

    [Fact]
    public void Muting_and_closing_a_caller_who_is_not_there_does_nothing()
    {
        var callers = new TalkBackCallers(_output, _clock);
        callers.Mute(99, true);
        callers.HideVideo(99);
        callers.ShowVideo(99);
        Assert.Null(callers.StateOf(99));
    }

    private static byte[] MuLaw(short value, int count) => [.. Enumerable.Repeat(MuLawEncoder.LinearToMuLawSample(value), count)];

    /// <summary>VP8 frames of a small grey picture, a key frame first.</summary>
    internal static byte[][] Vp8Frames(int count)
    {
        const int width = 64;
        const int height = 48;
        using var encoder = new Vp8Encoder(width, height, 200_000, keyFrameInterval: 600);
        byte[] y = [.. Enumerable.Repeat((byte)128, width * height)];
        byte[] uv = [.. Enumerable.Repeat((byte)128, width / 2 * (height / 2))];
        var frames = new byte[count][];
        fixed (byte* py = y)
        fixed (byte* puv = uv)
        {
            for (int i = 0; i < count; i++)
            {
                y[i] ^= 0x20;
                frames[i] = encoder.Encode(py, puv, puv, width, width / 2, i * 333_333L, 333_333, keyFrame: i == 0)?.Data
                    ?? throw new Xunit.Sdk.XunitException("the encoder left a picture out");
            }
        }

        return frames;
    }
}

/// <summary>Where callers' sound and pictures would go at the PC: kept, for a test to look at.</summary>
internal sealed class FakeTalkBackOutput : ITalkBackOutput
{
    private readonly BlockingCollection<(long Caller, short[] Samples)> _sound = [];
    private readonly BlockingCollection<(long Caller, string Name, DecodedPicture Picture)> _pictures = [];

    /// <summary>The callers whose waiting sound was dropped, in order.</summary>
    public ConcurrentQueue<long> Silenced { get; } = new();

    /// <summary>The callers whose window was closed, in order.</summary>
    public ConcurrentQueue<long> Closed { get; } = new();

    public bool HasSound => _sound.Count > 0;

    public void Play(long caller, ReadOnlySpan<short> samples) => _sound.Add((caller, samples.ToArray()));

    public void Silence(long caller) => Silenced.Enqueue(caller);

    public void Show(long caller, string name, DecodedPicture picture) => _pictures.Add((caller, name, picture));

    public void Close(long caller) => Closed.Enqueue(caller);

    public (long Caller, short[] Samples) NextSound() =>
        _sound.TryTake(out var sound, TestTimeouts.Patience) ? sound : throw new TimeoutException("No sound was played.");

    /// <summary>The next sound played for <paramref name="caller"/>, passing over the others'.</summary>
    public short[] NextSoundFrom(long caller)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
        while (DateTime.UtcNow < deadline) // also while another caller's, or the ringback, plays on
        {
            if (_sound.TryTake(out var sound, TimeSpan.FromMilliseconds(100)) && sound.Samples is not null && sound.Caller == caller)
            {
                return sound.Samples;
            }
        }

        throw new TimeoutException($"No sound was played for {caller}.");
    }

    /// <summary>Whether any sound played so far, whoever sent it, is as <paramref name="expected"/> says; forgets what it looked at.</summary>
    public bool Hears(Func<short[], bool> expected)
    {
        while (_sound.TryTake(out var sound))
        {
            if (expected(sound.Samples))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Forgets the sound played so far.</summary>
    public void Drain() => Hears(_ => false);

    public (long Caller, string Name, DecodedPicture Picture) NextPicture() =>
        _pictures.TryTake(out var picture, TestTimeouts.Patience) ? picture : throw new TimeoutException("No picture was shown.");

    public bool HasPicture(TimeSpan within) => _pictures.TryTake(out _, within);
}
