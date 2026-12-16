using Capture.Audio;

namespace Capture.TalkBack;

/// <summary>
/// Where callers who talk back are heard at this PC (<see cref="CallerSpeakers"/>), and whether
/// that playback device is recorded with what it plays, so that callers' sound is in the recording
/// and viewers hear it. Chosen by <see cref="Choose"/>, again whenever the devices or what is
/// recorded change.
/// </summary>
/// <param name="Device">The playback device; null for Windows' default when no playback device is known.</param>
/// <param name="Recorded">Whether it is recorded with this program's own sound: callers are then recorded.</param>
internal sealed record CallerPlayback(AudioDeviceInfo? Device, bool Recorded)
{
    /// <summary>Windows' default playback device, as no other is known; nothing is said to be recorded.</summary>
    public static CallerPlayback WindowsDefault { get; } = new(null, false);

    /// <summary>What the person at this PC is told while callers are recorded: "Callers' sound is being recorded: Speakers is recorded."; null while they are not.</summary>
    public string? Warning => Recorded ? $"Callers' sound is being recorded: {Device?.Name ?? "the playback device"} is recorded." : null;

    /// <summary>
    /// The first playback device of <paramref name="connected"/> that is not <paramref name="recorded"/>,
    /// Windows' default first, then the others in the order given. When every one is recorded,
    /// callers are still heard, on the default (or the first), and recorded: the person at this PC
    /// is told (<see cref="Warning"/>) rather than not hearing them at all.
    /// </summary>
    /// <param name="connected">The audio devices connected now; recording devices are passed over.</param>
    /// <param name="recorded">The IDs of the playback devices recorded with this program's own sound (<see cref="AudioDeviceSupervisor.PlaybackRecordedWithOwnSound"/>).</param>
    public static CallerPlayback Choose(IEnumerable<AudioDeviceInfo> connected, IEnumerable<string> recorded)
    {
        var taken = new HashSet<string>(recorded, AudioDevices.IdComparer);
        AudioDeviceInfo[] outputs = [.. connected.Where(device => device.Kind == AudioDeviceKind.Output).OrderByDescending(device => device.IsDefault)];
        return outputs.FirstOrDefault(device => !taken.Contains(device.Id)) is { } free ? new CallerPlayback(free, false)
            : outputs.Length > 0 ? new CallerPlayback(outputs[0], true)
            : WindowsDefault;
    }
}
