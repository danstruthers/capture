using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Capture.Output;
using Capture.TalkBack;

namespace Capture;

/// <summary>What the person at this PC is shown of the capture, by the console window's title and the tray icon.</summary>
/// <param name="Recording">Whether the recording runs, is paused or is stopped.</param>
/// <param name="PauseReason">Why the recording is paused; null unless it is.</param>
/// <param name="Watchers">Who is watching, in the order they came (<see cref="StreamServer.Watchers"/>); null without the server.</param>
/// <param name="CamerasOn">How many cameras are being captured.</param>
/// <param name="CallersRecorded">What to tell the person at this PC while callers who talk back are recorded (<see cref="CallerPlayback.Warning"/>); null while they are not.</param>
/// <param name="Phone">The phone on the SIP account (<see cref="Phone.PhoneLine"/>); null without one.</param>
internal readonly record struct PresenceState(RecordingState Recording, PauseReason? PauseReason, IReadOnlyList<Watcher>? Watchers, int CamerasOn, string? CallersRecorded = null, PhonePresence? Phone = null)
{
    /// <summary>How many are watching; null without the server.</summary>
    public int? Viewers => Watchers?.Count;

    /// <summary>The same state: the same watchers in the same order, not just the same list.</summary>
    public bool Equals(PresenceState other) =>
        Recording == other.Recording
        && PauseReason == other.PauseReason
        && CamerasOn == other.CamerasOn
        && CallersRecorded == other.CallersRecorded
        && Phone == other.Phone
        && (Watchers is null ? other.Watchers is null : other.Watchers is not null && Watchers.SequenceEqual(other.Watchers));

    public override int GetHashCode() => HashCode.Combine(Recording, PauseReason, Watchers?.Count, CamerasOn, CallersRecorded, Phone);
}

/// <summary>The phone on the SIP account, as the tray icon shows it (R37).</summary>
/// <param name="DoNotDisturb">Whether calls to it are turned away as busy (<see cref="Phone.PhoneLine.DoNotDisturb"/>).</param>
internal readonly record struct PhonePresence(bool DoNotDisturb);

/// <summary>A notification from the tray icon: someone started watching (<see cref="TrayView.NoticeFor"/>).</summary>
/// <param name="Title">At most <see cref="MaxTitleLength"/> characters.</param>
/// <param name="Text">At most <see cref="MaxTextLength"/> characters; a line for each.</param>
internal readonly record struct TrayNotice(string Title, string Text)
{
    /// <summary>The longest title Windows shows for a tray icon's notification.</summary>
    public const int MaxTitleLength = 63;

    /// <summary>The longest text Windows shows for a tray icon's notification.</summary>
    public const int MaxTextLength = 255;
}

/// <summary>The tray icon's picture: a red dot while recording, an amber one with two bars while paused, a grey ring otherwise.</summary>
internal enum TrayLook
{
    NotRecording,
    Recording,
    Paused,
}

/// <summary>What an item of the tray icon's menu does. The numbers are the menu items' ids, so none of them is 0 (no choice).</summary>
internal enum TrayCommand
{
    /// <summary>Nothing: the line at the top that says the state.</summary>
    None = 0,
    Pause = 1,
    Resume,
    StartRecording,
    StopRecording,
    OpenViewer,
    Quit,

    /// <summary>No longer plays the sound of a caller who talks back (<see cref="TrayMenuItem.Caller"/>).</summary>
    Mute,

    /// <summary>Plays a muted caller's sound again.</summary>
    Unmute,

    /// <summary>Opens again the window of a caller's camera that the person at this PC closed.</summary>
    ShowVideo,

    /// <summary>Shows the phone window (<see cref="Phone.PhoneWindow"/>).</summary>
    OpenPhone,

    /// <summary>Shows the phone window and calls the help line from it (<see cref="Phone.PhoneLine.CallForHelp"/>).</summary>
    CallForHelp,

    /// <summary>Turns Do not disturb on or off: on, calls to the phone are turned away as busy (calls to watch are not).</summary>
    DoNotDisturb,
}

/// <summary>An item of the tray icon's menu.</summary>
/// <param name="Enabled">Whether it can be chosen; one that cannot is shown greyed.</param>
/// <param name="SeparatorBefore">Whether a line separates it from the items above.</param>
/// <param name="Caller">The watcher it acts on (<see cref="Watcher.Id"/>), for muting, unmuting and showing the video; 0 for the others.</param>
/// <param name="Checked">Whether it is shown with a check mark: a switch that is on.</param>
internal readonly record struct TrayMenuItem(TrayCommand Command, string Text, bool Enabled = true, bool SeparatorBefore = false, long Caller = 0, bool Checked = false);

/// <summary>
/// What the tray icon shows for a <see cref="PresenceState"/>: its picture, its tooltip and its
/// menu. Worked out here, apart from the icon itself (<see cref="TrayIcon"/>), so that it can be
/// tested without one.
/// </summary>
/// <param name="Watched">Whether anyone watches: the picture then has a blue dot in its corner.</param>
/// <param name="Tooltip">The state in words, at most <see cref="MaxTooltipLength"/> characters.</param>
internal sealed record TrayView(TrayLook Look, bool Watched, string Tooltip, IReadOnlyList<TrayMenuItem> Menu)
{
    /// <summary>The longest tooltip Windows shows for a tray icon.</summary>
    public const int MaxTooltipLength = 127;

    /// <param name="hasViewer">Whether there is a viewer page to open: the server is on.</param>
    public static TrayView For(PresenceState state, bool hasViewer)
    {
        TrayLook look = state.Recording switch
        {
            RecordingState.Recording => TrayLook.Recording,
            RecordingState.Paused => TrayLook.Paused,
            _ => TrayLook.NotRecording,
        };

        // At the top, greyed: the state, then each viewer on a line of their own, with how they
        // watch; under one who talks back, an item that mutes or unmutes them if they send sound,
        // and one that shows their camera again if its window was closed.
        var menu = new List<TrayMenuItem> { new(TrayCommand.None, Capitalize(Summary(state)["capture: ".Length..]), Enabled: false) };

        // While someone is heard and callers are recorded, that comes right under the state.
        if (state.CallersRecorded is { } warning && AnyoneHeard(state.Watchers))
        {
            menu.Add(new TrayMenuItem(TrayCommand.None, warning, Enabled: false));
        }

        foreach (Watcher watcher in state.Watchers ?? [])
        {
            menu.Add(new TrayMenuItem(TrayCommand.None, watcher.Describe(), Enabled: false));
            if (watcher.TalkingBack is not { } talking)
            {
                continue;
            }

            if (talking.Sound)
            {
                menu.Add(talking.Muted
                    ? new TrayMenuItem(TrayCommand.Unmute, $"Unmute {watcher.Name}", Caller: watcher.Id)
                    : new TrayMenuItem(TrayCommand.Mute, $"Mute {watcher.Name}", Caller: watcher.Id));
            }

            if (talking.Video && talking.VideoHidden)
            {
                menu.Add(new TrayMenuItem(TrayCommand.ShowVideo, $"Show the video from {watcher.Name}", Caller: watcher.Id));
            }
        }

        bool recording = state.Recording != RecordingState.Stopped;
        menu.Add(state.Recording == RecordingState.Paused
            ? new(TrayCommand.Resume, "Resume recording", SeparatorBefore: true)
            : new(TrayCommand.Pause, "Pause recording", Enabled: state.Recording == RecordingState.Recording, SeparatorBefore: true));
        menu.Add(recording ? new(TrayCommand.StopRecording, "Stop recording") : new(TrayCommand.StartRecording, "Start recording"));
        if (state.Phone is { } phone)
        {
            menu.Add(new(TrayCommand.OpenPhone, "Phone…", SeparatorBefore: true));
            menu.Add(new(TrayCommand.CallForHelp, "Call for help"));
            menu.Add(new(TrayCommand.DoNotDisturb, "Do not disturb", Checked: phone.DoNotDisturb));
        }

        if (hasViewer)
        {
            menu.Add(new(TrayCommand.OpenViewer, "Open viewer", SeparatorBefore: true));
        }

        menu.Add(new(TrayCommand.Quit, "Quit capture", SeparatorBefore: true));
        return new TrayView(look, state.Viewers > 0, TooltipFor(state), menu);
    }

    /// <summary>
    /// "capture: recording paused (PCI) · 2 watching: Ada Admin (talking back), Front desk (400001)
    /// · camera on" ("2 cameras on" for two), at most <see cref="MaxTooltipLength"/> characters: the
    /// names are cut ("…") to leave room for the rest.
    /// </summary>
    public static string TooltipFor(PresenceState state)
    {
        string summary = Summary(state);
        if (state.Watchers is not { Count: > 0 } watchers)
        {
            return ViewerNames.Shorten(summary, MaxTooltipLength);
        }

        int room = MaxTooltipLength - summary.Length - ": ".Length;
        return room < 2 // not even one character and "…"
            ? ViewerNames.Shorten(summary, MaxTooltipLength)
            : Summary(state, ViewerNames.Shorten(string.Join(", ", watchers.Select(watcher => watcher.ShortName)), room));
    }

    /// <summary>
    /// What to tell the person at this PC when someone starts watching or talking back: of
    /// <paramref name="watchers"/>, those after <paramref name="seenUpTo"/> (by <see cref="Watcher.Id"/>),
    /// each told once however often they stop and start being sent media; and those who started
    /// talking back after <paramref name="talkSeenUpTo"/> (by <see cref="TalkBackState.Number"/>),
    /// told each time they start again. One who does both at once is told of once, as one who
    /// started watching. Null when there are none.
    /// </summary>
    /// <param name="seenUpTo">The highest id told of so far; 0 for none.</param>
    /// <param name="talkSeenUpTo">The highest number of talking back told of so far; 0 for none.</param>
    /// <param name="callersRecorded">That callers are recorded (<see cref="PresenceState.CallersRecorded"/>): said last, whole, when one of those told of is heard.</param>
    /// <param name="watchingBefore">
    /// Who was watching when last looked: someone among them who watches in another window of a
    /// browser (a pop-out of the viewer page, another tab) has not started watching (<see cref="Watcher.SamePerson"/>),
    /// nor have two windows of one person that come at once started twice.
    /// </param>
    public static TrayNotice? NoticeFor(IReadOnlyList<Watcher>? watchers, long seenUpTo, long talkSeenUpTo = 0, string? callersRecorded = null, IReadOnlyList<Watcher>? watchingBefore = null)
    {
        IReadOnlyList<Watcher> before = watchingBefore ?? [];
        var started = new List<Watcher>();
        foreach (Watcher watcher in watchers ?? [])
        {
            if (watcher.Id > seenUpTo && !before.Any(watcher.SamePerson) && !started.Any(watcher.SamePerson))
            {
                started.Add(watcher);
            }
        }

        Watcher[] news = [.. (watchers ?? []).Where(watcher => started.Contains(watcher) || watcher.TalkingBack?.Number > talkSeenUpTo)];
        if (news.Length == 0)
        {
            return null;
        }

        string title = started.Count > 0
            ? Title([.. started], " started watching", " started watching")
            : Title(news, " is talking back", " are talking back");
        string who = string.Join('\n', news.Select(watcher => watcher.Describe()));
        string text = callersRecorded is { } warning && AnyoneHeard(news) && warning.Length < TrayNotice.MaxTextLength - 2
            ? $"{ViewerNames.Shorten(who, TrayNotice.MaxTextLength - warning.Length - 1)}\n{warning}"
            : ViewerNames.Shorten(who, TrayNotice.MaxTextLength);
        return new TrayNotice(title, text);

        static string Title(Watcher[] who, string one, string many) => who.Length == 1
            ? ViewerNames.Shorten(who[0].Name, TrayNotice.MaxTitleLength - one.Length) + one
            : $"{who.Length}{many}";
    }

    /// <summary>Whether any of <paramref name="watchers"/> talks back with sound that is played: sends it, and is not muted.</summary>
    private static bool AnyoneHeard(IEnumerable<Watcher>? watchers) => (watchers ?? []).Any(watcher => watcher.TalkingBack is { Sound: true, Muted: false });

    /// <summary>The highest <see cref="TalkBackState.Number"/> among <paramref name="watchers"/>, or <paramref name="seenUpTo"/> if that is higher: what <see cref="NoticeFor"/> has told of, once its notice is shown.</summary>
    public static long TalkSeenUpTo(IReadOnlyList<Watcher>? watchers, long seenUpTo) =>
        Math.Max(seenUpTo, (watchers ?? []).Max(watcher => watcher.TalkingBack?.Number) ?? 0);

    /// <summary>"capture: recording paused (PCI) · 2 watching · camera on": the state, with <paramref name="names"/> after the count of viewers if given.</summary>
    private static string Summary(PresenceState state, string? names = null)
    {
        var parts = new List<string>
        {
            state.Recording switch
            {
                RecordingState.Recording => "recording",
                RecordingState.Paused => state.PauseReason is { } reason ? $"recording paused ({reason.Label()})" : "recording paused",
                _ => "not recording",
            },
        };

        if (state.Watchers is { } watchers)
        {
            parts.Add(names is null ? ConsolePresence.HowMany(watchers) : $"{ConsolePresence.HowMany(watchers)}: {names}");
        }

        if (ConsolePresence.CamerasOn(state.CamerasOn) is { } cameras)
        {
            parts.Add(cameras);
        }

        if (state.Phone is { DoNotDisturb: true })
        {
            parts.Add("do not disturb");
        }

        return $"capture: {string.Join(" · ", parts)}";
    }

    /// <summary>
    /// The request a menu item makes of the capture session: pausing gives the reason "manual".
    /// Null for the items that are not requests (opening the viewer, quitting).
    /// </summary>
    public static CommandRequest? CommandFor(TrayCommand command) => command switch
    {
        TrayCommand.Pause => new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Manual),
        TrayCommand.Resume => new CommandRequest(CommandTarget.Recording, CommandAction.Resume),
        TrayCommand.StartRecording => new CommandRequest(CommandTarget.Recording, CommandAction.Start),
        TrayCommand.StopRecording => new CommandRequest(CommandTarget.Recording, CommandAction.Stop),
        _ => null,
    };

    /// <summary>
    /// Draws the icon's picture, <paramref name="size"/> pixels square, with a transparent
    /// background: a red dot while recording; an amber dot with two dark bars while paused; a grey
    /// ring when not recording; each with a white edge, so that it shows on a dark taskbar and a light
    /// one. While anyone watches, a blue dot sits in the bottom right corner.
    /// </summary>
    public static Bitmap Draw(TrayLook look, bool watched, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);

        float edge = Math.Max(1f, size / 16f);
        var disc = new RectangleF(edge, edge, size - (2 * edge), size - (2 * edge));
        using var outline = new Pen(Color.White, edge);
        switch (look)
        {
            case TrayLook.Recording:
                using (var red = new SolidBrush(Color.FromArgb(0xD3, 0x2F, 0x2F)))
                {
                    graphics.FillEllipse(red, disc);
                }

                graphics.DrawEllipse(outline, disc);
                break;

            case TrayLook.Paused:
                using (var amber = new SolidBrush(Color.FromArgb(0xF9, 0xA8, 0x25)))
                using (var dark = new SolidBrush(Color.FromArgb(0x33, 0x33, 0x33)))
                {
                    graphics.FillEllipse(amber, disc);
                    float barWidth = size * 0.14f;
                    float barHeight = size * 0.44f;
                    float top = (size - barHeight) / 2;
                    float gap = size * 0.12f;
                    graphics.FillRectangle(dark, (size / 2f) - (gap / 2) - barWidth, top, barWidth, barHeight);
                    graphics.FillRectangle(dark, (size / 2f) + (gap / 2), top, barWidth, barHeight);
                }

                graphics.DrawEllipse(outline, disc);
                break;

            default:
                float ring = Math.Max(2f, size / 7f);
                var inner = RectangleF.Inflate(disc, -ring / 2, -ring / 2);
                using (var white = new Pen(Color.White, ring + (2 * edge)))
                using (var grey = new Pen(Color.FromArgb(0x75, 0x75, 0x75), ring))
                {
                    graphics.DrawEllipse(white, inner);
                    graphics.DrawEllipse(grey, inner);
                }

                break;
        }

        if (watched)
        {
            float dot = size * 0.42f;
            var corner = new RectangleF(size - dot, size - dot, dot - 0.5f, dot - 0.5f);
            using var blue = new SolidBrush(Color.FromArgb(0x1E, 0x88, 0xE5));
            graphics.FillEllipse(blue, corner);
            graphics.DrawEllipse(outline, corner);
        }

        return bitmap;
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
