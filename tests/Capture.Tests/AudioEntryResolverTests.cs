using Capture.Audio;

namespace Capture.Tests;

/// <summary>Which device each entry of the audio selection stands for (<see cref="AudioEntryResolver"/>), on stand-in devices.</summary>
public sealed class AudioEntryResolverTests
{
    [Fact]
    public void An_entry_stands_for_its_device_or_Windows_default_and_says_why_when_it_cannot_be_recorded()
    {
        var devices = new FakeAudioEndpoints();
        devices.Add("mic", AudioDeviceKind.Input, isDefault: true);
        devices.Add("headset", AudioDeviceKind.Input);
        devices.Unplug("headset");
        var resolver = new AudioEntryResolver(devices);

        AudioEntryResolution mic = resolver.Resolve(AudioSelection.DefaultInput);
        Assert.True(mic.CanRecord);
        Assert.Equal("mic", mic.Device.Id);

        Assert.Equal((false, "there is no playback device"), (resolver.Resolve(AudioSelection.DefaultOutput).CanRecord, resolver.Resolve(AudioSelection.DefaultOutput).Problem));
        AudioEntryResolution unplugged = resolver.Resolve("headset");
        Assert.Equal(("headset", "not connected"), (unplugged.Device?.Id, unplugged.Problem));
        Assert.Equal("Windows has no audio device with this ID", resolver.Resolve("nothing").Problem);

        Assert.Equal(["default-input", "headset"], resolver.ResolveAll(["default-input", "headset"]).Keys);
    }
}
