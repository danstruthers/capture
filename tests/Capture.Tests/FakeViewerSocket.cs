using System.Collections.Concurrent;
using System.Text.Json;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A viewer's WebSocket for <see cref="ViewerConnection"/> tests: keeps what is sent to it, can
/// stop reading for a while (<see cref="Hold"/>) or fail every send, and knows whether it was closed.
/// </summary>
internal sealed class FakeViewerSocket(string query = "") : IViewerSocket
{
    private static int _next;

    private readonly BlockingCollection<object> _received = [];
    private readonly ManualResetEventSlim _reading = new(true);
    private int _disconnects;

    public string RemoteEndPoint { get; } = $"10.0.0.{Interlocked.Increment(ref _next) % 250}:50000";

    /// <summary>Whether it stands for a viewer on this PC (<see cref="HttpRequests.FromThisPc"/>).</summary>
    public bool FromThisPc { get; init; }

    /// <summary>Who called, when it stands for a viewer page's SIP call (as <see cref="IViewerSocket.CallerName"/>); null for a WebSocket.</summary>
    public string? CallerName { get; init; }

    /// <summary>Every send fails from now on, as when the network went away.</summary>
    public bool FailSends { get; set; }

    /// <summary>How many times the connection asked for the socket to be closed (see <see cref="Disconnected"/>).</summary>
    public int Disconnects => Volatile.Read(ref _disconnects);

    public bool Disconnected => Disconnects > 0;

    /// <summary>Called with the name each time a value of the query is asked for, before it is given: lets a test act at that moment.</summary>
    public Action<string>? OnQuery { get; init; }

    /// <summary>A value from the query the viewer connected with (such as video=jpeg), unescaped; null if it gave none.</summary>
    public string? QueryValue(string name)
    {
        OnQuery?.Invoke(name);
        return query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair[0] == name)
            .Select(pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty)
            .FirstOrDefault();
    }

    public bool SendText(string text) => Deliver(text);

    public bool SendBytes(byte[] data) => Deliver(data);

    public void Disconnect(bool withoutWaiting = false)
    {
        Interlocked.Increment(ref _disconnects);
        DisconnectedWithoutWaiting |= withoutWaiting;
    }

    /// <summary>Whether a disconnect was asked not to wait for a send in progress.</summary>
    public bool DisconnectedWithoutWaiting { get; private set; }

    /// <summary>The viewer stops reading: the next send waits until <see cref="Release"/>.</summary>
    public void Hold() => _reading.Reset();

    /// <summary>The viewer reads again after <see cref="Hold"/>: the send that waited, and every one after it, goes through.</summary>
    public void Release() => _reading.Set();

    /// <summary>The next message, text (a string) or binary (a byte array); throws if none comes in time.</summary>
    public object Next(int timeoutMs = 5000) =>
        _received.TryTake(out object? message, timeoutMs) ? message : throw new TimeoutException("Nothing was sent to the viewer.");

    /// <summary>The next text message, parsed; binary ones before it are skipped.</summary>
    public JsonElement NextText(int timeoutMs = 5000)
    {
        while (true)
        {
            if (Next(timeoutMs) is string text)
            {
                return JsonDocument.Parse(text).RootElement.Clone();
            }
        }
    }

    /// <summary>The next text message of a type ("state", "error", "offer", ...), skipping others.</summary>
    public JsonElement NextOfType(string type, int timeoutMs = 5000)
    {
        while (true)
        {
            JsonElement message = NextText(timeoutMs);
            if (message.TryGetProperty("type", out JsonElement found) && found.GetString() == type)
            {
                return message;
            }
        }
    }

    /// <summary>What has been sent so far, waiting a moment for the sender thread to finish.</summary>
    public List<object> Drain(int quietMs = 300)
    {
        var messages = new List<object>();
        while (_received.TryTake(out object? message, quietMs))
        {
            messages.Add(message);
        }

        return messages;
    }

    /// <summary>
    /// After <see cref="Hold"/>: makes the connection send its state, and waits until that send
    /// is stuck. Whatever is queued from then on waits behind it, all together.
    /// </summary>
    public void StickNextSend(StreamServer server)
    {
        _stuck.Reset();
        server.BroadcastState();
        if (!_stuck.Wait(TestTimeouts.Brief))
        {
            throw new TimeoutException("The connection sent nothing.");
        }
    }

    private readonly ManualResetEventSlim _stuck = new(false);

    private bool Deliver(object message)
    {
        if (!_reading.IsSet)
        {
            _stuck.Set();
        }

        _reading.Wait();
        if (FailSends)
        {
            return false;
        }

        _received.Add(message);
        return true;
    }
}

/// <summary>The capture side of a <see cref="StreamServer"/> for tests: a fixed state, and the requests it was given.</summary>
internal sealed class FakeRemoteControl : IRemoteControl
{
    public ConcurrentQueue<object> Requests { get; } = new();

    /// <summary>Who asked for each request, as the event logs would note it: <see cref="RequestContext.From"/> and <see cref="RequestContext.Person"/>.</summary>
    public ConcurrentQueue<(string? From, string? Person)> Askers { get; } = new();

    /// <summary>Set to refuse every request with this message.</summary>
    public string? Refusal { get; set; }

    /// <summary>What <see cref="GetState"/> gives: a stopped recording, streaming, nothing wrong.</summary>
    public StateMessage State { get; set; } = new(
        RemoteControl: true,
        ScreenLayout.Separate,
        new RecordingInfo(RecordingState.Stopped, [], @"C:\Videos\Capture", 0, 0, null),
        new StreamingInfo(StreamingState.Streaming, 0, 0),
        new VideoInfo(VideoMode.H264, 30, 60),
        [],
        AudioInfo.Off,
        new CameraState(null, 30, null, null, []),
        new CamerasState(CameraSlot.MaxCameras, [new CameraStreamState(CameraDevices.StreamId, null, 30, null, null)], []),
        PrivacyInfo.None);

    public StateMessage GetState() => State;

    public void Execute(CommandRequest command) => Handle(command);

    public void Configure(ConfigureRequest settings) => Handle(settings);

    public void Redact(RedactRequest request) => Handle(request);

    /// <summary>What <see cref="GetRecordings"/> gives.</summary>
    public (string Folder, IReadOnlyList<RecordedFile> Files) Recordings { get; set; } = (@"C:\Videos\Capture", []);

    public (string Folder, IReadOnlyList<RecordedFile> Files) GetRecordings() => Recordings;

    /// <summary>What <see cref="GetVideoStats"/> gives.</summary>
    public IReadOnlyList<(string Id, VideoStats Stats)> VideoStats { get; set; } = [];

    public IReadOnlyList<(string Id, VideoStats Stats)> GetVideoStats() => VideoStats;

    /// <summary>What <see cref="GetOffload"/> gives: null, as without --copy-to.</summary>
    public OffloadStatus? Offload { get; set; }

    public OffloadStatus? GetOffload() => Offload;

    private void Handle(object request)
    {
        Requests.Enqueue(request);
        Askers.Enqueue((RequestContext.From, RequestContext.Person));
        if (Refusal is { } refusal)
        {
            throw new RefusedException(refusal);
        }
    }
}
