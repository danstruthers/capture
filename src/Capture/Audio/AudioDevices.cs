using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Audio;

/// <summary>Which way an audio device faces, which decides how it is recorded.</summary>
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

    /// <summary>
    /// Whether it is to be recorded without this program's own sound, the sound of callers who talk
    /// back: through Windows' process loopback, which records all Windows plays but that sound.
    /// Only the default playback device's entry asks for it, and only while no playback device is
    /// named as well (<see cref="AudioDeviceSupervisor"/>), so that nothing is recorded twice.
    /// </summary>
    public bool WithoutOwnSound { get; init; }
}

/// <summary>
/// What the capture client needs from the audio devices: <see cref="AudioDeviceSupervisor"/> to
/// find and open them, and the capture session to list them for viewers. <see cref="AudioDevices.System"/>
/// is this PC's; tests put stand-ins in its place.
/// </summary>
internal interface IAudioEndpoints
{
    /// <summary>The ID of Windows' default device of a kind, or null when there is none.</summary>
    string? GetDefaultId(AudioDeviceKind kind);

    /// <summary>The device with this ID, connected or not; null when Windows does not know it.</summary>
    AudioDeviceInfo? Get(string id);

    /// <summary>Starts recording from a connected device. Throws if that cannot be done.</summary>
    IAudioSource Open(AudioDeviceInfo device, MediaClock clock);

    /// <summary>The devices connected now: recording devices, then playback devices.</summary>
    IReadOnlyList<AudioDeviceInfo> List();
}

/// <summary>
/// The audio devices of this PC, through Core Audio: the same devices, names and IDs as Windows'
/// sound settings. Recording devices are recorded through Media Foundation, playback devices by
/// WASAPI loopback.
/// </summary>
internal static unsafe class AudioDevices
{
    /// <summary>This PC's audio devices, as the supervisor and the session use them.</summary>
    public static readonly IAudioEndpoints System = new SystemEndpoints();

    /// <summary>How device IDs compare: Windows' endpoint IDs, in any letter case.</summary>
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
            HResults.Check(enumerator->EnumAudioEndpoints(EDataFlow.eAll, states, &collection), "list the audio devices");
            try
            {
                uint count = 0;
                HResults.Check(collection->GetCount(&count), "list the audio devices");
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

    /// <summary>The ID of Windows' default communications device of a kind (a headset's, often, for calls), or null when there is none.</summary>
    public static string? GetDefaultCommunicationsId(AudioDeviceKind kind) => WithEnumerator(enumerator => GetDefaultId(enumerator, kind, ERole.eCommunications));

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
        if (DeviceLookup.IsNumber(selector, out int number))
        {
            return connected.FirstOrDefault(device => device.Number == number)
                ?? throw new ArgumentException($"Audio device {number} does not exist.");
        }

        return FindByName(connected, selector)
            ?? FindByName(disconnected(), selector)
            ?? throw new ArgumentException($"No audio device has a name containing \"{DeviceLookup.Tidy(selector)}\".");
    }

    /// <summary>The device with this id or whole name, or else the one device whose name contains it (see <see cref="DeviceLookup"/>); null if none does. Throws if several do.</summary>
    internal static AudioDeviceInfo? FindByName(IReadOnlyList<AudioDeviceInfo> devices, string selector) =>
        DeviceLookup.ByIdOrName(devices, selector, device => device.Id, device => device.Name, "audio devices", "the device number");

    /// <summary>eConsole, unless another role is given: the device Windows' sound settings call the default.</summary>
    private static string? GetDefaultId(IMMDeviceEnumerator* enumerator, AudioDeviceKind kind, ERole role = ERole.eConsole)
    {
        EDataFlow dataFlow = kind == AudioDeviceKind.Input ? EDataFlow.eCapture : EDataFlow.eRender;
        IMMDevice* device = null;
        if (enumerator->GetDefaultAudioEndpoint(dataFlow, role, &device).FAILED)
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
        HResults.Check(Wasapi.CreateDeviceEnumerator(out IMMDeviceEnumerator* enumerator), "open the audio device list");
        try
        {
            return use(enumerator);
        }
        finally
        {
            Com.Release(enumerator);
        }
    }

    private delegate T EnumeratorUse<T>(IMMDeviceEnumerator* enumerator);

    private sealed class SystemEndpoints : IAudioEndpoints
    {
        private int _toldWhole; // whether the log has said that the default playback device is recorded whole after all

        /// <inheritdoc/>
        public string? GetDefaultId(AudioDeviceKind kind) => AudioDevices.GetDefaultId(kind);

        /// <inheritdoc/>
        public AudioDeviceInfo? Get(string id) => AudioDevices.Get(id);

        /// <inheritdoc/>
        /// <remarks>
        /// A playback device to be recorded without this program's own sound that cannot be (an older
        /// Windows) is recorded whole instead, rather than not at all: its source says so
        /// (<see cref="IAudioSource.LeavesOutOwnSound"/>), and callers who talk back are then played
        /// on another playback device if there is one (<see cref="TalkBack.CallerPlayback"/>).
        /// </remarks>
        public IAudioSource Open(AudioDeviceInfo device, MediaClock clock)
        {
            if (device.Kind == AudioDeviceKind.Input)
            {
                return new RecordingDeviceSource(device, clock);
            }

            if (device.WithoutOwnSound)
            {
                try
                {
                    return new LoopbackSource(device, clock);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (Interlocked.Exchange(ref _toldWhole, 1) == 0)
                    {
                        Log.Warn($"{device.Name} is recorded with all it plays, callers who talk back included: Windows cannot leave this program's own sound out ({ex.Message.TrimEnd('.')}).");
                    }

                    return new LoopbackSource(device with { WithoutOwnSound = false }, clock);
                }
            }

            return new LoopbackSource(device, clock);
        }

        /// <inheritdoc/>
        public IReadOnlyList<AudioDeviceInfo> List() => AudioDevices.Enumerate();
    }
}
