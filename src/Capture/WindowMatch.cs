using System.Text.RegularExpressions;

namespace Capture;

/// <summary>
/// Which windows something applies to, by title and by program, as the privacy rules and --window
/// name them: <c>window=</c> a pattern for the title and/or <c>process=</c> one for the program's
/// file name (".exe" may be left out), separated by <c>;</c>. <c>*</c> stands for any text, <c>?</c>
/// for one character; letter case does not matter. A window has to match every pattern given.
/// </summary>
/// <param name="Window">The pattern for the title; null to take any title.</param>
/// <param name="Process">The pattern for the program's file name; null to take any program.</param>
internal sealed record WindowMatch(string? Window, string? Process)
{
    /// <summary>
    /// Parses "window=...; process=..." (either, or both). Text without <c>=</c> is a pattern for
    /// the title alone, when <paramref name="bareTitle"/> allows it (--window "*Notepad*").
    /// Throws <see cref="FormatException"/>, saying what is wrong.
    /// </summary>
    public static WindowMatch Parse(string text, bool bareTitle = false)
    {
        string[] parts = text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (bareTitle && parts.Length == 1 && !parts[0].Contains('='))
        {
            return new WindowMatch(parts[0], null);
        }

        return Parse(parts);
    }

    /// <summary>Parses the parts of a rule after its action: each <c>window=</c> or <c>process=</c> with a pattern, at most once each.</summary>
    public static WindowMatch Parse(IEnumerable<string> parts)
    {
        string? window = null;
        string? process = null;
        foreach (string matcher in parts)
        {
            string[] pair = matcher.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair[1].Length == 0)
            {
                throw new FormatException($"'{matcher}' is not window=<pattern> or process=<pattern>");
            }

            switch (pair[0].ToLowerInvariant())
            {
                case "window" when window is null:
                    window = pair[1];
                    break;
                case "process" when process is null:
                    process = pair[1];
                    break;
                case "window" or "process":
                    throw new FormatException($"{pair[0]} is given twice");
                default:
                    throw new FormatException($"'{pair[0]}' is not window or process");
            }
        }

        return window is null && process is null
            ? throw new FormatException("give window=<pattern>, process=<pattern> or both")
            : new WindowMatch(window, process);
    }

    /// <summary>Whether <paramref name="window"/> matches every pattern given.</summary>
    public bool Matches(WindowInfo window) =>
        (Window is null || Glob(Window).IsMatch(window.Title))
        && (Process is null || Glob(Process).IsMatch(window.Process) || (!Process.Contains('.') && Glob(Process + ".exe").IsMatch(window.Process)));

    /// <summary>"window=*Payment*; process=chrome.exe", with only the patterns given.</summary>
    public override string ToString() =>
        string.Join("; ", new[] { Window is null ? null : $"window={Window}", Process is null ? null : $"process={Process}" }.OfType<string>());

    /// <summary>A pattern with * and ? as a regular expression for the whole text, ignoring letter case.</summary>
    private static Regex Glob(string pattern) =>
        new($"^{Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".")}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
}
