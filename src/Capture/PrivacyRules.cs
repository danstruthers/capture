using System.Text.RegularExpressions;

namespace Capture;

/// <summary>What a privacy rule does while a window it matches is there.</summary>
internal enum PrivacyRuleAction
{
    /// <summary>While a matching window is in the foreground, the recording is paused (and with it what viewers see and hear).</summary>
    Pause,

    /// <summary>Every matching window that can be seen is covered by a redaction, which follows it as it moves.</summary>
    Redact,
}

/// <summary>A top-level window that can be seen: not minimized, hidden or cloaked.</summary>
/// <param name="Handle">Tells it apart from other windows while it exists.</param>
/// <param name="Title">Its title, as the taskbar shows it.</param>
/// <param name="Process">The file name of the program it belongs to ("chrome.exe"); empty if that cannot be found out.</param>
/// <param name="Rect">Where it is, in desktop pixels.</param>
/// <param name="IsForeground">Whether it is the window the person is working in.</param>
internal sealed record WindowInfo(nint Handle, string Title, string Process, DesktopRect Rect, bool IsForeground);

/// <summary>
/// A rule that keeps windows out of the capture without anyone having to remember (--privacy-rule):
/// what it does, and which windows it applies to, by title and by program. Written
/// "redact:pci/blur; window=*Payment*; process=chrome.exe" or "pause:pci; process=keepass.exe":
/// <list type="bullet">
/// <item>the action, <c>pause</c> or <c>redact</c>; for pause, optionally <c>:reason</c> (privacy
/// when not given); for redact, optionally <c>:kind</c> (display when not given, which leaves the
/// sound alone; pci and sensitive mute it) and <c>/look</c> as for --redact;</item>
/// <item>then, separated by <c>;</c>, <c>window=</c> a pattern for the title and/or <c>process=</c>
/// one for the program's file name (".exe" may be left out). <c>*</c> stands for any text, <c>?</c>
/// for one character; letter case does not matter. A window has to match every pattern given.</item>
/// </list>
/// </summary>
/// <param name="Text">As it was written, normalized, for the log and the event log.</param>
internal sealed record PrivacyRule(PrivacyRuleAction Action, PauseReason Reason, RedactionKind Kind, RedactionLook Look, string? Window, string? Process, string Text)
{
    /// <summary>Parses a rule; throws <see cref="FormatException"/>, saying what is wrong.</summary>
    public static PrivacyRule Parse(string text)
    {
        string[] parts = text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new FormatException("a rule is an action, then window=... and/or process=..., separated by ;");
        }

        string head = parts[0];
        string? look = null;
        if (head.IndexOf('/') is var slash and >= 0)
        {
            look = head[(slash + 1)..];
            head = head[..slash];
        }

        string[] action = head.Split(':', 2, StringSplitOptions.TrimEntries);
        PauseReason reason = PauseReason.Privacy;
        RedactionKind kind = RedactionKind.Display;
        RedactionLook redactionLook = default;
        PrivacyRuleAction what = EnumNames.Parse<PrivacyRuleAction>(action[0]) ?? throw new FormatException($"'{action[0]}' is not pause or redact");
        if (what == PrivacyRuleAction.Pause)
        {
            if (look is not null)
            {
                throw new FormatException("only a redact rule says how it looks");
            }

            if (action.Length == 2)
            {
                reason = EnumNames.Parse<PauseReason>(action[1]) ?? throw new FormatException($"the reason for a pause has to be {EnumNames.List<PauseReason>()}");
            }
        }
        else
        {
            if (action.Length == 2)
            {
                kind = EnumNames.Parse<RedactionKind>(action[1]) ?? throw new FormatException($"the kind of redaction has to be {EnumNames.List<RedactionKind>()}");
            }

            if (look is not null)
            {
                redactionLook = RedactionLook.Parse(look);
            }
        }

        string? window = null;
        string? process = null;
        foreach (string matcher in parts[1..])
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

        string normalized = what == PrivacyRuleAction.Pause
            ? $"pause:{Name(reason)}"
            : $"redact:{Name(kind)}{(redactionLook == default ? string.Empty : $"/{redactionLook}")}";
        normalized += (window is null ? string.Empty : $"; window={window}") + (process is null ? string.Empty : $"; process={process}");
        return new PrivacyRule(what, reason, kind, redactionLook, window, process, normalized);
    }

    /// <summary>Whether <paramref name="window"/> matches every pattern of the rule.</summary>
    public bool Matches(WindowInfo window) =>
        (Window is null || Glob(Window).IsMatch(window.Title))
        && (Process is null || Glob(Process).IsMatch(window.Process) || (!Process.Contains('.') && Glob(Process + ".exe").IsMatch(window.Process)));

    public override string ToString() => Text;

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    /// <summary>A pattern with * and ? as a regular expression for the whole text, ignoring letter case.</summary>
    private static Regex Glob(string pattern) =>
        new($"^{Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".")}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
}

/// <summary>A redaction a rule wants: over one window it matches, keyed by the rule and the window so that it keeps its id as the window moves.</summary>
internal sealed record RuleRedaction(PrivacyRule Rule, nint Window, string Title, DesktopRect Area);

/// <summary>What the privacy rules want at one moment.</summary>
/// <param name="Pause">The pause rule that applies to the foreground window, if one does (the first in the list).</param>
/// <param name="Redactions">One redaction for each redact rule and each window it matches, in the order of the rules and then of the windows.</param>
internal sealed record PrivacyRuleOutcome(PrivacyRule? Pause, IReadOnlyList<RuleRedaction> Redactions)
{
    /// <summary>What the rules want, given the windows that can be seen.</summary>
    public static PrivacyRuleOutcome Evaluate(IReadOnlyList<PrivacyRule> rules, IReadOnlyList<WindowInfo> windows)
    {
        PrivacyRule? pause = windows.FirstOrDefault(window => window.IsForeground) is { } foreground
            ? rules.FirstOrDefault(rule => rule.Action == PrivacyRuleAction.Pause && rule.Matches(foreground))
            : null;
        RuleRedaction[] redactions =
        [
            .. rules.Where(rule => rule.Action == PrivacyRuleAction.Redact)
                .SelectMany(rule => windows.Where(rule.Matches).Select(window => new RuleRedaction(rule, window.Handle, window.Title, window.Rect))),
        ];
        return new PrivacyRuleOutcome(pause, redactions);
    }
}
