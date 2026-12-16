using System.Collections.Concurrent;
using Capture.Audio;
using Capture.TalkBack;

namespace Capture.Tests;

/// <summary>
/// The speakers that play callers' sound (<see cref="CallerSpeakers"/>): a stream to the playback
/// device opens when a caller's sound comes, takes the callers' sound added together, and closes
/// after a quiet spell. A fake stream stands in for the device, so nothing is played.
/// </summary>
public sealed class CallerSpeakersTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Nothing_is_opened_until_a_caller_is_heard_and_then_their_sound_is_played()
    {
        var device = new FakeDevice();
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromSeconds(30));
        Thread.Sleep(100);
        Assert.Equal(0, device.Opened);

        speakers.Play(1, Tone(1000, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Played.Any(sample => sample == 1000), Timeout), "the caller's sound was not played");
        Assert.Equal(1, device.Opened);
    }

    [Fact]
    public void After_a_quiet_spell_the_stream_closes_and_the_next_sound_opens_it_again()
    {
        var device = new FakeDevice();
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromMilliseconds(200));
        speakers.Play(1, Tone(500, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Closed == 1, Timeout), "the stream did not close after the quiet spell");

        speakers.Play(2, Tone(700, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Opened == 2 && device.Played.Any(sample => sample == 700), Timeout), "the stream did not open again");
    }

    [Fact]
    public void A_caller_silenced_is_not_heard_any_more()
    {
        var device = new FakeDevice(holdRoom: true);
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromSeconds(30));
        speakers.Play(1, Tone(900, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Opened == 1, Timeout));
        speakers.Silence(1);
        device.GiveRoom();
        Thread.Sleep(200);
        Assert.DoesNotContain((short)900, device.Played);
    }

    [Fact]
    public void A_device_that_cannot_be_opened_drops_the_sound_and_is_tried_again_for_later_sound()
    {
        var device = new FakeDevice { Failures = 1 };
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromSeconds(30), retryAfter: TimeSpan.FromMilliseconds(100));
        speakers.Play(1, Tone(300, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Attempts == 1, Timeout));
        Thread.Sleep(300);
        Assert.Equal(1, device.Attempts); // not tried again and again for sound that is not there

        speakers.Play(1, Tone(400, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Played.Any(sample => sample == 400), Timeout), "the device was not tried again");
        Assert.DoesNotContain((short)300, device.Played);
    }

    [Fact]
    public void Moved_to_another_device_the_stream_closes_and_callers_go_on_in_a_new_one()
    {
        var device = new FakeDevice();
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromSeconds(30));
        speakers.Play(1, Tone(1000, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Played.Any(sample => sample == 1000), Timeout));

        speakers.Reopen();
        Assert.True(SpinWait.SpinUntil(() => device.Closed == 1, Timeout), "the stream was not closed");

        speakers.Play(1, Tone(800, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Opened == 2 && device.Played.Any(sample => sample == 800), Timeout), "callers did not go on in a new stream");
        Assert.Equal(1, device.Closed);
    }

    [Fact]
    public void Moved_while_nothing_plays_nothing_is_opened_until_a_caller_is_heard()
    {
        var device = new FakeDevice();
        using var speakers = new CallerSpeakers(device.Open, closeAfter: TimeSpan.FromSeconds(30));
        speakers.Reopen();
        Thread.Sleep(100);
        Assert.Equal(0, device.Opened);

        speakers.Play(1, Tone(600, CallerMix.Prebuffer * 2));
        Assert.True(SpinWait.SpinUntil(() => device.Played.Any(sample => sample == 600), Timeout));
        Thread.Sleep(100);
        Assert.Equal((1, 0), (device.Opened, device.Closed)); // the move asked for before is not made again
    }

    private static short[] Tone(short value, int count) => Enumerable.Repeat(value, count).ToArray();

    /// <summary>A playback device that takes 10 ms of sound every 10 ms, and keeps what it was given.</summary>
    private sealed class FakeDevice(bool holdRoom = false)
    {
        private readonly ManualResetEventSlim _room = new(!holdRoom);
        private int _opened;
        private int _closed;
        private int _attempts;

        public ConcurrentQueue<short> Played { get; } = new();

        public int Opened => Volatile.Read(ref _opened);

        public int Closed => Volatile.Read(ref _closed);

        public int Attempts => Volatile.Read(ref _attempts);

        public int Failures { get; set; }

        public void GiveRoom() => _room.Set();

        public ICallerRenderStream Open()
        {
            Interlocked.Increment(ref _attempts);
            if (Failures > 0)
            {
                Failures--;
                throw new InvalidOperationException("no playback device");
            }

            Interlocked.Increment(ref _opened);
            return new Stream(this);
        }

        private sealed class Stream(FakeDevice device) : ICallerRenderStream
        {
            public int WaitForRoom(TimeSpan timeout)
            {
                if (!device._room.Wait(timeout))
                {
                    return 0;
                }

                Thread.Sleep(10);
                return PcmFormat.SampleRate / 100;
            }

            public void Write(ReadOnlySpan<short> samples)
            {
                foreach (short sample in samples)
                {
                    device.Played.Enqueue(sample);
                }
            }

            public void Dispose() => Interlocked.Increment(ref device._closed);
        }
    }
}
