using Capture.TalkBack;
using Capture.Video;

namespace Capture.Phone;

/// <summary>
/// Where the phone's calls are heard and seen at this PC: their sound, and the phone's tones, on
/// the playback device callers who talk back are heard on (<see cref="CallerOutput"/>), so that
/// what is recorded leaves them out in the same way; their pictures in the phone window, once there
/// is one (<see cref="Window"/>).
/// </summary>
internal sealed class PhoneOutput(ITalkBackOutput speakers) : ITalkBackOutput
{
    /// <summary>The phone window: set once it is made, which is once the phone is; pictures before it are not shown.</summary>
    public PhoneWindow? Window { get; set; }

    public void Play(long caller, ReadOnlySpan<short> samples) => speakers.Play(caller, samples);

    public void Silence(long caller) => speakers.Silence(caller);

    public void Show(long caller, string name, DecodedPicture picture) => Window?.ShowPicture(caller, picture);

    public void Close(long caller) => Window?.ClosePicture(caller);
}
