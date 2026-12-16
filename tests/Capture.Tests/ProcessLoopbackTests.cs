using Capture.Audio;
using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>
/// Windows' process loopback (<see cref="ProcessLoopback"/>), by which the default playback
/// device's entry records what Windows plays without this program's own sound: callers who talk back.
/// </summary>
public sealed class ProcessLoopbackTests
{
    [Fact]
    public void Windows_is_asked_for_all_it_plays_but_the_sound_of_one_process_and_its_children()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19043))
        {
            return; // no process loopback before Windows 10 21H1
        }

        AUDIOCLIENT_ACTIVATION_PARAMS parameters = ProcessLoopback.Excluding(4242);

        Assert.Equal(AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, parameters.ActivationType);
        Assert.Equal(4242u, parameters.ProcessLoopbackParams.TargetProcessId);
        Assert.Equal(PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE, parameters.ProcessLoopbackParams.ProcessLoopbackMode);
    }

    [FactNeeding(Needs.AudioDevices | Needs.MediaFoundation)]
    public void What_Windows_plays_is_recorded_without_this_programs_own_sound()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19043))
        {
            return; // no process loopback before Windows 10 21H1
        }

        AudioDeviceInfo? speakers = AudioDevices.Enumerate().FirstOrDefault(device => device.Kind == AudioDeviceKind.Output && device.IsDefault);
        if (speakers is null)
        {
            return; // only recording devices here: nothing plays, so there is nothing to record
        }

        using IAudioSource source = AudioDevices.System.Open(speakers with { WithoutOwnSound = true }, new MediaClock());

        Assert.True(source.LeavesOutOwnSound, $"recorded as {source.Format}");
        Assert.Matches(@"^48000 Hz, 2 ch, 16-bit PCM, without this program's own sound$", source.Format);
        Assert.Equal((speakers.Name, AudioDeviceKind.Output), (source.Name, source.Kind));
        Thread.Sleep(500);
        Assert.Null(source.Failure);
    }
}
