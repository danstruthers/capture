using Capture.Audio;
using Capture.TalkBack;

namespace Capture.Tests;

/// <summary>
/// Which playback device callers who talk back are heard on (<see cref="CallerPlayback.Choose"/>):
/// one that is not recorded, Windows' default first; and, when every one is recorded, the default,
/// with a warning for the person at the PC.
/// </summary>
public sealed class CallerPlaybackTests
{
    private static readonly AudioDeviceInfo Microphone = new("mic", "Microphone", AudioDeviceKind.Input) { IsDefault = true };
    private static readonly AudioDeviceInfo Headset = new("headset", "Headset", AudioDeviceKind.Output);
    private static readonly AudioDeviceInfo Monitor = new("monitor", "Monitor speakers", AudioDeviceKind.Output);
    private static readonly AudioDeviceInfo Speakers = new("speakers", "Speakers", AudioDeviceKind.Output) { IsDefault = true };
    private static readonly AudioDeviceInfo[] Connected = [Microphone, Headset, Monitor, Speakers];

    [Fact]
    public void Callers_are_heard_on_the_default_playback_device_when_it_is_not_recorded()
    {
        CallerPlayback playback = CallerPlayback.Choose(Connected, recorded: []);

        Assert.Equal(("speakers", false), (playback.Device?.Id, playback.Recorded));
        Assert.Null(playback.Warning);
    }

    [Fact]
    public void Callers_are_heard_on_another_playback_device_when_the_default_one_is_recorded()
    {
        Assert.Equal(("headset", false), Chosen(CallerPlayback.Choose(Connected, recorded: ["speakers"])));
        Assert.Equal(("monitor", false), Chosen(CallerPlayback.Choose(Connected, recorded: ["speakers", "headset"])));
        Assert.Equal(("speakers", false), Chosen(CallerPlayback.Choose(Connected, recorded: ["headset", "monitor"])));
    }

    [Fact]
    public void When_every_playback_device_is_recorded_callers_are_heard_on_the_default_one_and_the_person_at_the_PC_is_told()
    {
        CallerPlayback playback = CallerPlayback.Choose(Connected, recorded: ["speakers", "headset", "monitor"]);

        Assert.Equal(("speakers", true), Chosen(playback));
        Assert.Equal("Callers' sound is being recorded: Speakers is recorded.", playback.Warning);
    }

    [Fact]
    public void Device_ids_are_compared_as_Windows_does_in_any_letter_case()
    {
        Assert.Equal(("headset", false), Chosen(CallerPlayback.Choose(Connected, recorded: ["SPEAKERS"])));
    }

    [Fact]
    public void Without_a_default_the_first_playback_device_listed_is_taken()
    {
        AudioDeviceInfo[] noDefault = [Headset, Monitor];

        Assert.Equal(("headset", false), Chosen(CallerPlayback.Choose(noDefault, recorded: [])));
        Assert.Equal(("monitor", false), Chosen(CallerPlayback.Choose(noDefault, recorded: ["headset"])));
        Assert.Equal(("headset", true), Chosen(CallerPlayback.Choose(noDefault, recorded: ["headset", "monitor"])));
    }

    [Fact]
    public void With_no_playback_device_known_Windows_default_is_used_and_nothing_is_said_to_be_recorded()
    {
        CallerPlayback playback = CallerPlayback.Choose([Microphone], recorded: ["mic"]);

        Assert.Equal((null, false), Chosen(playback));
        Assert.Null(playback.Warning);
        Assert.Equal(CallerPlayback.WindowsDefault, playback);
    }

    private static (string? Id, bool Recorded) Chosen(CallerPlayback playback) => (playback.Device?.Id, playback.Recorded);
}
