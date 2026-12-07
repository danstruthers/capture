using System.Drawing;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>What the tray icon shows and offers for each state: its picture, its tooltip, its menu and what the menu asks of the session.</summary>
public sealed class TrayViewTests
{
    [Theory]
    [InlineData("Recording", null, null, 0, "capture: recording")]
    [InlineData("Recording", null, 0, 0, "capture: recording · nobody watching")]
    [InlineData("Recording", null, 2, 1, "capture: recording · 2 watching · camera on")]
    [InlineData("Recording", null, 1, 3, "capture: recording · 1 watching · 3 cameras on")]
    [InlineData("Paused", "Pci", 1, 0, "capture: recording paused (PCI) · 1 watching")]
    [InlineData("Paused", "Manual", null, 0, "capture: recording paused (Manual)")]
    [InlineData("Stopped", null, 3, 0, "capture: not recording · 3 watching")]
    public void The_tooltip_says_the_state_the_pause_reason_and_who_watches(string recording, string? reason, int? viewers, int camerasOn, string tooltip)
    {
        Assert.Equal(tooltip, TrayView.For(new PresenceState(Enum.Parse<RecordingState>(recording), reason is null ? null : Enum.Parse<PauseReason>(reason), viewers, camerasOn), hasViewer: true).Tooltip);
    }

    [Fact]
    public void Every_tooltip_fits_in_what_Windows_shows()
    {
        foreach (RecordingState recording in Enum.GetValues<RecordingState>())
        {
            foreach (PauseReason reason in Enum.GetValues<PauseReason>())
            {
                string tooltip = TrayView.TooltipFor(new PresenceState(recording, reason, int.MaxValue, CameraSlot.MaxCameras));
                Assert.True(tooltip.Length <= TrayView.MaxTooltipLength, tooltip);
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
        TrayView view = TrayView.For(new PresenceState(state, state == RecordingState.Paused ? PauseReason.Break : null, viewers, 0), hasViewer: true);
        Assert.Equal(Enum.Parse<TrayLook>(look), view.Look);
        Assert.Equal(watched, view.Watched);
    }

    [Fact]
    public void The_menu_offers_what_can_be_done_now()
    {
        string[] Items(RecordingState recording, bool hasViewer) =>
            [.. TrayView.For(new PresenceState(recording, recording == RecordingState.Paused ? PauseReason.Pci : null, 0, 0), hasViewer).Menu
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
}
