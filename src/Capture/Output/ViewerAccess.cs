using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace Capture.Output;

/// <summary>
/// Who may connect, and who may use what the server offers beyond watching. A page may open the
/// WebSocket if it is this capture client's own or from an origin given with --allow-origin
/// (<see cref="IsOriginAllowed"/>), and a client needs the token if there is one. Over HTTP (the
/// recordings, and control requests) a client also has to be one that could control the capture
/// over the WebSocket: it reached this server by an IP address, localhost or this PC's name (or is
/// a page from an origin given with --allow-origin), and remote control is on (<see cref="Refusal"/>).
/// </summary>
internal static class ViewerAccess
{
    /// <summary>Why a client may not use <paramref name="what"/> ("the recordings"); null when it may.</summary>
    /// <param name="origin">The Origin header: present when a page asked (fetch), absent for a link followed or a program.</param>
    /// <param name="host">The Host header: how the client reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="ThisPcNames"/> unless a test says otherwise.</param>
    /// <param name="needsControl">Whether it changes or hands over something (not just reads the status), so that remote control has to be on.</param>
    public static string? Refusal(string what, string? token, string? origin, string? host, StreamSettings settings, IReadOnlySet<string>? thisPc = null, bool needsControl = true)
    {
        bool reachable = origin is { Length: > 0 }
            ? IsOriginAllowed(origin, host, settings.AllowedOrigins, thisPc)
            : IsTrustedHost(host, thisPc);
        if (!reachable)
        {
            return $"{Capitalized(what)} are served only to this capture client's own page, opened by an IP address, localhost or this PC's name, to a program that reached it so, or to a page from an origin given with --allow-origin.";
        }

        if (settings.Token is { } expected && !TokenMatches(token, expected))
        {
            return $"{Capitalized(what)} need this capture client's token: add ?token=... as in the address it shows at startup.";
        }

        return settings.RemoteControl || !needsControl ? null : $"Viewers may only watch this capture client (--no-remote-control), not use {what}.";
    }

    /// <summary>Whether a page from <paramref name="origin"/> may read the answer (CORS): one from an origin given with --allow-origin.</summary>
    public static bool MayRead(string? origin, string? host, StreamSettings settings) =>
        origin is { Length: > 0 } && IsOriginAllowed(origin, host, settings.AllowedOrigins);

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
    public static bool IsOriginAllowed(string? origin, string? host, IReadOnlyList<string> allowedOrigins, IReadOnlySet<string>? thisPc = null) =>
        string.IsNullOrEmpty(origin)
        || allowedOrigins.Contains("*")
        || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
        || (host is { Length: > 0 }
            && origin.Equals($"http://{host}", StringComparison.OrdinalIgnoreCase)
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

    /// <summary>A token for viewers when none was set: 128 random bits, in characters that need no escaping in a URL.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Capitalized(string what) => char.ToUpperInvariant(what[0]) + what[1..];
}
