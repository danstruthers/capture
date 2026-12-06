using Capture.Audio;

namespace Capture.Tests;

/// <summary>
/// The audio's timing, on a clock the test moves itself: which windows the mixer mixes when, what
/// it does after a stall, devices too loud together, a device that fails; when a device that will
/// not open is tried again, and how long one may take to open. Nothing here waits for real time to
/// pass.
/// </summary>
public sealed class AudioTimingTests : IDisposable
{
    private readonly FakeAudioEndpoints _endpoints = new();
    private readonly ManualClock _clock = new(MediaClock.FromSeconds(10));
    private AudioMixer? _mixer;
    private AudioDeviceSupervisor? _devices;

    public void Dispose()
    {
        _endpoints.OpenAll();
        _mixer?.Dispose();
        _devices?.Dispose();
    }

    [Fact]
    public void Each_window_is_mixed_once_and_only_when_it_is_complete()
    {
        AudioMixer mixer = SteppedMixer(("mic", 1000));
        Assert.Null(mixer.MixNext()); // the first call starts at the present: nothing is complete yet

        _clock.Advance(TimeSpan.FromMilliseconds(100));
        AudioFrame[] frames = MixAll(mixer);

        Assert.Equal(5, frames.Length); // 100 ms is five 20 ms frames
        Assert.All(frames.Zip(frames.Skip(1)), pair => Assert.Equal(pair.First.Timestamp + PcmFormat.FrameDuration, pair.Second.Timestamp));
        Assert.All(frames, frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));

        // Nothing is mixed again until more time has passed.
        Assert.Null(mixer.MixNext());
    }

    [Fact]
    public void After_a_short_stall_the_mixer_catches_up_and_after_a_long_one_it_starts_again_at_the_present()
    {
        AudioMixer mixer = SteppedMixer(("mic", 1000));
        mixer.MixNext();
        _clock.Advance(TimeSpan.FromMilliseconds(40));
        long last = MixAll(mixer)[^1].Timestamp;

        // A second's stall: every window in it is mixed, none skipped.
        _clock.Advance(TimeSpan.FromSeconds(1));
        AudioFrame[] caughtUp = MixAll(mixer);
        Assert.Equal(PcmFormat.FramesPerSecond, caughtUp.Length);
        Assert.Equal(last + PcmFormat.FrameDuration, caughtUp[0].Timestamp);
        last = caughtUp[^1].Timestamp;

        // Three seconds: too long to catch up with (more than MaxFramesBehind). The mixer skips to the present.
        Assert.True(3 * PcmFormat.FramesPerSecond > AudioMixer.MaxFramesBehind);
        _clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(MixAll(mixer));
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        AudioFrame resumed = Assert.Single(MixAll(mixer));
        Assert.InRange(resumed.Timestamp - last, MediaClock.FromSeconds(2.9), MediaClock.FromSeconds(3.1));
    }

    [Theory]
    [InlineData(30000, PeakLimiter.Ceiling)]
    [InlineData(-30000, -PeakLimiter.Ceiling)]
    public void Devices_too_loud_together_are_limited_rather_than_clipped_or_wrapped_round(short level, short mixed)
    {
        // A steady level from the start: the limiter holds it at the ceiling (-1 dBFS).
        AudioMixer mixer = SteppedMixer(("mic", level), ("line", level));
        mixer.MixNext();
        _clock.Advance(TimeSpan.FromMilliseconds(20));

        Assert.All(Assert.Single(MixAll(mixer)).Samples, sample => Assert.Equal(mixed, sample));
    }

    [Fact]
    public void A_device_that_failed_is_left_out_of_the_mix_at_once()
    {
        AudioMixer mixer = SteppedMixer(("mic", 1000), ("line", 200));
        mixer.MixNext();
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.All(Assert.Single(MixAll(mixer)).Samples, sample => Assert.Equal(1200, sample));

        // Before the next check replaces it, what it recorded is no longer to be trusted.
        _endpoints.Unplug("line");
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.All(Assert.Single(MixAll(mixer)).Samples, sample => Assert.Equal(1000, sample));
    }

    [Fact]
    public void A_device_that_will_not_open_is_tried_again_after_twice_as_long_each_time_up_to_a_limit()
    {
        _endpoints.Add("busy", AudioDeviceKind.Input).FailsToOpen = true;
        AudioDeviceSupervisor devices = Supervisor(["busy"], maxRetryDelay: TimeSpan.FromSeconds(10));
        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(1, _endpoints.TimesTried("busy"));

        // Tried again after 2 s, then 4, then 8, then never more than 10 apart.
        int tries = 1;
        foreach (int seconds in new[] { 2, 4, 8, 10, 10 })
        {
            Check(after: TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(100));
            Assert.Equal(tries, _endpoints.TimesTried("busy"));

            Check(after: TimeSpan.FromMilliseconds(100));
            Assert.Equal(++tries, _endpoints.TimesTried("busy"));
        }
    }

    [Fact]
    public void A_device_that_opens_but_fails_soon_after_is_not_reopened_at_once_but_one_that_worked_for_a_while_is()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input);
        AudioDeviceSupervisor devices = Supervisor(["mic"]);
        devices.SetActive(true);
        devices.Settle();

        // It fails five seconds in: it had not proved itself, so it waits before the next try.
        Check(after: TimeSpan.FromSeconds(5));
        _endpoints.Unplug("mic");
        _endpoints.Plug("mic");
        Check(after: TimeSpan.Zero);
        Assert.Equal(1, _endpoints.TimesOpened("mic"));
        Check(after: TimeSpan.FromSeconds(2));
        Assert.Equal(2, _endpoints.TimesOpened("mic"));

        // This time it records for a minute: when it fails then, it is opened again straight away.
        Check(after: TimeSpan.FromMinutes(1));
        _endpoints.Unplug("mic");
        _endpoints.Plug("mic");
        Check(after: TimeSpan.Zero);
        Assert.Equal(3, _endpoints.TimesOpened("mic"));
    }

    [Fact]
    public void A_newly_chosen_device_that_does_not_answer_in_time_is_refused_and_the_selection_stays()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input);
        _endpoints.Add("asleep", AudioDeviceKind.Input).HeldBack = true;
        AudioDeviceSupervisor devices = Supervisor(["mic"], openTimeout: TimeSpan.FromMilliseconds(200));
        devices.SetActive(true);
        devices.Settle();

        RefusedException refusal = Assert.Throws<RefusedException>(() => devices.SetSelection(["mic", "asleep"]));

        Assert.Contains("asleep cannot be recorded: it did not respond within 0.2 s.", refusal.Message);
        Assert.Equal(["mic"], devices.Selection);

        // Should it answer after all, it is closed again rather than left open.
        _endpoints.OpenAll();
        Assert.True(SpinWait.SpinUntil(() => _endpoints.OpenIds.SequenceEqual(["mic"]) && _endpoints.TimesOpened("asleep") == 1, TestTimeouts.Brief), string.Join(", ", _endpoints.OpenIds));
    }

    [Fact]
    public void Audio_that_arrives_late_for_a_window_already_written_overwrites_it_and_carries_on_from_there()
    {
        var timeline = new AudioTimeline();
        short[] first = new short[PcmFormat.SamplesPerFrame * 10];
        Array.Fill(first, (short)100);
        timeline.Write(MediaClock.FromSeconds(1), first);

        // A source that jumps back more than the jitter it is allowed (a clock that was reset).
        short[] again = new short[PcmFormat.SamplesPerFrame];
        Array.Fill(again, (short)7);
        timeline.Write(MediaClock.FromSeconds(1), again);

        Assert.Equal(PcmFormat.TimeToSample(MediaClock.FromSeconds(1)) + again.Length, timeline.End);
        short[] read = new short[PcmFormat.SamplesPerFrame];
        timeline.Read(PcmFormat.TimeToSample(MediaClock.FromSeconds(1)), read);
        Assert.All(read, sample => Assert.Equal(7, sample));
    }

    [Fact]
    public void Blocks_written_one_after_another_follow_on_without_a_gap()
    {
        var timeline = new AudioTimeline();
        long start = MediaClock.FromSeconds(2);
        var writer = timeline.WriterFrom(start);

        // A resampler hands its output back in pieces of any size.
        byte[] block = new byte[2 * 37];
        for (int i = 0; i < 37; i++)
        {
            BitConverter.TryWriteBytes(block.AsSpan(2 * i), (short)i);
        }

        writer(block);
        writer(block);

        Assert.Equal(PcmFormat.TimeToSample(start) + 74, timeline.End);
        short[] read = new short[74];
        timeline.Read(PcmFormat.TimeToSample(start), read);
        Assert.Equal([.. Enumerable.Range(0, 37).Select(i => (short)i), .. Enumerable.Range(0, 37).Select(i => (short)i)], read);
    }

    /// <summary>A mixer that is not started, so that the test steps it with MixNext, with these devices open.</summary>
    private AudioMixer SteppedMixer(params (string Id, short Level)[] devices)
    {
        foreach ((string id, short level) in devices)
        {
            _endpoints.Add(id, AudioDeviceKind.Input).Level = level;
        }

        _mixer = new AudioMixer(_clock.Media, Supervisor([.. devices.Select(device => device.Id)]));
        _devices = null; // the mixer owns it
        _mixer.SetActive(true);
        _mixer.Devices.Settle();
        return _mixer;
    }

    private AudioDeviceSupervisor Supervisor(string[] selection, TimeSpan? openTimeout = null, TimeSpan? maxRetryDelay = null) =>
        _devices = new AudioDeviceSupervisor(_clock.Media, _endpoints, selection, Timeout.InfiniteTimeSpan, _clock, openTimeout, maxRetryDelay);

    /// <summary>Moves the clock on, then looks at the devices as the periodic check would.</summary>
    private void Check(TimeSpan after)
    {
        _clock.Advance(after);
        _devices!.RefreshDevices();
        _devices!.Settle();
    }

    private static AudioFrame[] MixAll(AudioMixer mixer)
    {
        var frames = new List<AudioFrame>();
        while (mixer.MixNext() is { } frame)
        {
            frames.Add(frame);
        }

        return [.. frames];
    }
}
