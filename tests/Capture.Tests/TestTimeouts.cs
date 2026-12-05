using Capture.Audio;

namespace Capture.Tests;

/// <summary>How long tests wait for what happens on other threads before they give up.</summary>
internal static class TestTimeouts
{
    /// <summary>How long to wait for a running pipeline or camera: real encoders on a busy machine can be slow to start.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Waits for devices to finish opening and closing in the background, failing the test if they take longer than five seconds.</summary>
    public static void Settle(this AudioDeviceSupervisor devices) =>
        Assert.True(devices.WaitUntilSettled(TimeSpan.FromSeconds(5)), "devices are still opening or closing");
}
