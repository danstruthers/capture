using System.Collections.Concurrent;
using Capture.Audio;

namespace Capture.Tests;

/// <summary>The mix itself, from stand-in devices that each record a constant level.</summary>
public sealed class AudioMixerTests : IDisposable
{
    private readonly FakeAudioEndpoints _endpoints = new();
    private readonly MediaClock _clock = new();
    private readonly BlockingCollection<AudioFrame> _frames = new();
    private AudioMixer? _mixer;

    public void Dispose()
    {
        _mixer?.Dispose();
        _frames.Dispose();
    }

    /// <summary>A mixer for the selection, running, with its frames going to <see cref="_frames"/>.</summary>
    private AudioMixer StartMixing(params string[] selection) => StartMixing(null, selection);

    private AudioMixer StartMixing(PauseTimeline? pauses, params string[] selection) => StartMixing(pauses, null, selection);

    private AudioMixer StartMixing(PauseTimeline? pauses, Privacy? privacy, params string[] selection)
    {
        _mixer = new AudioMixer(_clock, new AudioDeviceSupervisor(_clock, _endpoints, selection, checkInterval: Timeout.InfiniteTimeSpan), pauses, privacy);
        _mixer.FrameMixed += _frames.Add;
        _mixer.Start();
        _mixer.SetActive(true);
        return _mixer;
    }

    [Fact]
    public void Each_selected_device_is_in_the_mix_once()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true).Level = -300;
        _endpoints.Add("headphones", AudioDeviceKind.Output).Level = 5000;

        // The microphone is selected twice, by its own entry and as the default; it is mixed in once.
        AudioMixer mixer = StartMixing(AudioSelection.DefaultInput, "mic", "speakers");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "devices are still opening");

        // Frames from before both devices were open may hold only one of them; take recent ones.
        while (_frames.TryTake(out _))
        {
        }

        for (int i = 0; i < 5; i++)
        {
            Assert.True(_frames.TryTake(out AudioFrame? frame, TimeSpan.FromSeconds(2)), "no audio frames");
            Assert.All(frame!.Samples, sample => Assert.Equal(700, sample));
        }
    }

    [Fact]
    public void Audio_captured_during_a_pause_is_silence()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        var pauses = new PauseTimeline(_clock);
        AudioMixer mixer = StartMixing(pauses, "mic");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "the device is still opening");

        // Frames from before the device was open are silent anyway; start from one that is not.
        while (_frames.TryTake(out _))
        {
        }

        Assert.True(_frames.TryTake(out AudioFrame? first, TimeSpan.FromSeconds(2)), "no audio frames");
        Assert.All(first!.Samples, sample => Assert.Equal(1000, sample));

        long before = _clock.Now;
        pauses.Begin(PauseReason.Pci);
        long began = _clock.Now;
        Thread.Sleep(200);
        long beforeEnd = _clock.Now;
        pauses.End();
        long ended = _clock.Now;

        // Mixed a little behind real time, so some of these come after the pause ended.
        var heard = new List<AudioFrame>();
        while (heard.Count == 0 || heard[^1].Timestamp < ended + 5 * PcmFormat.FrameDuration)
        {
            Assert.True(_frames.TryTake(out AudioFrame? frame, TimeSpan.FromSeconds(2)), "no audio frames");
            heard.Add(frame!);
        }

        long end(AudioFrame frame) => frame.Timestamp + PcmFormat.FrameDuration;
        Assert.All(heard.Where(frame => frame.Timestamp >= began && end(frame) <= beforeEnd), frame => Assert.All(frame.Samples, sample => Assert.Equal(0, sample)));
        Assert.All(heard.Where(frame => end(frame) <= before || frame.Timestamp >= ended), frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));
        Assert.Contains(heard, frame => frame.Timestamp >= began && end(frame) <= beforeEnd);
    }

    [Fact]
    public void A_handler_that_throws_does_not_end_the_mixing()
    {
        _mixer = new AudioMixer(_clock, new AudioDeviceSupervisor(_clock, _endpoints, [], checkInterval: Timeout.InfiniteTimeSpan));
        int calls = 0;
        _mixer.FrameMixed += _ =>
        {
            if (Interlocked.Increment(ref calls) <= 3)
            {
                throw new InvalidOperationException("a handler broke");
            }
        };
        _mixer.FrameMixed += _frames.Add;
        _mixer.Start();
        _mixer.SetActive(true);

        // The frames the handler threw on are lost to the handlers after it; the mixing goes on.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(_frames.TryTake(out _, TimeSpan.FromSeconds(2)), "the mixing stopped");
        }

        Assert.True(calls > 5);
    }

    [Fact]
    public void Nothing_selected_is_silence()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        StartMixing();

        Assert.True(_frames.TryTake(out AudioFrame? frame, TimeSpan.FromSeconds(2)), "no audio frames");
        Assert.All(frame!.Samples, sample => Assert.Equal(0, sample));
        Assert.Empty(_endpoints.OpenIds);
    }

    [Fact]
    public void Frames_follow_each_other_without_gaps_while_devices_come_and_go()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true).Level = 200;
        AudioMixer mixer = StartMixing("mic");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "devices are still opening");
        while (_frames.TryTake(out _))
        {
        }

        mixer.Devices.SetSelection(["speakers"]);
        mixer.Devices.SetSelection(["mic", "speakers"]);
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "devices are still opening or closing");

        // Half a second of frames, from before the changes on.
        var frames = new List<AudioFrame>();
        while (frames.Count < 25)
        {
            Assert.True(_frames.TryTake(out AudioFrame? frame, TimeSpan.FromSeconds(2)), "no audio frames");
            frames.Add(frame!);
        }

        Assert.All(frames.Zip(frames.Skip(1)), pair => Assert.Equal(PcmFormat.FrameDuration, pair.Second.Timestamp - pair.First.Timestamp));

        // And now both are in the mix.
        while (_frames.TryTake(out _))
        {
        }

        Assert.True(_frames.TryTake(out AudioFrame? latest, TimeSpan.FromSeconds(2)), "no audio frames");
        Assert.All(latest!.Samples, sample => Assert.Equal(1200, sample));
    }

    [Fact]
    public void A_redaction_of_card_details_mutes_the_sound_and_one_of_the_display_only_does_not()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        var privacy = new Privacy(_clock);
        AudioMixer mixer = StartMixing(null, privacy, "mic");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "the device is still opening");

        privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Display);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));

        Redaction pci = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Pci);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(0, sample)));

        privacy.Remove(pci.Id);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));
    }

    [Fact]
    public void The_microphones_and_the_speakers_are_paused_each_on_their_own()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true).Level = 200;
        var privacy = new Privacy(_clock);
        AudioMixer mixer = StartMixing(null, privacy, "mic", "speakers");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "devices are still opening");
        Assert.All(FramesFromNow(3), frame => Assert.All(frame.Samples, sample => Assert.Equal(1200, sample)));

        privacy.Microphone.Begin(PauseReason.Pci);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(200, sample)));

        privacy.Speakers.Begin(PauseReason.Privacy);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(0, sample)));

        privacy.Microphone.End();
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));
    }

    /// <summary>The next frames that begin after now (the mixer runs a little behind real time).</summary>
    private List<AudioFrame> FramesFromNow(int count)
    {
        long now = _clock.Now;
        var frames = new List<AudioFrame>();
        while (frames.Count < count)
        {
            Assert.True(_frames.TryTake(out AudioFrame? frame, TimeSpan.FromSeconds(2)), "no audio frames");
            if (frame!.Timestamp >= now)
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    [Fact]
    public void A_redaction_that_garbles_the_sound_garbles_it_and_one_that_mutes_it_wins()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).Level = 1000;
        var privacy = new Privacy(_clock);
        AudioMixer mixer = StartMixing(null, privacy, "mic");
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "the device is still opening");

        Redaction garbled = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Pci, new RedactionLook(RedactionVideo.Blur), RedactionAudio.Garble);
        List<AudioFrame> wah = FramesFromNow(10);
        short[] heard = [.. wah.Skip(5).SelectMany(frame => frame.Samples)];
        Assert.DoesNotContain(heard, sample => sample == 1000); // the sound is replaced (a steady level is no voice: the garble of it is silence)

        Redaction muted = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Sensitive);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(0, sample)));

        privacy.Remove(muted.Id);
        privacy.Remove(garbled.Id);
        Assert.All(FramesFromNow(5), frame => Assert.All(frame.Samples, sample => Assert.Equal(1000, sample)));
    }
}
