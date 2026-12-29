using System.Drawing;
using System.Text;
using Capture.Appearance;
using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// The look the capture client's windows share with its viewer pages and with the private phone
/// system's admin UI (<see cref="Look"/>): one file, theme.css, holds it, and this checks that the
/// windows take it from there, and that what they write can be read on what it is written on.
/// </summary>
public sealed class LookTests
{
    private const string Sample = """
        /* A comment with --accent: #000000; in it. */
        :root { --text-base: 14px; --cut: 7px; --font-mono: "Not Here Mono", "Consolas", monospace; }
        @media (pointer: coarse) { :root { --text-base: 40px; } }
        :root,
        :root[data-theme="dark"] { --bg: #000000; --accent: #3FE0FF; --surface: rgba(255, 255, 255, 0.5); --button-bg: transparent; }
        :root[data-theme="light"] { --bg: #ffffff; --accent: #ff5b1f; --surface: rgba(0, 0, 0, 0.5); --button-bg: #ffffff; }
        """;

    public static TheoryData<bool> Modes => [true, false];

    [Fact]
    public void A_theme_file_has_colours_for_each_mode_and_sizes_and_fonts_for_both()
    {
        var file = ThemeFile.Parse(Sample);
        Assert.Equal(Color.FromArgb(0x3F, 0xE0, 0xFF), file.Color("dark", "--accent"));
        Assert.Equal(Color.FromArgb(0xFF, 0x5B, 0x1F), file.Color("light", "--accent"));
        Assert.Equal(128, file.Color("dark", "--surface").A);
        Assert.Equal(0, file.Color("dark", "--button-bg").A);
        Assert.Equal(14, file.Pixels("--text-base")); // a mouse's, not a finger's
        Assert.Equal(["Not Here Mono", "Consolas", "monospace"], file.Fonts("--font-mono"));

        // A value the file does not have is a mistake here, not a colour to guess.
        Assert.Contains("--missing", Assert.Throws<InvalidOperationException>(() => file.Color("dark", "--missing")).Message);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void The_windows_have_the_viewer_pages_own_colours(bool dark)
    {
        var file = ThemeFile.Parse(Encoding.UTF8.GetString(ViewerPage.Find("/theme.css")!.Value.Content));
        string mode = dark ? "dark" : "light";
        Look look = dark ? Look.Dark : Look.Light;
        Assert.Equal(dark, look.IsDark);
        Assert.Equal(file.Color(mode, "--bg"), look.Page);
        Assert.Equal(file.Color(mode, "--accent"), look.Accent);
        Assert.Equal(file.Color(mode, "--danger-bg"), look.End);
        Assert.Equal(file.Color(mode, "--answer-bg"), look.Answer);
        Assert.Equal(file.Pixels("--text-base"), look.BaseText);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Nothing_the_windows_are_filled_with_can_be_seen_through(bool dark)
    {
        Look look = dark ? Look.Dark : Look.Light;
        Assert.All(new[] { look.Page, look.Grid, look.Card, look.Button, look.ButtonHover, look.Field, look.Video, look.Dialog, look.Face }, color => Assert.Equal(255, color.A));
        Assert.InRange(look.OverVideo.A, 100, 254); // the band behind words over a picture can
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Words_can_be_read_on_what_they_are_written_on(bool dark)
    {
        Look look = dark ? Look.Dark : Look.Light;
        (string What, Color Words, Color On)[] pairs =
        [
            ("words on the panel", look.Text, look.Card),
            ("quiet words on the panel", look.Quiet, look.Card),
            ("a field's name", look.Quiet, look.Card),
            ("words on the page", look.Text, look.Page),
            ("Ready", look.Ready, look.Card),
            ("not registered", look.Danger, look.Card),
            ("a button", look.Text, look.Button),
            ("a button pointed at", look.Text, look.ButtonHover),
            ("the main button", look.OnAccent, look.Accent),
            ("the main button pointed at", look.OnAccent, look.AccentHover),
            ("Answer", look.OnAnswer, look.Answer),
            ("Decline", look.OnEnd, look.End),
            ("the number typed", look.Text, look.Field),
            ("words by the picture", look.OnVideo, look.Video),
            ("who calls", look.Text, look.Dialog),
            ("that they call", look.Quiet, look.Dialog),
            ("the letters for someone", look.OnFace, look.Face),
        ];
        Assert.Empty(pairs.Select(pair => (pair.What, Ratio: Contrast(pair.Words, pair.On))).Where(pair => pair.Ratio < 4.5).Select(pair => $"{pair.What}: {pair.Ratio:0.00}"));
    }

    [Fact]
    public void High_contrast_has_Windows_own_colours()
    {
        Look look = Look.HighContrast();
        Assert.Equal(SystemColors.Window.ToArgb(), look.Page.ToArgb());
        Assert.Equal(SystemColors.WindowText.ToArgb(), look.Text.ToArgb());
        Assert.Equal(SystemColors.Highlight.ToArgb(), look.Accent.ToArgb());
        Assert.Equal(SystemColors.HighlightText.ToArgb(), look.OnAccent.ToArgb());
        Assert.Equal(SystemColors.GrayText.ToArgb(), look.Faded(look.Text, look.Page).ToArgb());
    }

    [Fact]
    public void A_mode_asked_for_is_the_one_shown_whatever_Windows_is_set_to()
    {
        if (Look.HighContrastIsOn)
        {
            return; // it comes before either
        }

        Assert.Same(Look.Dark, Look.Current(ThemeChoice.Dark));
        Assert.Same(Look.Light, Look.Current(ThemeChoice.Light));
        Assert.Contains(Look.Current(ThemeChoice.Windows), new[] { Look.Dark, Look.Light });
    }

    [Fact]
    public void The_first_font_this_PC_has_is_used()
    {
        Assert.Equal("Segoe UI", Look.FirstInstalled(["No Such Font Anywhere", "Segoe UI", "Arial"]));
        Assert.Equal("Segoe UI", Look.FirstInstalled(["No Such Font Anywhere", "sans-serif"])); // Windows' own, with none of them
    }

    internal static double Contrast(Color one, Color other)
    {
        static double Light(Color color)
        {
            static double Part(byte value) => value / 255.0 is var part && part <= 0.04045 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4);
            return (0.2126 * Part(color.R)) + (0.7152 * Part(color.G)) + (0.0722 * Part(color.B));
        }

        double a = Light(one), b = Light(other);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
