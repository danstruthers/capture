using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Capture.Output;

namespace Capture;

/// <summary>What the person at this PC is shown of the capture, by the console window's title and the tray icon.</summary>
/// <param name="Recording">Whether the recording runs, is paused or is stopped.</param>
/// <param name="PauseReason">Why the recording is paused; null unless it is.</param>
/// <param name="Viewers">How many viewers watch; null without the server.</param>
/// <param name="CamerasOn">How many cameras are being captured.</param>
internal readonly record struct PresenceState(RecordingState Recording, PauseReason? PauseReason, int? Viewers, int CamerasOn);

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
}

/// <summary>An item of the tray icon's menu.</summary>
/// <param name="Enabled">Whether it can be chosen; one that cannot is shown greyed.</param>
/// <param name="SeparatorBefore">Whether a line separates it from the items above.</param>
internal readonly record struct TrayMenuItem(TrayCommand Command, string Text, bool Enabled = true, bool SeparatorBefore = false);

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

        string tooltip = TooltipFor(state);
        bool recording = state.Recording != RecordingState.Stopped;
        var menu = new List<TrayMenuItem>
        {
            new(TrayCommand.None, Capitalize(tooltip["capture: ".Length..]), Enabled: false),
            state.Recording == RecordingState.Paused
                ? new(TrayCommand.Resume, "Resume recording", SeparatorBefore: true)
                : new(TrayCommand.Pause, "Pause recording", Enabled: state.Recording == RecordingState.Recording, SeparatorBefore: true),
            recording ? new(TrayCommand.StopRecording, "Stop recording") : new(TrayCommand.StartRecording, "Start recording"),
        };

        if (hasViewer)
        {
            menu.Add(new(TrayCommand.OpenViewer, "Open viewer", SeparatorBefore: true));
        }

        menu.Add(new(TrayCommand.Quit, "Quit capture", SeparatorBefore: true));
        return new TrayView(look, state.Viewers > 0, tooltip, menu);
    }

    /// <summary>"capture: recording paused (PCI) · 2 watching · camera on" ("2 cameras on" for two), cut to <see cref="MaxTooltipLength"/>.</summary>
    public static string TooltipFor(PresenceState state)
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

        if (state.Viewers is { } viewers)
        {
            parts.Add(viewers == 0 ? "nobody watching" : $"{viewers} watching");
        }

        if (ConsolePresence.CamerasOn(state.CamerasOn) is { } cameras)
        {
            parts.Add(cameras);
        }

        string text = $"capture: {string.Join(" · ", parts)}";
        return text.Length <= MaxTooltipLength ? text : string.Concat(text.AsSpan(0, MaxTooltipLength - 1), "…");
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
