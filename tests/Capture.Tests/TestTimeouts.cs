using Capture.Audio;

namespace Capture.Tests;

/// <summary>How long tests wait for what happens on other threads before they give up.</summary>
internal static class TestTimeouts
{
    /// <summary>
    /// How long to wait for what a background thread does at once, in memory: a state that changes, a
    /// stand-in device that opens, a client let go. It takes milliseconds; the rest is room for a
    /// loaded build machine.
    /// </summary>
    public static readonly TimeSpan Brief = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long to wait for what goes through the disk, Media Foundation or the network: files
    /// finished or moved, a stream's new encoder, a web request.
    /// </summary>
    public static readonly TimeSpan Slow = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for a running pipeline or camera: real encoders on a busy machine can be slow to start.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Waits for devices to finish opening and closing in the background, failing the test if they take longer than <see cref="Brief"/>.</summary>
    public static void Settle(this AudioDeviceSupervisor devices) =>
        Assert.True(devices.WaitUntilSettled(Brief), "devices are still opening or closing");
}
