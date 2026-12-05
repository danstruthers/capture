using System.Globalization;
using System.Text;
using Capture.Interop;
using Capture.Video;
using WebSocketSharp.Server;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>How the capture client is doing, for monitoring (GET /health).</summary>
/// <param name="Status">"ok", or "problem" when <paramref name="Problems"/> has any.</param>
/// <param name="RecordedSeconds">The recording's length so far; 0 while stopped.</param>
/// <param name="FreeBytes">Free space where the recordings go; null when it cannot be told.</param>
/// <param name="Problems">What is wrong now, for people: a stream that cannot be captured, a recording that stopped by itself, a device lost, little room left.</param>
internal sealed record HealthReport(
    string Status,
    string Version,
    RecordingState Recording,
    double RecordedSeconds,
    long RecordedBytes,
    StreamingState Streaming,
    int Clients,
    long? FreeBytes,
    IReadOnlyList<string> Problems);

/// <summary>
/// The capture client's health and running totals over HTTP, for monitoring many PCs: GET /health
/// (<see cref="HealthReport"/> as JSON: 200 when all is well, 503 when something is wrong) and
/// GET /metrics (the same and each stream's running totals, in the Prometheus text format). They
/// only read, so remote control does not have to be on; the token and the address checks apply
/// as for everything else (<see cref="ViewerAccess"/>).
/// </summary>
internal static class HealthEndpoint
{
    public const string HealthPath = "/health";
    public const string MetricsPath = "/metrics";

    /// <summary>Less free space than this is a problem: recording stops at 500 MB.</summary>
    internal const long LowFreeSpace = 1L << 30;

    /// <summary>Whether a GET of this path is for this endpoint.</summary>
    public static bool Handles(string path) =>
        path.Equals(HealthPath, StringComparison.OrdinalIgnoreCase) || path.Equals(MetricsPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>How the capture client is doing now.</summary>
    /// <param name="freeSpace">The free space in a folder, or null if unknown: <see cref="Win32.FreeSpace"/>, unless a test says otherwise.</param>
    internal static HealthReport Health(ICaptureStatus status, Func<string, long?> freeSpace)
    {
        StateMessage state = status.GetState();
        long? free = freeSpace(status.GetRecordings().Folder);
        var problems = new List<string>();
        if (state.Recording.Problem is { } recording)
        {
            problems.Add($"recording: {recording}");
        }

        problems.AddRange(state.Sources.Where(source => source.Problem is not null).Select(source => $"{source.Id}: {source.Problem}"));
        if (state.Camera.Problem is { } camera)
        {
            problems.Add($"camera: {camera}");
        }

        problems.AddRange(state.Audio.Devices
            .Where(device => device.Selected && device.Status == AudioDeviceStatus.Unavailable)
            .Select(device => $"audio device {device.Name}: {device.Problem ?? "unavailable"}"));
        if (free < LowFreeSpace)
        {
            problems.Add($"only {free / 1_048_576} MB free where the recordings go");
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
            problems);
    }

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
        return text.ToString();
    }

    /// <summary>Answers a GET of <see cref="HealthPath"/> or <see cref="MetricsPath"/>.</summary>
    public static void Serve(HttpRequestEventArgs request, StreamServer server)
    {
        var response = request.Response;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        string? refusal = ViewerAccess.Refusal(
            "the status", request.Request.QueryString["token"], request.Request.Headers["Origin"], request.Request.Headers["Host"], server.Settings, needsControl: false);
        if (refusal is not null)
        {
            AppLog.Warn($"Refused {request.Request.Url.AbsolutePath} to {request.Request.RemoteEndPoint}: {refusal}");
            Send(response, 403, "text/plain; charset=utf-8", refusal);
        }
        else if (request.Request.Url.AbsolutePath.Equals(MetricsPath, StringComparison.OrdinalIgnoreCase))
        {
            Send(response, 200, "text/plain; version=0.0.4; charset=utf-8", Metrics(server.Control, Win32.FreeSpace));
        }
        else
        {
            HealthReport health = Health(server.Control, Win32.FreeSpace);
            Send(response, health.Problems.Count == 0 ? 200 : 503, "application/json; charset=utf-8", ViewerProtocol.Serialize(health));
        }
    }

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static void Send(WebSocketSharp.Net.HttpListenerResponse response, int status, string contentType, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        response.Close(bytes, willBlock: true);
    }
}
