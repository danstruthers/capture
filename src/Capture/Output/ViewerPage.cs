using System.Text;
using Microsoft.AspNetCore.Http;

namespace Capture.Output;

/// <summary>
/// The viewer page (HTML, CSS and JavaScript from wwwroot, built into the program), served by the
/// capture client on the same port as its WebSocket: http://host:8081/ is the page, and the page
/// connects back to ws://host:8081/ (with --cert, https:// and wss://). The same files hold the
/// overview of several PCs, http://host:8081/overview, which connects to each PC it lists.
/// </summary>
internal static class ViewerPage
{
    private static readonly Dictionary<string, (byte[] Content, string ContentType)> Files = Load();

    /// <summary>The names of the page's files, as they are asked for: "index.html", "viewer.js", ...</summary>
    internal static IEnumerable<string> Names => Files.Keys;

    /// <summary>
    /// The file a GET asks for, or null if there is no such file. "/" is index.html, the viewer, and
    /// "/overview" is overview.html, the overview of several PCs. The query is not part of the path.
    /// </summary>
    internal static (byte[] Content, string ContentType)? Find(string path)
    {
        string name = path.TrimStart('/') switch
        {
            "" => "index.html",
            var other when other.Equals("overview", StringComparison.OrdinalIgnoreCase) => "overview.html",
            var other => other,
        };
        return Files.TryGetValue(name, out var file) ? file : null;
    }

    /// <summary>Answers a GET: the file, or 404.</summary>
    internal static Task Serve(HttpContext context)
    {
        HttpResponse response = context.Response;

        // No other site may show the page inside a frame of its own, where it could be made to
        // connect or have its buttons clicked unseen (X-Frame-Options for browsers that predate CSP).
        response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.XContentTypeOptions = "nosniff";

        // The page always matches the program that serves it: never let a browser keep an older copy.
        response.Headers.CacheControl = "no-store";

        return Find(context.Request.Path.Value ?? "/") is { } file
            ? HttpRequests.Send(response, 200, file.ContentType, file.Content, context.RequestAborted)
            : HttpRequests.Send(response, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found. The viewer page is at /, the overview of several PCs at /overview."), context.RequestAborted);
    }

    private static Dictionary<string, (byte[], string)> Load()
    {
        const string Prefix = "wwwroot/";
        var files = new Dictionary<string, (byte[], string)>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(ViewerPage).Assembly;
        foreach (string resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            string name = resource[Prefix.Length..];
            files[name] = (copy.ToArray(), ContentTypeOf(name));
        }

        return files;
    }

    private static string ContentTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };
}
