using Capture.Audio;
using Capture.TalkBack;

namespace Capture.Phone;

/// <summary>The microphone the phone's calls send, open while a call is answered.</summary>
internal interface IPhoneMicrophone : IDisposable
{
    /// <summary>Raised every 20 ms, on the microphone's own thread, with what it heard: 48 kHz mono (<see cref="PcmFormat"/>).</summary>
    event Action<AudioFrame>? Captured;

    /// <summary>The device's name, for the log.</summary>
    string Name { get; }
}

/// <summary>
/// What the capture client's phone (<see cref="PhoneLine"/>) plays, shows and listens with: the
/// other side's sound and pictures, and the ring, go to <see cref="Output"/> (at this PC, the
/// speakers callers who talk back are heard on, and the phone window); and what is said goes from
/// the microphone <see cref="OpenMicrophone"/> opens.
/// </summary>
/// <param name="Output">Where the other side's sound and pictures, and the phone's tones, go: by call, as each caller who talks back has theirs.</param>
/// <param name="OpenMicrophone">Opens the microphone, when a call is answered; it is closed when no call is.</param>
internal sealed record PhoneDevices(ITalkBackOutput Output, Func<IPhoneMicrophone> OpenMicrophone)
{
    /// <summary>A phone that plays and shows nothing, and hears silence: for a server with no PC to ring.</summary>
    public static PhoneDevices None { get; } = new(TalkBackCallers.Nowhere, () => new SilentMicrophone());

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
