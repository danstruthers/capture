using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// Control requests over HTTP, for programs that would rather not hold a WebSocket open (a script,
/// a payment page that pauses the recording while card details are taken): POST /control?token=...
/// with one request as the body, in the same JSON as over the WebSocket, such as
/// <c>{"type":"command","target":"recording","action":"pause","reason":"pci"}</c>. Only for the
/// clients that may control the capture (<see cref="ViewerAccess"/>): with the full token or the
/// token of a person whose role is control, not the view-only one; the log and the event logs name
/// the person who asked. The answer is 204 when it was done; otherwise the error message the
/// WebSocket would send, as JSON, with 400 for a request that could not be understood, 409 for one
/// that was refused, 500 for one that failed, and 403 for a client that may not ask.
/// </summary>
internal static class ControlEndpoint
{
    public const string Path = "/control";

    /// <summary>More than any request needs; a limit on what a client can make the server read.</summary>
    private const int MaxBodyLength = 64 * 1024;

    /// <summary>Whether a request for this path is for this endpoint.</summary>
    public static bool Handles(string path) => path.Equals(Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>What to answer a POST with: the status, and the body (null for none).</summary>
    /// <param name="from">Where the request came from, for the log and the event logs: "an HTTP client at ...". The person whose token it gave is added.</param>
    /// <param name="thisPc">This PC's names; <see cref="ViewerAccess.ThisPcNames"/> unless a test says otherwise.</param>
    internal static (int Status, string? Body) Decide(string body, string? token, string? origin, string? host, StreamSettings settings, IRemoteControl control, string from, IReadOnlySet<string>? thisPc = null)
    {
        ClientIdentity who = ViewerAccess.IdentityOf(token, settings);
        string asking = who.Describe(from); // "Alice Smith (an HTTP client at ...)"
        if (ViewerAccess.Refusal("control requests", who, origin, host, settings, thisPc) is { } refused)
        {
            AppLog.Warn($"Refused a control request from {asking}: {refused}");
            return (403, ViewerProtocol.Error(refused, code: ErrorCodes.Refused));
        }

        return ControlRequests.Handle(body, control, asking, out JsonElement? id, who.Name) switch
        {
            null => (204, null),
            { Code: not null } error => (400, ViewerProtocol.Error(error.Message, id, error.Code)),
            { Failed: true } error => (500, ViewerProtocol.Error(error.Message, id)),
            { } error => (409, ViewerProtocol.Error(error.Message, id)),
        };
    }

    /// <summary>Answers a POST to <see cref="Path"/>.</summary>
    public static async Task Serve(HttpContext context, StreamServer server)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        string? origin = HttpRequests.Header(request, "Origin");
        string? host = HttpRequests.Header(request, "Host");
        AllowReading(response, origin, host, server.Settings);

        (int status, string? body) = request.ContentLength is not { } length || length > MaxBodyLength
            ? (413, ViewerProtocol.Error($"A request has to say how long it is, and be at most {MaxBodyLength / 1024} KB.", code: ErrorCodes.Invalid))
            : Decide(await ReadBody(request, context.RequestAborted), HttpRequests.Query(request, "token"), origin, host, server.Settings, server.Control, $"an HTTP client at {HttpRequests.RemoteEndPoint(context)}");

        response.Headers.CacheControl = "no-store";
        if (body is null)
        {
            response.StatusCode = status;
            return;
        }

        await HttpRequests.Send(response, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body), context.RequestAborted);
    }

    /// <summary>
    /// Answers a browser's preflight (OPTIONS) before a page from another origin posts JSON: allowed
    /// for an origin given with --allow-origin, as reading the answer is.
    /// </summary>
    public static Task Preflight(HttpContext context, StreamServer server)
    {
        HttpResponse response = context.Response;
        bool allowed = AllowReading(response, HttpRequests.Header(context.Request, "Origin"), HttpRequests.Header(context.Request, "Host"), server.Settings);
        if (allowed)
        {
            response.Headers.AccessControlAllowMethods = "POST";
            response.Headers.AccessControlAllowHeaders = "Content-Type";
            response.Headers.AccessControlMaxAge = "600";
        }

        response.StatusCode = allowed ? 204 : 403;
        return Task.CompletedTask;
    }

    /// <summary>Lets a page from an origin given with --allow-origin read the answer; returns whether it may.</summary>
    private static bool AllowReading(HttpResponse response, string? origin, string? host, StreamSettings settings)
    {
        if (!ViewerAccess.MayRead(origin, host, settings))
        {
            return false;
        }

        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.Vary = "Origin";
        return true;
    }

    private static async Task<string> ReadBody(HttpRequest request, CancellationToken cancel)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync(cancel);
    }
}
