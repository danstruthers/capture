using System.Collections.Concurrent;
using System.Text.Json;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Net;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// One viewer: what it wants to be sent, its WebRTC session (H.264 or VP8 mode), and the messages
/// waiting to go to it.
/// <para>
/// Threads: the viewer's messages arrive on its socket's receive loop; video and audio come
/// from the encoder and mixer threads; WebRTC events from SIPSorcery's threads; state changes from
/// the capture session. <c>_peerLock</c> guards starting, replacing and closing the WebRTC session
/// (<c>_peer</c>, <c>_closed</c>); <c>_peer</c> is read without it, so a reader takes the value once
/// and works with that session, which may have been closed meanwhile. <c>_selectionLock</c> guards
/// which streams the viewer wants. Only the sender thread writes to the socket (the server sends
/// a refused client its reason before any connection exists); everything else queues.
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

    private readonly StreamServer _server;
    private readonly IViewerSocket _socket;
    private readonly object _peerLock = new();
    private readonly object _selectionLock = new();

    private readonly ConcurrentQueue<string> _textMessages = new();
    private readonly ConcurrentQueue<byte[]> _audioMessages = new();
    private readonly ConcurrentDictionary<int, byte[]> _pictures = new();
    private readonly ManualResetEventSlim _sendPending = new(false);
    private readonly Dictionary<int, long> _pictureSentAt = []; // the sender thread's own: when it last sent a picture of each stream, by number
    private string? _pendingState;

    private volatile WebRtcPeer? _peer;
    private int _sessions; // WebRTC sessions offered so far; under _peerLock
    private IReadOnlySet<string>? _selection; // null: every stream
    private volatile bool _wantsAudio = true;
    private volatile int _ownMode = -1; // a VideoMode this viewer chose for itself; -1: the server's
    private volatile int _pictureIntervalMs; // the least time between two pictures of a stream (select's maxFps); 0: no limit
    private volatile int _talkBack; // what the viewer sends back (select's talkBack): 1 its microphone, 2 its camera
    private volatile bool _closed;
    private volatile ClientIdentity _identity;
    private volatile bool _overflowed; // MaxQueuedTextMessages reached
    private long _sendingSince;        // Environment.TickCount64 when the send in progress began; 0 when not sending
    private int _heldPictureWaitMs = Timeout.Infinite; // the sender thread's own: how long until a picture held back for maxFps may go; Timeout.Infinite when none waits

    /// <param name="identity">
    /// Who the viewer is, by its token (<see cref="ViewerAccess.IdentityOf"/>): whether it may
    /// control the capture (if remote control is on) or only watch, and the person in the people
    /// file it is, if any. Anyone, with every right, unless given.
    /// </param>
    public ViewerConnection(StreamServer server, IViewerSocket socket, ClientIdentity? identity = null)
    {
        _server = server;
        _socket = socket;
        _identity = identity ?? ClientIdentity.Anyone;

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
            _ownMode = SelectRequest.ParseVideoMode(socket.QueryValue("video")) is { } mode && VideoInfo.Offered.Contains(mode) ? (int)mode : -1;
        }
        catch (RefusedException)
        {
            // An address with a mistake in it, or VP8 where it cannot be encoded: the viewer follows the capture client's mode.
        }

        // Everything goes out on this connection's own thread, so that one slow viewer never holds
        // up another, nor the thread that wanted to send.
        new Thread(SendLoop) { IsBackground = true, Name = "websocket-sender" }.Start();
    }

    /// <summary>The viewer's address and port: "10.0.0.5:50123".</summary>
    public string Address => _socket.RemoteEndPoint;

    /// <summary>
    /// The viewer, for the log: its address, after the name of the person it is, if any, or else the
    /// name its SIP call gave ("Alice Smith (10.0.0.5:50123)").
    /// </summary>
    public string Name => (Identity.Name ?? _socket.CallerName) is { } who ? $"{who} ({Address})" : Address;

    /// <summary>
    /// Who is watching, for the person at this PC (<see cref="StreamServer.Watchers"/>): the person
    /// in the people file it is, or else the name its SIP call gave, or else its address without the
    /// port ("10.0.0.5").
    /// </summary>
    public string WatcherName => ViewerNames.Clean(Identity.Name) ?? _socket.CallerName ?? ViewerNames.Clean(HostOf(Address)) ?? ViewerNames.Someone;

    /// <summary>
    /// Who the viewer is, by its token. Replaced when the people file changes the person's name or
    /// gives them more to do (<see cref="StreamServer"/>); a viewer whose person was removed, or may
    /// do less, is disconnected instead.
    /// </summary>
    public ClientIdentity Identity
    {
        get => _identity;
        internal set => _identity = value;
    }

    /// <summary>
    /// Whether this viewer's token lets it control the capture: false for the view-only token and a
    /// person whose role is view. The state it is sent says it cannot control (remoteControl false),
    /// so that its page offers no controls.
    /// </summary>
    public bool MayControl => Identity.Rights == ViewerRights.Control;

    /// <summary>The viewer's WebRTC session now, if it has one: for tests.</summary>
    internal WebRtcPeer? Peer => _peer;

    /// <summary>Where what the viewer sends back goes (<see cref="TalkBackCallers"/>): set as the server lets it in.</summary>
    internal CallerFeed? Feed { get; set; }

    /// <summary>What the viewer sends back over WebRTC (select's "talkBack"), from its next session on.</summary>
    public TalkBackRequest TalkBack => new((_talkBack & 1) != 0, (_talkBack & 2) != 0);

    /// <summary>How this viewer gets its video: the mode it chose for itself, or else the capture client's.</summary>
    public VideoMode Mode => _ownMode < 0 ? _server.Mode : (VideoMode)_ownMode;

    /// <summary>Whether this viewer gets its video over WebRTC (H.264 or VP8 mode), rather than over the WebSocket.</summary>
    private bool UsesWebRtc => Mode != VideoMode.Jpeg;

    /// <summary>The video codec of the WebRTC session this viewer's mode wants.</summary>
    private WebRtcVideoCodec Codec => Mode == VideoMode.Vp8 ? WebRtcVideoCodec.Vp8 : WebRtcVideoCodec.H264;

    // Who receives what: these three decide both what the capture client has to produce (the
    // server's demand queries) and what is sent to this viewer (the Send and Queue methods below).
    /// <summary>Whether the viewer is being sent the sound now: media is flowing to it, and it has not turned the sound off.</summary>
    public bool ReceivesAudio => MediaFlowing && _wantsAudio;

    /// <summary>Whether the viewer is being sent anything now: the sound, or any stream on offer that it selected.</summary>
    public bool ReceivesAnything => MediaFlowing && ((_wantsAudio && _server.HasAudio) || _server.Sources.Any(source => IsSelected(source.Id)));

    /// <summary>Whether the viewer is being sent media at all: streaming, and in JPEG mode or with a WebRTC session up.</summary>
    private bool MediaFlowing =>
        !_closed && _server.State == StreamingState.Streaming && (Mode == VideoMode.Jpeg || _peer is { IsConnected: true });

    /// <summary>Whether the viewer is being sent this stream now: media is flowing to it, and it selected the stream (or selected none, which means all).</summary>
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

    /// <summary>
    /// Queues a PCM audio message, in JPEG mode only, if the viewer hears the sound. At most a
    /// second's worth waits: a slow viewer loses the oldest.
    /// </summary>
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

    /// <summary>
    /// Sends a frame over the WebRTC session, if the viewer watches the stream and gets that codec:
    /// in H.264 mode, of the stream's own encoder or of its live encoder for slow networks; in VP8
    /// mode, of its VP8 encoder. Called on the stream's encoder thread.
    /// </summary>
    public void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding = VideoEncoding.Full)
    {
        if (UsesWebRtc && (encoding == VideoEncoding.Vp8) == (Mode == VideoMode.Vp8) && Receives(sourceId))
        {
            _peer?.SendVideo(sourceId, frame, encoding);
        }
    }

    /// <summary>The streams this viewer should get reduced for its slow network, each with the bit rate it takes of it (<see cref="WebRtcPeer.LiveTargets"/>); H.264 mode only.</summary>
    public IReadOnlyList<(EncodedStream Source, int BitrateBps)> LiveTargets() =>
        Mode == VideoMode.H264 && MediaFlowing && _peer is { Codec: WebRtcVideoCodec.H264 } peer ? peer.LiveTargets() : [];

    /// <summary>
    /// In VP8 mode, each of <paramref name="sources"/> this viewer is being sent now, with the bit
    /// rate it takes of it (<see cref="WebRtcPeer.Vp8TargetBps"/>): what the stream's VP8 encoder has
    /// to make for it. Empty in the other modes, and while nothing flows to it.
    /// </summary>
    public IReadOnlyList<(EncodedStream Source, int BitrateBps)> Vp8Targets(IReadOnlyList<EncodedStream> sources) =>
        Mode == VideoMode.Vp8 && MediaFlowing && _peer is { Codec: WebRtcVideoCodec.Vp8 } peer
            ? [.. sources.Where(source => IsSelected(source.Id)).Select(source => (source, peer.Vp8TargetBps(source)))]
            : [];

    /// <summary>How each stream reaches this viewer over WebRTC, for its state; null without a session, or without congestion control.</summary>
    public IReadOnlyList<WebRtcStreamInfo>? DescribeWebRtc() =>
        UsesWebRtc && _peer is { IsConnected: true } peer ? peer.DescribeVideo() : null;

    /// <summary>
    /// The audio codec this viewer's WebRTC session agreed on, if it is to be sent audio over
    /// WebRTC now; otherwise <see cref="WebRtcAudioCodec.None"/>.
    /// </summary>
    public WebRtcAudioCodec WebRtcAudioCodec =>
        UsesWebRtc && ReceivesAudio && _peer is { } peer ? peer.AudioCodec : WebRtcAudioCodec.None;

    /// <summary>Sends 20 ms of audio, encoded in <paramref name="codec"/>, over the WebRTC session if that is the codec it agreed on.</summary>
    public void SendAudio(WebRtcAudioCodec codec, byte[] payload, long captureTime)
    {
        if (UsesWebRtc && ReceivesAudio)
        {
            _peer?.SendAudio(codec, payload, captureTime);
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

    /// <summary>
    /// Starts or ends this viewer's WebRTC session so that it matches the streaming state and video
    /// mode: a session in the other codec (the mode went from H.264 to VP8, or back) is replaced.
    /// </summary>
    public void Reconcile()
    {
        WebRtcPeer? ended = null;
        lock (_peerLock)
        {
            // Decided under the lock, so that a Close in between cannot leave a new session behind on a closed connection.
            bool wantPeer = !_closed && _server.State != StreamingState.Stopped && UsesWebRtc;
            if (_peer is not null && (!wantPeer || _peer.Codec != Codec))
            {
                ended = _peer;
                _peer = null;
            }
            else if (wantPeer && _peer is null)
            {
                StartPeerLocked();
            }
        }

        if (ended is not null)
        {
            End(ended, _server.State == StreamingState.Stopped ? "streaming stopped" : "the video mode changed", failed: false);
            _server.NotifyChanged();

            // One in the other codec is wanted instead: offered once the old one is closed.
            Reconcile();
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

    /// <summary>
    /// Acts on a text message from the viewer. Never throws: a request that is unreadable, or that
    /// fails or is refused, gets an error message back instead (with its id, if it had one).
    /// Called on the socket's receive loop.
    /// </summary>
    public void HandleMessage(string json)
    {
        JsonElement? id = null;
        try
        {
            switch (ViewerRequest.Read(json, out id))
            {
                case SelectRequest select:
                    HandleSelect(select);
                    break;

                case ControlRequest control:
                    HandleControl(control, id);
                    break;

                case RestartRequest restart:
                    HandleRestart(restart);
                    break;

                case IceCandidateMessage candidate when !string.IsNullOrWhiteSpace(candidate.Candidate): // empty: the end of the candidates
                    if (CurrentPeer(candidate.Session) is { } peer && RTCIceCandidateInit.TryParse(candidate.Json, out RTCIceCandidateInit? init))
                    {
                        peer.AddIceCandidate(init);
                    }

                    break;

                case AnswerMessage answer:
                    if (CurrentPeer(answer.Session) is { } answered && RTCSessionDescriptionInit.TryParse(answer.Json, out RTCSessionDescriptionInit? description))
                    {
                        HandleAnswer(answered, description);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            ControlError error = ControlRequests.Unreadable(ex, Name);
            SendText(ViewerProtocol.Error(error.Message, id, error.Code));
        }
    }

    /// <summary>
    /// Closes the connection, once: removes it from the server (which raises
    /// <see cref="StreamServer.Changed"/>), ends its WebRTC session and its sender thread, and closes
    /// the socket, waiting up to 2 s for the close to go out. Logs <paramref name="reason"/>.
    /// </summary>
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
        Feed?.Dispose();
        _socket.Disconnect(withoutWaiting: stuck);
        Log.Info($"Client {Name} left ({reason}). Clients: {_server.ClientCount}");
    }

    internal bool IsSelected(string sourceId)
    {
        lock (_selectionLock)
        {
            return _selection is null || _selection.Contains(sourceId);
        }
    }

    /// <summary>The WebRTC session an answer or ICE candidate from the viewer is for (its "session"), if it is the current one; null otherwise.</summary>
    private WebRtcPeer? CurrentPeer(int? session)
    {
        WebRtcPeer? peer = _peer;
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
        WebRtcPeer peer = _server.CreatePeer(++_sessions, Name, SendText, _socket.FromThisPc, Codec, TalkBack, Feed);
        peer.Connected += OnPeerConnected;
        peer.Ended += OnPeerEnded;
        peer.CongestionChanged += _server.NotifyChanged; // the live encoders have to follow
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

        Log.Info($"Client {Name} is receiving the WebRTC stream{(peer.Codec == WebRtcVideoCodec.Vp8 ? " (VP8)" : string.Empty)}.");
        _server.NotifyChanged();

        // So that the new viewer has pictures straight away: of the encoder its session carries.
        foreach (EncodedStream source in _server.Sources)
        {
            if (IsSelected(source.Id))
            {
                RequestKeyFrame(peer, source);
            }
        }
    }

    /// <summary>Asks a stream for a key frame for this viewer: of its VP8 encoder in a VP8 session, never of the recording's.</summary>
    private static void RequestKeyFrame(WebRtcPeer? peer, EncodedStream source)
    {
        if (peer?.Codec == WebRtcVideoCodec.Vp8)
        {
            source.RequestVp8KeyFrame();
        }
        else
        {
            source.RequestKeyFrame();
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

        if (_server.State == StreamingState.Stopped || !UsesWebRtc)
        {
            return; // no session is wanted now; one is offered when it is
        }

        Log.Info($"Client {Name} asked for a new WebRTC session.");
        RestartPeer("the viewer asked for a new one");
    }

    /// <summary>A video mode, for the log: "H.264 over WebRTC".</summary>
    private static string Describe(VideoMode mode) => mode switch
    {
        VideoMode.Jpeg => "JPEG pictures",
        VideoMode.Vp8 => "VP8 over WebRTC",
        _ => "H.264 over WebRTC",
    };

    /// <summary>What this viewer wants to be sent from now on.</summary>
    private void HandleSelect(SelectRequest request)
    {
        if (request.Video == VideoMode.Vp8 && Vp8Support.Problem is { } vp8Problem)
        {
            throw new RefusedException($"select: VP8 cannot be encoded on the capture PC: {vp8Problem}.");
        }

        List<EncodedStream> added;
        lock (_selectionLock)
        {
            added = [.. _server.Sources.Where(source => !(_selection?.Contains(source.Id) ?? true) && (request.Sources?.Contains(source.Id) ?? true))];
            _selection = request.Sources;
        }

        _wantsAudio = request.Audio;
        _pictureIntervalMs = request.MaxFps is { } maxFps ? (int)Math.Round(1000 / maxFps) : 0;
        _sendPending.Set(); // a picture held back for the old rate may go sooner now

        string streams = request.Sources is null ? "every stream" : request.Sources.Count == 0 ? "no streams" : string.Join(", ", request.Sources);
        string rate = request.MaxFps is { } fps ? FormattableString.Invariant($", at most {fps:0.##} JPEG pictures a second") : string.Empty;
        Log.Debug($"Client {Name} selected {streams}{(request.Audio ? " with audio" : " without audio")}{rate}.");

        // A viewer that starts or stops talking back, or sends back something else, gets a new
        // WebRTC session that takes it. One that stops is no longer played or shown at once.
        int talkBack = (request.TalkBack.Audio ? 1 : 0) | (request.TalkBack.Video ? 2 : 0);
        bool talkBackChanged = Interlocked.Exchange(ref _talkBack, talkBack) != talkBack;
        if (talkBackChanged)
        {
            Log.Info(request.TalkBack.Any ? $"Client {Name} talks back: it sends {request.TalkBack}." : $"Client {Name} stopped talking back.");
            if (!request.TalkBack.Any)
            {
                Feed?.Stop();
            }
        }

        // A viewer that changes how it gets its video gets a WebRTC session, or loses it, or gets
        // one in the other codec, now.
        int mode = request.Video is { } video ? (int)video : -1;
        bool modeChanged = Interlocked.Exchange(ref _ownMode, mode) != mode;
        if (modeChanged)
        {
            Log.Info($"Client {Name} {(request.Video is { } chosen ? $"gets {Describe(chosen)}, whatever the others get" : "follows the capture client's video method")}.");
        }

        if (modeChanged || talkBackChanged)
        {
            if (talkBackChanged)
            {
                RestartPeer(request.TalkBack.Any ? "the viewer talks back" : "the viewer stopped talking back");
            }
            else
            {
                TryReconcile();
            }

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
            WebRtcPeer? current = _peer;
            foreach (EncodedStream source in added)
            {
                current?.WaitForKeyFrame(source.Id);
                RequestKeyFrame(current, source);
            }
        }

        _server.NotifyChanged();
    }

    /// <summary>
    /// Runs a "command", "configure" or "redact" request. The viewer always hears back about a
    /// request that did not work: with the reason when it was refused, otherwise with what went wrong.
    /// </summary>
    /// <param name="id">The request's "id", if it had one: the error that answers it carries it.</param>
    private void HandleControl(ControlRequest request, JsonElement? id)
    {
        if (!_server.Settings.RemoteControl)
        {
            SendText(ViewerProtocol.Error("Remote control is turned off on the capture client.", id));
            return;
        }

        ClientIdentity who = Identity;
        if (who.Rights != ViewerRights.Control)
        {
            SendText(ViewerProtocol.Error(
                who.Name is { } name
                    ? $"{name} may watch this capture client, not control it (their role in the people file is view)."
                    : "This viewer connected with the view-only token: it may watch, not control the capture client.",
                id));
            return;
        }

        // The log and the recordings' event logs say who asked: "Alice Smith (a viewer at 10.0.0.5:50123)".
        if (ControlRequests.Handle(request, _server.Control, who.Describe($"a viewer at {Address}"), who.Name) is { } error)
        {
            SendText(ViewerProtocol.Error(error.Message, id, error.Code));
        }
    }

    /// <summary>
    /// Writes everything queued to the socket: the newest state, then text messages in order
    /// (offers, ICE candidates, errors), then audio, then the newest picture of each stream. A send
    /// that fails closes the connection: otherwise it would stay on the server's list, and keep
    /// its streams and the audio devices running, with nobody receiving them. A picture that
    /// would come sooner than the viewer's maxFps allows waits, and the loop wakes for it in time.
    /// </summary>
    private void SendLoop()
    {
        while (!_closed)
        {
            _sendPending.Wait(_heldPictureWaitMs);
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

        _heldPictureWaitMs = Timeout.Infinite;
        int interval = _pictureIntervalMs;
        foreach (int number in _pictures.Keys)
        {
            long now = Environment.TickCount64;
            if (interval > 0 && _pictureSentAt.TryGetValue(number, out long sentAt) && now - sentAt < interval)
            {
                // Too soon for the viewer's maxFps: the picture waits, and a newer one may take its place meanwhile.
                int wait = (int)(interval - (now - sentAt));
                _heldPictureWaitMs = _heldPictureWaitMs == Timeout.Infinite ? wait : Math.Min(_heldPictureWaitMs, wait);
                continue;
            }

            if (!_closed && _pictures.TryRemove(number, out byte[]? picture))
            {
                if (!Timed(() => _socket.SendBytes(picture)))
                {
                    return false;
                }

                _pictureSentAt[number] = now;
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

    /// <summary>"10.0.0.5:50123" -> "10.0.0.5"; "[fd00::5]:50123" -> "fd00::5"; anything else as it is.</summary>
    internal static string HostOf(string address)
    {
        if (address.StartsWith('[') && address.IndexOf(']') is > 1 and int close)
        {
            return address[1..close];
        }

        int colon = address.IndexOf(':');
        return colon > 0 && colon == address.LastIndexOf(':') ? address[..colon] : address;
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

    /// <summary>Whether the viewer is on this PC, so that no network lies between them (<see cref="CongestionSettings.ThisPcToo"/>).</summary>
    bool FromThisPc => false;

    /// <summary>
    /// Who called, for a viewer page's SIP call: the name the SIP server gave, or the caller's SIP
    /// user (<see cref="ViewerNames.ForCall"/>). Null for a WebSocket, whose viewer is known by its address.
    /// </summary>
    string? CallerName => null;

    /// <summary>A value from the query string of the address the viewer connected to (?select=, ?token=).</summary>
    string? QueryValue(string name);

    /// <summary>Sends now, on the calling thread; false if it failed. Only the connection's sender thread calls this, and the server before a connection exists (to refuse one).</summary>
    bool SendText(string text);

    /// <summary>Sends now, on the calling thread; false if it failed. Only the connection's sender thread calls this.</summary>
    bool SendBytes(byte[] data);

    /// <summary>Closes the WebSocket; never throws. <paramref name="withoutWaiting"/>: for one stuck in a send, which the close would otherwise wait for.</summary>
    void Disconnect(bool withoutWaiting = false);
}
