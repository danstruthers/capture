using Capture.Audio;

namespace Capture.Tests;

/// <summary>
/// Which devices are open when, with stand-in devices: the selection, the default-device entries,
/// refusals, and devices that are slow, stop or will not open. AudioDeviceTests does the same with
/// this PC's real devices.
/// </summary>
public sealed class AudioDeviceSupervisorTests : IDisposable
{
    private readonly FakeAudioEndpoints _endpoints = new();
    private AudioDeviceSupervisor? _devices;

    public void Dispose()
    {
        _endpoints.OpenAll(); // a test that holds a device back must not hold up the shutdown
        _devices?.Dispose();
    }

    // The periodic check is off: each test calls RefreshDevices itself, so that no timer runs a check in between.
    private AudioDeviceSupervisor Devices(params string[] selection) =>
        _devices = new AudioDeviceSupervisor(new MediaClock(), _endpoints, selection, checkInterval: Timeout.InfiniteTimeSpan);

    private static AudioEntryState[] States(AudioDeviceSupervisor devices) => [.. devices.GetEntries().Select(entry => entry.State)];

    [Fact]
    public void Selected_devices_are_open_only_while_active()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("line", AudioDeviceKind.Input);
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true);
        AudioDeviceSupervisor devices = Devices("mic", "speakers");

        Assert.Empty(_endpoints.OpenIds);
        Assert.Equal([AudioEntryState.Idle, AudioEntryState.Idle], States(devices));

        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(["mic", "speakers"], _endpoints.OpenIds);
        Assert.Equal([AudioEntryState.Capturing, AudioEntryState.Capturing], States(devices));
        Assert.Equal(["mic", "speakers"], devices.Current.Sources.Select(source => source.Name).Order());

        devices.SetSelection(["speakers", "line"]);
        devices.Settle();
        Assert.Equal(["line", "speakers"], _endpoints.OpenIds);
        Assert.Equal(1, _endpoints.TimesOpened("speakers")); // kept open, not opened again

        devices.SetActive(false);
        devices.Settle();
        Assert.Empty(_endpoints.OpenIds);
        Assert.Empty(devices.Current.Sources);
        Assert.Equal(["speakers", "line"], devices.Selection);
    }

    [Fact]
    public void A_default_entry_shares_its_device_and_moves_when_the_windows_default_does()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("headset", AudioDeviceKind.Input);
        AudioDeviceSupervisor devices = Devices(AudioSelection.DefaultInput, "mic");

        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(["mic"], _endpoints.OpenIds);
        Assert.All(devices.GetEntries(), entry => Assert.Equal(("mic", AudioEntryState.Capturing), (entry.Device?.Id, entry.State)));

        _endpoints.SetDefault(AudioDeviceKind.Input, "headset");
        devices.RefreshDevices();
        devices.Settle();
        Assert.Equal(["headset", "mic"], _endpoints.OpenIds);
        Assert.Equal("headset", devices.GetEntries()[0].Device?.Id);
    }

    [Fact]
    public void The_default_playback_entry_leaves_out_this_programs_own_sound_unless_a_playback_device_is_named()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true);
        _endpoints.Add("headset", AudioDeviceKind.Output);
        AudioDeviceSupervisor devices = Devices(AudioSelection.DefaultInput, AudioSelection.DefaultOutput);
        Assert.Empty(devices.PlaybackRecordedWithOwnSound()); // nor while idle

        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(["mic", "speakers"], _endpoints.OpenIds);
        Assert.Equal((false, true), (_endpoints.OpenWithoutOwnSound("mic"), _endpoints.OpenWithoutOwnSound("speakers")));
        Assert.Empty(devices.PlaybackRecordedWithOwnSound());
        Assert.All(devices.GetEntries(), entry => Assert.Equal(AudioEntryState.Capturing, entry.State));

        // A playback device named as well: every playback device is recorded as all it plays, as
        // the named one has to be, so that nothing it plays is recorded twice.
        devices.SetSelection([AudioSelection.DefaultInput, AudioSelection.DefaultOutput, "headset"]);
        devices.Settle();
        Assert.Equal(["headset", "mic", "speakers"], _endpoints.OpenIds);
        Assert.Equal((false, false), (_endpoints.OpenWithoutOwnSound("speakers"), _endpoints.OpenWithoutOwnSound("headset")));
        Assert.Equal(2, _endpoints.TimesOpened("speakers"));
        Assert.Equal(["headset", "speakers"], devices.PlaybackRecordedWithOwnSound().Order());

        devices.SetSelection([AudioSelection.DefaultOutput]);
        devices.Settle();
        Assert.Equal(["speakers"], _endpoints.OpenIds);
        Assert.Equal(true, _endpoints.OpenWithoutOwnSound("speakers"));
        Assert.Empty(devices.PlaybackRecordedWithOwnSound());
    }

    [Fact]
    public void The_default_playback_device_named_as_well_is_recorded_once_with_this_programs_own_sound()
    {
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true);
        AudioDeviceSupervisor devices = Devices(AudioSelection.DefaultOutput, "speakers");
        Assert.Equal(["speakers"], devices.PlaybackRecordedWithOwnSound()); // already while idle: as soon as anything is recorded, they are

        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(["speakers"], _endpoints.OpenIds);
        Assert.Equal(false, _endpoints.OpenWithoutOwnSound("speakers"));
        Assert.Equal(["speakers"], devices.PlaybackRecordedWithOwnSound());
    }

    [Fact]
    public void A_playback_device_recorded_with_this_programs_own_sound_after_all_counts_as_such()
    {
        _endpoints.Add("speakers", AudioDeviceKind.Output, isDefault: true).KeepsOwnSound = true;
        AudioDeviceSupervisor devices = Devices(AudioSelection.DefaultOutput);
        Assert.Empty(devices.PlaybackRecordedWithOwnSound());

        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(true, _endpoints.OpenWithoutOwnSound("speakers")); // asked, but Windows could not
        Assert.Equal(["speakers"], devices.PlaybackRecordedWithOwnSound());
    }

    [Fact]
    public void A_device_that_cannot_be_recorded_is_refused_and_the_selection_stays_as_it_was()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("busy", AudioDeviceKind.Input).FailsToOpen = true;
        _endpoints.Add("unplugged", AudioDeviceKind.Output).Connected = false;
        AudioDeviceSupervisor devices = Devices("mic");
        devices.SetActive(true);
        devices.Settle();

        Assert.Contains("busy cannot be recorded", Assert.Throws<RefusedException>(() => devices.SetSelection(["busy"])).Message);
        Assert.Contains("not connected", Assert.Throws<RefusedException>(() => devices.SetSelection(["mic", "unplugged"])).Message);
        Assert.Throws<RefusedException>(() => devices.SetSelection(["no-such-device"]));
        Assert.Contains("no playback device", Assert.Throws<RefusedException>(() => devices.SetSelection([AudioSelection.DefaultOutput])).Message);

        devices.Settle();
        Assert.Equal(["mic"], devices.Selection);
        Assert.Equal(["mic"], _endpoints.OpenIds);
        Assert.Equal([AudioEntryState.Capturing], States(devices));
    }

    [Fact]
    public void A_selection_can_be_checked_without_opening_or_changing_anything()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("busy", AudioDeviceKind.Input).FailsToOpen = true;
        _endpoints.Add("unplugged", AudioDeviceKind.Output).Connected = false;
        AudioDeviceSupervisor devices = Devices("mic");
        devices.SetActive(true);
        devices.Settle();

        devices.Check(["mic", "busy"]); // that it fails to open is only found out by opening it
        Assert.Contains("not connected", Assert.Throws<RefusedException>(() => devices.Check(["mic", "unplugged"])).Message);
        Assert.Throws<RefusedException>(() => devices.Check(["no-such-device"]));
        Assert.Throws<RefusedException>(() => devices.Check([.. Enumerable.Range(0, AudioSelection.MaxEntries + 1).Select(i => $"device{i}")]));

        devices.Settle();
        Assert.Equal(["mic"], devices.Selection);
        Assert.Equal(["mic"], _endpoints.OpenIds);
    }

    [Fact]
    public async Task A_slow_device_does_not_hold_up_the_others()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        _endpoints.Add("monitor", AudioDeviceKind.Output, isDefault: true).HeldBack = true;
        AudioDeviceSupervisor devices = Devices("mic", "monitor");

        // Turning audio on returns while a device is still opening (held back until OpenAll, below);
        // if it waited for that device, this would time out.
        await Task.Run(() => devices.SetActive(true)).WaitAsync(TestTimeouts.Brief);

        Assert.True(SpinWait.SpinUntil(() => devices.GetEntries()[0].State == AudioEntryState.Capturing, TestTimeouts.Brief));
        Assert.Equal(AudioEntryState.Starting, devices.GetEntries()[1].State);

        _endpoints.OpenAll();
        devices.Settle();
        Assert.Equal([AudioEntryState.Capturing, AudioEntryState.Capturing], States(devices));
    }

    [Fact]
    public void A_device_that_does_not_answer_counts_as_unavailable_and_is_recorded_if_it_does()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true).HeldBack = true;
        var time = new ManualClock(); // moved on by the test, so that a busy machine cannot use up the open timeout early
        AudioDeviceSupervisor devices = _devices = new AudioDeviceSupervisor(
            new MediaClock(), _endpoints, ["mic"], checkInterval: Timeout.InfiniteTimeSpan, time: time, openTimeout: TimeSpan.FromSeconds(1));

        devices.SetActive(true);
        Assert.Equal(AudioEntryState.Starting, devices.GetEntries()[0].State);

        time.Advance(TimeSpan.FromSeconds(1));
        devices.RefreshDevices();
        AudioEntryStatus waiting = devices.GetEntries()[0];
        Assert.Equal(AudioEntryState.Unavailable, waiting.State);
        Assert.Contains("has not answered", waiting.Problem);
        Assert.Equal(1, _endpoints.TimesTried("mic")); // not opened again alongside the one that hangs

        _endpoints.OpenAll();
        devices.Settle();
        Assert.Equal(AudioEntryState.Capturing, devices.GetEntries()[0].State);
    }

    [Fact]
    public void A_device_that_will_not_open_is_tried_again_later_rather_than_at_every_check()
    {
        _endpoints.Add("busy", AudioDeviceKind.Input).FailsToOpen = true;
        AudioDeviceSupervisor devices = Devices("busy"); // accepted while idle: nothing is opened yet
        devices.SetActive(true);
        devices.Settle();

        AudioEntryStatus status = Assert.Single(devices.GetEntries());
        Assert.Equal((AudioEntryState.Unavailable, "Another program is using it."), (status.State, status.Problem));

        devices.RefreshDevices();
        devices.Settle();
        Assert.Equal(1, _endpoints.TimesTried("busy"));

        // Turning audio off and on again gives it a fresh try.
        _endpoints.Device("busy").FailsToOpen = false;
        devices.SetActive(false);
        devices.SetActive(true);
        devices.Settle();
        Assert.Equal([AudioEntryState.Capturing], States(devices));
        Assert.Equal(2, _endpoints.TimesTried("busy"));
    }

    [Fact]
    public void A_device_that_fails_as_soon_as_it_opens_waits_before_each_new_try()
    {
        _endpoints.Add("flaky", AudioDeviceKind.Input).StopsWhenOpened = true;
        AudioDeviceSupervisor devices = Devices("flaky");
        devices.SetActive(true);
        devices.Settle();
        Assert.Equal(1, _endpoints.TimesOpened("flaky"));

        // The check finds it stopped. It had not been recording for long, so it is not opened
        // again straight away, nor at the next check.
        devices.RefreshDevices();
        devices.Settle();
        devices.RefreshDevices();
        devices.Settle();
        Assert.Equal(1, _endpoints.TimesOpened("flaky"));
        Assert.Equal([AudioEntryState.Unavailable], States(devices));
    }

    [Fact]
    public void A_device_that_stops_is_shown_as_unavailable_and_opened_again_when_it_is_back()
    {
        _endpoints.Add("mic", AudioDeviceKind.Input, isDefault: true);
        AudioDeviceSupervisor devices = Devices("mic");
        devices.SetActive(true);
        devices.Settle();

        _endpoints.Unplug("mic");
        devices.RefreshDevices();
        devices.Settle();
        AudioEntryStatus status = Assert.Single(devices.GetEntries());
        Assert.Equal((AudioEntryState.Unavailable, "not connected"), (status.State, status.Problem));
        Assert.Empty(_endpoints.OpenIds);

        _endpoints.Plug("mic");
        devices.RefreshDevices();
        devices.Settle();
        Assert.Equal([AudioEntryState.Capturing], States(devices));
        Assert.Equal(2, _endpoints.TimesOpened("mic"));
    }
}
