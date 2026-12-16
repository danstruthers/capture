using Capture.Output;
using TerraFX.Interop.Windows;

namespace Capture;

/// <summary>
/// What the capture client does to this PC's desktop while it runs: the console window's title says
/// what it is doing and who watches, so that it shows even when the window is minimised ("capture:
/// recording · 1 watching: Ada Admin in a browser · camera on"), and Windows is kept from going to
/// sleep while it records, which would
/// stop an unattended recording part way (the screens may still turn off).
/// <para>
/// Threads: the session's update thread only. Windows wants that, too: a request to stay awake
/// belongs to the (long-lived) thread that made it.
/// </para>
/// </summary>
/// <param name="keepAwake">Asks Windows to stay awake, or lets it sleep again: <see cref="KeepSystemAwake"/>; null to do nothing.</param>
/// <param name="showTitle">Shows the title: <see cref="SetConsoleTitle"/>; null to do nothing. It may throw when there is no console window.</param>
internal sealed class ConsolePresence(Action<bool>? keepAwake, Action<string>? showTitle)
{
    private bool _keepingAwake;
    private string? _title;
    private bool _titleWorks = showTitle is not null;

    /// <summary>Asks Windows, for this thread, to stay awake (but not to keep the screens on), or lets it sleep again.</summary>
    public static void KeepSystemAwake(bool awake) =>
        TerraFX.Interop.Windows.Windows.SetThreadExecutionState(awake ? ES.ES_CONTINUOUS | ES.ES_SYSTEM_REQUIRED : ES.ES_CONTINUOUS);

    /// <summary>Sets the console window's title. It may throw when the process has no console window.</summary>
    public static void SetConsoleTitle(string title) => Console.Title = title;

    /// <summary>
    /// The title for what the capture client is doing now: "capture: recording · 2 watching: Ada
    /// Admin in a browser, Front desk (400001) on a phone · camera on" (and "nobody watching").
    /// </summary>
    /// <param name="watchers">Who is watching, in the order they came; null without a server.</param>
    /// <param name="camerasOn">How many cameras are being captured.</param>
    public static string Title(RecordingState recording, PauseReason? pauseReason, IReadOnlyList<Watcher>? watchers, int camerasOn, PrivacyInfo privacy)
    {
        var parts = new List<string>
        {
            recording switch
            {
                RecordingState.Recording => "recording",
                RecordingState.Paused => $"recording paused ({pauseReason?.Label()})",
                _ => "not recording",
            },
        };

        if (watchers is not null)
        {
            parts.Add(watchers.Count == 0 ? HowMany(watchers) : $"{HowMany(watchers)}: {string.Join(", ", watchers.Select(watcher => watcher.Describe()))}");
        }

        if (CamerasOn(camerasOn) is { } cameras)
        {
            parts.Add(cameras);
        }

        if (privacy.Redactions.Count is > 0 and int redacted)
        {
            parts.Add($"{redacted} redacted{(privacy.Audio.Describe() is { } sound ? $", {sound}" : string.Empty)}");
        }

        parts.AddRange(privacy.Screens.Select(paused => $"screen {paused.Screen} paused"));
        foreach ((PauseReason? reason, string what) in new[] { (privacy.Camera, camerasOn > 1 ? "cameras" : "camera"), (privacy.Microphone, "microphones"), (privacy.Speakers, "speakers") })
        {
            if (reason is not null)
            {
                parts.Add($"{what} paused");
            }
        }

        return $"capture: {string.Join(" · ", parts)}";
    }

    /// <summary>"nobody watching", "1 watching", "2 watching" and so on.</summary>
    public static string HowMany(IReadOnlyList<Watcher> watchers) => watchers.Count == 0 ? "nobody watching" : $"{watchers.Count} watching";

    /// <summary>"camera on", or "2 cameras on" and so on; null when none is.</summary>
    public static string? CamerasOn(int count) => count switch
    {
        <= 0 => null,
        1 => "camera on",
        _ => $"{count} cameras on",
    };

    /// <summary>Keeps Windows awake (while recording), or lets it sleep again; asks only when that changes.</summary>
    public void KeepAwake(bool awake)
    {
        if (awake == _keepingAwake || keepAwake is null)
        {
            return;
        }

        _keepingAwake = awake;
        keepAwake(awake);
        Log.Debug(awake ? "Keeping the PC awake while recording." : "The PC may sleep again.");
    }

    /// <summary>Shows <paramref name="title"/>, when it differs from the one shown. Without a console window, nothing is shown from then on.</summary>
    public void ShowTitle(string title)
    {
        if (!_titleWorks || title == _title)
        {
            return;
        }

        try
        {
            showTitle!(title);
            _title = title;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            _titleWorks = false; // no console window
        }
    }
}
