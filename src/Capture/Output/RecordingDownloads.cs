using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// The recordings, over HTTP on the viewer's port: GET /recordings lists the files this run of the
/// capture client has recorded (<see cref="RecordingsList"/>, as JSON), and GET /recordings/{id}
/// downloads a finished one. Only those files, never anything else in the folder, and only to a
/// client that could control the capture: one with the full token or the token of a person whose
/// role is control, not a token that may only watch (<see cref="ViewerAccess"/>); the log says who
/// each file is sent to. A file moved off this PC (--copy-to, <see cref="RecordingOffload"/>)
/// stays in the list, saying where it went; asking for it is answered 410 Gone, with that place.
/// An encrypted file (--encrypt-to, name.mp4.enc) is listed and downloaded as it is, encrypted.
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
    /// <param name="thisPc">This PC's names; <see cref="ViewerAccess.ThisPcNames"/> unless a test says otherwise.</param>
    internal static Answer Decide(string path, string? token, string? origin, string? host, StreamSettings settings, IRemoteControl control, IReadOnlySet<string>? thisPc = null)
    {
        if (ViewerAccess.Refusal("the recordings", ViewerAccess.IdentityOf(token, settings), origin, host, settings, thisPc) is { } refused)
        {
            return new Refusal(403, refused);
        }

        (string folder, IReadOnlyList<RecordedFile> files) = control.GetRecordings();
        string rest = path[Prefix.Length..].Trim('/');
        if (rest.Length == 0)
        {
            return new Listing(new RecordingsList(folder, [.. files.Reverse().Select(Describe).OfType<RecordingFileInfo>()]));
        }

        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            || files.FirstOrDefault(file => file.Id == id) is not { } found)
        {
            return new Refusal(404, "There is no such recording. GET /recordings lists them.");
        }

        if (found.MovedTo is { } moved)
        {
            return new Refusal(410, $"That file has been moved off this PC, to {moved.Path} (--copy-to). Fetch it from there.");
        }

        if (SizeOf(found.Path) is null)
        {
            return new Refusal(404, "There is no such recording. GET /recordings lists them.");
        }

        return found.Finished
            ? new Download(found.Path, Path.GetFileName(found.Path))
            : new Refusal(409, "That file is still being recorded. It can be downloaded once it is finished.");
    }

    /// <summary>Answers a GET for the recordings (see <see cref="Handles"/>).</summary>
    public static async Task Serve(HttpContext context, StreamServer server)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        string? origin = HttpRequests.Header(request, "Origin");
        string? host = HttpRequests.Header(request, "Host");
        string? token = HttpRequests.Query(request, "token");
        Answer answer = Decide(request.Path.Value!, token, origin, host, server.Settings, server.Control);
        string from = ViewerAccess.IdentityOf(token, server.Settings).Describe($"an HTTP client at {HttpRequests.RemoteEndPoint(context)}");

        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";

        // A page from an origin given with --allow-origin may read the answer.
        if (ViewerAccess.MayRead(origin, host, server.Settings))
        {
            response.Headers.AccessControlAllowOrigin = origin;
            response.Headers.Vary = "Origin";
        }

        switch (answer)
        {
            case Refusal refusal:
                if (refusal.Status == 403)
                {
                    AppLog.Warn($"Refused {request.Path} to {from}: {refusal.Message}");
                }

                await HttpRequests.Send(response, refusal.Status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(refusal.Message), context.RequestAborted);
                break;

            case Listing listing:
                await HttpRequests.Send(response, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ViewerProtocol.Serialize(listing.List)), context.RequestAborted);
                break;

            case Download download:
                AppLog.Info($"Sending {download.Name} to {from}.");
                await SendFile(context, download);
                break;
        }
    }

    /// <summary>The Content-Disposition of a download: the plain name for old browsers, and in full (RFC 6266) for the rest.</summary>
    internal static string ContentDisposition(string name)
    {
        string plain = new([.. name.Select(c => c is >= ' ' and <= '~' and not '"' and not '\\' ? c : '_')]);
        return $"attachment; filename=\"{plain}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
    }

    /// <summary>What a download is sent as: an MP4 video, or bytes that only capture --decrypt makes sense of (name.mp4.enc).</summary>
    internal static string ContentType(string name) =>
        EncryptedFile.IsEncrypted(name) ? "application/octet-stream" : "video/mp4";

    private static async Task SendFile(HttpContext context, Download download)
    {
        HttpResponse response = context.Response;
        FileStream file;
        try
        {
            // Shared: the recording may still have other files open in the folder, and Windows may index or scan it.
            file = new FileStream(download.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyBufferSize, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await HttpRequests.Send(response, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"The file cannot be read: {ex.Message}"), context.RequestAborted);
            return;
        }

        await using (file)
        {
            response.StatusCode = 200;
            response.ContentType = ContentType(download.Name);
            response.ContentLength = file.Length;
            response.Headers.ContentDisposition = ContentDisposition(download.Name);

            // In pieces, each sent as it is read, so that a large file is never held in memory.
            byte[] buffer = new byte[CopyBufferSize];
            int read;
            while ((read = await file.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
            }
        }
    }

    /// <summary>A file for the list: as it is in the folder, or where it was moved to; null if it is not there (any more).</summary>
    private static RecordingFileInfo? Describe(RecordedFile file) =>
        file.MovedTo is { } moved ? new RecordingFileInfo(file.Id, Path.GetFileName(file.Path), moved.Bytes, file.Started, file.Finished, moved.Path)
        : SizeOf(file.Path) is { } bytes ? new RecordingFileInfo(file.Id, Path.GetFileName(file.Path), bytes, file.Started, file.Finished)
        : null;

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

    /// <summary>What <see cref="Decide"/> answers with: one of the records below.</summary>
    internal abstract record Answer;

    /// <summary>No: the HTTP status (403, 404, 409 or 410) and a plain-text message that says why, and what to do instead.</summary>
    internal sealed record Refusal(int Status, string Message) : Answer;

    /// <summary>The list of recordings, newest first, to send as JSON.</summary>
    internal sealed record Listing(RecordingsList List) : Answer;

    /// <summary>A finished file to send: its full path, and the name to save it under.</summary>
    internal sealed record Download(string Path, string Name) : Answer;
}
