using System.Globalization;
using System.Text;
using Capture.Interop;
using Capture.Video;
using Microsoft.AspNetCore.Http;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>How the capture client is doing, for monitoring (GET /health).</summary>
/// <param name="Status">"ok", or "problem" when <paramref name="Problems"/> has any.</param>
/// <param name="RecordedSeconds">The recording's length so far; 0 while stopped.</param>
/// <param name="FreeBytes">Free space where the recordings go; null when it cannot be told.</param>
/// <param name="Problems">What is wrong now, for people: a stream that cannot be captured, a recording that stopped by itself, a device lost, little room left, recordings that have waited long to be moved off the PC.</param>
/// <param name="Offload">How moving the finished recordings off the PC (--copy-to) is doing; null without it.</param>
/// <param name="Connected">Who is connected to the WebSocket, by name (null for the shared tokens) and role.</param>
internal sealed record HealthReport(
    string Status,
    string Version,
    RecordingState Recording,
    double RecordedSeconds,
    long RecordedBytes,
    StreamingState Streaming,
    int Clients,
    long? FreeBytes,
    IReadOnlyList<string> Problems,
    OffloadReport? Offload = null,
    IReadOnlyList<ConnectedClient>? Connected = null);

/// <summary>A client connected to the WebSocket, as GET /health lists it.</summary>
/// <param name="Name">The name of the person in the people file (--people) whose token it gave; null for the shared tokens, and when no token is needed.</param>
/// <param name="Role">What its token lets it do: control (and watch), or view (watch only).</param>
internal sealed record ConnectedClient(string? Name, PersonRole Role);

/// <summary>The offloading's part of GET /health (<see cref="OffloadStatus"/>).</summary>
/// <param name="Destination">Where the files go (--copy-to): a folder, or an address such as s3://bucket/prefix/, never with a secret in it.</param>
/// <param name="Mode">"move" or "copy" (--copy-mode).</param>
/// <param name="Waiting">Files finished and not yet moved or copied there.</param>
/// <param name="OldestWaitSeconds">How long the one waiting longest has waited, in this run; 0 when none waits.</param>
/// <param name="Offloaded">Files this run has moved or copied there.</param>
/// <param name="LastError">Why the last try failed, while a file it was about still waits; null otherwise.</param>
internal sealed record OffloadReport(string Destination, OffloadMode Mode, int Waiting, double OldestWaitSeconds, int Offloaded, string? LastError);

/// <summary>
/// The capture client's health and running totals over HTTP, for monitoring many PCs: GET /health
/// (<see cref="HealthReport"/> as JSON, with who is connected: 200 when all is well, 503 when something is wrong) and
/// GET /metrics (the same and each stream's running totals, in the Prometheus text format). They
/// only read, so remote control does not have to be on and a token that may only watch will do; the token
/// and the address checks apply as for everything else (<see cref="ViewerAccess"/>). A page from an
/// origin given with --allow-origin may read the answers (CORS).
/// </summary>
internal static class HealthEndpoint
{
    public const string HealthPath = "/health";
    public const string MetricsPath = "/metrics";

    /// <summary>Less free space than this is a problem: recording stops at 500 MB.</summary>
    internal const long LowFreeSpace = 1L << 30;

    /// <summary>A finished recording that has waited this long to be moved off the PC (--copy-to) is a problem.</summary>
    internal static readonly TimeSpan StuckOffload = TimeSpan.FromHours(1);

    /// <summary>Whether a GET of this path is for this endpoint.</summary>
    public static bool Handles(string path) =>
        path.Equals(HealthPath, StringComparison.OrdinalIgnoreCase) || path.Equals(MetricsPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>How the capture client is doing now.</summary>
    /// <param name="freeSpace">The free space in a folder, or null if unknown: <see cref="Win32.FreeSpace"/>, unless a test says otherwise.</param>
    /// <param name="connected">Who is connected to the server (<see cref="StreamServer.ConnectedClients"/>); null to leave it out.</param>
    internal static HealthReport Health(ICaptureStatus status, Func<string, long?> freeSpace, IReadOnlyList<ConnectedClient>? connected = null)
    {
        StateMessage state = status.GetState();
        long? free = freeSpace(status.GetRecordings().Folder);
        var problems = new List<string>();
        if (state.Recording.Problem is { } recording)
        {
            problems.Add($"recording: {recording}");
        }

        problems.AddRange(state.Sources.Where(source => source.Problem is not null).Select(source => $"{source.Id}: {source.Problem}"));

        // Each camera's problem, or why there is none, unless its stream has said it already.
        problems.AddRange(state.Cameras.Streams
            .Where(camera => camera.Problem is not null && !state.Sources.Any(source => source.Id == camera.Id && source.Problem == camera.Problem))
            .Select(camera => $"{camera.Id}: {camera.Problem}"));

        problems.AddRange(state.Audio.Devices
            .Where(device => device.Selected && device.Status == AudioDeviceStatus.Unavailable)
            .Select(device => $"audio device {device.Name}: {device.Problem ?? "unavailable"}"));
        if (free < LowFreeSpace)
        {
            problems.Add($"only {free / 1_048_576} MB free where the recordings go");
        }

        OffloadStatus? offload = status.GetOffload();
        if (offload is { Waiting: > 0 } && offload.OldestWait >= StuckOffload)
        {
            string done = offload.Mode == OffloadMode.Move ? "moved" : "copied";
            string why = offload.LastError is { } error ? $": {error}" : string.Empty;
            problems.Add($"{offload.Waiting} finished recording{(offload.Waiting == 1 ? string.Empty : "s")} not yet {done} to {offload.Destination}, the oldest waiting {Describe(offload.OldestWait)}{why}");
        }

        return new HealthReport(
            problems.Count == 0 ? "ok" : "problem",
            state.Version,
            state.Recording.State,
            state.Recording.Seconds,
            state.Recording.Bytes,
            state.Streaming.State,
            state.Streaming.Clients,
            free,
            problems,
            offload is null ? null : new OffloadReport(
                offload.Destination, offload.Mode, offload.Waiting, Math.Round(offload.OldestWait.TotalSeconds), offload.Offloaded, offload.LastError),
            connected);
    }

    /// <summary>"40 min", "3 h 5 min".</summary>
    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{(int)span.TotalMinutes} min";

    /// <summary>The health and each stream's running totals, in the Prometheus text format.</summary>
    internal static string Metrics(ICaptureStatus status, Func<string, long?> freeSpace)
    {
        HealthReport health = Health(status, freeSpace);
        var text = new StringBuilder();
        void Metric(string name, string type, string help, IEnumerable<(string Labels, double Value)> values)
        {
            text.Append($"# HELP {name} {help}\n# TYPE {name} {type}\n");
            foreach ((string labels, double value) in values)
            {
                text.Append(name).Append(labels.Length == 0 ? string.Empty : $"{{{labels}}}").Append(' ')
                    .Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        void Gauge(string name, string help, double value) => Metric(name, "gauge", help, [(string.Empty, value)]);

        Metric("capture_info", "gauge", "The capture client's version.", [($"version=\"{health.Version}\"", 1)]);
        Metric("capture_recording", "gauge", "1 for the recording's state now.", [($"state=\"{Name(health.Recording)}\"", 1)]);
        Gauge("capture_recorded_seconds", "The recording's length so far.", health.RecordedSeconds);
        Gauge("capture_recorded_bytes", "The recording's size so far.", health.RecordedBytes);
        Metric("capture_streaming", "gauge", "1 for the streaming state now.", [($"state=\"{Name(health.Streaming)}\"", 1)]);
        Gauge("capture_clients", "Clients connected.", health.Clients);
        if (health.FreeBytes is { } free)
        {
            Gauge("capture_free_bytes", "Free space where the recordings go.", free);
        }

        Gauge("capture_problems", "What is wrong now (GET /health says what).", health.Problems.Count);
        if (health.Offload is { } offload)
        {
            Gauge("capture_offload_waiting", "Finished recordings not yet moved or copied to --copy-to.", offload.Waiting);
            Gauge("capture_offload_oldest_wait_seconds", "How long the finished recording waiting longest for --copy-to has waited.", offload.OldestWaitSeconds);
            Metric("capture_offloaded_total", "counter", "Recordings moved or copied to --copy-to.", [(string.Empty, offload.Offloaded)]);
        }

        IReadOnlyList<(string Id, VideoStats Stats)> streams = status.GetVideoStats();
        void Counter(string name, string help, Func<VideoStats, double> value) =>
            Metric(name, "counter", help, streams.Select(stream => ($"stream=\"{stream.Id}\"", value(stream.Stats))));

        Counter("capture_frames_captured_total", "Pictures taken.", stats => stats.FramesCaptured);
        Counter("capture_frames_unchanged_total", "Pictures that were the same as the one before.", stats => stats.FramesUnchanged);
        Counter("capture_frames_encoded_total", "H.264 frames encoded.", stats => stats.FramesEncoded);
        Counter("capture_frames_dropped_total", "Pictures dropped because an encoder was behind.", stats => stats.FramesDropped);
        Counter("capture_key_frames_total", "H.264 key frames.", stats => stats.KeyFrames);
        Counter("capture_encoded_bytes_total", "H.264 bytes encoded.", stats => stats.BytesEncoded);
        Counter("capture_jpeg_frames_total", "JPEG pictures encoded.", stats => stats.JpegFrames);
        Counter("capture_jpeg_bytes_total", "JPEG bytes encoded.", stats => stats.JpegBytes);
        Metric("capture_live_encoder", "gauge", "1 while a second encoder runs for the stream, for WebRTC viewers on slow networks.", streams.Select(stream => ($"stream=\"{stream.Id}\"", stream.Stats.LiveEncoding ? 1.0 : 0.0)));
        Metric("capture_vp8_encoder", "gauge", "1 while a VP8 encoder runs for the stream, for WebRTC viewers that get VP8.", streams.Select(stream => ($"stream=\"{stream.Id}\"", stream.Stats.Vp8Encoding ? 1.0 : 0.0)));
        Counter("capture_frames_gpu_path_total", "Pictures that went to the H.264 encoder on the GPU path (--gpu-path).", stats => stats.GpuFrames);
        Metric("capture_gpu_path", "gauge", "1 while the stream's pictures go to the H.264 encoder on the GPU path (--gpu-path).", streams.Select(stream => ($"stream=\"{stream.Id}\"", stream.Stats.GpuPath ? 1.0 : 0.0)));
        return text.ToString();
    }

    /// <summary>Answers a GET of <see cref="HealthPath"/> or <see cref="MetricsPath"/>.</summary>
    public static Task Serve(HttpContext context, StreamServer server)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";

        // A page from an origin given with --allow-origin may read the answer: the overview of
        // several PCs (overview.html) served by another capture client shows the free space from it.
        string? origin = HttpRequests.Header(request, "Origin");
        string? host = HttpRequests.Header(request, "Host");
        if (ViewerAccess.MayRead(origin, host, server.Settings))
        {
            response.Headers.AccessControlAllowOrigin = origin;
            response.Headers.Vary = "Origin";
        }

        // Any token of this capture client will do: the status only reads.
        ClientIdentity who = ViewerAccess.IdentityOf(HttpRequests.Query(request, "token"), server.Settings);
        string? refusal = ViewerAccess.Refusal("the status", who, origin, host, server.Settings, needsControl: false);
        if (refusal is not null)
        {
            AppLog.Warn($"Refused {request.Path} to {who.Describe($"an HTTP client at {HttpRequests.RemoteEndPoint(context)}")}: {refusal}");
            return Send(context, 403, "text/plain; charset=utf-8", refusal);
        }

        if (request.Path.Value!.Equals(MetricsPath, StringComparison.OrdinalIgnoreCase))
        {
            return Send(context, 200, "text/plain; version=0.0.4; charset=utf-8", Metrics(server.Control, Win32.FreeSpace));
        }

        HealthReport health = Health(server.Control, Win32.FreeSpace, server.ConnectedClients);
        return Send(context, health.Problems.Count == 0 ? 200 : 503, "application/json; charset=utf-8", ViewerProtocol.Serialize(health));
    }

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static Task Send(HttpContext context, int status, string contentType, string body) =>
        HttpRequests.Send(context.Response, status, contentType, Encoding.UTF8.GetBytes(body), context.RequestAborted);
}
