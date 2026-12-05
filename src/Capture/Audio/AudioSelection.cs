namespace Capture.Audio;

/// <summary>The audio sources of --audio-source: shorthands for Windows' default devices.</summary>
internal enum AudioSourceKind
{
    None,
    Microphone,
    Desktop,
    Both,
}

/// <summary>
/// What the audio is recorded from: a list of entries, each either an audio device's ID or one of
/// two stand-ins for Windows' default recording and playback device. A stand-in follows the
/// default when it changes; it and the device it stands for are recorded only once.
/// </summary>
internal static class AudioSelection
{
    /// <summary>The stand-in for Windows' default recording device.</summary>
    public const string DefaultInput = "default-input";

    /// <summary>The stand-in for Windows' default playback device.</summary>
    public const string DefaultOutput = "default-output";

    /// <summary>More than anyone would select; a limit on what a viewer can send.</summary>
    public const int MaxEntries = 64;

    /// <summary>The stand-in for Windows' default device of a kind.</summary>
    public static string DefaultFor(AudioDeviceKind kind) => kind == AudioDeviceKind.Input ? DefaultInput : DefaultOutput;

    /// <summary>
    /// An entry for people: "the default recording device (Microphone (USB Audio))", or the
    /// device's name. <paramref name="startsSentence"/> capitalizes the words added, not a name.
    /// </summary>
    /// <param name="device">The device the entry stands for now; null if none (no default device, or an ID Windows does not know).</param>
    public static string Label(string entry, AudioDeviceInfo? device, bool startsSentence = false)
    {
        string label = KindOfDefault(entry) is { } kind
            ? device is null ? $"the default {AudioDevices.Describe(kind)}" : $"the default {AudioDevices.Describe(kind)} ({device.Name})"
            : device?.Name ?? $"audio device {entry}";
        return startsSentence && device?.Name != label ? char.ToUpperInvariant(label[0]) + label[1..] : label;
    }

    /// <summary>
    /// Which default device a stand-in stands for, or null for a device ID. Letter case does not
    /// matter, as it does not for device IDs (<see cref="AudioDevices.IdComparer"/>).
    /// </summary>
    public static AudioDeviceKind? KindOfDefault(string entry) =>
        AudioDevices.IdComparer.Equals(entry, DefaultInput) ? AudioDeviceKind.Input
        : AudioDevices.IdComparer.Equals(entry, DefaultOutput) ? AudioDeviceKind.Output
        : null;

    /// <summary>The selection an <c>--audio-source</c> stands for.</summary>
    public static string[] For(AudioSourceKind source) => source switch
    {
        AudioSourceKind.Microphone => [DefaultInput],
        AudioSourceKind.Desktop => [DefaultOutput],
        AudioSourceKind.Both => [DefaultInput, DefaultOutput],
        _ => [],
    };

    /// <summary>The audio source a selection amounts to, or null when it names particular devices.</summary>
    public static AudioSourceKind? AsSource(IReadOnlyCollection<string> selection)
    {
        foreach (AudioSourceKind source in Enum.GetValues<AudioSourceKind>())
        {
            string[] entries = For(source);
            if (entries.Length == selection.Count && entries.All(selection.Contains))
            {
                return source;
            }
        }

        return null;
    }

    /// <summary>
    /// The selection the command line asks for: the default devices of <paramref name="source"/>
    /// and the given <paramref name="devices"/>. A recording device given takes the place of the
    /// default recording device, a playback device that of the default playback device.
    /// </summary>
    public static string[] FromOptions(AudioSourceKind source, IEnumerable<AudioDeviceInfo> devices)
    {
        List<AudioDeviceInfo> chosen = [.. devices.DistinctBy(device => device.Id, AudioDevices.IdComparer)];
        var selection = new List<string>(For(source).Where(entry => !chosen.Any(device => DefaultFor(device.Kind) == entry)));
        selection.AddRange(chosen.Select(device => device.Id));
        return [.. selection];
    }

    /// <summary>
    /// Trims the entries, spells the stand-ins as <see cref="DefaultInput"/> and
    /// <see cref="DefaultOutput"/> are, and drops empty and repeated entries, keeping the order.
    /// </summary>
    public static string[] Normalize(IEnumerable<string> entries) =>
        [.. entries
            .Select(entry => entry.Trim())
            .Select(entry => KindOfDefault(entry) is { } kind ? DefaultFor(kind) : entry)
            .Where(entry => entry.Length > 0)
            .Distinct(AudioDevices.IdComparer)];
}
