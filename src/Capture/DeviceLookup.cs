using System.Text.RegularExpressions;

namespace Capture;

/// <summary>
/// How a device named on the command line, in capture.json or by a viewer is found: one rule for
/// audio devices and cameras alike. A selector is
/// <list type="number">
/// <item>a number, as --list-devices shows it (numbers change when devices are plugged in or out,
/// so a saved setting is better off with a name);</item>
/// <item>the device's id, as Windows knows it;</item>
/// <item>its whole name;</item>
/// <item>or part of its name, when only one device's name contains it.</item>
/// </list>
/// Case, spaces round the selector and runs of spaces within it do not count (Windows gives some
/// cameras names like "USB  Live  Camera").
/// </summary>
internal static partial class DeviceLookup
{
    /// <summary>The number the selector is, if it is one.</summary>
    public static bool IsNumber(string selector, out int number) => int.TryParse(selector.Trim(), out number);

    /// <summary>
    /// The device the selector names by id, whole name or part of the name (steps 2-4 above); null
    /// if none. Throws <see cref="ArgumentException"/> if several names contain it.
    /// </summary>
    /// <param name="kinds">What the devices are, for the message: "audio devices".</param>
    /// <param name="numberHint">What else the user can give, for the message: "the device number".</param>
    public static T? ByIdOrName<T>(IEnumerable<T> devices, string selector, Func<T, string> id, Func<T, string> name, string kinds, string numberHint)
    {
        string text = Tidy(selector);
        List<T> all = [.. devices];
        if (all.FirstOrDefault(device => id(device).Equals(text, StringComparison.OrdinalIgnoreCase) || Tidy(name(device)).Equals(text, StringComparison.CurrentCultureIgnoreCase)) is { } exact)
        {
            return exact;
        }

        List<T> matches = [.. all.Where(device => Tidy(name(device)).Contains(text, StringComparison.CurrentCultureIgnoreCase))];
        return matches.Count switch
        {
            0 => default,
            1 => matches[0],
            _ => throw new ArgumentException($"\"{text}\" matches {matches.Count} {kinds} ({string.Join("; ", matches.Select(name))}). Use more of the name, or {numberHint}."),
        };
    }

    /// <summary>The text with spaces round it removed, and each run of spaces within it made one.</summary>
    public static string Tidy(string text) => Spaces().Replace(text.Trim(), " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
