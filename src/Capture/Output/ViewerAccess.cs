using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace Capture.Output;

/// <summary>What a client's token lets it do.</summary>
internal enum ViewerRights
{
    /// <summary>Nothing: it gave no token, or not one of this capture client's.</summary>
    None,

    /// <summary>
    /// Watch: connect, get the state and the media, choose streams, ask for a new WebRTC session,
    /// and read the status (GET /health, /metrics). Not control the capture or download recordings.
    /// </summary>
    Watch,

    /// <summary>Everything a client can do, so far as --no-remote-control allows.</summary>
    Control,
}

/// <summary>
/// Who a client is, as its token says: a person in the people file (--people), or whoever has the
/// shared token (--token) or the view-only token (--view-token); and so what it may do.
/// </summary>
/// <param name="Name">The person's name from the people file; null for the shared tokens, and when no token is needed.</param>
/// <param name="Rights">What its token lets it do.</param>
/// <param name="Description">How the log names its token: "Alice Smith", "the shared token", "the view-only token".</param>
internal sealed record ClientIdentity(string? Name, ViewerRights Rights, string Description)
{
    /// <summary>A client that gave no token of this capture client's, when one is needed.</summary>
    public static ClientIdentity Nobody { get; } = new(null, ViewerRights.None, "no token of this capture client's");

    /// <summary>Any client, when the capture client needs no token at all.</summary>
    public static ClientIdentity Anyone { get; } = new(null, ViewerRights.Control, "no token (none is needed)");

    /// <summary>Whoever has the shared token (--token).</summary>
    public static ClientIdentity SharedToken { get; } = new(null, ViewerRights.Control, "the shared token");

    /// <summary>Whoever has the view-only token (--view-token).</summary>
    public static ClientIdentity ViewOnlyToken { get; } = new(null, ViewerRights.Watch, "the view-only token");

    /// <summary>A caller the SIP server passed on without a token (--sip-trust): the server decided it may call, and it may watch.</summary>
    public static ClientIdentity SipServer { get; } = new(null, ViewerRights.Watch, "no token, let through by the SIP server");

    /// <summary>The person in the people file whose token it gave; null for the others.</summary>
    public Person? Person { get; init; }

    /// <summary>What the page is told it is: <see cref="PersonRole.Control"/> for a token that may control, otherwise <see cref="PersonRole.View"/>.</summary>
    public PersonRole Role => Rights == ViewerRights.Control ? PersonRole.Control : PersonRole.View;

    /// <summary>A person in the people file, with the rights of their role.</summary>
    public static ClientIdentity Of(Person person) =>
        new(person.Name, person.Role == PersonRole.Control ? ViewerRights.Control : ViewerRights.Watch, person.Name) { Person = person };

    /// <summary>Who asked, for the log and the event logs: "Alice Smith (a viewer at 10.0.0.5:50123)" for a person; otherwise <paramref name="from"/> as it is.</summary>
    /// <param name="from">Where the request came from: "a viewer at ...", "an HTTP client at ...".</param>
    public string Describe(string from) => Name is null ? from : $"{Name} ({from})";
}

/// <summary>
/// Who may connect, and who may use what the server offers beyond watching. A page may open the
/// WebSocket if it is this capture client's own or from an origin given with --allow-origin
/// (<see cref="IsOriginAllowed"/>), and a client needs a token if there is one: the full token
/// (--token) for everything, the view-only token (--view-token) to watch, and each person's own
/// token in the people file (--people) for what their role allows (<see cref="IdentityOf"/>).
/// Over HTTP (the recordings, and control requests) a client also has to be one that could
/// control the capture over the WebSocket: it reached this server by an IP address, localhost or
/// this PC's name (or is a page from an origin given with --allow-origin), it gave a token that
/// may control, and remote control is on (<see cref="Refusal"/>).
/// </summary>
internal static class ViewerAccess
{
    /// <summary>
    /// Who a client that gave <paramref name="token"/> is, and so what it may do: anything when the
    /// capture client has no token and no people file; otherwise everything with the full token,
    /// watch with the view-only one, what their role allows with a person's own, and nothing with
    /// any other or none.
    /// </summary>
    public static ClientIdentity IdentityOf(string? token, StreamSettings settings)
    {
        PeopleList? people = settings.People?.Current;
        if (settings.Token is null && settings.ViewToken is null && people is null)
        {
            return ClientIdentity.Anyone;
        }

        // Every token compared, whichever matches, so that the time taken says nothing about which one it was.
        bool full = settings.Token is { } expected && TokenMatches(token, expected);
        bool view = settings.ViewToken is { } viewOnly && TokenMatches(token, viewOnly);
        Person? person = people?.Find(token);
        return full ? ClientIdentity.SharedToken
            : view ? ClientIdentity.ViewOnlyToken
            : person is not null ? ClientIdentity.Of(person)
            : ClientIdentity.Nobody;
    }

    /// <summary>Why a client may not use <paramref name="what"/> ("the recordings"); null when it may.</summary>
    /// <param name="who">Who the client is, by its token (<see cref="IdentityOf"/>).</param>
    /// <param name="origin">The Origin header: present when a page asked (fetch), absent for a link followed or a program.</param>
    /// <param name="host">The Host header: how the client reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="ThisPcNames"/> unless a test says otherwise.</param>
    /// <param name="needsControl">Whether it changes or hands over something (not just reads the status), so that a token that may control and remote control are needed.</param>
    public static string? Refusal(string what, ClientIdentity who, string? origin, string? host, StreamSettings settings, IReadOnlySet<string>? thisPc = null, bool needsControl = true)
    {
        bool reachable = origin is { Length: > 0 }
            ? IsOriginAllowed(origin, host, settings.AllowedOrigins, thisPc, settings.Secure)
            : IsTrustedHost(host, thisPc);
        if (!reachable)
        {
            return $"{Capitalized(what)} are served only to this capture client's own page, opened by an IP address, localhost or this PC's name, to a program that reached it so, or to a page from an origin given with --allow-origin.";
        }

        if (who.Rights == ViewerRights.None)
        {
            return $"{Capitalized(what)} need this capture client's token: add ?token=... as in the address it shows at startup.";
        }

        if (needsControl && who.Rights == ViewerRights.Watch)
        {
            return who.Name is { } name
                ? $"{name} may watch this capture client, not use {what} (their role in the people file is view)."
                : $"The view-only token lets a client watch this capture client, not use {what}.";
        }

        return settings.RemoteControl || !needsControl ? null : $"Viewers may only watch this capture client (--no-remote-control), not use {what}.";
    }

    /// <summary>Whether a page from <paramref name="origin"/> may read the answer (CORS): one from an origin given with --allow-origin.</summary>
    public static bool MayRead(string? origin, string? host, StreamSettings settings) =>
        origin is { Length: > 0 } && IsOriginAllowed(origin, host, settings.AllowedOrigins, secure: settings.Secure);

    /// <summary>
    /// A WebSocket is not covered by the browser's same-origin policy: any web page can open one to
    /// this port. Checking the Origin header keeps arbitrary sites from watching or controlling
    /// the capture. Clients that send no Origin (anything that is not a browser) are not restricted by this.
    /// <para>
    /// Allowed: the page this capture client serves itself, and any origin given with
    /// --allow-origin. The page is recognised by its origin being this server's address as the
    /// browser reached it (the Host header). That counts only when the browser reached it by an
    /// IP address, by localhost or by this PC's name: under any other name the page could be a
    /// web site whose name was pointed at this PC to get past the check (DNS rebinding).
    /// </para>
    /// </summary>
    /// <param name="host">The request's Host header: how the browser reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="ThisPcNames"/> unless a test says otherwise.</param>
    /// <param name="secure">Whether this server serves HTTPS (--cert), so that its own page's origin is https:// rather than http://.</param>
    public static bool IsOriginAllowed(string? origin, string? host, IReadOnlyList<string> allowedOrigins, IReadOnlySet<string>? thisPc = null, bool secure = false) =>
        string.IsNullOrEmpty(origin)
        || allowedOrigins.Contains("*")
        || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
        || (host is { Length: > 0 }
            && origin.Equals($"{(secure ? "https" : "http")}://{host}", StringComparison.OrdinalIgnoreCase)
            && IsTrustedHostName(HostName(host), thisPc ?? ThisPcNames));

    /// <summary>Whether a Host header names this server by an IP address, localhost or this PC's name, which no other site can take over (see <see cref="IsOriginAllowed"/>).</summary>
    public static bool IsTrustedHost(string? host, IReadOnlySet<string>? thisPc = null) =>
        host is { Length: > 0 } && IsTrustedHostName(HostName(host), thisPc ?? ThisPcNames);

    /// <summary>This PC's own names: its computer name, and its full DNS name when it has one.</summary>
    public static IReadOnlySet<string> ThisPcNames { get; } = FindThisPcNames();

    /// <summary>"192.168.1.20:8081" -> "192.168.1.20"; "[::1]:8081" -> "[::1]"; "localhost" -> "localhost".</summary>
    private static string HostName(string host)
    {
        if (host.StartsWith('['))
        {
            int close = host.IndexOf(']');
            return close < 0 ? host : host[..(close + 1)];
        }

        int colon = host.IndexOf(':');
        return colon < 0 ? host : host[..colon];
    }

    private static bool IsTrustedHostName(string name, IReadOnlySet<string> thisPc) =>
        IPAddress.TryParse(name.Trim('[', ']'), out _)
        || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || thisPc.Contains(name);

    private static HashSet<string> FindThisPcNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Environment.MachineName };
        try
        {
            IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
            names.Add(properties.HostName);
            if (properties.DomainName is { Length: > 0 } domain)
            {
                names.Add($"{properties.HostName}.{domain}");
            }
        }
        catch (NetworkInformationException)
        {
            // The computer name is still right.
        }

        return names;
    }

    /// <summary>Whether a client gave the token; compared in constant time, so that timing gives nothing away.</summary>
    public static bool TokenMatches(string? given, string expected) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    /// <summary>A new token: for viewers when none was set (or only a view-only one), and for a person in the people file (capture --new-token). 128 random bits, in characters that need no escaping in a URL.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Capitalized(string what) => char.ToUpperInvariant(what[0]) + what[1..];
}
