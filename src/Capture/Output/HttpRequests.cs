using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Capture.Output;

/// <summary>What the server's endpoints read from a request and how they answer one, the same way for each.</summary>
internal static class HttpRequests
{
    /// <summary>A header's value; null when the request has none (or an empty one).</summary>
    public static string? Header(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out StringValues values) && values.Count > 0 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;

    /// <summary>A value from the query string, unescaped: the first, if it is given more than once; null if it is not given.</summary>
    public static string? Query(HttpRequest request, string name) => Query(request.Query, name);

    /// <inheritdoc cref="Query(HttpRequest, string)"/>
    public static string? Query(IQueryCollection query, string name) =>
        query.TryGetValue(name, out StringValues values) && values.Count > 0 ? values[0] ?? string.Empty : null;

    /// <summary>The client's address and port, for the log: "192.168.1.20:50123".</summary>
    public static string RemoteEndPoint(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address ? new IPEndPoint(address, context.Connection.RemotePort).ToString() : "client";

    /// <summary>
    /// Whether the client is on this PC: it connected from a loopback address, or from the address
    /// it connected to (this PC's own, as when a page on this PC opens http://192.168.1.10:8081/).
    /// </summary>
    public static bool FromThisPc(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote
        && (IPAddress.IsLoopback(remote) || (context.Connection.LocalIpAddress is { } local && Plain(remote).Equals(Plain(local))));

    /// <summary>Answers with this status and body.</summary>
    public static async Task Send(HttpResponse response, int status, string contentType, byte[] body, CancellationToken cancel)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, cancel);
    }

    /// <summary>An IPv4 address as itself, not mapped into IPv6 (as a dual-mode socket gives it).</summary>
    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
