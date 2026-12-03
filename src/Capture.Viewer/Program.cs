// Serves the single-page viewer in wwwroot. The page is plain HTML, CSS and JavaScript; it talks
// to the capture client directly (WebSocket signaling, then WebRTC), so this host only hands out files.

// The page comes from wwwroot in the current folder when there is one (running from the source
// folder, where edits show without a build), otherwise from the copy next to this program.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = Directory.Exists("wwwroot") ? Directory.GetCurrentDirectory() : AppContext.BaseDirectory,
});
var app = builder.Build();

// No other site may show the page inside a frame of its own, where it could be made to connect
// somewhere or have its buttons clicked unseen. (X-Frame-Options for browsers that predate CSP.)
app.Use((context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    context.Response.Headers.XFrameOptions = "DENY";
    return next(context);
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // A test tool: always serve the current files, never a cached copy.
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-store",
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"Capture Viewer serves {app.Environment.WebRootPath}");
    foreach (string url in app.Urls)
    {
        Console.WriteLine($"Capture Viewer is at {url}");
    }
});

app.Run();
