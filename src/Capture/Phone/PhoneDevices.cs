using Capture.Audio;
using Capture.TalkBack;
using Capture.Video;

namespace Capture.Phone;

/// <summary>The microphone the phone's calls send, open while a call is answered.</summary>
internal interface IPhoneMicrophone : IDisposable
{
    /// <summary>Raised every 20 ms, on the microphone's own thread, with what it heard: 48 kHz mono (<see cref="PcmFormat"/>).</summary>
    event Action<AudioFrame>? Captured;

    /// <summary>The device's name, for the log.</summary>
    string Name { get; }
}

/// <summary>A microphone or a camera the phone window offers (<see cref="PhoneLine.Microphones"/>, <see cref="PhoneLine.Cameras"/>).</summary>
/// <param name="Id">Windows' id for it; null for whichever microphone is Windows' default.</param>
/// <param name="Name">What it is called.</param>
/// <param name="Chosen">Whether it is the one the phone's calls use.</param>
internal sealed record PhoneDevice(string? Id, string Name, bool Chosen);

/// <summary>
/// The cameras, as the phone switches one on for a call that wants video when none is on
/// (<see cref="PhoneDevices.Camera"/>): at this PC, the session's. Called on the thread pool, one
/// call at a time; each can take a while, as opening a camera does.
/// </summary>
internal interface IPhoneCamera
{
    /// <summary>Whether a camera is on because <see cref="TurnOn"/> switched it on, and nobody has changed it since.</summary>
    bool TurnedOn { get; }

    /// <summary>The cameras connected, with the one the phone's calls send, or would: the one that is on, else the one <see cref="TurnOn"/> would switch on. Listing them can take a while.</summary>
    IReadOnlyList<PhoneDevice> Cameras { get; }

    /// <summary>
    /// Chooses the camera the phone's calls send: from the next call on, if none is on; or in
    /// place of the one that is on, for whoever watches and for the recording too.
    /// </summary>
    /// <returns>Null once it is chosen; otherwise why it could not be, and nothing has changed.</returns>
    string? Choose(string id);

    /// <summary>
    /// Switches a camera on for the phone's calls, unless one is on already (which is left as it
    /// is): the one used last, else the one named at the start, else the first connected. It is
    /// on like any camera: sent, and recorded.
    /// </summary>
    /// <returns>Null once a camera is on; otherwise why none could be ("no camera is connected", "Webcam cannot be used: …").</returns>
    string? TurnOn();

    /// <summary>Switches off the camera <see cref="TurnOn"/> switched on, unless somebody has changed it since.</summary>
    void TurnOff();
}

/// <summary>
/// What the capture client's phone (<see cref="PhoneLine"/>) plays, shows and listens with: the
/// other side's sound and pictures, and the ring, go to <see cref="Output"/> (at this PC, the
/// speakers callers who talk back are heard on, and the phone window); and what is said goes from
/// the microphone <see cref="OpenMicrophone"/> opens.
/// </summary>
/// <param name="Output">Where the other side's sound and pictures, and the phone's tones, go: by call, as each caller who talks back has theirs.</param>
/// <param name="OpenMicrophone">Opens the microphone chosen, by its id, or (null) Windows' default, when a call is answered; it is closed when no call is.</param>
internal sealed record PhoneDevices(ITalkBackOutput Output, Func<string?, IPhoneMicrophone> OpenMicrophone)
{
    /// <summary>The microphones connected, to choose from, by id and name. Called off the window's thread: it can take a while.</summary>
    public Func<IReadOnlyList<(string Id, string Name)>> ListMicrophones { get; init; } = () => [];

    /// <summary>Switches a camera on for a call that wants video when none is on, and off again; null where the phone cannot (then a call sends a camera only if one is on).</summary>
    public IPhoneCamera? Camera { get; init; }

    /// <summary>The clock for <see cref="KeepCameraOpen"/>: the system's, unless a test moves its own.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// How long a camera the phone switched on stays on once no call wants it, in case one does
    /// again (a call resumed): as long as a camera nobody watches stays open.
    /// </summary>
    public TimeSpan KeepCameraOpen { get; init; } = CameraTimings.Default.KeepOpen;

    /// <summary>A phone that plays and shows nothing, and hears silence: for a server with no PC to ring.</summary>
    public static PhoneDevices None { get; } = new(TalkBackCallers.Nowhere, _ => new SilentMicrophone());

    /// <summary>A microphone that says nothing at all, not even silence.</summary>
    private sealed class SilentMicrophone : IPhoneMicrophone
    {
        public event Action<AudioFrame>? Captured
        {
            add { }
            remove { }
        }

        public string Name => "no microphone";

        public void Dispose()
        {
        }
    }
}
