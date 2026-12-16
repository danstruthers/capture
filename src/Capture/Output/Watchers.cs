using System.Globalization;
using System.Text;
using Capture.TalkBack;
using SIPSorcery.SIP;

namespace Capture.Output;

/// <summary>How a viewer watches, so far as the capture client can tell.</summary>
internal enum ViewerKind
{
    /// <summary>A viewer page, over the WebSocket or a SIP call's data channel (or another program over the WebSocket).</summary>
    Browser,

    /// <summary>A phone, whose call a PBX such as FreeSWITCH bridged to the capture client over plain RTP.</summary>
    Phone,
}

/// <summary>
/// Someone being sent the capture now (<see cref="StreamServer.Watchers"/>), as the person at this
/// PC is shown them: by name, and how they watch.
/// </summary>
/// <param name="Id">Which client it is: numbered as they come, so that the list is in that order, and a viewer who stops being sent media for a while (a pause, a new WebRTC session) keeps theirs.</param>
/// <param name="Name">Who they are, at most <see cref="ViewerNames.MaxLength"/> characters on one line (<see cref="ViewerNames"/>): plain text, never markup.</param>
/// <param name="Kind">How they watch.</param>
/// <param name="TalkingBack">Whether they are talking back (sending their microphone or camera to this PC), and how; null if not.</param>
internal sealed record Watcher(long Id, string Name, ViewerKind Kind, TalkBackState? TalkingBack = null)
{
    /// <summary>"Ada Admin in a browser", "Front desk (400001) on a phone (talking back)", "Bob in a browser (talking back, muted)".</summary>
    public string Describe()
    {
        string how = Kind == ViewerKind.Phone ? "on a phone" : "in a browser";
        return TalkingBack switch
        {
            null => $"{Name} {how}",
            { Muted: true } => $"{Name} {how} (talking back, muted)",
            _ => $"{Name} {how} (talking back)",
        };
    }

    /// <summary>"Ada Admin", "Ada Admin (talking back)" or "Ada Admin (muted)": for the tooltip, where room is short.</summary>
    public string ShortName => TalkingBack switch
    {
        null => Name,
        { Muted: true } => $"{Name} (muted)",
        _ => $"{Name} (talking back)",
    };

    /// <summary>
    /// <paramref name="watchers"/> as the person at this PC is shown them: someone watching in
    /// several windows of a browser (the viewer page's pop-outs, or tabs), each a connection of its
    /// own by the same name, is one, in the order they came. The windows that talk back are the ones
    /// listed, each with its own controls; of none that does, the first. Phones are each their own.
    /// </summary>
    public static IReadOnlyList<Watcher> OnePerPerson(IEnumerable<Watcher> watchers)
    {
        Watcher[] all = [.. watchers];
        return [.. all.Where(watcher => watcher.Kind != ViewerKind.Browser || Listed(watcher, [.. all.Where(other => other.SamePerson(watcher))]))];

        static bool Listed(Watcher watcher, Watcher[] windows) =>
            watcher.TalkingBack is not null || (windows.All(window => window.TalkingBack is null) && windows[0] == watcher);
    }

    /// <summary>Whether <paramref name="other"/> is this viewer in another window of a browser: by the same name. Phones are each their own.</summary>
    public bool SamePerson(Watcher other) => Kind == ViewerKind.Browser && other.Kind == ViewerKind.Browser && Name == other.Name;
}

/// <summary>
/// The names viewers are shown by to the person at this PC. A viewer page's or a phone's SIP call
/// is named by the SIP server, when the server is trusted to say (--sip-trust), in
/// <see cref="SipEndpoint.ViewerHeader"/>: a display string, percent-encoded UTF-8 as JavaScript's
/// encodeURIComponent makes it, which is decoded and nothing more. Without one that can be read, the
/// call is named by its caller's SIP user (a phone's number), and failing that
/// <see cref="Someone"/>. Every name is made one line of plain text, without characters that do
/// not show or that turn text round, and at most <see cref="MaxLength"/> characters long.
/// </summary>
internal static class ViewerNames
{
    /// <summary>The longest name shown, in UTF-16 units: as long as a person's name in the people file can be.</summary>
    public const int MaxLength = PeopleList.MaxNameLength;

    /// <summary>The longest header read: far more than <see cref="MaxLength"/> characters can take, even at 12 characters each (%F0%9F%98%80).</summary>
    public const int MaxHeaderLength = 4096;

    /// <summary>A caller known by nothing at all.</summary>
    public const string Someone = "Someone";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Who a call is from, for the person at this PC: the name the SIP server gave in
    /// <see cref="SipEndpoint.ViewerHeader"/>, if <paramref name="headerTrusted"/> and it can be read
    /// (one header, not empty, well formed); otherwise the caller's SIP user, from the From header
    /// (never the display name the caller gave itself); otherwise <see cref="Someone"/>.
    /// </summary>
    /// <param name="headerTrusted">Whether the call came from a SIP server trusted to name its callers (--sip-trust, and from the server).</param>
    public static string ForCall(SIPRequest invite, bool headerTrusted) =>
        (headerTrusted ? FromServer(invite) : null) ?? FromCaller(invite) ?? Someone;

    /// <summary>The name in the call's <see cref="SipEndpoint.ViewerHeader"/>; null when it has none, more than one (which did the server add?) or one that cannot be read.</summary>
    public static string? FromServer(SIPRequest invite)
    {
        string[] given = [.. SipEndpoint.Headers(invite, SipEndpoint.ViewerHeader)];
        return given.Length == 1 ? Decode(given[0]) : null;
    }

    /// <summary>The caller's SIP user (a phone's number), unescaped and made a name; null when there is none.</summary>
    public static string? FromCaller(SIPRequest invite)
    {
        try
        {
            return Clean(invite.Header.From?.FromURI?.UnescapedUser);
        }
        catch (Exception)
        {
            return null; // an escape in it that cannot be undone: as if it had none
        }
    }

    /// <summary>
    /// A header's percent-encoded UTF-8, decoded and made a name (<see cref="Clean"/>). Null for
    /// none, for one that is empty or longer than <see cref="MaxHeaderLength"/>, and for one
    /// encodeURIComponent could not have made: a character it would have encoded (a space, +, &lt;),
    /// a % without two hex digits after it, or bytes that are not UTF-8.
    /// </summary>
    public static string? Decode(string? header)
    {
        if (header is null || header.Length > MaxHeaderLength)
        {
            return null;
        }

        byte[] bytes = new byte[header.Length];
        int count = 0;
        for (int i = 0; i < header.Length; i++)
        {
            char c = header[i];
            if (c == '%')
            {
                if (i + 2 >= header.Length || !char.IsAsciiHexDigit(header[i + 1]) || !char.IsAsciiHexDigit(header[i + 2]))
                {
                    return null;
                }

                bytes[count++] = (byte)((HexValue(header[i + 1]) << 4) | HexValue(header[i + 2]));
                i += 2;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')')
            {
                bytes[count++] = (byte)c;
            }
            else
            {
                return null;
            }
        }

        try
        {
            return Clean(StrictUtf8.GetString(bytes, 0, count));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="text"/> as a name: on one line (line breaks, tabs and other control
    /// characters become spaces, and runs of spaces one), without characters that do not show or
    /// that change the direction of the text (U+202E, U+200B), trimmed, and cut to
    /// <see cref="MaxLength"/> (<see cref="Shorten"/>). Null when nothing is left.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var name = new StringBuilder(Math.Min(text.Length, MaxLength * 2));
        bool space = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Format: // bidirectional controls, zero-width spaces, soft hyphens
                    continue;
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator:
                    space = name.Length > 0;
                    continue;
                default:
                    if (Rune.IsWhiteSpace(rune))
                    {
                        space = name.Length > 0;
                        continue;
                    }

                    break;
            }

            if (space)
            {
                name.Append(' ');
                space = false;
            }

            name.Append(rune.ToString());
            if (name.Length > MaxLength * 2)
            {
                break; // enough to cut from
            }
        }

        return name.Length == 0 ? null : Shorten(name.ToString(), MaxLength);
    }

    /// <summary>
    /// <paramref name="text"/> if it is at most <paramref name="length"/> UTF-16 units long;
    /// otherwise as much of it as fits with "…" after it, cut between characters (never inside a
    /// surrogate pair or before a combining mark), without the spaces, commas and line breaks before the cut.
    /// </summary>
    public static string Shorten(string text, int length)
    {
        if (text.Length <= length)
        {
            return text;
        }

        if (length <= 0)
        {
            return string.Empty;
        }

        int end = 0;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            int next = elements.ElementIndex + elements.GetTextElement().Length;
            if (next > length - 1)
            {
                break;
            }

            end = next;
        }

        return string.Concat(text.AsSpan(0, end).TrimEnd(" ,\n"), "…");
    }

    private static int HexValue(char digit) => digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10;
}
