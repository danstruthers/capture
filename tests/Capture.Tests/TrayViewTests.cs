using System.Drawing;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;

namespace Capture.Tests;

/// <summary>What the tray icon shows and offers for each state: its picture, its tooltip, its menu, its notice of who started watching, and what the menu asks of the session.</summary>
public sealed class TrayViewTests
{
    private static readonly Watcher Ada = new(1, "Ada Admin", ViewerKind.Browser);
    private static readonly Watcher FrontDesk = new(2, "Front desk (400001)", ViewerKind.Phone);

    [Theory]
    [InlineData("Recording", null, null, 0, "capture: recording")]
    [InlineData("Recording", null, "", 0, "capture: recording · nobody watching")]
    [InlineData("Recording", null, "Ada Admin|Front desk (400001)", 1, "capture: recording · 2 watching: Ada Admin, Front desk (400001) · camera on")]
    [InlineData("Recording", null, "Ada Admin", 3, "capture: recording · 1 watching: Ada Admin · 3 cameras on")]
    [InlineData("Paused", "Pci", "Ada Admin", 0, "capture: recording paused (PCI) · 1 watching: Ada Admin")]
    [InlineData("Paused", "Manual", null, 0, "capture: recording paused (Manual)")]
    [InlineData("Stopped", null, "A|B|C", 0, "capture: not recording · 3 watching: A, B, C")]
    public void The_tooltip_says_the_state_the_pause_reason_and_who_watches(string recording, string? reason, string? watching, int camerasOn, string tooltip)
    {
        Assert.Equal(tooltip, TrayView.For(new PresenceState(Enum.Parse<RecordingState>(recording), reason is null ? null : Enum.Parse<PauseReason>(reason), Watchers(watching), camerasOn), hasViewer: true).Tooltip);
    }

    [Fact]
    public void Every_tooltip_fits_in_what_Windows_shows_and_keeps_the_count_and_the_cameras()
    {
        // As many as can watch, each with as long a name as there can be, ending in a character of two UTF-16 units.
        IReadOnlyList<Watcher> many = [.. Enumerable.Range(1, StreamServer.MaxClients).Select(id => new Watcher(id, new string('x', ViewerNames.MaxLength - 2) + "😀", ViewerKind.Browser))];
        foreach (RecordingState recording in Enum.GetValues<RecordingState>())
        {
            foreach (PauseReason reason in Enum.GetValues<PauseReason>())
            {
                string tooltip = TrayView.TooltipFor(new PresenceState(recording, reason, many, CameraSlot.MaxCameras));
                Assert.True(tooltip.Length <= TrayView.MaxTooltipLength, tooltip);
                Assert.Contains($"{StreamServer.MaxClients} watching: xxx", tooltip);
                Assert.EndsWith($"… · {CameraSlot.MaxCameras} cameras on", tooltip);
                Assert.DoesNotContain(tooltip, char.IsSurrogate);
            }
        }
    }

    [Theory]
    [InlineData("Recording", null, "Recording", false)]
    [InlineData("Paused", 0, "Paused", false)]
    [InlineData("Stopped", 1, "NotRecording", true)]
    [InlineData("Recording", 4, "Recording", true)]
    public void The_picture_says_whether_it_records_and_whether_anyone_watches(string recording, int? viewers, string look, bool watched)
    {
        RecordingState state = Enum.Parse<RecordingState>(recording);
        IReadOnlyList<Watcher>? watchers = viewers is { } count ? [.. Enumerable.Range(1, count).Select(id => new Watcher(id, $"Viewer {id}", ViewerKind.Browser))] : null;
        TrayView view = TrayView.For(new PresenceState(state, state == RecordingState.Paused ? PauseReason.Break : null, watchers, 0), hasViewer: true);
        Assert.Equal(Enum.Parse<TrayLook>(look), view.Look);
        Assert.Equal(watched, view.Watched);
    }

    [Fact]
    public void The_menu_offers_what_can_be_done_now_under_the_state_and_each_viewer()
    {
        string[] Items(RecordingState recording, bool hasViewer, IReadOnlyList<Watcher>? watchers = null) =>
            [.. TrayView.For(new PresenceState(recording, recording == RecordingState.Paused ? PauseReason.Pci : null, watchers ?? [], 0), hasViewer).Menu
                .Select(item => $"{(item.SeparatorBefore ? "-" : string.Empty)}{item.Command}{(item.Enabled ? string.Empty : " (greyed)")}: {item.Text}")];

        Assert.Equal(
            ["None (greyed): Recording · nobody watching", "-Pause: Pause recording", "StopRecording: Stop recording", "-OpenViewer: Open viewer", "-Quit: Quit capture"],
            Items(RecordingState.Recording, hasViewer: true));
        Assert.Equal(
            ["None (greyed): Recording paused (PCI) · nobody watching", "-Resume: Resume recording", "StopRecording: Stop recording", "-OpenViewer: Open viewer", "-Quit: Quit capture"],
            Items(RecordingState.Paused, hasViewer: true));
        Assert.Equal(
            ["None (greyed): Not recording · nobody watching", "-Pause (greyed): Pause recording", "StartRecording: Start recording", "-Quit: Quit capture"],
            Items(RecordingState.Stopped, hasViewer: false));

        // Who watches, one to a line, each with how they watch.
        Assert.Equal(
            [
                "None (greyed): Recording · 2 watching",
                "None (greyed): Ada Admin in a browser",
                "None (greyed): Front desk (400001) on a phone",
                "-Pause: Pause recording",
                "StopRecording: Stop recording",
                "-OpenViewer: Open viewer",
                "-Quit: Quit capture",
            ],
            Items(RecordingState.Recording, hasViewer: true, [Ada, FrontDesk]));
    }

    [Fact]
    public void Someone_who_starts_watching_is_announced_once()
    {
        Watcher bob = new(3, "Bob", ViewerKind.Browser);
        Assert.Null(TrayView.NoticeFor(null, seenUpTo: 0));
        Assert.Null(TrayView.NoticeFor([], seenUpTo: 0));

        Assert.Equal(new TrayNotice("Ada Admin started watching", "Ada Admin in a browser"), TrayView.NoticeFor([Ada], seenUpTo: 0));

        // Still watching, or watching again (after a pause, or a new WebRTC session): announced already.
        Assert.Null(TrayView.NoticeFor([Ada], seenUpTo: 1));

        Assert.Equal(new TrayNotice("2 started watching", "Front desk (400001) on a phone\nBob in a browser"), TrayView.NoticeFor([Ada, FrontDesk, bob], seenUpTo: 1));

        // However long, it fits in what Windows shows.
        IReadOnlyList<Watcher> many = [.. Enumerable.Range(10, StreamServer.MaxClients).Select(id => new Watcher(id, new string('y', ViewerNames.MaxLength - 1) + "…", ViewerKind.Phone))];
        TrayNotice longest = TrayView.NoticeFor([many[0]], seenUpTo: 3)!.Value;
        Assert.True(longest.Title.Length <= TrayNotice.MaxTitleLength, longest.Title);
        Assert.EndsWith("started watching", longest.Title);
        TrayNotice all = TrayView.NoticeFor(many, seenUpTo: 3)!.Value;
        Assert.Equal($"{StreamServer.MaxClients} started watching", all.Title);
        Assert.True(all.Text.Length <= TrayNotice.MaxTextLength, all.Text);
    }

    [Fact]
    public void With_a_phone_the_menu_opens_its_window_and_switches_do_not_disturb()
    {
        string[] Items(PhonePresence? phone) =>
            [.. TrayView.For(new PresenceState(RecordingState.Recording, null, [], 0, Phone: phone), hasViewer: true).Menu
                .Select(item => $"{(item.SeparatorBefore ? "-" : string.Empty)}{item.Command}{(item.Checked ? " (checked)" : string.Empty)}: {item.Text}")];

        Assert.Equal(
            ["None: Recording · nobody watching", "-Pause: Pause recording", "StopRecording: Stop recording", "-OpenPhone: Phone…", "CallForHelp: Call for help", "DoNotDisturb: Do not disturb", "-OpenViewer: Open viewer", "-Quit: Quit capture"],
            Items(new PhonePresence(DoNotDisturb: false)));
        Assert.Contains("DoNotDisturb (checked): Do not disturb", Items(new PhonePresence(DoNotDisturb: true)));
        Assert.DoesNotContain(Items(null), item => item.Contains("Phone", StringComparison.Ordinal) || item.Contains("help", StringComparison.Ordinal) || item.Contains("disturb", StringComparison.Ordinal));

        // Said in the tooltip too, as calls are turned away while it is on.
        Assert.Equal("capture: recording · nobody watching · do not disturb", TrayView.TooltipFor(new PresenceState(RecordingState.Recording, null, [], 0, Phone: new PhonePresence(DoNotDisturb: true))));
        Assert.Equal("capture: recording · nobody watching", TrayView.TooltipFor(new PresenceState(RecordingState.Recording, null, [], 0, Phone: new PhonePresence(DoNotDisturb: false))));

        // A change of it is a change of state, which the icon shows.
        Assert.NotEqual(new PresenceState(RecordingState.Recording, null, [], 0, Phone: new PhonePresence(false)), new PresenceState(RecordingState.Recording, null, [], 0, Phone: new PhonePresence(true)));
    }

    [Fact]
    public void Another_window_of_someone_already_watching_is_not_announced()
    {
        // A pop-out window of the viewer page (or another tab) is a connection of its own, by the same name.
        Watcher popOut = new(5, "Ada Admin", ViewerKind.Browser);
        Assert.Null(TrayView.NoticeFor([Ada, popOut], seenUpTo: 1, watchingBefore: [Ada]));

        // Nor when the first window closes and the other stays, or the first is sent nothing while its stream is in the other.
        Assert.Null(TrayView.NoticeFor([popOut], seenUpTo: 1, watchingBefore: [Ada, popOut]));
        Assert.Null(TrayView.NoticeFor([popOut], seenUpTo: 1, watchingBefore: [Ada]));

        // Two windows that come at once are one person; a phone by the same name is another.
        Assert.Equal(new TrayNotice("Ada Admin started watching", "Ada Admin in a browser"), TrayView.NoticeFor([Ada, popOut], seenUpTo: 0));
        Watcher phone = new(6, "Ada Admin", ViewerKind.Phone);
        Assert.Equal(new TrayNotice("Ada Admin started watching", "Ada Admin on a phone"), TrayView.NoticeFor([Ada, phone], seenUpTo: 1, watchingBefore: [Ada]));

        // Someone who left and came back is announced again.
        Assert.Equal(new TrayNotice("Ada Admin started watching", "Ada Admin in a browser"), TrayView.NoticeFor([popOut], seenUpTo: 1, watchingBefore: []));
    }

    [Fact]
    public void Someone_watching_in_several_windows_is_listed_once_unless_more_than_one_talks_back()
    {
        Watcher popOut = new(3, "Ada Admin", ViewerKind.Browser);
        Watcher anotherPhone = new(4, "Front desk (400001)", ViewerKind.Phone);
        Assert.Equal([Ada, FrontDesk, anotherPhone], Watcher.OnePerPerson([Ada, FrontDesk, popOut, anotherPhone]));

        // The window that talks back is the one listed, with its controls; two that do are both listed.
        Watcher talking = popOut with { TalkingBack = new TalkBackState(Number: 1, Sound: true, Video: false, Muted: false, VideoHidden: false) };
        Assert.Equal([FrontDesk, talking], Watcher.OnePerPerson([Ada, FrontDesk, talking]));
        Watcher talkingToo = new(5, "Ada Admin", ViewerKind.Browser, new TalkBackState(Number: 2, Sound: true, Video: false, Muted: true, VideoHidden: false));
        Assert.Equal([talking, talkingToo], Watcher.OnePerPerson([Ada, talking, talkingToo]));

        // So the tray counts people.
        TrayView view = TrayView.For(new PresenceState(RecordingState.Recording, null, Watcher.OnePerPerson([Ada, popOut]), 0), hasViewer: true);
        Assert.Equal("capture: recording · 1 watching: Ada Admin", view.Tooltip);
    }

    [Fact]
    public void Who_is_talking_back_is_said_and_the_menu_mutes_them_or_shows_their_window_again()
    {
        Watcher talking = Ada with { TalkingBack = new TalkBackState(Number: 1, Sound: true, Video: true, Muted: false, VideoHidden: false) };
        Watcher muted = FrontDesk with { TalkingBack = new TalkBackState(Number: 2, Sound: true, Video: true, Muted: true, VideoHidden: true) };
        Watcher camera = new(3, "Bob", ViewerKind.Browser, new TalkBackState(Number: 3, Sound: false, Video: true, Muted: false, VideoHidden: false));
        Assert.Equal("Ada Admin in a browser (talking back)", talking.Describe());
        Assert.Equal("Front desk (400001) on a phone (talking back, muted)", muted.Describe());

        var state = new PresenceState(RecordingState.Recording, null, [talking, muted, camera], 0);
        Assert.Equal("capture: recording · 3 watching: Ada Admin (talking back), Front desk (400001) (muted), Bob (talking back)", TrayView.TooltipFor(state));

        TrayMenuItem[] menu = [.. TrayView.For(state, hasViewer: false).Menu];
        Assert.Equal(
            [
                "None (greyed): Recording · 3 watching",
                "None (greyed): Ada Admin in a browser (talking back)",
                "Mute 1: Mute Ada Admin",
                "None (greyed): Front desk (400001) on a phone (talking back, muted)",
                "Unmute 2: Unmute Front desk (400001)",
                "ShowVideo 2: Show the video from Front desk (400001)",
                "None (greyed): Bob in a browser (talking back)",
                "-Pause: Pause recording",
                "StopRecording: Stop recording",
                "-Quit: Quit capture",
            ],
            menu.Select(item => $"{(item.SeparatorBefore ? "-" : string.Empty)}{item.Command}{(item.Caller == 0 ? string.Empty : $" {item.Caller}")}{(item.Enabled ? string.Empty : " (greyed)")}: {item.Text}"));
    }

    [Fact]
    public void When_callers_sound_is_recorded_the_menu_and_the_notice_say_so_while_someone_is_heard()
    {
        const string warning = "Callers' sound is being recorded: Speakers is recorded.";
        Watcher camera = new(3, "Bob", ViewerKind.Browser, new TalkBackState(Number: 3, Sound: false, Video: true, Muted: false, VideoHidden: false));
        Watcher talking = Ada with { TalkingBack = new TalkBackState(Number: 4, Sound: true, Video: false, Muted: false, VideoHidden: false) };

        // Nobody's sound is played: there is nothing to say.
        var cameraOnly = new PresenceState(RecordingState.Recording, null, [camera], 0, CallersRecorded: warning);
        Assert.DoesNotContain(TrayView.For(cameraOnly, hasViewer: false).Menu, item => item.Text == warning);
        Assert.NotEqual(cameraOnly, cameraOnly with { CallersRecorded = null }); // a change the tray icon is told of

        // Someone is heard: right under the state, and in the notice that they started.
        var state = new PresenceState(RecordingState.Recording, null, [talking, camera], 0, CallersRecorded: warning);
        Assert.Equal(new TrayMenuItem(TrayCommand.None, warning, Enabled: false), TrayView.For(state, hasViewer: false).Menu[1]);
        Assert.Equal(
            new TrayNotice("Ada Admin is talking back", $"Ada Admin in a browser (talking back)\n{warning}"),
            TrayView.NoticeFor(state.Watchers, seenUpTo: 3, talkSeenUpTo: 3, callersRecorded: state.CallersRecorded));
        Assert.Equal(new TrayNotice("Ada Admin is talking back", "Ada Admin in a browser (talking back)"), TrayView.NoticeFor(state.Watchers, seenUpTo: 3, talkSeenUpTo: 3));
    }

    [Fact]
    public void Someone_who_starts_talking_back_is_announced_each_time_they_start()
    {
        Watcher ada = Ada with { TalkingBack = new TalkBackState(5, Sound: true, Video: false, Muted: false, VideoHidden: false) };
        Assert.Equal(new TrayNotice("Ada Admin is talking back", "Ada Admin in a browser (talking back)"), TrayView.NoticeFor([ada], seenUpTo: 1, talkSeenUpTo: 4));
        Assert.Null(TrayView.NoticeFor([ada], seenUpTo: 1, talkSeenUpTo: 5));

        // A phone that starts watching and talking back at once is announced once, for both.
        Watcher phone = FrontDesk with { TalkingBack = new TalkBackState(6, Sound: true, Video: false, Muted: false, VideoHidden: false) };
        Assert.Equal(new TrayNotice("Front desk (400001) started watching", "Front desk (400001) on a phone (talking back)"), TrayView.NoticeFor([ada, phone], seenUpTo: 1, talkSeenUpTo: 5));

        Watcher bob = new(3, "Bob", ViewerKind.Browser, new TalkBackState(7, Sound: true, Video: true, Muted: false, VideoHidden: false));
        Assert.Equal(new TrayNotice("2 are talking back", "Ada Admin in a browser (talking back)\nBob in a browser (talking back)"), TrayView.NoticeFor([ada, bob], seenUpTo: 3, talkSeenUpTo: 4));
    }

    [Fact]
    public void The_menu_asks_the_session_as_a_viewer_would_and_pausing_gives_the_manual_reason()
    {
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Manual), TrayView.CommandFor(TrayCommand.Pause));
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Resume), TrayView.CommandFor(TrayCommand.Resume));
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Start), TrayView.CommandFor(TrayCommand.StartRecording));
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Stop), TrayView.CommandFor(TrayCommand.StopRecording));
        Assert.Null(TrayView.CommandFor(TrayCommand.OpenViewer));
        Assert.Null(TrayView.CommandFor(TrayCommand.Quit));
        Assert.Null(TrayView.CommandFor(TrayCommand.None));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void The_pictures_are_red_amber_or_a_hollow_ring_with_a_blue_dot_while_watched(int size)
    {
        int middle = size / 2;
        using (Bitmap recording = TrayView.Draw(TrayLook.Recording, false, size))
        {
            Color centre = recording.GetPixel(middle, middle);
            Assert.True(centre is { A: 255, R: > 200, G: < 80, B: < 80 }, $"recording: {centre}");
            Assert.Equal(0, recording.GetPixel(0, 0).A);
            Assert.Equal(0, recording.GetPixel(size - 1, size - 1).A); // no blue dot
        }

        using (Bitmap paused = TrayView.Draw(TrayLook.Paused, false, size))
        {
            Color between = paused.GetPixel(middle, middle);
            Color bar = paused.GetPixel((int)(size * 0.38), middle);
            Assert.True(between is { A: 255, R: > 200, G: > 140, B: < 80 }, $"paused, between the bars: {between}");
            Assert.True(bar is { A: 255, R: < 100, G: < 100, B: < 100 }, $"paused, a bar: {bar}");
        }

        using (Bitmap idle = TrayView.Draw(TrayLook.NotRecording, false, size))
        {
            Assert.Equal(0, idle.GetPixel(middle, middle).A); // hollow
            Color ring = idle.GetPixel(middle, (int)(size * 0.15));
            Assert.True(ring is { A: > 200 } && Math.Abs(ring.R - ring.B) < 30 && ring.R < 200, $"not recording, the ring: {ring}");
        }

        using (Bitmap watched = TrayView.Draw(TrayLook.Recording, true, size))
        {
            Color dot = watched.GetPixel((int)(size * 0.8), (int)(size * 0.8));
            Assert.True(dot is { A: 255, B: > 200, R: < 80 }, $"the watched dot: {dot}");
        }
    }

    /// <summary>Viewers in a browser by these names, separated by |; none for an empty string; null (no server) for null.</summary>
    private static IReadOnlyList<Watcher>? Watchers(string? names) =>
        names is null ? null : [.. names.Split('|', StringSplitOptions.RemoveEmptyEntries).Select((name, index) => new Watcher(index + 1, name, ViewerKind.Browser))];
}
