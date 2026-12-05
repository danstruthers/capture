using System.Text;
using System.Text.Json;
using WebSocketSharp.Server;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// Control requests over HTTP, for programs that would rather not hold a WebSocket open (a script,
/// a payment page that pauses the recording while card details are taken): POST /control?token=...
/// with one request as the body, in the same JSON as over the WebSocket, such as
/// <c>{"type":"command","target":"recording","action":"pause","reason":"pci"}</c>. Only for the
/// clients that may control the capture (<see cref="ViewerAccess"/>). The answer is 204 when it
/// was done; otherwise the error message the WebSocket would send, as JSON, with 400 for a request
/// that could not be understood, 409 for one that was refused, 500 for one that failed, and 403
/// for a client that may not ask.
/// </summary>
internal static class ControlEndpoint
{
    public const string Path = "/control";

    /// <summary>More than any request needs; a limit on what a client can make the server read.</summary>
    private const int MaxBodyLength = 64 * 1024;

    /// <summary>Whether a request for this path is for this endpoint.</summary>
    public static bool Handles(string path) => path.Equals(Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>What to answer a POST with: the status, and the body (null for none).</summary>
    /// <param name="from">Who asked, for the log.</param>
    /// <param name="thisPc">This PC's names; <see cref="StreamServer.ThisPcNames"/> unless a test says otherwise.</param>
    internal static (int Status, string? Body) Decide(string body, string? token, string? origin, string? host, StreamSettings settings, IRemoteControl control, string from, IReadOnlySet<string>? thisPc = null)
    {
        if (ViewerAccess.Refusal("control requests", token, origin, host, settings, thisPc) is { } refused)
        {
            AppLog.Warn($"Refused a control request from {from}: {refused}");
            return (403, ViewerProtocol.Error(refused, code: ErrorCodes.Refused));
        }

        JsonElement request;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            request = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return (400, ViewerProtocol.Error($"The request could not be read: {ex.Message}", code: ErrorCodes.Invalid));
        }

        string? type = request.ValueKind == JsonValueKind.Object ? ViewerProtocol.TypeOf(request) : null;
        if (!ControlRequests.IsControl(type))
        {
            return (400, ViewerProtocol.Error($"POST {Path} takes a command, configure or redact request.", code: ErrorCodes.Invalid));
        }

        JsonElement? id = request.TryGetProperty("id", out JsonElement given) ? given : null;
        return ControlRequests.Handle(type, request, control, from) switch
        {
            null => (204, null),
            { Code: not null } error => (400, ViewerProtocol.Error(error.Message, id, error.Code)),
            { Failed: true } error => (500, ViewerProtocol.Error(error.Message, id)),
            { } error => (409, ViewerProtocol.Error(error.Message, id)),
        };
    }

    /// <summary>Answers a POST to <see cref="Path"/>.</summary>
    public static void Serve(HttpRequestEventArgs request, StreamServer server)
    {
        var response = request.Response;
        string? origin = request.Request.Headers["Origin"];
        string? host = request.Request.Headers["Host"];
        AllowReading(response, origin, host, server.Settings);

        (int status, string? body) = request.Request.ContentLength64 is < 0 or > MaxBodyLength
            ? (413, ViewerProtocol.Error($"A request has to say how long it is, and be at most {MaxBodyLength / 1024} KB.", code: ErrorCodes.Invalid))
            : Decide(ReadBody(request.Request), request.Request.QueryString["token"], origin, host, server.Settings, server.Control, $"an HTTP client at {request.Request.RemoteEndPoint}");

        response.StatusCode = status;
        response.Headers["Cache-Control"] = "no-store";
        if (body is null)
        {
            response.Close();
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(body);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.Close(bytes, willBlock: true);
    }

    /// <summary>
    /// Answers a browser's preflight (OPTIONS) before a page from another origin posts JSON: allowed
    /// for an origin given with --allow-origin, as reading the answer is.
    /// </summary>
    public static void Preflight(HttpRequestEventArgs request, StreamServer server)
    {
        var response = request.Response;
        bool allowed = AllowReading(response, request.Request.Headers["Origin"], request.Request.Headers["Host"], server.Settings);
        if (allowed)
        {
            response.Headers["Access-Control-Allow-Methods"] = "POST";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            response.Headers["Access-Control-Max-Age"] = "600";
        }

        response.StatusCode = allowed ? 204 : 403;
        response.Close();
    }

    /// <summary>Lets a page from an origin given with --allow-origin read the answer; returns whether it may.</summary>
    private static bool AllowReading(WebSocketSharp.Net.HttpListenerResponse response, string? origin, string? host, StreamSettings settings)
    {
        if (!ViewerAccess.MayRead(origin, host, settings))
        {
            return false;
        }

        response.Headers["Access-Control-Allow-Origin"] = origin;
        response.Headers["Vary"] = "Origin";
        return true;
    }

    private static string ReadBody(WebSocketSharp.Net.HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
