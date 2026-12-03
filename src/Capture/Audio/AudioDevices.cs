using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

internal enum AudioDeviceKind
{
    /// <summary>A recording device: a microphone, line in, ...</summary>
    Input,

    /// <summary>A playback device, recorded as what it plays (loopback).</summary>
    Output,
}

/// <summary>An audio device as Windows knows it.</summary>
/// <param name="Id">The endpoint ID, which stays the same for as long as the device is installed.</param>
internal sealed record AudioDeviceInfo(string Id, string Name, AudioDeviceKind Kind)
{
    /// <summary>Whether it is plugged in and enabled, so that it can be recorded.</summary>
    public bool IsConnected { get; init; } = true;

    /// <summary>
    /// Whether it was Windows' default device of its kind when <see cref="AudioDevices.Enumerate"/>
    /// listed it. Only that list says: a device looked up by ID (<see cref="AudioDevices.Get"/>) is never marked default.
    /// </summary>
    public bool IsDefault { get; init; }

    /// <summary>Its number in <see cref="AudioDevices.Enumerate"/> (and --list-devices), from 1; 0 for a device looked up by ID.</summary>
    public int Number { get; init; }
}

/// <summary>What the mixer needs from the audio devices. Tests put their own devices in its place.</summary>
internal interface IAudioEndpoints
{
    /// <summary>The ID of Windows' default device of a kind, or null when there is none.</summary>
    string? GetDefaultId(AudioDeviceKind kind);

    /// <summary>The device with this ID, connected or not; null when Windows does not know it.</summary>
    AudioDeviceInfo? Get(string id);

    /// <summary>Starts recording from a connected device. Throws if that cannot be done.</summary>
    IAudioSource Open(AudioDeviceInfo device, MediaClock clock);
}

/// <summary>
/// The audio devices of this PC, through Core Audio: the same devices, names and IDs as Windows'
/// sound settings. Recording devices are recorded through Media Foundation, playback devices by
/// WASAPI loopback.
/// </summary>
internal static unsafe class AudioDevices
{
    public static readonly IAudioEndpoints System = new SystemEndpoints();

    public static StringComparer IdComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>"recording device" or "playback device".</summary>
    public static string Describe(AudioDeviceKind kind) => kind == AudioDeviceKind.Input ? "recording device" : "playback device";

    /// <summary>The connected devices: recording devices, then playback devices, each kind by name, numbered from 1.</summary>
    public static IReadOnlyList<AudioDeviceInfo> Enumerate()
    {
        List<AudioDeviceInfo> devices = List((uint)DEVICE.DEVICE_STATE_ACTIVE);
        return
        [
            .. devices
                .OrderBy(device => device.Kind)
                .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select((device, index) => device with { Number = index + 1 }),
        ];
    }

    /// <summary>The devices Windows knows in the given states (DEVICE_STATE_ACTIVE and the others), unnumbered.</summary>
    private static List<AudioDeviceInfo> List(uint states) =>
        WithEnumerator(enumerator =>
        {
            string? defaultInput = GetDefaultId(enumerator, AudioDeviceKind.Input);
            string? defaultOutput = GetDefaultId(enumerator, AudioDeviceKind.Output);
            var found = new List<AudioDeviceInfo>();

            // eAll: the collection holds both kinds.
            IMMDeviceCollection* collection = null;
            Check(enumerator->EnumAudioEndpoints(EDataFlow.eAll, states, &collection), "list the audio devices");
            try
            {
                uint count = 0;
                Check(collection->GetCount(&count), "list the audio devices");
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice* device = null;
                    if (collection->Item(i, &device).FAILED)
                    {
                        continue;
                    }

                    try
                    {
                        if (Read(device) is { } info)
                        {
                            string? defaultId = info.Kind == AudioDeviceKind.Input ? defaultInput : defaultOutput;
                            found.Add(info with { IsDefault = IdComparer.Equals(info.Id, defaultId) });
                        }
                    }
                    finally
                    {
                        Com.Release(device);
                    }
                }
            }
            finally
            {
                Com.Release(collection);
            }

            return found;
        });

    /// <summary>The device with this ID, connected or not; null when Windows does not know it.</summary>
    public static AudioDeviceInfo? Get(string id) => WithEnumerator(enumerator =>
    {
        if (string.IsNullOrWhiteSpace(id) || Wasapi.GetDevice(enumerator, id, out IMMDevice* device).FAILED)
        {
            return null;
        }

        try
        {
            return Read(device);
        }
        finally
        {
            Com.Release(device);
        }
    });

    /// <summary>The ID of Windows' default device of a kind, or null when there is none.</summary>
    public static string? GetDefaultId(AudioDeviceKind kind) => WithEnumerator(enumerator => GetDefaultId(enumerator, kind));

    /// <summary>
    /// A device by its number in <see cref="Enumerate"/> or by its name or part of it. A name is
    /// looked for among the connected devices first, then among those that are unplugged or
    /// disabled: such a device (<see cref="AudioDeviceInfo.IsConnected"/> false) is recorded once
    /// it is back. Numbers count connected devices only. Throws <see cref="ArgumentException"/> if
    /// the selector matches no device or several.
    /// </summary>
    public static AudioDeviceInfo Find(string selector) => Find(Enumerate(), () => List(Wasapi.DisconnectedStates), selector);

    /// <summary><see cref="Find(string)"/> among these devices: the connected ones, and (asked for only when needed) those that are not.</summary>
    internal static AudioDeviceInfo Find(IReadOnlyList<AudioDeviceInfo> connected, Func<IReadOnlyList<AudioDeviceInfo>> disconnected, string selector)
    {
        string text = selector.Trim();
        if (int.TryParse(text, out int number))
        {
            return connected.FirstOrDefault(device => device.Number == number)
                ?? throw new ArgumentException($"Audio device {number} does not exist.");
        }

        return FindByName(connected, text)
            ?? FindByName(disconnected(), text)
            ?? throw new ArgumentException($"No audio device has a name containing \"{text}\".");
    }

    /// <summary>The device with exactly this name, or else the one device whose name contains it; null if none does. Throws if several do.</summary>
    internal static AudioDeviceInfo? FindByName(IReadOnlyList<AudioDeviceInfo> devices, string text)
    {
        if (devices.FirstOrDefault(device => device.Name.Equals(text, StringComparison.CurrentCultureIgnoreCase)) is { } exact)
        {
            return exact;
        }

        List<AudioDeviceInfo> matches = [.. devices.Where(device => device.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))];
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new ArgumentException($"\"{text}\" matches {matches.Count} audio devices ({string.Join("; ", matches.Select(m => m.Name))}). Use more of the name, or the device number."),
        };
    }

    /// <summary>A Media Foundation source for a recording device.</summary>
    public static IMFMediaSource* OpenInput(AudioDeviceInfo device)
    {
        IMFAttributes* attributes = Mf.CreateAttributes(2);
        try
        {
            Mf.Check(
                Mf.SetGuid(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_AUDCAP_GUID),
                "Set device source type");
            Mf.Check(
                Mf.SetString(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_AUDCAP_ENDPOINT_ID, device.Id),
                "Select audio device");
            IMFMediaSource* source = null;
            Mf.Check(MFCreateDeviceSource(attributes, &source), $"Open audio device ({device.Name})");
            return source;
        }
        finally
        {
            Com.Release(attributes);
        }
    }

    /// <summary>eConsole: the device Windows' sound settings call the default.</summary>
    private static string? GetDefaultId(IMMDeviceEnumerator* enumerator, AudioDeviceKind kind)
    {
        EDataFlow dataFlow = kind == AudioDeviceKind.Input ? EDataFlow.eCapture : EDataFlow.eRender;
        IMMDevice* device = null;
        if (enumerator->GetDefaultAudioEndpoint(dataFlow, ERole.eConsole, &device).FAILED)
        {
            return null; // E_NOTFOUND: there are no devices of this kind
        }

        try
        {
            return Wasapi.GetId(device);
        }
        finally
        {
            Com.Release(device);
        }
    }

    private static AudioDeviceInfo? Read(IMMDevice* device)
    {
        if (Wasapi.GetId(device) is not { } id || Wasapi.GetDataFlow(device) is not { } dataFlow)
        {
            return null;
        }

        uint state = 0;
        bool connected = device->GetState(&state).SUCCEEDED && state == DEVICE.DEVICE_STATE_ACTIVE;
        AudioDeviceKind kind = dataFlow == EDataFlow.eCapture ? AudioDeviceKind.Input : AudioDeviceKind.Output;
        return new AudioDeviceInfo(id, Wasapi.GetFriendlyName(device) ?? id, kind) { IsConnected = connected };
    }

    private static T WithEnumerator<T>(EnumeratorUse<T> use)
    {
        Check(Wasapi.CreateDeviceEnumerator(out IMMDeviceEnumerator* enumerator), "open the audio device list");
        try
        {
            return use(enumerator);
        }
        finally
        {
            Com.Release(enumerator);
        }
    }

    private static void Check(HRESULT hr, string action)
    {
        if (hr.FAILED)
        {
            throw new InvalidOperationException($"Could not {action} (0x{hr.Value:X8}).");
        }
    }

    private delegate T EnumeratorUse<T>(IMMDeviceEnumerator* enumerator);

    private sealed class SystemEndpoints : IAudioEndpoints
    {
        public string? GetDefaultId(AudioDeviceKind kind) => AudioDevices.GetDefaultId(kind);

        public AudioDeviceInfo? Get(string id) => AudioDevices.Get(id);

        public IAudioSource Open(AudioDeviceInfo device, MediaClock clock) =>
            device.Kind == AudioDeviceKind.Input ? new RecordingDeviceSource(device, clock) : new LoopbackSource(device, clock);
    }
}
