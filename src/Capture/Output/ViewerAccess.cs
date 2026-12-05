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
/// Who may connect, and who may use what the server offers beyond watching. A page may open the
/// WebSocket if it is this capture client's own or from an origin given with --allow-origin
/// (<see cref="IsOriginAllowed"/>), and a client needs a token if there is one: the full token
/// (--token) for everything, the view-only token (--view-token) to watch (<see cref="RightsOf"/>).
/// Over HTTP (the recordings, and control requests) a client also has to be one that could
/// control the capture over the WebSocket: it reached this server by an IP address, localhost or
/// this PC's name (or is a page from an origin given with --allow-origin), it gave the full
/// token, and remote control is on (<see cref="Refusal"/>).
/// </summary>
internal static class ViewerAccess
{
    /// <summary>
    /// What a client that gave <paramref name="token"/> may do: everything when the capture client
    /// has no token at all; otherwise everything with the full token, watch with the view-only one,
    /// and nothing with any other or none.
    /// </summary>
    public static ViewerRights RightsOf(string? token, StreamSettings settings)
    {
        if (settings.Token is null && settings.ViewToken is null)
        {
            return ViewerRights.Control;
        }

        // Both compared, whichever matches, so that the time taken says nothing about which one it was.
        bool full = settings.Token is { } expected && TokenMatches(token, expected);
        bool view = settings.ViewToken is { } viewOnly && TokenMatches(token, viewOnly);
        return full ? ViewerRights.Control : view ? ViewerRights.Watch : ViewerRights.None;
    }

    /// <summary>Why a client may not use <paramref name="what"/> ("the recordings"); null when it may.</summary>
    /// <param name="origin">The Origin header: present when a page asked (fetch), absent for a link followed or a program.</param>
    /// <param name="host">The Host header: how the client reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="ThisPcNames"/> unless a test says otherwise.</param>
    /// <param name="needsControl">Whether it changes or hands over something (not just reads the status), so that the full token and remote control are needed.</param>
    public static string? Refusal(string what, string? token, string? origin, string? host, StreamSettings settings, IReadOnlySet<string>? thisPc = null, bool needsControl = true)
    {
        bool reachable = origin is { Length: > 0 }
            ? IsOriginAllowed(origin, host, settings.AllowedOrigins, thisPc, settings.Secure)
            : IsTrustedHost(host, thisPc);
        if (!reachable)
        {
            return $"{Capitalized(what)} are served only to this capture client's own page, opened by an IP address, localhost or this PC's name, to a program that reached it so, or to a page from an origin given with --allow-origin.";
        }

        ViewerRights rights = RightsOf(token, settings);
        if (rights == ViewerRights.None)
        {
            return $"{Capitalized(what)} need this capture client's token: add ?token=... as in the address it shows at startup.";
        }

        if (needsControl && rights == ViewerRights.Watch)
        {
            return $"The view-only token lets a client watch this capture client, not use {what}.";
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

    /// <summary>A token for viewers when none was set (or only a view-only one): 128 random bits, in characters that need no escaping in a URL.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Capitalized(string what) => char.ToUpperInvariant(what[0]) + what[1..];
}
