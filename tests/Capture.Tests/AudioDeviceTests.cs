using Capture.Audio;

namespace Capture.Tests;

/// <summary>
/// This PC's real audio devices: the list, looking devices up, and recording every one of them at
/// once through the mixer. Recording them is skipped on a machine without audio devices.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class AudioDeviceTests
{
    [Fact]
    public void Every_connected_device_is_listed_once_with_its_kind_and_the_defaults_marked()
    {
        IReadOnlyList<AudioDeviceInfo> devices = AudioDevices.Enumerate();

        Assert.Equal(devices.Count, devices.Select(device => device.Id).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, devices.Count), devices.Select(device => device.Number));
        Assert.True(devices.SkipWhile(device => device.Kind == AudioDeviceKind.Input).All(device => device.Kind == AudioDeviceKind.Output), "recording devices come first");
        Assert.All(devices, device => Assert.True(device.IsConnected && device.Name.Length > 0, device.ToString()));

        foreach (AudioDeviceKind kind in new[] { AudioDeviceKind.Input, AudioDeviceKind.Output })
        {
            AudioDeviceInfo[] ofKind = [.. devices.Where(device => device.Kind == kind)];
            string? defaultId = AudioDevices.GetDefaultId(kind);
            if (ofKind.Length == 0)
            {
                Assert.Null(defaultId);
            }
            else
            {
                Assert.Equal(defaultId, Assert.Single(ofKind, device => device.IsDefault).Id);
            }
        }

        foreach (AudioDeviceInfo device in devices)
        {
            Assert.Equal(device with { IsDefault = false, Number = 0 }, AudioDevices.Get(device.Id));
        }

        Assert.Null(AudioDevices.Get("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}"));
    }

    [Fact]
    public void A_device_is_found_by_its_number_or_its_name()
    {
        IReadOnlyList<AudioDeviceInfo> devices = AudioDevices.Enumerate();

        foreach (AudioDeviceInfo device in devices)
        {
            Assert.Equal(device, AudioDevices.Find(device.Number.ToString()));
            if (devices.Count(other => other.Name.Equals(device.Name, StringComparison.CurrentCultureIgnoreCase)) == 1)
            {
                Assert.Equal(device, AudioDevices.Find(device.Name.ToUpperInvariant())); // two devices of the same name need their numbers
            }
        }

        Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => AudioDevices.Find((devices.Count + 1).ToString())).Message);
        Assert.Contains("No audio device", Assert.Throws<ArgumentException>(() => AudioDevices.Find("no device is called this")).Message);
    }

    private static readonly AudioDeviceInfo[] Connected =
    [
        new("{in-1}", "Microphone (USB Audio)", AudioDeviceKind.Input) { Number = 1, IsDefault = true },
        new("{in-2}", "Microphone Array (Realtek)", AudioDeviceKind.Input) { Number = 2 },
        new("{out-1}", "Speakers (Realtek)", AudioDeviceKind.Output) { Number = 3, IsDefault = true },
        new("{out-2}", "Speakers", AudioDeviceKind.Output) { Number = 4 },
    ];

    private static readonly AudioDeviceInfo[] Unplugged = [new("{in-3}", "Headset (Bluetooth)", AudioDeviceKind.Input) { IsConnected = false }];

    [Theory]
    [InlineData("2", "{in-2}")]
    [InlineData("speakers", "{out-2}")]            // the exact name wins over the names that contain it
    [InlineData(" usb ", "{in-1}")]                // part of one name; spaces round it do not count
    [InlineData("{out-1}", "{out-1}")]             // its id, as the viewer's configure request gives it
    [InlineData("microphone   array", "{in-2}")]   // runs of spaces count as one, as for cameras
    [InlineData("headset", "{in-3}")]              // not connected: found among the unplugged ones, recorded once it is back
    public void A_device_is_found_by_number_exact_name_or_part_of_a_name(string selector, string id)
    {
        Assert.Equal(id, AudioDevices.Find(Connected, () => Unplugged, selector).Id);
    }

    [Theory]
    [InlineData("5", "Audio device 5 does not exist")]
    [InlineData("realtek", "matches 2 audio devices")]
    [InlineData("hdmi", "No audio device has a name containing \"hdmi\"")]
    public void A_device_that_is_not_there_or_not_named_clearly_is_reported(string selector, string expected)
    {
        Assert.Contains(expected, Assert.Throws<ArgumentException>(() => AudioDevices.Find(Connected, () => Unplugged, selector)).Message);
    }

    [Fact]
    public void The_unplugged_devices_are_looked_up_only_when_no_connected_one_matches()
    {
        int lookedUp = 0;
        IReadOnlyList<AudioDeviceInfo> Unplugged2()
        {
            lookedUp++;
            return Unplugged;
        }

        AudioDevices.Find(Connected, Unplugged2, "usb");
        AudioDevices.Find(Connected, Unplugged2, "1");
        Assert.Equal(0, lookedUp);
    }

    [FactNeeding(Needs.AudioDevices | Needs.MediaFoundation)]
    public void Every_device_can_be_recorded_at_once()
    {
        IReadOnlyList<AudioDeviceInfo> devices = AudioDevices.Enumerate();

        string[] selection = [.. devices.Select(device => device.Id), AudioSelection.DefaultInput, AudioSelection.DefaultOutput];
        selection = [.. selection.Where(entry => AudioSelection.KindOfDefault(entry) is not { } kind || devices.Any(device => device.Kind == kind))];

        var clock = new MediaClock();
        using var mixer = new AudioMixer(clock, new AudioDeviceSupervisor(clock, AudioDevices.System, selection));
        mixer.Start();
        mixer.SetActive(true);

        // They open in the background, side by side; some take seconds to wake up.
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(20)), "the devices are still opening after 20 s");
        IReadOnlyList<AudioEntryStatus> inputs = mixer.Devices.GetEntries();
        Assert.Equal(selection.Length, inputs.Count);
        Assert.All(inputs, input => Assert.True(input.State == AudioEntryState.Capturing, $"{input.Device?.Name ?? input.Id}: {input.State} {input.Problem}"));
        Assert.All(inputs, input => Assert.Matches(@"^\d+ Hz, \d+ ch, \d+-bit (float|PCM)$", input.Format));

        // The default entries share their devices' sources: every device is in the mix once.
        Assert.Equal(devices.Count, inputs.Select(input => input.Device!.Id).Distinct().Count());

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (mixer.FramesProduced < 25 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        Assert.True(mixer.FramesProduced >= 25, $"only {mixer.FramesProduced} frames in 3 s");

        // The mixer makes frames of silence too, so its count proves little: each device's audio
        // has to land where it was captured, at the present on the session clock. A recording
        // device always delivers; a playback device only while something plays.
        Thread.Sleep(1000);
        long now = PcmFormat.TimeToSample(clock.Now);
        foreach (IAudioSource source in mixer.Devices.Current.Sources)
        {
            long end = source.Timeline.End;
            if (source is RecordingDeviceSource || end >= 0)
            {
                long behindMs = (now - end) * 1000 / PcmFormat.SampleRate;
                Assert.True(Math.Abs(behindMs) <= 300, $"{source.Name}: its newest audio is {behindMs} ms away from the present (at sample {end}, the present is {now})");
            }
        }

        mixer.SetActive(false);
        Assert.All(mixer.Devices.GetEntries(), input => Assert.Equal(AudioEntryState.Idle, input.State));
        Assert.True(mixer.Devices.WaitUntilSettled(TimeSpan.FromSeconds(10)), "the devices are still closing after 10 s");
    }
}
