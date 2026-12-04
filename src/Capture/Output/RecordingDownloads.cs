using System.Globalization;
using System.Text;
using WebSocketSharp.Server;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// The recordings, over HTTP on the viewer's port: GET /recordings lists the files this run of the
/// capture client has recorded (<see cref="RecordingsList"/>, as JSON), and GET /recordings/{id}
/// downloads a finished one. Only those files, never anything else in the folder, and only to a
/// client that could control the capture: it has the token, remote control is on, and it reached
/// this server by an IP address, localhost or this PC's name (or is a page from an origin given
/// with --allow-origin), as for the WebSocket.
/// </summary>
internal static class RecordingDownloads
{
    public const string Prefix = "/recordings";

    private const int CopyBufferSize = 1 << 20;

    /// <summary>Whether a GET of this path is for the recordings.</summary>
    public static bool Handles(string path) =>
        path.Equals(Prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What to answer a GET of <paramref name="path"/> with: the list, a file, or a refusal.
    /// </summary>
    /// <param name="origin">The Origin header: present when a page asked (fetch), absent for a link followed.</param>
    /// <param name="host">The Host header: how the client reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="StreamServer.ThisPcNames"/> unless a test says otherwise.</param>
    internal static Answer Decide(string path, string? token, string? origin, string? host, StreamSettings settings, IRemoteControl control, IReadOnlySet<string>? thisPc = null)
    {
        bool reachable = origin is { Length: > 0 }
            ? StreamServer.IsOriginAllowed(origin, host, settings.AllowedOrigins, thisPc)
            : StreamServer.IsTrustedHost(host, thisPc);
        if (!reachable)
        {
            return new Refusal(403, "The recordings are served only to this capture client's own page, opened by an IP address, localhost or this PC's name, or to a page from an origin given with --allow-origin.");
        }

        if (settings.Token is { } expected && !StreamServer.TokenMatches(token, expected))
        {
            return new Refusal(403, "The recordings need this capture client's token: add ?token=... as in the address it shows at startup.");
        }

        if (!settings.RemoteControl)
        {
            return new Refusal(403, "Viewers may only watch this capture client (--no-remote-control), not download its recordings.");
        }

        (string folder, IReadOnlyList<RecordedFile> files) = control.GetRecordings();
        string rest = path[Prefix.Length..].Trim('/');
        if (rest.Length == 0)
        {
            return new Listing(new RecordingsList(folder, [.. files.Reverse().Select(Describe).OfType<RecordingFileInfo>()]));
        }

        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            || files.FirstOrDefault(file => file.Id == id) is not { } found
            || SizeOf(found.Path) is null)
        {
            return new Refusal(404, "There is no such recording. GET /recordings lists them.");
        }

        return found.Finished
            ? new Download(found.Path, Path.GetFileName(found.Path))
            : new Refusal(409, "That file is still being recorded. It can be downloaded once it is finished.");
    }

    /// <summary>Answers a GET for the recordings (see <see cref="Handles"/>).</summary>
    public static void Serve(HttpRequestEventArgs request, StreamServer server)
    {
        var response = request.Response;
        string? origin = request.Request.Headers["Origin"];
        string? host = request.Request.Headers["Host"];
        Answer answer = Decide(request.Request.Url.AbsolutePath, request.Request.QueryString["token"], origin, host, server.Settings, server.Control);

        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";

        // A page from an origin given with --allow-origin may read the answer.
        if (origin is { Length: > 0 } && StreamServer.IsOriginAllowed(origin, host, server.Settings.AllowedOrigins))
        {
            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Vary"] = "Origin";
        }

        switch (answer)
        {
            case Refusal refusal:
                if (refusal.Status == 403)
                {
                    AppLog.Warn($"Refused {request.Request.Url.AbsolutePath} to {request.Request.RemoteEndPoint}: {refusal.Message}");
                }

                Send(response, refusal.Status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal.Message));
                break;

            case Listing listing:
                Send(response, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ViewerProtocol.Serialize(listing.List)));
                break;

            case Download download:
                SendFile(response, download);
                break;
        }
    }

    /// <summary>The Content-Disposition of a download: the plain name for old browsers, and in full (RFC 6266) for the rest.</summary>
    internal static string ContentDisposition(string name)
    {
        string plain = new([.. name.Select(c => c is >= ' ' and <= '~' and not '"' and not '\\' ? c : '_')]);
        return $"attachment; filename=\"{plain}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
    }

    private static void Send(WebSocketSharp.Net.HttpListenerResponse response, int status, string contentType, byte[] body)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        response.Close(body, willBlock: true);
    }

    private static void SendFile(WebSocketSharp.Net.HttpListenerResponse response, Download download)
    {
        FileStream file;
        try
        {
            // Shared: the recording may still have other files open in the folder, and Windows may index or scan it.
            file = new FileStream(download.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyBufferSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Send(response, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"The file cannot be read: {ex.Message}"));
            return;
        }

        using (file)
        {
            response.StatusCode = 200;
            response.ContentType = "video/mp4";
            response.ContentLength64 = file.Length;
            response.Headers["Content-Disposition"] = ContentDisposition(download.Name);

            // In pieces, each sent as it is read, so that a large file is never held in memory.
            Stream output = response.OutputStream;
            byte[] buffer = new byte[CopyBufferSize];
            int read;
            while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                output.Flush();
            }

            response.Close();
        }
    }

    private static RecordingFileInfo? Describe(RecordedFile file) =>
        SizeOf(file.Path) is { } bytes ? new RecordingFileInfo(file.Id, Path.GetFileName(file.Path), bytes, file.Started, file.Finished) : null;

    /// <summary>The file's size, or null if it is not there (any more): moved, deleted, or not yet created.</summary>
    private static long? SizeOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal abstract record Answer;

    internal sealed record Refusal(int Status, string Message) : Answer;

    internal sealed record Listing(RecordingsList List) : Answer;

    internal sealed record Download(string Path, string Name) : Answer;
}
