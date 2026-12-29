using System.Drawing;
using System.Text;
using Capture.Output;
using Microsoft.Win32;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Appearance;

/// <summary>Which mode the windows are shown in (--theme).</summary>
internal enum ThemeChoice
{
    /// <summary>The one Windows is set to for its programs, as it changes.</summary>
    Windows,

    Dark,
    Light,
}

/// <summary>
/// How the capture client's windows look: the colours, sizes and fonts of the phone system's admin
/// UI and of the viewer pages, from the one file that holds them (wwwroot/theme.css, built in, a copy
/// of the admin UI's own), so that a change of the look is a change of that file. There is a dark look
/// and a light one; and with Windows' high contrast on, Windows' own colours, which come before either.
/// </summary>
internal sealed class Look
{
    private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly ThemeFile File = ThemeFile.Parse(Encoding.UTF8.GetString((ViewerPage.Find("/theme.css") ?? throw new InvalidOperationException("theme.css is not built in.")).Content));

    private readonly Color? _faded; // what a button that cannot be pressed has in place of every colour, in high contrast

    private Look(bool dark, Func<string, Color> color, Color? faded = null)
    {
        IsDark = dark;
        _faded = faded;
        Page = color("--bg");
        Color Solid(string name, Color behind) => Over(color(name), behind);
        Grid = Solid("--bg-grid", Page);
        Card = Solid("--surface", Page);
        CardLine = color("--surface-line");
        Dialog = color("--dialog-bg");
        Text = color("--text");
        Quiet = color("--text-muted");
        Accent = color("--accent");
        AccentHover = color("--accent-hover");
        OnAccent = color("--on-accent");
        Focus = color("--focus");
        Button = Solid("--button-bg", Card);
        ButtonHover = Solid("--nav-hover-bg", Card);
        ButtonLine = color("--control-line");
        Field = color("--field-bg");
        FieldLine = color("--field-line");
        Danger = color("--danger");
        End = color("--danger-bg");
        OnEnd = color("--on-danger");
        Answer = color("--answer-bg");
        OnAnswer = color("--on-answer");
        Ready = color("--ready");
        Video = color("--video-bg");
        OnVideo = color("--on-video");
        OverVideo = color("--over-video");
        SelfLine = color("--video-self-line");
        Face = color("--face-bg");
        OnFace = color("--on-face");
        MarkA = color("--logo-a");
        MarkB = color("--logo-b");
    }

    public static Look Dark { get; } = new(dark: true, name => File.Color("dark", name));

    public static Look Light { get; } = new(dark: false, name => File.Color("light", name));

    /// <summary>Whether Windows' high contrast is on.</summary>
    public static unsafe bool HighContrastIsOn
    {
        get
        {
            const uint HighContrastOn = 0x1; // HCF_HIGHCONTRASTON
            var contrast = new HIGHCONTRASTW { cbSize = (uint)sizeof(HIGHCONTRASTW) };
            return SystemParametersInfoW(SPI.SPI_GETHIGHCONTRAST, contrast.cbSize, &contrast, 0) && (contrast.dwFlags & HighContrastOn) != 0;
        }
    }

    public bool IsDark { get; }

    /// <summary>Behind everything, with a grid of faint lines.</summary>
    public Color Page { get; }

    public Color Grid { get; }

    /// <summary>A panel on the page, and its edge.</summary>
    public Color Card { get; }

    public Color CardLine { get; }

    /// <summary>Behind what comes up over the page: the card for a call that rings.</summary>
    public Color Dialog { get; }

    public Color Text { get; }

    /// <summary>Words that matter less, such as a field's name.</summary>
    public Color Quiet { get; }

    public Color Accent { get; }

    public Color AccentHover { get; }

    public Color OnAccent { get; }

    /// <summary>Around what has the keyboard.</summary>
    public Color Focus { get; }

    public Color Button { get; }

    public Color ButtonHover { get; }

    public Color ButtonLine { get; }

    public Color Field { get; }

    public Color FieldLine { get; }

    /// <summary>Words that say something is wrong.</summary>
    public Color Danger { get; }

    /// <summary>Hang up and Decline, and the band of a warning.</summary>
    public Color End { get; }

    public Color OnEnd { get; }

    public Color Answer { get; }

    public Color OnAnswer { get; }

    /// <summary>That the phone can be called.</summary>
    public Color Ready { get; }

    /// <summary>Behind a picture that does not fill its place.</summary>
    public Color Video { get; }

    public Color OnVideo { get; }

    /// <summary>Behind words over a picture: it can be seen through.</summary>
    public Color OverVideo { get; }

    /// <summary>Around the small picture of what is sent.</summary>
    public Color SelfLine { get; }

    /// <summary>The disc with the letters that stand for someone.</summary>
    public Color Face { get; }

    public Color OnFace { get; }

    /// <summary>The two colours of the mark (<see cref="Paint.Mark"/>).</summary>
    public Color MarkA { get; }

    public Color MarkB { get; }

    // Sizes, in pixels at 96 DPI: the same in every mode.
    public float BaseText { get; } = File.Pixels("--text-base");

    public float SmallText { get; } = File.Pixels("--text-small");

    public float LabelText { get; } = File.Pixels("--text-label");

    public float CallerText { get; } = File.Pixels("--text-caller");

    public float FaceText { get; } = File.Pixels("--text-face-large");

    public float FaceSize { get; } = File.Pixels("--phone-face-large");

    public float RoundButton { get; } = File.Pixels("--phone-round-large");

    public float Cut { get; } = File.Pixels("--cut");

    public float BracketSize { get; } = File.Pixels("--bracket-size");

    public float BracketWidth { get; } = File.Pixels("--bracket-width");

    public float GridSize { get; } = File.Pixels("--grid-size");

    /// <summary>The font of ordinary words, and the one of buttons, names of fields and times: the first of the theme's that this PC has.</summary>
    public string BodyFont { get; } = FirstInstalled(File.Fonts("--font-body"));

    public string MonoFont { get; } = FirstInstalled(File.Fonts("--font-mono"));

    /// <summary>The look to show now.</summary>
    public static Look Current(ThemeChoice choice) =>
        HighContrastIsOn ? HighContrast()
        : choice switch
        {
            ThemeChoice.Dark => Dark,
            ThemeChoice.Light => Light,
            _ => Registry.GetValue(Personalize, "AppsUseLightTheme", 1) is 0 ? Dark : Light,
        };

    /// <summary>Windows' own colours, whatever they are set to: nothing is told apart by a colour of ours.</summary>
    internal static Look HighContrast()
    {
        Color window = Plain(SystemColors.Window), text = Plain(SystemColors.WindowText), chosen = Plain(SystemColors.Highlight), onChosen = Plain(SystemColors.HighlightText);
        return new Look(
            window.GetBrightness() < 0.5f,
            name => name switch
            {
                "--bg" or "--bg-grid" or "--surface" or "--dialog-bg" or "--button-bg" or "--nav-hover-bg" or "--field-bg" or "--video-bg" or "--over-video" or "--face-bg" or "--logo-b" => window,
                "--accent" or "--accent-hover" or "--answer-bg" or "--danger-bg" or "--logo-a" => chosen,
                "--on-accent" or "--on-answer" or "--on-danger" => onChosen,
                _ => text,
            },
            faded: Plain(SystemColors.GrayText));

        static Color Plain(Color color) => Color.FromArgb(color.ToArgb());
    }

    /// <summary>A colour of something that cannot be pressed now: most of the way to what is behind it, as the admin UI's are.</summary>
    public Color Faded(Color color, Color behind) => _faded is { } grey && color.ToArgb() != behind.ToArgb() ? grey : Over(Color.FromArgb(140, color), behind);

    /// <summary>The first of these fonts that this PC has; Segoe UI, Windows' own, if it has none.</summary>
    internal static string FirstInstalled(IEnumerable<string> names) => names.FirstOrDefault(Installed) ?? "Segoe UI";

    /// <summary>A colour over another, which it may let through.</summary>
    internal static Color Over(Color color, Color behind)
    {
        int Part(byte front, byte back) => ((front * color.A) + (back * (255 - color.A)) + 127) / 255;
        return Color.FromArgb(255, Part(color.R, behind.R), Part(color.G, behind.G), Part(color.B, behind.B));
    }

    private static bool Installed(string name)
    {
        try
        {
            using var family = new FontFamily(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
