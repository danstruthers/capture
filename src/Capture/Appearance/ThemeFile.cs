using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Capture.Appearance;

/// <summary>
/// theme.css, as far as the windows need it: its values by name ("--accent"), with a set of colours
/// for each mode (<c>:root[data-theme="dark"]</c>, <c>"light"</c>), and the sizes and fonts both modes
/// share, in its first block. What a finger's larger sizes change (the block in the media query) is
/// left out: the windows are worked with a mouse.
/// </summary>
internal sealed partial class ThemeFile
{
    private readonly Dictionary<string, Dictionary<string, string>> _blocks;

    private ThemeFile(Dictionary<string, Dictionary<string, string>> blocks) => _blocks = blocks;

    /// <summary>Reads the file's text.</summary>
    public static ThemeFile Parse(string css)
    {
        string plain = Comment().Replace(css, string.Empty);
        var blocks = new Dictionary<string, Dictionary<string, string>>();
        foreach (Match block in Block().Matches(plain))
        {
            // ":root" alone is what both modes share, the first time: the media query's comes later.
            string name = Mode().Match(block.Groups["selector"].Value) is { Success: true } mode ? mode.Groups["mode"].Value : string.Empty;
            blocks.TryAdd(name, Values(block.Groups["values"].Value));
        }

        return new ThemeFile(blocks);
    }

    /// <summary>A mode's colour, which may be one that can be seen through (A below 255).</summary>
    public Color Color(string mode, string name)
    {
        string value = Value(mode, name);
        if (value == "transparent")
        {
            return System.Drawing.Color.FromArgb(0, 0, 0, 0);
        }

        if (value is ['#', ..] && value.Length == 7 && int.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
        {
            return System.Drawing.Color.FromArgb(255, System.Drawing.Color.FromArgb(rgb));
        }

        if (Rgba().Match(value) is { Success: true } parts)
        {
            int Part(int number) => int.Parse(parts.Groups[number].ValueSpan, CultureInfo.InvariantCulture);
            double alpha = double.Parse(parts.Groups[4].ValueSpan, CultureInfo.InvariantCulture);
            return System.Drawing.Color.FromArgb((int)Math.Round(alpha * 255, MidpointRounding.AwayFromZero), Part(1), Part(2), Part(3));
        }

        throw new InvalidOperationException($"theme.css: {name} is not a colour the windows can use: {value}");
    }

    /// <summary>A size, in pixels at 96 DPI.</summary>
    public float Pixels(string name)
    {
        string value = Value(string.Empty, name);
        return value == "0" ? 0
            : value.EndsWith("px", StringComparison.Ordinal) && float.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out float pixels) ? pixels
            : throw new InvalidOperationException($"theme.css: {name} is not a size in pixels: {value}");
    }

    /// <summary>A list of fonts, the one wanted most first.</summary>
    public string[] Fonts(string name) => [.. Value(string.Empty, name).Split(',').Select(font => font.Trim().Trim('"', '\''))];

    private static Dictionary<string, string> Values(string block)
    {
        var values = new Dictionary<string, string>();
        foreach (Match value in Setting().Matches(block))
        {
            values[value.Groups["name"].Value] = value.Groups["value"].Value.Trim();
        }

        return values;
    }

    private string Value(string block, string name) =>
        _blocks.TryGetValue(block, out Dictionary<string, string>? values) && values.TryGetValue(name, out string? value)
            ? value
            : throw new InvalidOperationException($"theme.css has no {name}{(block.Length > 0 ? $" for the {block} mode" : string.Empty)}.");

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(?<selector>:root[^{}]*)\{(?<values>[^{}]*)\}")]
    private static partial Regex Block();

    [GeneratedRegex(@"data-theme=""(?<mode>\w+)""")]
    private static partial Regex Mode();

    [GeneratedRegex(@"(?<name>--[\w-]+)\s*:\s*(?<value>[^;]+);")]
    private static partial Regex Setting();

    [GeneratedRegex(@"^rgba\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*([\d.]+)\s*\)$")]
    private static partial Regex Rgba();
}
