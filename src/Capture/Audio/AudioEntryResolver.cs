using System.Diagnostics.CodeAnalysis;

namespace Capture.Audio;

/// <summary>The device an entry of the audio selection stands for right now, and why it cannot be recorded if it cannot.</summary>
/// <param name="Device">The device; null when the entry stands for none (an unknown ID, or no default device).</param>
/// <param name="Problem">Why it cannot be recorded; null when it can.</param>
internal readonly record struct AudioEntryResolution(AudioDeviceInfo? Device, string? Problem)
{
    /// <summary>Whether the entry can be recorded: then it has a device, and no problem.</summary>
    [MemberNotNullWhen(true, nameof(Device))]
    public bool CanRecord => Problem is null && Device is not null;

    /// <summary>An entry that stands for <paramref name="device"/>, which can be recorded.</summary>
    public static AudioEntryResolution Recordable(AudioDeviceInfo device) => new(device, null);

    /// <summary>An entry that cannot be recorded, because of <paramref name="problem"/>; <paramref name="device"/> is null when it stands for none.</summary>
    public static AudioEntryResolution NotRecordable(AudioDeviceInfo? device, string problem) => new(device, problem);
}

/// <summary>
/// Works out which device each entry of an audio selection stands for: a device by its ID, or
/// Windows' default recording or playback device as it is now (<see cref="AudioSelection.DefaultInput"/>,
/// <see cref="AudioSelection.DefaultOutput"/>).
/// <para>Threads: any.</para>
/// </summary>
internal sealed class AudioEntryResolver(IAudioEndpoints endpoints)
{
    /// <summary>Which device <paramref name="entry"/> stands for right now, or why it stands for none that can be recorded. Never throws.</summary>
    public AudioEntryResolution Resolve(string entry)
    {
        try
        {
            if (AudioSelection.KindOfDefault(entry) is { } kind)
            {
                string? id = endpoints.GetDefaultId(kind);
                AudioDeviceInfo? device = id is null ? null : endpoints.Get(id);
                return device is null
                    ? AudioEntryResolution.NotRecordable(null, $"there is no {AudioDevices.Describe(kind)}")
                    : AudioEntryResolution.Recordable(device);
            }

            AudioDeviceInfo? known = endpoints.Get(entry);
            return known is null ? AudioEntryResolution.NotRecordable(null, "Windows has no audio device with this ID")
                : !known.IsConnected ? AudioEntryResolution.NotRecordable(known, "not connected")
                : AudioEntryResolution.Recordable(known);
        }
        catch (Exception ex)
        {
            return AudioEntryResolution.NotRecordable(null, ex.Message);
        }
    }

    /// <summary>Each entry of <paramref name="selection"/>, resolved.</summary>
    public Dictionary<string, AudioEntryResolution> ResolveAll(IEnumerable<string> selection)
    {
        var resolved = new Dictionary<string, AudioEntryResolution>(AudioDevices.IdComparer);
        foreach (string entry in selection)
        {
            resolved[entry] = Resolve(entry);
        }

        return resolved;
    }
}
