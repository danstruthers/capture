using System.Collections.Concurrent;
using System.Text.Json;
using Capture.Video;
using SIPSorcery.Net;
using WebSocketSharp;
using WebSocketSharp.Server;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// One viewer: what it wants to be sent, its WebRTC session (H.264 mode), and the messages waiting
/// to go to it.
/// <para>
/// Threads: the viewer's messages arrive on WebSocketSharp's receive thread; video and audio come
/// from the encoder and mixer threads; WebRTC events from SIPSorcery's threads; state changes from
/// the capture session. <c>_peerLock</c> guards starting, replacing and closing the WebRTC session
/// (<c>_peer</c>, <c>_closed</c>); <c>_peer</c> is read without it, so a reader takes the value once
/// and works with that session, which may have been closed meanwhile. <c>_selectionLock</c> guards
/// which streams the viewer wants. Only the sender thread writes to the socket; everything else
/// queues.
/// </para>
/// </summary>
internal sealed class ViewerConnection
{
    /// <summary>One second of PCM audio messages (JPEG mode) may wait for a slow viewer; older ones are dropped.</summary>
    private const int MaxQueuedAudioMessages = 50;

    /// <summary>
    /// Text messages (replies, WebRTC signaling) waiting for a viewer. A viewer that lets this many
    /// pile up has stopped reading, and is disconnected rather than left to fill the memory.
    /// </summary>
    internal const int MaxQueuedTextMessages = 256;

    /// <summary>How much of a viewer's request goes into the log.</summary>
    private const int MaxLoggedRequestLength = 200;

    private readonly StreamServer _server;
    private readonly IViewerSocket _socket;
    private readonly object _peerLock = new();
    private readonly object _selectionLock = new();

    private readonly ConcurrentQueue<string> _textMessages = new();
    private readonly ConcurrentQueue<byte[]> _audioMessages = new();
    private readonly ConcurrentDictionary<int, byte[]> _pictures = new();
    private readonly ManualResetEventSlim _sendPending = new(false);
    private string? _pendingState;

    private volatile WebRtcPeer? _peer;
    private int _sessions; // WebRTC sessions offered so far; under _peerLock
    private IReadOnlySet<string>? _selection; // null: every stream
    private volatile bool _wantsAudio = true;
    private volatile int _ownMode = -1; // a VideoMode this viewer chose for itself; -1: the server's
    private volatile bool _closed;
    private volatile bool _overflowed; // MaxQueuedTextMessages reached
    private long _sendingSince;        // Environment.TickCount64 when the send in progress began; 0 when not sending

    public ViewerConnection(StreamServer server, IViewerSocket socket)
    {
        _server = server;
        _socket = socket;

        // A viewer can say up front what it wants (?select=screen2&audio=0), so it is never sent anything else.
        if (socket.QueryValue("select") is { } select)
        {
            _selection = new HashSet<string>(select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (socket.QueryValue("audio") is "0" or "false")
        {
            _wantsAudio = false;
        }

        // ... and how it gets its video (?video=jpeg), whatever the other viewers do.
        try
        {
            _ownMode = SelectRequest.ParseVideoMode(socket.QueryValue("video")) is { } mode ? (int)mode : -1;
        }
        catch (RefusedException)
        {
            // An address with a mistake in it: the viewer follows the capture client's mode.
        }

        // Everything goes out on this connection's own thread, so that one slow viewer never holds
        // up another, nor the thread that wanted to send.
        new Thread(SendLoop) { IsBackground = true, Name = "websocket-sender" }.Start();
    }

    public string Name => _socket.RemoteEndPoint;

    /// <summary>How this viewer gets its video: the mode it chose for itself, or else the capture client's.</summary>
    public VideoMode Mode => _ownMode < 0 ? _server.Mode : (VideoMode)_ownMode;

    // Who receives what: these three decide both what the capture client has to produce (the
    // server's demand queries) and what is sent to this viewer (the Send and Queue methods below).
    public bool ReceivesAudio => MediaFlowing && _wantsAudio;

    public bool ReceivesAnything => MediaFlowing && ((_wantsAudio && _server.HasAudio) || _server.Sources.Any(source => IsSelected(source.Id)));

    /// <summary>Whether the viewer is being sent media at all: streaming, and in JPEG mode or with a WebRTC session up.</summary>
    private bool MediaFlowing =>
        !_closed && _server.State == StreamingState.Streaming && (Mode == VideoMode.Jpeg || _peer is { IsConnected: true });

    public bool Receives(string sourceId) => MediaFlowing && IsSelected(sourceId);

    /// <summary>Queues a text message; text messages go out in order.</summary>
    public void SendText(string text)
    {
        if (_closed)
        {
            return;
        }

        // Closed by the sender thread, not here: SendText is called from inside WebRTC code that
        // holds locks of its own, which closing the session would need.
        if (_textMessages.Count >= MaxQueuedTextMessages)
        {
            _overflowed = true;
        }
        else
        {
            _textMessages.Enqueue(text);
        }

        _sendPending.Set();
    }

    /// <summary>Queues the state. Only the newest waiting state goes out: a slow viewer skips states rather than falling behind.</summary>
    public void SendState(string json)
    {
        if (!_closed)
        {
            Volatile.Write(ref _pendingState, json);
            _sendPending.Set();
        }
    }

    /// <summary>Offers a picture. Only the newest one of each stream waits: a slow viewer gets fewer pictures, not older ones.</summary>
    public void QueuePicture(EncodedStream source, byte[] message)
    {
        if (Mode == VideoMode.Jpeg && Receives(source.Id))
        {
            _pictures[source.Number] = message;
            _sendPending.Set();
        }
    }

    public void QueueAudio(byte[] message)
    {
        if (Mode != VideoMode.Jpeg || !ReceivesAudio)
        {
            return;
        }

        _audioMessages.Enqueue(message);
        while (_audioMessages.Count > MaxQueuedAudioMessages)
        {
            _audioMessages.TryDequeue(out _);
        }

        _sendPending.Set();
    }

    public void SendVideo(string sourceId, EncodedVideoFrame frame)
    {
        if (Mode == VideoMode.H264 && Receives(sourceId))
        {
            _peer?.SendVideo(sourceId, frame);
        }
    }

    public void SendAudio(byte[] muLaw, long captureTime)
    {
        if (Mode == VideoMode.H264 && ReceivesAudio)
        {
            _peer?.SendAudio(muLaw, captureTime);
        }
    }

    /// <summary>After a pause: every stream starts again from a key frame.</summary>
    public void WaitForKeyFrames() => _peer?.WaitForKeyFrames();

    /// <summary>Whether this viewer watches any of these streams (one that selected none watches all of them).</summary>
    public bool WatchesAnyOf(IReadOnlySet<string> sourceIds)
    {
        lock (_selectionLock)
        {
            return _selection is null ? sourceIds.Count > 0 : _selection.Overlaps(sourceIds);
        }
    }

    /// <summary><see cref="Reconcile"/>, telling the viewer rather than the caller if its WebRTC session cannot be set up.</summary>
    public void TryReconcile()
    {
        try
        {
            Reconcile();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set up WebRTC for {Name}: {ex.Message}");
            SendText(ViewerProtocol.Error($"The capture client could not set up WebRTC ({ex.Message}).", code: ErrorCodes.WebRtc));
        }
    }

    /// <summary>Starts or ends this viewer's WebRTC session so that it matches the streaming state and video mode.</summary>
    public void Reconcile()
    {
        WebRtcPeer? ended = null;
        lock (_peerLock)
        {
            // Decided under the lock, so that a Close in between cannot leave a new session behind on a closed connection.
            bool wantPeer = !_closed && _server.State != StreamingState.Stopped && Mode == VideoMode.H264;
            if (wantPeer && _peer is null)
            {
                StartPeerLocked();
            }
            else if (!wantPeer && _peer is not null)
            {
                ended = _peer;
                _peer = null;
            }
        }

        if (ended is not null)
        {
            End(ended, _server.State == StreamingState.Stopped ? "streaming stopped" : "the video mode changed", failed: false);
            _server.NotifyChanged();
        }
    }

    /// <summary>Replaces the WebRTC session with one that has a track for each of the current streams.</summary>
    public void RestartPeer(string reason)
    {
        WebRtcPeer? ended;
        lock (_peerLock)
        {
            ended = _peer;
            _peer = null;
        }

        if (ended is not null)
        {
            End(ended, reason, failed: false);
        }

        TryReconcile();
    }

    public void HandleMessage(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string? type = ViewerProtocol.TypeOf(root);
            if (type == "select")
            {
                HandleSelect(SelectRequest.Parse(root));
            }
            else if (type is "command" or "configure" or "redact")
            {
                HandleControl(type, root);
            }
            else if (type == "restart")
            {
                HandleRestart(RestartRequest.Parse(root));
            }
            else if (root.TryGetProperty("candidate", out JsonElement candidate))
            {
                // An empty candidate string is the browser's end-of-candidates marker.
                if (CurrentPeer(root) is { } peer
                    && candidate.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(candidate.GetString())
                    && RTCIceCandidateInit.TryParse(json, out RTCIceCandidateInit? init))
                {
                    peer.AddIceCandidate(init);
                }
            }
            else if (type == "answer" && root.TryGetProperty("sdp", out _))
            {
                if (CurrentPeer(root) is { } peer && RTCSessionDescriptionInit.TryParse(json, out RTCSessionDescriptionInit? answer))
                {
                    HandleAnswer(peer, answer);
                }
            }
            else
            {
                throw new RefusedException(type is null ? "The message has no type." : $"'{type}' is not a message type this capture client knows.");
            }
        }
        catch (Exception ex)
        {
            string message = ex is RefusedException ? ex.Message : $"The message could not be read: {ex.Message}";
            Log.Warn($"Ignored a message from {Name}: {message}");
            SendText(ViewerProtocol.Error(message, TryGetRequestId(json), ErrorCodes.Invalid));
        }
    }

    public void Close(string reason) => Close(reason, stuck: false);

    /// <param name="stuck">The sender thread is stuck in a send: the socket is closed without waiting for it.</param>
    private void Close(string reason, bool stuck)
    {
        WebRtcPeer? peer;
        lock (_peerLock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            peer = _peer;
            _peer = null;
        }

        _sendPending.Set(); // ends the sender thread
        _server.Remove(this);
        peer?.Close(reason);
        _socket.Disconnect(withoutWaiting: stuck);
        Log.Info($"Client {Name} left ({reason}). Clients: {_server.ClientCount}");
    }

    private bool IsSelected(string sourceId)
    {
        lock (_selectionLock)
        {
            return _selection is null || _selection.Contains(sourceId);
        }
    }

    /// <summary>The "id" of a request that could not be handled, read again from its text (the parsed one is gone by then); null if it has none.</summary>
    private static JsonElement? TryGetRequestId(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("id", out JsonElement id) ? id.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The WebRTC session an answer or ICE candidate from the viewer is for, if it is the current one; null otherwise.</summary>
    private WebRtcPeer? CurrentPeer(JsonElement message)
    {
        WebRtcPeer? peer = _peer;
        int? session = ViewerProtocol.SessionOf(message);
        if (peer is null || peer.Session != session)
        {
            Log.Debug($"Ignored WebRTC signaling from {Name} for session {session?.ToString() ?? "(none)"}; the current one is {peer?.Session.ToString() ?? "(none)"}.");
            return null;
        }

        return peer;
    }

    /// <summary>Closes a WebRTC session that is no longer <c>_peer</c>, and tells the viewer to close its side.</summary>
    private void End(WebRtcPeer peer, string reason, bool failed)
    {
        peer.Close(reason);
        SendText(ViewerProtocol.Serialize(new CloseMessage(peer.Session, reason, failed)));
    }

    /// <summary>The session is set up before its offer goes out, so that the answer always finds it. Called holding _peerLock.</summary>
    private void StartPeerLocked()
    {
        WebRtcPeer peer = _server.CreatePeer(++_sessions, Name, SendText);
        peer.Connected += OnPeerConnected;
        peer.Ended += OnPeerEnded;
        _peer = peer;
        try
        {
            peer.Offer();
        }
        catch
        {
            _peer = null; // the peer has closed itself
            throw;
        }
    }

    private void OnPeerConnected(WebRtcPeer peer)
    {
        if (!ReferenceEquals(_peer, peer))
        {
            return;
        }

        Log.Info($"Client {Name} is receiving the WebRTC stream.");
        _server.NotifyChanged();

        // So that the new viewer has pictures straight away.
        foreach (EncodedStream source in _server.Sources)
        {
            if (IsSelected(source.Id))
            {
                source.RequestKeyFrame();
            }
        }
    }

    /// <summary>The connection failed or closed by itself (a session this side replaced or closed is no longer <c>_peer</c>).</summary>
    private void OnPeerEnded(WebRtcPeer peer, bool failed)
    {
        bool wasConnected;
        lock (_peerLock)
        {
            if (!ReferenceEquals(_peer, peer))
            {
                return;
            }

            wasConnected = peer.IsConnected;
            _peer = null;
        }

        // The viewer is told, and asks for a new session ("restart") when it wants one.
        End(peer, failed ? "the connection failed" : "the connection closed", failed);
        if (failed)
        {
            Log.Warn($"The WebRTC connection to {Name} failed.");
        }

        if (wasConnected)
        {
            _server.NotifyChanged();
        }
    }

    private void HandleAnswer(WebRtcPeer peer, RTCSessionDescriptionInit answer)
    {
        if (peer.Answer(answer) is var result && result != SetDescriptionResultEnum.OK)
        {
            Log.Warn($"Client {Name} sent an SDP answer that cannot be used ({result}).");
            SendText(ViewerProtocol.Error($"The capture client could not use this browser's WebRTC answer ({result}).", code: ErrorCodes.WebRtc));
        }
    }

    /// <summary>The viewer's side of a session failed: it gets a new one, unless the one it means has been replaced already.</summary>
    private void HandleRestart(RestartRequest request)
    {
        WebRtcPeer? peer = _peer;
        if (peer is not null && peer.Session != request.Session)
        {
            Log.Debug($"Client {Name} asked for a new WebRTC session in place of session {request.Session}, which has been replaced already.");
            return;
        }

        if (_server.State == StreamingState.Stopped || Mode != VideoMode.H264)
        {
            return; // no session is wanted now; one is offered when it is
        }

        Log.Info($"Client {Name} asked for a new WebRTC session.");
        RestartPeer("the viewer asked for a new one");
    }

    /// <summary>What this viewer wants to be sent from now on.</summary>
    private void HandleSelect(SelectRequest request)
    {
        List<EncodedStream> added;
        lock (_selectionLock)
        {
            added = [.. _server.Sources.Where(source => !(_selection?.Contains(source.Id) ?? true) && (request.Sources?.Contains(source.Id) ?? true))];
            _selection = request.Sources;
        }

        _wantsAudio = request.Audio;

        string streams = request.Sources is null ? "every stream" : request.Sources.Count == 0 ? "no streams" : string.Join(", ", request.Sources);
        Log.Debug($"Client {Name} selected {streams}{(request.Audio ? " with audio" : " without audio")}.");

        // A viewer that changes how it gets its video gets a WebRTC session, or loses it, now.
        int mode = request.Video is { } video ? (int)video : -1;
        if (Interlocked.Exchange(ref _ownMode, mode) != mode)
        {
            Log.Info($"Client {Name} {(request.Video is null ? "follows the capture client's video method" : $"gets {(request.Video == VideoMode.Jpeg ? "JPEG pictures" : "H.264 over WebRTC")}, whatever the others get")}.");
            TryReconcile();
            _server.NotifyChanged();
            return;
        }

        // A stream that came after this viewer's WebRTC session was set up has no track in it, or
        // an old one: that takes a new session. (Streams it did not watch did not restart it.)
        if (_peer is { } peer && added.Any(source => !peer.Carries(source)))
        {
            RestartPeer("the viewer chose a stream that is new");
        }
        else
        {
            // A stream this viewer has not been receiving can only be decoded from a key frame.
            foreach (EncodedStream source in added)
            {
                _peer?.WaitForKeyFrame(source.Id);
                source.RequestKeyFrame();
            }
        }

        _server.NotifyChanged();
    }

    /// <summary>
    /// Runs a "command", "configure" or "redact" request. The viewer always hears back about a
    /// request that did not work: with the reason when it was refused, otherwise with what went wrong.
    /// </summary>
    private void HandleControl(string type, JsonElement root)
    {
        JsonElement? request = root.TryGetProperty("id", out JsonElement id) ? id : null;
        if (!_server.Settings.RemoteControl)
        {
            SendText(ViewerProtocol.Error("Remote control is turned off on the capture client.", request));
            return;
        }

        // Read first: a request that cannot be is not understood ("invalid"), which is not the same
        // as one that is understood and refused.
        object parsed;
        try
        {
            parsed = type switch
            {
                "command" => CommandRequest.Parse(root),
                "redact" => RedactRequest.Parse(root),
                _ => ConfigureRequest.Parse(root),
            };
        }
        catch (Exception ex)
        {
            string message = ex is RefusedException ? ex.Message : $"The message could not be read: {ex.Message}";
            Log.Warn($"Ignored a message from {Name}: {message}");
            SendText(ViewerProtocol.Error(message, request, ErrorCodes.Invalid));
            return;
        }

        try
        {
            switch (parsed)
            {
                case CommandRequest command:
                    Log.Info($"Remote control from {Name}: {command}");
                    _server.Control.Execute(command);
                    break;

                case RedactRequest redact:
                    Log.Info($"Remote control from {Name}: {redact}");
                    _server.Control.Redact(redact);
                    break;

                default:
                    string text = root.GetRawText();
                    Log.Info($"Remote control from {Name}: {(text.Length > MaxLoggedRequestLength ? $"{text[..MaxLoggedRequestLength]}..." : text)}");
                    _server.Control.Configure((ConfigureRequest)parsed);
                    break;
            }
        }
        catch (RefusedException ex)
        {
            Log.Warn($"Remote control request refused: {ex.Message}");
            SendText(ViewerProtocol.Error(ex.Message, request));
        }
        catch (Exception ex)
        {
            Log.Error($"Remote control request failed: {ex.Message}", ex);
            SendText(ViewerProtocol.Error($"The capture client could not do that: {ex.Message}", request));
        }
    }

    /// <summary>
    /// Writes everything queued to the socket: the newest state, then text messages in order
    /// (offers, ICE candidates, errors), then audio, then the newest picture of each stream. A send
    /// that fails closes the connection: otherwise it would stay on the server's list, and keep
    /// its streams and the audio devices running, with nobody receiving them.
    /// </summary>
    private void SendLoop()
    {
        while (!_closed)
        {
            _sendPending.Wait();
            _sendPending.Reset();

            if (_overflowed)
            {
                Log.Warn($"Client {Name} let {MaxQueuedTextMessages} messages pile up without reading them.");
                Close("it stopped reading");
                return;
            }

            if (!SendQueued())
            {
                Close("the connection was lost");
                return;
            }
        }
    }

    /// <summary>One pass over the queues; false if a send failed.</summary>
    private bool SendQueued()
    {
        if (Interlocked.Exchange(ref _pendingState, null) is { } state && !Timed(() => _socket.SendText(state)))
        {
            return false;
        }

        while (!_closed && _textMessages.TryDequeue(out string? text))
        {
            if (!Timed(() => _socket.SendText(text)))
            {
                return false;
            }
        }

        while (!_closed && _audioMessages.TryDequeue(out byte[]? audio))
        {
            if (!Timed(() => _socket.SendBytes(audio)))
            {
                return false;
            }
        }

        foreach (int number in _pictures.Keys)
        {
            if (!_closed && _pictures.TryRemove(number, out byte[]? picture) && !Timed(() => _socket.SendBytes(picture)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A send, with when it began kept for <see cref="CloseIfStuck"/>.</summary>
    private bool Timed(Func<bool> send)
    {
        Volatile.Write(ref _sendingSince, Environment.TickCount64);
        try
        {
            return send();
        }
        finally
        {
            Volatile.Write(ref _sendingSince, 0);
        }
    }

    /// <summary>
    /// Lets go of a viewer that has been in one send for longer than the server allows: its
    /// connection is still there, but it has stopped reading (a suspended browser, a computer
    /// asleep, a tab whose connection was not closed), so the send waits for room that will not
    /// come, and nothing on the sender thread can notice. Called from outside it, every second.
    /// </summary>
    public void CloseIfStuck()
    {
        long since = Volatile.Read(ref _sendingSince);
        if (since != 0 && !_closed && Environment.TickCount64 - since > _server.StuckSendLimit.TotalMilliseconds)
        {
            Log.Warn($"Client {Name} has not taken what was sent to it for {_server.StuckSendLimit.TotalSeconds:0.#} s.");
            Close("it stopped reading", stuck: true);
        }
    }
}

/// <summary>
/// What a <see cref="ViewerConnection"/> needs of its viewer's WebSocket: <see cref="ViewerSocket"/>,
/// or a stand-in that a test can inspect.
/// </summary>
internal interface IViewerSocket
{
    /// <summary>The viewer's address and port, for the log.</summary>
    string RemoteEndPoint { get; }

    /// <summary>A value from the query string of the address the viewer connected to (?select=, ?token=).</summary>
    string? QueryValue(string name);

    /// <summary>Sends now, on the calling thread; false if it failed. Only the connection's sender thread calls this, and the server before a connection exists (to refuse one).</summary>
    bool SendText(string text);

    /// <summary>Sends now, on the calling thread; false if it failed. Only the connection's sender thread calls this, and the server before a connection exists (to refuse one).</summary>
    bool SendBytes(byte[] data);

    /// <summary>Closes the WebSocket; never throws. <paramref name="withoutWaiting"/>: for one stuck in a send, which the close would otherwise wait for.</summary>
    void Disconnect(bool withoutWaiting = false);
}

/// <summary>The WebSocket of one viewer. WebSocketSharp makes one for each connection; it hands everything to its <see cref="ViewerConnection"/>.</summary>
internal sealed class ViewerSocket : WebSocketBehavior, IViewerSocket
{
    // Set on the thread that opens the connection, read on the one that receives from it.
    private volatile ViewerConnection? _connection;

    // An error made the connection unusable. WebSocketSharp reports a send that failed (the viewer
    // dropped the connection) through OnError rather than by throwing, and a viewer that vanished
    // without closing may never raise OnClose: without this, such a connection would be thought
    // alive for ever, keeping its place among the clients and its streams captured.
    private volatile bool _broken;

    public StreamServer Server { get; set; } = null!;

    public string RemoteEndPoint { get; private set; } = "client";

    public string? QueryValue(string name) => Context.QueryString[name];

    /// <summary>Sends now, on the calling thread; only the connection's sender thread calls this.</summary>
    public bool SendText(string text) => Send(() => Context.WebSocket.Send(text));

    /// <summary>Sends now, on the calling thread; only the connection's sender thread calls this.</summary>
    public bool SendBytes(byte[] data) => Send(() => Context.WebSocket.Send(data));

    /// <summary>False if the send failed: it threw, or it raised <see cref="OnError"/> (which happens on this thread, inside the send).</summary>
    private bool Send(Action send)
    {
        if (_broken)
        {
            return false;
        }

        try
        {
            send();
            return !_broken && Context.WebSocket.ReadyState == WebSocketState.Open;
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Send to {RemoteEndPoint} failed: {ex.Message}");
            return false;
        }
    }

    public void Disconnect(bool withoutWaiting = false)
    {
        try
        {
            // A close sends a close frame, which would wait behind a send that is stuck because
            // the viewer stopped reading (ViewerConnection.CloseIfStuck): that close goes on by itself.
            if (withoutWaiting)
            {
                Context.WebSocket.CloseAsync();
            }
            else
            {
                Context.WebSocket.Close();
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Closing the connection to {RemoteEndPoint}: {ex.Message}");
        }
    }

    protected override void OnOpen()
    {
        RemoteEndPoint = Context.UserEndPoint?.ToString() ?? "client";
        _connection = Server.Open(this);

        // The socket receives (and can close) while Open runs, and a close then found no
        // connection to end; end it here instead.
        if (_connection is not null && Context.WebSocket.ReadyState != WebSocketState.Open)
        {
            _connection.Close("client disconnected");
        }
    }

    protected override void OnMessage(MessageEventArgs e)
    {
        if (e.IsText)
        {
            _connection?.HandleMessage(e.Data);
        }
    }

    protected override void OnClose(CloseEventArgs e) => _connection?.Close("client disconnected");

    protected override void OnError(WebSocketSharp.ErrorEventArgs e)
    {
        // The next send reports the failure, and the connection's sender then closes it.
        _broken = true;
        AppLog.Debug($"WebSocket error for {RemoteEndPoint}: {e.Message}");
    }
}
