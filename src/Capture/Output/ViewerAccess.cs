namespace Capture.Output;

/// <summary>
/// Who may use what the server offers beyond watching, over HTTP (the recordings, and control
/// requests): a client that could control the capture over the WebSocket. It reached this server
/// by an IP address, localhost or this PC's name (or is a page from an origin given with
/// --allow-origin), it has the token if there is one, and remote control is on.
/// </summary>
internal static class ViewerAccess
{
    /// <summary>Why a client may not use <paramref name="what"/> ("the recordings"); null when it may.</summary>
    /// <param name="origin">The Origin header: present when a page asked (fetch), absent for a link followed or a program.</param>
    /// <param name="host">The Host header: how the client reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="StreamServer.ThisPcNames"/> unless a test says otherwise.</param>
    /// <param name="needsControl">Whether it changes or hands over something (not just reads the status), so that remote control has to be on.</param>
    public static string? Refusal(string what, string? token, string? origin, string? host, StreamSettings settings, IReadOnlySet<string>? thisPc = null, bool needsControl = true)
    {
        bool reachable = origin is { Length: > 0 }
            ? StreamServer.IsOriginAllowed(origin, host, settings.AllowedOrigins, thisPc)
            : StreamServer.IsTrustedHost(host, thisPc);
        if (!reachable)
        {
            return $"{Capitalized(what)} are served only to this capture client's own page, opened by an IP address, localhost or this PC's name, to a program that reached it so, or to a page from an origin given with --allow-origin.";
        }

        if (settings.Token is { } expected && !StreamServer.TokenMatches(token, expected))
        {
            return $"{Capitalized(what)} need this capture client's token: add ?token=... as in the address it shows at startup.";
        }

        return settings.RemoteControl || !needsControl ? null : $"Viewers may only watch this capture client (--no-remote-control), not use {what}.";
    }

    /// <summary>Whether a page from <paramref name="origin"/> may read the answer (CORS): one from an origin given with --allow-origin.</summary>
    public static bool MayRead(string? origin, string? host, StreamSettings settings) =>
        origin is { Length: > 0 } && StreamServer.IsOriginAllowed(origin, host, settings.AllowedOrigins);

    private static string Capitalized(string what) => char.ToUpperInvariant(what[0]) + what[1..];
}
