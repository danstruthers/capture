using Capture.Appearance;
using Capture.Video;

namespace Capture.TalkBack;

/// <summary>
/// Where callers' sound and video go at this PC: a playback device (<see cref="CallerSpeakers"/>),
/// the one <see cref="Playback"/> says, and a window for each caller who sends video
/// (<see cref="CallerWindows"/>), made when the first picture comes. The windows' close button and
/// Mute item act on <see cref="Callers"/>. While the playback device is recorded, every window
/// says so (<see cref="CallerPlayback.Warning"/>).
/// </summary>
internal sealed class CallerOutput : ITalkBackOutput, IDisposable
{
    private readonly object _lock = new();
    private readonly CallerSpeakers _speakers;
    private readonly Lazy<CallerWindows> _windows;
    private volatile CallerPlayback _playback = CallerPlayback.WindowsDefault;

    /// <param name="look">How the callers' windows look (<see cref="CallerWindows"/>); as Windows is set if left out.</param>
    public CallerOutput(Func<Look>? look = null)
    {
        _speakers = new CallerSpeakers(() => SpeakerStream.Open(_playback.Device?.Id));
        _windows = new Lazy<CallerWindows>(() => new CallerWindows(
            caller => Callers?.HideVideo(caller),
            (caller, muted) => Callers?.Mute(caller, muted),
            caller => Callers?.StateOf(caller)?.Muted == true,
            look: look)
        {
            Notice = _playback.Warning,
        });
    }

    /// <summary>The callers whose windows these are: set once they are made, as they are made with this.</summary>
    public TalkBackCallers? Callers { get; set; }

    /// <summary>
    /// Where callers are heard, and whether that is recorded (<see cref="CallerPlayback.Choose"/>):
    /// set by the capture session as the devices and what is recorded change. Moving to another
    /// device closes the stream open now, for callers to go on on that one; the log says where they
    /// went, and warns when they are recorded.
    /// </summary>
    public CallerPlayback Playback
    {
        get => _playback;
        set
        {
            lock (_lock)
            {
                CallerPlayback before = _playback;
                if (value == before)
                {
                    return;
                }

                _playback = value;
                bool moved = !string.Equals(before.Device?.Id, value.Device?.Id, StringComparison.OrdinalIgnoreCase);
                if (moved)
                {
                    _speakers.Reopen();
                }

                if (value.Warning != before.Warning && _windows.IsValueCreated)
                {
                    _windows.Value.Notice = value.Warning;
                }

                if (value.Warning is { } warning && (moved || before.Warning is null))
                {
                    Log.Warn($"Talk back: {warning} Callers are heard on it, as every playback device is recorded: what they say is in the recording, and viewers hear it. Recording Windows' default playback device rather than naming one leaves them out.");
                }
                else if (moved && value.Device is { IsDefault: true } chosenDefault)
                {
                    Log.Debug($"Talk back: callers are heard on {chosenDefault.Name}, Windows' default playback device.");
                }
                else if (moved && value.Device is { } other)
                {
                    Log.Info($"Talk back: callers are heard on {other.Name}, as it is not recorded and Windows' default playback device is.");
                }
            }
        }
    }

    public void Play(long caller, ReadOnlySpan<short> samples) => _speakers.Play(caller, samples);

    public void Silence(long caller) => _speakers.Silence(caller);

    public void Show(long caller, string name, DecodedPicture picture)
    {
        CallerWindows windows = _windows.Value;
        windows.Notice = _playback.Warning; // in case the playback changed as the windows were made
        windows.Show(caller, name, picture);
    }

    public void Close(long caller)
    {
        if (_windows.IsValueCreated)
        {
            _windows.Value.Close(caller);
        }
    }

    public void Dispose()
    {
        _speakers.Dispose();
        if (_windows.IsValueCreated)
        {
            _windows.Value.Dispose();
        }
    }
}
