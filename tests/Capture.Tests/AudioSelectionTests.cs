using Capture.Audio;

namespace Capture.Tests;

/// <summary>Which audio devices a selection names: the default-device entries, names given in part, and what the command line adds.</summary>
public sealed class AudioSelectionTests
{
    private static readonly AudioDeviceInfo Microphone = new("mic", "Microphone", AudioDeviceKind.Input);
    private static readonly AudioDeviceInfo Speakers = new("speakers", "Speakers", AudioDeviceKind.Output);

    [Theory]
    [InlineData("none", new string[0])]
    [InlineData("microphone", new[] { AudioSelection.DefaultInput })]
    [InlineData("desktop", new[] { AudioSelection.DefaultOutput })]
    [InlineData("both", new[] { AudioSelection.DefaultInput, AudioSelection.DefaultOutput })]
    public void The_audio_sources_are_windows_default_devices(string name, string[] selection)
    {
        AudioSourceKind source = Enum.Parse<AudioSourceKind>(name, ignoreCase: true);

        Assert.Equal(selection, AudioSelection.For(source));
        Assert.Equal(source, AudioSelection.AsSource(selection));
        Assert.Equal(source, AudioSelection.AsSource([.. selection.Reverse()]));
    }

    [Fact]
    public void The_default_devices_stand_ins_are_known_in_any_letter_case_and_spelled_one_way()
    {
        Assert.Equal(AudioDeviceKind.Input, AudioSelection.KindOfDefault("Default-Input"));
        Assert.Equal(AudioDeviceKind.Output, AudioSelection.KindOfDefault("DEFAULT-OUTPUT"));
        Assert.Null(AudioSelection.KindOfDefault("{0.0.1.00000000}.{mic}"));

        Assert.Equal(
            [AudioSelection.DefaultInput, "Mic"],
            AudioSelection.Normalize([" Default-Input ", "Mic", "default-input", "mic", ""]));
    }

    [Fact]
    public void An_entry_is_labelled_by_the_device_it_stands_for()
    {
        var lower = new AudioDeviceInfo("mic2", "iPhone microphone", AudioDeviceKind.Input);

        Assert.Equal("the default recording device (Microphone)", AudioSelection.Label(AudioSelection.DefaultInput, Microphone));
        Assert.Equal("The default playback device", AudioSelection.Label(AudioSelection.DefaultOutput, null, startsSentence: true));
        Assert.Equal("iPhone microphone", AudioSelection.Label("mic2", lower, startsSentence: true)); // a name is left as it is
        Assert.Equal("Audio device {gone}", AudioSelection.Label("{gone}", null, startsSentence: true));
    }

    [Fact]
    public void A_device_is_found_by_its_whole_name_first_then_by_part_of_it()
    {
        AudioDeviceInfo headset = new("h", "Headset", AudioDeviceKind.Input);
        AudioDeviceInfo headsetMic = new("hm", "Headset Microphone", AudioDeviceKind.Input);

        Assert.Same(headset, AudioDevices.FindByName([headsetMic, headset], "headset"));
        Assert.Same(headsetMic, AudioDevices.FindByName([headsetMic, headset, Speakers], "micro"));
        Assert.Null(AudioDevices.FindByName([Microphone, Speakers], "headset"));
        Assert.Contains("matches 2", Assert.Throws<ArgumentException>(() => AudioDevices.FindByName([Microphone, headsetMic], "Micro")).Message);
    }

    [Fact]
    public void A_selection_of_particular_devices_is_no_audio_source()
    {
        Assert.Null(AudioSelection.AsSource(["mic"]));
        Assert.Null(AudioSelection.AsSource([AudioSelection.DefaultInput, "speakers"]));
    }

    [Fact]
    public void A_device_from_the_command_line_takes_the_place_of_the_default_of_its_kind()
    {
        Assert.Equal(["mic"], AudioSelection.FromOptions(AudioSourceKind.Microphone, [Microphone]));
        Assert.Equal([AudioSelection.DefaultOutput, "mic"], AudioSelection.FromOptions(AudioSourceKind.Both, [Microphone]));
        Assert.Equal([AudioSelection.DefaultInput, "speakers"], AudioSelection.FromOptions(AudioSourceKind.Microphone, [Speakers]));
        Assert.Equal(["mic", "speakers"], AudioSelection.FromOptions(AudioSourceKind.Both, [Microphone, Speakers, Microphone]));
        Assert.Equal(["speakers"], AudioSelection.FromOptions(AudioSourceKind.None, [Speakers]));
        Assert.Equal([AudioSelection.DefaultInput], AudioSelection.FromOptions(AudioSourceKind.Microphone, []));
    }

    [Fact]
    public void Repeated_and_empty_entries_are_dropped()
    {
        Assert.Equal(["a", "b"], AudioSelection.Normalize(["a", " b ", "", "A", "b"]));
    }
}
