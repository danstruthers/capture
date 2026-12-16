using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Capture.Audio;
using Capture.Phone;
using Capture.TalkBack;
using Capture.Video;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SIPSorcery.Media;
using SIPSorcery.Net;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>What the capture client tells its clients about itself; reading it changes nothing.</summary>
internal interface ICaptureStatus
{
    /// <summary>What the capture client is doing now.</summary>
    StateMessage GetState();

    /// <summary>The folder recordings go to, and the files this run has recorded (never anything else in the folder).</summary>
    (string Folder, IReadOnlyList<RecordedFile> Files) GetRecordings();

    /// <summary>Each stream's running totals, by stream id; subtract two to get rates.</summary>
    IReadOnlyList<(string Id, VideoStats Stats)> GetVideoStats();

    /// <summary>How moving the finished recordings off this PC (--copy-to) is doing; null when they are not.</summary>
    OffloadStatus? GetOffload();
}

/// <summary>
/// What clients may ask the capture client to do (viewers over the WebSocket, programs over HTTP,
/// and this PC's command line; see <see cref="ControlRequests"/>), besides reading its status.
/// </summary>
internal interface IRemoteControl : ICaptureStatus
{
    /// <summary>Throws <see cref="RefusedException"/>, with a message for the person who asked, if it cannot be done.</summary>
    void Execute(CommandRequest command);

    /// <summary>Throws <see cref="RefusedException"/> likewise.</summary>
    void Configure(ConfigureRequest settings);

    /// <summary>Throws <see cref="RefusedException"/> likewise.</summary>
    void Redact(RedactRequest request);
}

/// <summary>The server cannot listen on its port: another program has it, or it is not allowed.</summary>
internal sealed class ListenFailedException(string message, Exception inner) : Exception(message, inner);

/// <param name="RemoteControl">Whether viewers may control the capture, or only watch.</param>
/// <param name="Token">The shared secret a client can give (?token=) to connect with full rights. When it, <paramref name="ViewToken"/> and <paramref name="People"/> are all null, any client that passes the origin check is let in.</param>
/// <param name="ViewToken">A second secret, with which a client may watch but not control the capture or download recordings (<see cref="ViewerRights.Watch"/>); null for none.</param>
/// <param name="Certificate">The certificate, with its private key, to serve HTTPS and WSS with (--cert); null for HTTP and WS.</param>
/// <param name="People">The people file (--people): people with tokens of their own, each with a role; null for none. With one, a client needs a token even if <paramref name="Token"/> is null.</param>
/// <param name="Congestion">How WebRTC viewers' sessions cope with slow networks (--no-congestion-control); as they do unless given.</param>
/// <param name="Sip">The SIP server to register with, and as whom (--sip), so that viewers can call the capture client through it (<see cref="SipEndpoint"/>); null for none.</param>
internal sealed record StreamSettings(
    IPAddress BindAddress,
    int Port,
    IReadOnlyList<string> AllowedOrigins,
    string? StunServer,
    H264Profile Profile,
    bool RemoteControl,
    string? Token = null,
    string? ViewToken = null,
    X509Certificate2? Certificate = null,
    PeopleFile? People = null,
    CongestionSettings? Congestion = null,
    SipAccount? Sip = null)
{
    /// <summary>Whether the server serves HTTPS and WSS (only), rather than HTTP and WS.</summary>
    public bool Secure => Certificate is not null;

    /// <summary>Whether WebRTC viewers' video is paced to their networks, and reduced for slow ones.</summary>
    public bool CongestionControl => Congestion?.Enabled ?? true;
}

/// <summary>
/// The network side of the capture client: a web server (Kestrel) on one port, for the viewer
/// page, the WebSocket that each viewer connects to (one <see cref="ViewerConnection"/> each) and
/// the HTTP endpoints (<see cref="RecordingDownloads"/>, <see cref="HealthEndpoint"/>,
/// <see cref="ControlEndpoint"/>); the streaming state; and the video mode. The messages are
/// defined in <see cref="ViewerProtocol"/>. With a certificate it serves HTTPS and WSS, and nothing
/// unencrypted.
/// <para>
/// Media reaches viewers in one of two ways. In H.264 mode each viewer gets a WebRTC session
/// (<see cref="WebRtcPeer"/>) with a track per stream, and the sound as Opus at 48 kHz (or G.711 at
/// 8 kHz, if its browser does not take Opus); only the streams it selected are sent. VP8 mode is
/// the same with VP8 video, from one VP8 encoder per stream for all the viewers that get it, which
/// runs only while one does (<see cref="Vp8Targets"/>). In JPEG mode nothing but the WebSocket is
/// used: binary messages hold either a JPEG picture of one stream or a block of 8 kHz PCM
/// (<see cref="StreamFormat"/>).
/// </para>
/// <para>
/// <see cref="Changed"/> is raised, on whichever thread made the change, when the streaming state,
/// the video mode, the streams on offer, the set of viewers or what they watch changes.
/// </para>
/// </summary>
internal sealed class StreamServer : IDisposable
{
    /// <summary>
    /// The most clients connected at once: a viewer page uses one per window, so this is plenty,
    /// and each one costs a thread and, in H.264 mode, a WebRTC session.
    /// </summary>
    internal const int MaxClients = 16;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long stopping the web server waits for requests in progress (a download, say) before it drops them.</summary>
    private static readonly TimeSpan ServerStopTimeout = TimeSpan.FromSeconds(1.5);

    // Each client with the number it came as (_joined): the order the person at this PC is shown them in (Watchers).
    private readonly ConcurrentDictionary<ViewerConnection, long> _connections = new();
    private readonly ConcurrentDictionary<SipPhoneCall, long> _phones = new(); // phones' calls through the SIP server, answered
    private readonly object _peopleLock = new(); // Open and OnPeopleChanged, in step
    private readonly ViewerKeyFrames _viewerKeyFrames; // on the clock the peers go by (CongestionSettings.Time)
    private readonly object _stateLock = new();
    private readonly StreamDownsampler _downsampler = new(); // on the mixer's thread only (SendAudio)
    private readonly OpusStreamEncoder _opusEncoder = new(); // likewise
    private readonly G722StreamEncoder _g722Encoder = new(); // likewise
    private WebApplication? _server;
    private SipEndpoint? _sip;
    private volatile PhoneLine? _phone; // the SIP account's phone (SipEndpoint.Line), while there is one
    private StreamingState _state;
    private VideoMode _mode;
    private volatile EncodedStream[] _sources = [];
    private long _joined; // clients numbered so far

    /// <summary>Sets the server up; it listens only once <see cref="Start"/> is called.</summary>
    /// <param name="control">What viewers' requests are passed to, and where the state they are sent comes from.</param>
    /// <param name="hasAudio">Whether there is sound to offer viewers.</param>
    public StreamServer(StreamSettings settings, IRemoteControl control, StreamingState initialState, VideoMode initialMode, bool hasAudio)
    {
        Settings = settings;
        Control = control;
        HasAudio = hasAudio;
        _state = initialState;
        _mode = initialMode;
        _viewerKeyFrames = new ViewerKeyFrames((settings.Congestion ?? CongestionSettings.Default).Time);
        if (settings.People is { } people)
        {
            people.Changed += OnPeopleChanged;
        }
    }

    /// <summary>Raised when the streaming state, the video mode, the streams on offer, the set of viewers or what they watch changes.</summary>
    public event Action? Changed;

    /// <summary>Whether viewers are being sent media. Threads: any.</summary>
    public StreamingState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    /// <summary>The capture client's video mode, which a viewer gets unless it chose another. Threads: any.</summary>
    public VideoMode Mode
    {
        get
        {
            lock (_stateLock)
            {
                return _mode;
            }
        }
    }

    /// <summary>Clients connected, whether or not they are being sent anything: viewers, and phones calling through the SIP server.</summary>
    public int ClientCount => _connections.Count + _phones.Count;

    /// <summary>The clients connected now: for tests.</summary>
    internal IReadOnlyCollection<ViewerConnection> Connections => [.. _connections.Keys];

    /// <summary>Viewers being sent media right now, phones calling through the SIP server among them.</summary>
    public int ViewerCount => _connections.Keys.Count(connection => connection.ReceivesAnything) + (State == StreamingState.Streaming ? _phones.Count : 0);

    /// <summary>Whether any viewer is being sent the sound now, so that the audio has to be captured for it.</summary>
    public bool WantsAudio => HasAudio && (_connections.Keys.Any(connection => connection.ReceivesAudio) || (State == StreamingState.Streaming && !_phones.IsEmpty));

    /// <summary>How the server was set up: its address, its tokens, its certificate and so on.</summary>
    internal StreamSettings Settings { get; }

    /// <summary>What viewers' requests are passed to, and where the state they are sent comes from.</summary>
    internal IRemoteControl Control { get; }

    /// <summary>Whether there is sound to offer viewers.</summary>
    internal bool HasAudio { get; }

    /// <summary>The video streams on offer.</summary>
    internal IReadOnlyList<EncodedStream> Sources => _sources;

    /// <summary>Viewers receiving the given stream.</summary>
    public int ViewersOf(string sourceId) => _connections.Keys.Count(connection => connection.Receives(sourceId)) + (State == StreamingState.Streaming ? _phones.Keys.Count(phone => phone.SourceId == sourceId) : 0);

    /// <summary>
    /// Who is being sent media right now, as <see cref="ViewerCount"/> counts them, in the order they
    /// came: for the person at this PC. Each viewer by the name of the person in the people file it
    /// is, or else the name its SIP call gave, or else its address; each phone likewise, or else by
    /// the name its call gave or its number. Each says whether they are talking back (<see cref="TalkBack"/>).
    /// </summary>
    public IReadOnlyList<Watcher> Watchers
    {
        get
        {
            IEnumerable<Watcher> viewers = _connections
                .Where(pair => pair.Key.ReceivesAnything)
                .Select(pair => new Watcher(pair.Value, pair.Key.WatcherName, ViewerKind.Browser, TalkBack.StateOf(pair.Value)));
            IEnumerable<Watcher> phones = State == StreamingState.Streaming
                ? _phones.Select(pair => new Watcher(pair.Value, pair.Key.WatcherName, ViewerKind.Phone, TalkBack.StateOf(pair.Value)))
                : [];
            return [.. viewers.Concat(phones).OrderBy(watcher => watcher.Id)];
        }
    }

    /// <summary>Who is connected, by name (null for the shared tokens) and role, in no particular order: for GET /health.</summary>
    public IReadOnlyList<ConnectedClient> ConnectedClients =>
        [.. _connections.Keys.Select(connection => connection.Identity).Concat(_phones.Keys.Select(phone => phone.Identity)).Select(who => new ConnectedClient(who.Name, who.Role))];

    // Each viewer gets its video in its own mode (ViewerConnection.Mode): the capture client's
    // mode, unless the viewer chose another. So a stream may be wanted as H.264 and as JPEG at once.

    /// <summary>
    /// Whether any viewer is being sent this stream as H.264, over WebRTC, now; or a call of the
    /// phone sends it, whether viewers are sent anything or not (<see cref="PhoneLine.SourcesSent"/>).
    /// </summary>
    public bool WantsH264(string sourceId) =>
        _connections.Keys.Any(connection => connection.Mode == VideoMode.H264 && connection.Receives(sourceId))
        || (State == StreamingState.Streaming && _phones.Keys.Any(phone => phone.SourceId == sourceId)) // a phone's stream comes from its live encoder, fed by the stream's capture
        || (_phone?.SourcesSent.Contains(sourceId) ?? false); // likewise a call's

    /// <summary>
    /// What each stream's VP8 encoder should make for the viewers that are sent it as VP8 now: by
    /// stream id, the lowest bit rate any of them takes of it (<see cref="WebRtcPeer.Vp8TargetBps"/>;
    /// a viewer without congestion control takes the stream's own). A stream no such viewer receives
    /// is not listed, and needs no VP8 encoder.
    /// </summary>
    public IReadOnlyDictionary<string, int> Vp8Targets() => Lowest((connection, sources) => connection.Vp8Targets(sources));

    /// <summary>Whether any viewer is being sent this stream as JPEG pictures, over the WebSocket, now.</summary>
    public bool WantsJpeg(string sourceId) => _connections.Keys.Any(connection => connection.Mode == VideoMode.Jpeg && connection.Receives(sourceId));

    /// <summary>
    /// Starts listening. Throws <see cref="ListenFailedException"/> if the port cannot be had.
    /// </summary>
    public void Start()
    {
        SipSorceryLogging.Install();

        // An empty builder: no configuration files or environment variables (ASPNETCORE_URLS and the
        // like) take part, and nothing is logged but what ServerLogging passes on.
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = "capture" });
        builder.Logging.ClearProviders().AddProvider(new ServerLogging()).SetMinimumLevel(LogLevel.Warning);

        // The capture client handles Ctrl+C and closing its console itself (it finishes its files first).
        builder.Services.AddSingleton<IHostLifetime, NoHostLifetime>();
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;

            // One port for everything: the viewer page, the WebSocket it connects back to, and the
            // HTTP endpoints. With a certificate only HTTPS and WSS, over HTTP/1.1 or HTTP/2.
            kestrel.Listen(Settings.BindAddress, Settings.Port, listen =>
            {
                if (Settings.Certificate is { } certificate)
                {
                    listen.Protocols = HttpProtocols.Http1AndHttp2;
                    listen.UseHttps(certificate);
                }
                else
                {
                    listen.Protocols = HttpProtocols.Http1;
                }
            });
        });

        WebApplication server = builder.Build();
        server.UseWebSockets();
        server.Run(Serve);

        try
        {
            server.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            // Kestrel says it could not bind; the socket's error, innermost, says why.
            string reason = ex.GetBaseException().Message;
            DisposeQuietly(server);
            throw new ListenFailedException(
                $"Port {Settings.Port} on {Settings.BindAddress} is in use or not allowed ({reason}). Is another capture client running? Choose another --port, or stop it with capture --stop --port {Settings.Port}.",
                ex);
        }

        _server = server;

        if (Settings.Sip is { } account)
        {
            _sip = new SipEndpoint(account, this);
            _sip.Start();
        }
    }

    /// <summary>Answers one request: the viewer's WebSocket at /, or one of the HTTP endpoints.</summary>
    private async Task Serve(HttpContext context)
    {
        HttpRequest request = context.Request;
        string path = request.Path.Value ?? "/";
        try
        {
            if (context.WebSockets.IsWebSocketRequest && path == "/")
            {
                await ServeViewer(context);
            }
            else if (HttpMethods.IsGet(request.Method))
            {
                if (RecordingDownloads.Handles(path))
                {
                    await RecordingDownloads.Serve(context, this);
                }
                else if (HealthEndpoint.Handles(path))
                {
                    await HealthEndpoint.Serve(context, this);
                }
                else
                {
                    await ViewerPage.Serve(context);
                }
            }
            else if (HttpMethods.IsPost(request.Method) || HttpMethods.IsOptions(request.Method))
            {
                // Control requests from programs (ControlEndpoint), and a browser's preflight before one.
                if (!ControlEndpoint.Handles(path))
                {
                    context.Response.StatusCode = 404;
                }
                else if (HttpMethods.IsPost(request.Method))
                {
                    await ControlEndpoint.Serve(context, this);
                }
                else
                {
                    await ControlEndpoint.Preflight(context, this);
                }
            }
            else
            {
                context.Response.StatusCode = 501;
            }
        }
        catch (Exception ex)
        {
            // The path only: the query may hold the token.
            AppLog.Debug($"Serving {request.Method} {path} failed: {ex.Message}");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
            }
        }
    }

    /// <summary>
    /// A viewer's WebSocket: refused (403) from a page this capture client does not allow, before the
    /// handshake; otherwise accepted, and served until it closes (<see cref="ViewerSocket.RunAsync"/>).
    /// </summary>
    private async Task ServeViewer(HttpContext context)
    {
        if (!CheckOrigin(HttpRequests.Header(context.Request, "Origin"), HttpRequests.Header(context.Request, "Host")))
        {
            context.Response.StatusCode = 403;
            return;
        }

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        await new ViewerSocket(socket, context.Request.Query, HttpRequests.RemoteEndPoint(context), HttpRequests.FromThisPc(context)).RunAsync(this);
    }

    /// <summary>
    /// Sets the video streams on offer. A viewer watching a stream that is new, or that was put in
    /// place of one with the same id, gets a new WebRTC session with a track for it; the others keep
    /// theirs (a pop-out of one screen goes on when the camera is switched on, say). Viewers keep
    /// watching the streams they selected that still exist.
    /// </summary>
    public void SetSources(IReadOnlyList<EncodedStream> sources)
    {
        EncodedStream[] before = _sources;
        _sources = [.. sources];
        HashSet<string> changed = [.. sources.Where(source => !before.Contains(source)).Select(source => source.Id)];
        foreach (ViewerConnection connection in _connections.Keys)
        {
            if (connection.WatchesAnyOf(changed))
            {
                connection.RestartPeer("the video streams changed");
            }
        }

        _phone?.OnSourcesChanged();
        Changed?.Invoke();
    }

    /// <summary>Sends viewers media, from a pause or from stopped. If the state changed, asks every stream for a key frame and raises <see cref="Changed"/>.</summary>
    public void StartStreaming() => SetState(StreamingState.Streaming, from: null);

    /// <summary>Stops sending viewers media; they stay connected. Raises <see cref="Changed"/> if the state changed.</summary>
    public void StopStreaming() => SetState(StreamingState.Stopped, from: null);

    /// <summary>Stops sending viewers media for a while. Raises <see cref="Changed"/> if the state changed.</summary>
    /// <exception cref="RefusedException">Streaming is stopped.</exception>
    public void PauseStreaming() =>
        SetState(StreamingState.Paused, from: null, refusalWhenStopped: "Streaming is stopped, so there is nothing to pause.");

    /// <summary>Goes on sending viewers media after a pause; does nothing unless paused. If the state changed, asks every stream for a key frame and raises <see cref="Changed"/>.</summary>
    /// <exception cref="RefusedException">Streaming is stopped.</exception>
    public void ResumeStreaming() =>
        SetState(StreamingState.Streaming, from: StreamingState.Paused, refusalWhenStopped: "Streaming is stopped. Start it instead of resuming.");

    /// <summary>Sets the capture client's video mode, and brings each viewer's WebRTC session in line with it. Raises <see cref="Changed"/> if it changed.</summary>
    public void SetMode(VideoMode mode)
    {
        lock (_stateLock)
        {
            if (_mode == mode)
            {
                return;
            }

            _mode = mode;
        }

        Reconcile();
        Changed?.Invoke();
    }

    // What goes out over which transport is decided here, by the video mode; which viewer gets it,
    // by each connection (ViewerConnection.Receives), with the same rules that decide the demand.

    /// <summary>
    /// Sends an encoded frame of the stream to the viewers that watch it over WebRTC, while
    /// streaming: H.264 of the stream's own encoder (<see cref="VideoEncoding.Full"/>) or of its live
    /// encoder for viewers on slow networks (<see cref="VideoEncoding.Reduced"/>), or VP8 of its VP8
    /// encoder (<see cref="VideoEncoding.Vp8"/>); each viewer's session takes the one it carries.
    /// Called on the stream's encoder thread.
    /// </summary>
    public void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding = VideoEncoding.Full)
    {
        // The phone's calls, whether viewers are sent anything or not: the person at this PC placed or answered them.
        _phone?.SendVideo(sourceId, frame, encoding);
        if (State != StreamingState.Streaming)
        {
            return;
        }

        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.SendVideo(sourceId, frame, encoding);
        }

        foreach (SipPhoneCall phone in _phones.Keys)
        {
            phone.SendVideo(sourceId, frame, encoding);
        }
    }

    /// <summary>
    /// What each stream's live encoder should make for the WebRTC viewers whose networks cannot take
    /// the stream as it is, and for the phones calling through the SIP server, whose video always
    /// comes from it (<see cref="SipPhoneCall.VideoBitrateBps"/>): by stream id, the lowest bit rate
    /// any of them takes of it. A stream none of them receives is not listed. Without congestion
    /// control, only the phones' streams. The streams the phone's calls send are listed whether
    /// viewers are sent anything or not, at a phone's bit rate.
    /// </summary>
    public IReadOnlyDictionary<string, int> LiveTargets()
    {
        Dictionary<string, int> targets = [];
        if (State == StreamingState.Streaming)
        {
            if (Settings.CongestionControl)
            {
                targets = Lowest((connection, _) => connection.LiveTargets());
            }

            // A phone's video always comes from the live encoder, congestion control or not.
            foreach (SipPhoneCall phone in _phones.Keys)
            {
                if (phone.SourceId is { } id)
                {
                    AddPhoneTarget(id);
                }
            }
        }

        foreach (string id in _phone?.SourcesSent ?? [])
        {
            AddPhoneTarget(id);
        }

        return targets;

        void AddPhoneTarget(string id)
        {
            if (Find(id) is not null)
            {
                targets[id] = targets.TryGetValue(id, out int lowest) ? Math.Min(lowest, SipPhoneCall.VideoBitrateBps) : SipPhoneCall.VideoBitrateBps;
            }
        }
    }

    /// <summary>
    /// By stream id, the lowest bit rate any viewer asks of a stream (<paramref name="wanted"/>, given
    /// the streams sent now), of those streams; a stream nobody asks for is not listed.
    /// </summary>
    private Dictionary<string, int> Lowest(Func<ViewerConnection, EncodedStream[], IEnumerable<(EncodedStream Source, int BitrateBps)>> wanted)
    {
        var targets = new Dictionary<string, int>();
        EncodedStream[] sources = _sources;
        foreach (ViewerConnection connection in _connections.Keys)
        {
            foreach ((EncodedStream source, int bitrate) in wanted(connection, sources))
            {
                if (Array.IndexOf(sources, source) >= 0)
                {
                    targets[source.Id] = targets.TryGetValue(source.Id, out int lowest) ? Math.Min(lowest, bitrate) : bitrate;
                }
            }
        }

        return targets;
    }

    /// <summary>Queues a JPEG picture of the stream for the viewers that watch it over the WebSocket, while streaming. Called on the stream's JPEG thread.</summary>
    public void SendPicture(string sourceId, JpegFrame frame)
    {
        if (State != StreamingState.Streaming || _connections.IsEmpty || Find(sourceId) is not { } source)
        {
            return;
        }

        byte[] message = ViewerProtocol.MediaMessage(ViewerProtocol.PictureMessage, source.Number, frame.Timestamp, frame.Data);
        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.QueuePicture(source, message);
        }
    }

    /// <summary>Sends a frame of the mix to every viewer that hears it, in the form each takes, while streaming. Called on the mixer's thread only.</summary>
    public void SendAudio(AudioFrame frame)
    {
        if (State != StreamingState.Streaming || (_connections.IsEmpty && _phones.IsEmpty))
        {
            return;
        }

        // Viewers in JPEG mode get the mix at 8 kHz as PCM over the WebSocket. Over WebRTC each gets
        // what its session agreed on: Opus at 48 kHz, or G.711 at 8 kHz. Each is made once, and
        // only if a viewer wants it.
        short[]? samples = null;
        byte[]? pcm = null;
        byte[]? muLaw = null;
        byte[]? opus = null;
        foreach (ViewerConnection connection in _connections.Keys)
        {
            if (connection.Mode == VideoMode.Jpeg)
            {
                samples ??= _downsampler.Process(frame);
                pcm ??= ViewerProtocol.MediaMessage(ViewerProtocol.AudioMessage, 0, frame.Timestamp, MemoryMarshal.AsBytes(samples.AsSpan()));
                connection.QueueAudio(pcm);
                continue;
            }

            switch (connection.WebRtcAudioCodec)
            {
                case WebRtcAudioCodec.Opus:
                    opus ??= _opusEncoder.Encode(frame);
                    connection.SendAudio(WebRtcAudioCodec.Opus, opus, frame.Timestamp);
                    break;
                case WebRtcAudioCodec.G711:
                    samples ??= _downsampler.Process(frame);
                    muLaw ??= MuLaw(samples);
                    connection.SendAudio(WebRtcAudioCodec.G711, muLaw, frame.Timestamp);
                    break;
            }
        }

        // Phones calling through the SIP server likewise, in the codec each agreed on: A-law and
        // G.722 as well, which phones often prefer.
        byte[]? aLaw = null;
        byte[]? g722 = null;
        foreach (SipPhoneCall phone in _phones.Keys)
        {
            switch (phone.AudioCodec)
            {
                case WebRtcAudioCodec.Opus:
                    opus ??= _opusEncoder.Encode(frame);
                    phone.SendAudio(WebRtcAudioCodec.Opus, opus, frame.Timestamp);
                    break;
                case WebRtcAudioCodec.G711:
                    samples ??= _downsampler.Process(frame);
                    muLaw ??= MuLaw(samples);
                    phone.SendAudio(WebRtcAudioCodec.G711, muLaw, frame.Timestamp);
                    break;
                case WebRtcAudioCodec.G711ALaw:
                    samples ??= _downsampler.Process(frame);
                    aLaw ??= ALaw(samples);
                    phone.SendAudio(WebRtcAudioCodec.G711ALaw, aLaw, frame.Timestamp);
                    break;
                case WebRtcAudioCodec.G722:
                    g722 ??= _g722Encoder.Encode(frame);
                    phone.SendAudio(WebRtcAudioCodec.G722, g722, frame.Timestamp);
                    break;
            }
        }
    }

    /// <summary>8 kHz samples in G.711 mu-law.</summary>
    internal static byte[] MuLaw(short[] samples)
    {
        byte[] muLaw = new byte[samples.Length];
        for (int i = 0; i < muLaw.Length; i++)
        {
            muLaw[i] = MuLawEncoder.LinearToMuLawSample(samples[i]);
        }

        return muLaw;
    }

    /// <summary>8 kHz samples in G.711 A-law.</summary>
    internal static byte[] ALaw(short[] samples)
    {
        byte[] aLaw = new byte[samples.Length];
        for (int i = 0; i < aLaw.Length; i++)
        {
            aLaw[i] = ALawEncoder.LinearToALawSample(samples[i]);
        }

        return aLaw;
    }

    /// <summary>Sends the current state to every viewer.</summary>
    public void BroadcastState()
    {
        if (_connections.IsEmpty)
        {
            return;
        }

        // Once a second, as the state goes out: a viewer stuck in a send has stopped reading.
        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.CloseIfStuck();
        }

        var states = new StateMessages(Control.GetState());
        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.SendState(states.For(connection));
        }
    }

    /// <summary>How long a viewer may take to take one message before it is let go (<see cref="ViewerConnection.CloseIfStuck"/>).</summary>
    internal TimeSpan StuckSendLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The viewers and phones who talk back: what they send is played and shown at this PC, and
    /// nowhere else. Without an output given (tests, a server without a PC to play on), it is
    /// decoded and dropped.
    /// </summary>
    internal TalkBackCallers TalkBack { get; init; } = new(TalkBackCallers.Nowhere);

    /// <summary>
    /// What the phone on the SIP account (--sip) plays, shows and listens with (<see cref="PhoneLine"/>);
    /// without it given (tests, a server without a PC), nothing and silence.
    /// </summary>
    internal PhoneDevices Phone { get; init; } = PhoneDevices.None;

    /// <summary>The phone on the SIP account, once it is registering (--sip); null without one.</summary>
    internal PhoneLine? PhoneLine => _phone;

    /// <summary>The SIP account's phone is there: the streams its calls send are captured, and sent to them.</summary>
    internal void AttachPhone(PhoneLine phone) => _phone = phone;

    /// <summary>The SIP account's phone is gone.</summary>
    internal void DetachPhone(PhoneLine phone)
    {
        if (_phone == phone)
        {
            _phone = null;
        }
    }

    /// <summary>The phone's calls, or what they send, changed: the capture is brought in line (<see cref="Changed"/>).</summary>
    internal void OnPhoneChanged() => Changed?.Invoke();

    /// <summary>
    /// Disconnects every viewer and stops listening, giving up after <see cref="StopTimeout"/>: a
    /// viewer that is still connected but has stopped reading (a suspended browser) can hold a
    /// close up indefinitely. What is left behind runs on background threads, which end with the process.
    /// </summary>
    public void Dispose()
    {
        if (Settings.People is { } people)
        {
            people.Changed -= OnPeopleChanged;
        }

        var stopping = new Thread(Stop) { IsBackground = true, Name = "server-stop" };
        stopping.Start();
        if (!stopping.Join(StopTimeout))
        {
            AppLog.Warn($"Not every viewer disconnected within {StopTimeout.TotalSeconds:0} s; carrying on without waiting for them.");
        }

        void Stop()
        {
            // No more calls: those in progress end with their viewers, just below.
            _sip?.Dispose();

            foreach (ViewerConnection connection in _connections.Keys)
            {
                connection.Close("capture stopped");
            }

            if (_server is { } server)
            {
                try
                {
                    // Requests still in progress when the time is up are dropped.
                    using var patience = new CancellationTokenSource(ServerStopTimeout);
                    server.StopAsync(patience.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    AppLog.Debug($"Stopping the web server: {ex.Message}");
                }

                DisposeQuietly(server);
            }
        }
    }

    private static void DisposeQuietly(WebApplication server)
    {
        try
        {
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Disposing of the web server: {ex.Message}");
        }
    }

    /// <summary>
    /// Why a client that passed the origin check may not connect, for it and for the log; null if
    /// it may. The count is checked without a lock: two clients arriving together can take it one
    /// or two over the limit, which does no harm.
    /// </summary>
    internal string? Admit(string? token) => Admit(token, ViewerAccess.IdentityOf(token, Settings));

    /// <summary><see cref="Admit(string?)"/>, for a client already known: by its token, or as the SIP server vouched for it.</summary>
    internal string? Admit(string? token, ClientIdentity who)
    {
        if (who.Rights == ViewerRights.None)
        {
            return token is null
                ? "This capture client needs a token. Open the address it shows at startup, which ends in ?token=..."
                : "The token in the address is not this capture client's. Open the address it shows at startup.";
        }

        return ClientCount >= MaxClients
            ? $"The capture client already has {MaxClients} clients connected, the most it takes. Close a viewer window and try again."
            : null;
    }

    /// <summary>
    /// A client that has just connected (and passed the origin check): refused, told why and
    /// disconnected if <see cref="Admit(string?)"/> says so; otherwise it becomes a viewer, which gets the
    /// state, and a WebRTC offer if streaming in H.264 mode. One that gave the view-only token, or
    /// the token of a person whose role is view, may only watch (<see cref="ViewerConnection.MayControl"/>).
    /// Null if it was refused or could not be set up.
    /// </summary>
    /// <param name="socket">The client's connection.</param>
    /// <param name="withoutToken">Who the client is if it gave no token: a caller the SIP server vouched for (--sip-trust); null when a token is needed.</param>
    internal ViewerConnection? Open(IViewerSocket socket, ClientIdentity? withoutToken = null)
    {
        string? token = socket.QueryValue("token");
        ClientIdentity who;
        string? refusal;
        ViewerConnection? connection = null;

        // Known by the people list in force and registered in one step, so that a change to the
        // people file (OnPeopleChanged) comes either before, and the client is known by the new
        // list, or after, and it sees the client.
        lock (_peopleLock)
        {
            who = token is null && withoutToken is not null ? withoutToken : ViewerAccess.IdentityOf(token, Settings);
            refusal = Admit(token, who);
            if (refusal is null)
            {
                long id = Interlocked.Increment(ref _joined);
                connection = new ViewerConnection(this, socket, who);
                connection.Feed = TalkBack.Join(id, () => connection.WatcherName);
                _connections[connection] = id;
            }
        }

        if (connection is null)
        {
            // Said before closing, so that the viewer can show why and stop trying.
            AppLog.Warn($"Refused client {socket.RemoteEndPoint}: {refusal}");
            socket.SendText(ViewerProtocol.Error(refusal!, code: ErrorCodes.Refused));
            socket.Disconnect();
            return null;
        }

        AppLog.Info(who.Name is { } name
            ? $"{name} connected from {connection.Address} ({who.Role.ToString().ToLowerInvariant()}). Clients: {_connections.Count}"
            : $"Client {connection.Name} connected{(who == ClientIdentity.ViewOnlyToken ? " with the view-only token" : who == ClientIdentity.SipServer ? " through the SIP server, without a token (it may watch)" : string.Empty)}. Clients: {_connections.Count}");

        try
        {
            connection.SendState(new StateMessages(Control.GetState()).For(connection));
            connection.Reconcile();
        }
        catch (Exception ex)
        {
            // Left registered, it would count as a viewer for ever and keep the screens captured.
            AppLog.Error($"Could not set up client {connection.Name}: {ex.Message}");
            connection.Close("it could not be set up");
            return null;
        }

        Changed?.Invoke();
        return connection;
    }

    /// <summary>
    /// The people file changed: each client connected with a person's token is let go if that
    /// person is no longer in it, or now has a role that does less; otherwise it is known by its
    /// name and role in the new list. (A client let go for a lower role that connects again gets in
    /// with that role.) Clients with the shared tokens are left alone.
    /// <para>
    /// It goes by the list in force when it runs, not the one it is handed: two changes close
    /// together can be handed over in either order, and the last word has to be the file's. And
    /// it runs in step with <see cref="Open"/>, so that no client slips in under the list before.
    /// </para>
    /// </summary>
    private void OnPeopleChanged(PeopleList before, PeopleList after)
    {
        var leaving = new List<(ViewerConnection Connection, string Why)>();
        lock (_peopleLock)
        {
            PeopleList current = Settings.People?.Current ?? after;
            foreach (ViewerConnection connection in _connections.Keys)
            {
                if (connection.Identity.Person is not { } person)
                {
                    continue;
                }

                Person? now = current.FindByHash(person.TokenSha256);
                if (now is null)
                {
                    leaving.Add((connection, "no longer in the people file"));
                }
                else if (now.Role < person.Role)
                {
                    leaving.Add((connection, "their role in the people file is now view; they may connect again to watch"));
                }
                else if (now != person)
                {
                    connection.Identity = ClientIdentity.Of(now);
                }
            }
        }

        foreach ((ViewerConnection connection, string why) in leaving)
        {
            connection.Close(why);
        }

        Changed?.Invoke();
    }

    /// <summary>Forgets a connection that has closed, and raises <see cref="Changed"/> if it was still known.</summary>
    internal void Remove(ViewerConnection connection)
    {
        if (_connections.TryRemove(connection, out _))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>For a connection: something about what it receives has changed.</summary>
    internal void NotifyChanged() => Changed?.Invoke();

    /// <summary>
    /// A WebRTC session for a viewer, with a track for each of the current streams in
    /// <paramref name="codec"/>; without congestion control for a viewer on this PC (<see cref="CongestionSettings.For"/>).
    /// A viewer that talks back sends its microphone, its camera or both on it, to <paramref name="feed"/>.
    /// </summary>
    internal WebRtcPeer CreatePeer(int session, string viewer, Action<string> signal, bool viewerOnThisPc = false, WebRtcVideoCodec codec = WebRtcVideoCodec.H264, TalkBackRequest talkBack = default, CallerFeed? feed = null)
    {
        // profile-level-id: the profile, with level 3.1. That level is lower than large streams
        // need, but browsers decode what they are sent whatever level was declared (the end-to-end
        // test plays a 4096x1316 desktop stream in Edge).
        string profile = Settings.Profile switch
        {
            H264Profile.High => "64001f",
            H264Profile.Main => "4d001f",
            _ => "42e01f",
        };

        return new WebRtcPeer(
            session,
            _sources,
            HasAudio,
            IceConfiguration(),
            $"level-asymmetry-allowed=1;packetization-mode=1;profile-level-id={profile}",
            viewer,
            signal,
            RequestKeyFrame,
            (Settings.Congestion ?? CongestionSettings.Default).For(viewerOnThisPc),
            codec,
            talkBack,
            feed);
    }

    /// <summary>
    /// Asks a stream for a key frame of one of its encodings, for a viewer or a phone that has to
    /// start decoding afresh: no more often than <see cref="ViewerKeyFrames"/> allows, however many
    /// ask, since each costs the recording's encoder (or the live or VP8 one) a large frame.
    /// </summary>
    internal void RequestKeyFrame(string sourceId, VideoEncoding encoding)
    {
        if (!_viewerKeyFrames.Allow(sourceId, encoding))
        {
            return;
        }

        switch (encoding)
        {
            case VideoEncoding.Reduced:
                Find(sourceId)?.RequestLiveKeyFrame();
                break;
            case VideoEncoding.Vp8:
                Find(sourceId)?.RequestVp8KeyFrame();
                break;
            default:
                Find(sourceId)?.RequestKeyFrame();
                break;
        }
    }

    /// <summary>A phone's call through the SIP server was answered: it is a client now.</summary>
    internal void AddPhone(SipPhoneCall phone)
    {
        long id = Interlocked.Increment(ref _joined);
        phone.Feed = TalkBack.Join(id, () => phone.WatcherName);
        _phones[phone] = id;
        Changed?.Invoke();
    }

    /// <summary>A phone's call ended; false if it was not a client (never answered, or removed already).</summary>
    internal bool RemovePhone(SipPhoneCall phone)
    {
        if (!_phones.TryRemove(phone, out _))
        {
            return false;
        }

        phone.Feed?.Dispose();
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// How a WebRTC connection of this server finds its way to the other side: a viewer's media
    /// sessions (<see cref="CreatePeer"/>), and the connection a viewer calling through the SIP
    /// server talks over (<see cref="SipEndpoint"/>).
    /// </summary>
    internal RTCConfiguration IceConfiguration()
    {
        var configuration = new RTCConfiguration
        {
            X_UseRtpFeedbackProfile = true,

            // Offer this PC's addresses on every network adapter, not only the one with the route
            // to the Internet, so that a viewer on another network of this PC, or on a network
            // with no route out, can connect. A viewer may watch the screens, so the addresses it
            // learns tell it nothing it should not know.
            X_ICEIncludeAllInterfaceAddresses = true,
        };

        // --bind naming one adapter's address: the media goes through that adapter too.
        if (ServerAddresses.MediaBindAddress(Settings.BindAddress) is { } bind)
        {
            configuration.X_BindAddress = bind;
        }

        if (Settings.StunServer is { } stun)
        {
            configuration.iceServers = [new RTCIceServer { urls = stun }];
        }

        return configuration;
    }

    private EncodedStream? Find(string sourceId) => Array.Find(_sources, source => source.Id == sourceId);

    /// <param name="from">Only change from this state (null: from any).</param>
    /// <param name="refusalWhenStopped">If set, streaming being stopped is a mistake: this is thrown. Checked under the lock, so a concurrent stop cannot slip in between.</param>
    private void SetState(StreamingState state, StreamingState? from, string? refusalWhenStopped = null)
    {
        lock (_stateLock)
        {
            if (refusalWhenStopped is not null && _state == StreamingState.Stopped)
            {
                throw new RefusedException(refusalWhenStopped);
            }

            if (_state == state || (from is not null && _state != from))
            {
                return;
            }

            _state = state;
        }

        Reconcile();
        if (state == StreamingState.Streaming)
        {
            // Viewers that sat through a pause need fresh key frames to start decoding again.
            foreach (ViewerConnection connection in _connections.Keys)
            {
                connection.WaitForKeyFrames();
            }

            foreach (EncodedStream source in _sources)
            {
                source.RequestKeyFrame();
                source.RequestVp8KeyFrame();
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Brings every viewer's WebRTC session in line with the state; one viewer's failure does not stop the others.</summary>
    private void Reconcile()
    {
        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.TryReconcile();
        }
    }

    private bool CheckOrigin(string? origin, string? host)
    {
        bool allowed = ViewerAccess.IsOriginAllowed(origin, host, Settings.AllowedOrigins, secure: Settings.Secure);
        if (!allowed)
        {
            AppLog.Warn($"Rejected a client from origin {origin}. Pass --allow-origin {origin} to allow it.");
        }

        return allowed;
    }

    /// <summary>
    /// The state as each viewer is sent it: saying who the viewer is (its name and role), and, for
    /// one that may only watch, that it may not control the capture; each such form serialized
    /// once, when first wanted. A viewer with a WebRTC session under congestion control is also
    /// told how each of its streams reaches it, and gets a form of its own.
    /// </summary>
    private sealed class StateMessages(StateMessage state)
    {
        private readonly Dictionary<(string? Name, PersonRole Role), string> _forms = [];

        /// <summary>The state message to send this connection.</summary>
        public string For(ViewerConnection connection)
        {
            ClientIdentity who = connection.Identity;
            StateMessage Form() => state with
            {
                RemoteControl = state.RemoteControl && who.Rights == ViewerRights.Control,
                You = new YouInfo(who.Name, who.Role),
            };

            // A viewer that gets VP8 is told of each stream whose VP8 encoder failed: it gets no
            // pictures of it. Others are not: theirs are fine.
            if (connection.Mode == VideoMode.Vp8 && state.Sources.Any(source => source.Vp8Failed))
            {
                StateMessage own = Form() with { Sources = [.. state.Sources.Select(Vp8Problem)] };
                return ViewerProtocol.Serialize(connection.DescribeWebRtc() is { } its ? own with { WebRtc = its } : own);
            }

            if (connection.DescribeWebRtc() is { } webRtc)
            {
                return ViewerProtocol.Serialize(Form() with { WebRtc = webRtc });
            }

            if (!_forms.TryGetValue((who.Name, who.Role), out string? json))
            {
                json = ViewerProtocol.Serialize(Form());
                _forms[(who.Name, who.Role)] = json;
            }

            return json;
        }

        /// <summary>The stream as a viewer that gets VP8 sees it: with a problem when its VP8 encoder failed.</summary>
        internal static SourceInfo Vp8Problem(SourceInfo source) =>
            source.Vp8Failed ? source with { Problem = source.Problem ?? Vp8FailedProblem } : source;
    }

    /// <summary>What a viewer that gets VP8 is told of a stream whose VP8 encoder failed.</summary>
    internal const string Vp8FailedProblem = "its VP8 encoder failed, so it cannot be sent as VP8; choose H.264 or JPEG to watch it";
}
