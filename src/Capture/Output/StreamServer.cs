using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Capture.Audio;
using Capture.Video;
using SIPSorcery.Media;
using SIPSorcery.Net;
using WebSocketSharp.Server;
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
/// <param name="Token">The secret a client has to give (?token=) to connect; null lets in any client that passes the origin check.</param>
internal sealed record StreamSettings(IPAddress BindAddress, int Port, IReadOnlyList<string> AllowedOrigins, string? StunServer, H264Profile Profile, bool RemoteControl, string? Token = null);

/// <summary>
/// The network side of the capture client: a WebSocket server that each viewer connects to (one
/// <see cref="ViewerConnection"/> each), the streaming state, and the video mode. The messages are
/// defined in <see cref="ViewerProtocol"/>.
/// <para>
/// Media reaches viewers in one of two ways. In H.264 mode each viewer gets a WebRTC session
/// (<see cref="WebRtcPeer"/>) with a track per stream; only the streams it selected are sent. In
/// JPEG mode nothing but the WebSocket is used: binary messages hold either a JPEG picture of one
/// stream or a block of 8 kHz PCM (<see cref="StreamFormat"/>).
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

    private readonly ConcurrentDictionary<ViewerConnection, byte> _connections = new();
    private readonly object _stateLock = new();
    private readonly StreamDownsampler _downsampler = new(); // on the mixer's thread only (SendAudio)
    private HttpServer? _server;
    private StreamingState _state;
    private VideoMode _mode;
    private volatile EncodedStream[] _sources = [];

    public StreamServer(StreamSettings settings, IRemoteControl control, StreamingState initialState, VideoMode initialMode, bool hasAudio)
    {
        Settings = settings;
        Control = control;
        HasAudio = hasAudio;
        _state = initialState;
        _mode = initialMode;
    }

    /// <summary>Raised when the streaming state, the video mode, the streams on offer, the set of viewers or what they watch changes.</summary>
    public event Action? Changed;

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

    public int ClientCount => _connections.Count;

    /// <summary>Viewers being sent media right now.</summary>
    public int ViewerCount => _connections.Keys.Count(connection => connection.ReceivesAnything);

    public bool WantsAudio => HasAudio && _connections.Keys.Any(connection => connection.ReceivesAudio);

    internal StreamSettings Settings { get; }

    internal IRemoteControl Control { get; }

    internal bool HasAudio { get; }

    /// <summary>The video streams on offer.</summary>
    internal IReadOnlyList<EncodedStream> Sources => _sources;

    /// <summary>Viewers receiving the given stream.</summary>
    public int ViewersOf(string sourceId) => _connections.Keys.Count(connection => connection.Receives(sourceId));

    // Each viewer gets its video in its own mode (ViewerConnection.Mode): the capture client's
    // mode, unless the viewer chose another. So a stream may be wanted as H.264 and as JPEG at once.

    public bool WantsH264(string sourceId) => _connections.Keys.Any(connection => connection.Mode == VideoMode.H264 && connection.Receives(sourceId));

    public bool WantsJpeg(string sourceId) => _connections.Keys.Any(connection => connection.Mode == VideoMode.Jpeg && connection.Receives(sourceId));

    public void Start()
    {
        SipSorceryLogging.Install();

        // One port for both: the viewer page over HTTP, and the WebSocket it connects back to.
        _server = new HttpServer(Settings.BindAddress, Settings.Port);

        // The server otherwise prints its own diagnostics (port probes, malformed requests) straight to the console.
        _server.Log.Output = (data, _) => AppLog.Debug($"[signaling] {data.Message}");

        _server.OnGet += (_, request) =>
        {
            try
            {
                if (RecordingDownloads.Handles(request.Request.Url.AbsolutePath))
                {
                    RecordingDownloads.Serve(request, this);
                }
                else if (HealthEndpoint.Handles(request.Request.Url.AbsolutePath))
                {
                    HealthEndpoint.Serve(request, this);
                }
                else
                {
                    ViewerPage.Serve(request);
                }
            }
            catch (Exception ex)
            {
                AppLog.Debug($"Serving {request.Request.Url} failed: {ex.Message}");
            }
        };

        // Control requests from programs (ControlEndpoint), and a browser's preflight before one.
        _server.OnPost += (_, request) => Answer(request, ControlEndpoint.Serve);
        _server.OnOptions += (_, request) => Answer(request, ControlEndpoint.Preflight);

        _server.AddWebSocketService<ViewerSocket>("/", socket =>
        {
            socket.Server = this;

            // Runs during the handshake, when the socket already has the request's headers.
            socket.OriginValidator = origin => CheckOrigin(origin, socket.Context.Headers["Host"]);
        });

        try
        {
            _server.Start();
        }
        catch (Exception ex)
        {
            // WebSocketSharp says only that its listener failed; the socket's error says why.
            string reason = ex.InnerException?.Message ?? ex.Message;
            throw new ListenFailedException(
                $"Port {Settings.Port} on {Settings.BindAddress} is in use or not allowed ({reason}). Is another capture client running? Choose another --port, or stop it with capture --stop --port {Settings.Port}.",
                ex);
        }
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

        Changed?.Invoke();
    }

    public void StartStreaming() => SetState(StreamingState.Streaming, from: null);

    public void StopStreaming() => SetState(StreamingState.Stopped, from: null);

    public void PauseStreaming() =>
        SetState(StreamingState.Paused, from: null, refusalWhenStopped: "Streaming is stopped, so there is nothing to pause.");

    public void ResumeStreaming() =>
        SetState(StreamingState.Streaming, from: StreamingState.Paused, refusalWhenStopped: "Streaming is stopped. Start it instead of resuming.");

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

    public void SendVideo(string sourceId, EncodedVideoFrame frame)
    {
        if (State != StreamingState.Streaming)
        {
            return;
        }

        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.SendVideo(sourceId, frame);
        }
    }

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

    public void SendAudio(AudioFrame frame)
    {
        if (State != StreamingState.Streaming || _connections.IsEmpty)
        {
            return;
        }

        // Viewers get the mix at 8 kHz: PCM over the WebSocket for those in JPEG mode, G.711 over
        // WebRTC for the others; each made once, if anyone wants it.
        short[] samples = _downsampler.Process(frame);
        byte[]? pcm = null;
        byte[]? muLaw = null;
        foreach (ViewerConnection connection in _connections.Keys)
        {
            if (connection.Mode == VideoMode.Jpeg)
            {
                pcm ??= ViewerProtocol.MediaMessage(ViewerProtocol.AudioMessage, 0, frame.Timestamp, MemoryMarshal.AsBytes(samples.AsSpan()));
                connection.QueueAudio(pcm);
            }
            else
            {
                muLaw ??= MuLaw(samples);
                connection.SendAudio(muLaw, frame.Timestamp);
            }
        }
    }

    private static byte[] MuLaw(short[] samples)
    {
        byte[] muLaw = new byte[samples.Length];
        for (int i = 0; i < muLaw.Length; i++)
        {
            muLaw[i] = MuLawEncoder.LinearToMuLawSample(samples[i]);
        }

        return muLaw;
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

        string json = ViewerProtocol.Serialize(Control.GetState());
        foreach (ViewerConnection connection in _connections.Keys)
        {
            connection.SendState(json);
        }
    }

    /// <summary>How long a viewer may take to take one message before it is let go (<see cref="ViewerConnection.CloseIfStuck"/>).</summary>
    internal TimeSpan StuckSendLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Disconnects every viewer and stops listening, giving up after <see cref="StopTimeout"/>: a
    /// viewer that is still connected but has stopped reading (a suspended browser) can hold a
    /// close up indefinitely. What is left behind runs on background threads, which end with the process.
    /// </summary>
    public void Dispose()
    {
        var stopping = new Thread(Stop) { IsBackground = true, Name = "server-stop" };
        stopping.Start();
        if (!stopping.Join(StopTimeout))
        {
            AppLog.Warn($"Not every viewer disconnected within {StopTimeout.TotalSeconds:0} s; carrying on without waiting for them.");
        }

        void Stop()
        {
            foreach (ViewerConnection connection in _connections.Keys)
            {
                connection.Close("capture stopped");
            }

            try
            {
                _server?.Stop();
            }
            catch (Exception ex)
            {
                AppLog.Debug($"Stopping the signaling server: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// A WebSocket is not covered by the browser's same-origin policy: any web page can open one to
    /// this port. Checking the Origin header keeps arbitrary sites from watching or controlling
    /// the capture. Clients that send no Origin (anything that is not a browser) are not restricted by this.
    /// <para>
    /// Allowed: the page this capture client serves itself, and any origin given with
    /// --allow-origin. The page is recognised by its origin being this server's address as the
    /// browser reached it (the Host header). That counts only when the browser reached it by an
    /// IP address, by localhost or by this PC's name: under any other name the page could be a
    /// web site whose name was pointed at this PC to get past the check (DNS rebinding).
    /// </para>
    /// </summary>
    /// <param name="host">The request's Host header: how the browser reached this server.</param>
    /// <param name="thisPc">This PC's names; <see cref="ThisPcNames"/> unless a test says otherwise.</param>
    internal static bool IsOriginAllowed(string? origin, string? host, IReadOnlyList<string> allowedOrigins, IReadOnlySet<string>? thisPc = null) =>
        string.IsNullOrEmpty(origin)
        || allowedOrigins.Contains("*")
        || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
        || (host is { Length: > 0 }
            && origin.Equals($"http://{host}", StringComparison.OrdinalIgnoreCase)
            && IsTrustedHostName(HostName(host), thisPc ?? ThisPcNames));

    /// <summary>Whether a Host header names this server by an IP address, localhost or this PC's name, which no other site can take over (see <see cref="IsOriginAllowed"/>).</summary>
    internal static bool IsTrustedHost(string? host, IReadOnlySet<string>? thisPc = null) =>
        host is { Length: > 0 } && IsTrustedHostName(HostName(host), thisPc ?? ThisPcNames);

    /// <summary>This PC's own names: its computer name, and its full DNS name when it has one.</summary>
    internal static IReadOnlySet<string> ThisPcNames { get; } = FindThisPcNames();

    /// <summary>"192.168.1.20:8081" -> "192.168.1.20"; "[::1]:8081" -> "[::1]"; "localhost" -> "localhost".</summary>
    private static string HostName(string host)
    {
        if (host.StartsWith('['))
        {
            int close = host.IndexOf(']');
            return close < 0 ? host : host[..(close + 1)];
        }

        int colon = host.IndexOf(':');
        return colon < 0 ? host : host[..colon];
    }

    private static bool IsTrustedHostName(string name, IReadOnlySet<string> thisPc) =>
        IPAddress.TryParse(name.Trim('[', ']'), out _)
        || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || thisPc.Contains(name);

    private static HashSet<string> FindThisPcNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Environment.MachineName };
        try
        {
            IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
            names.Add(properties.HostName);
            if (properties.DomainName is { Length: > 0 } domain)
            {
                names.Add($"{properties.HostName}.{domain}");
            }
        }
        catch (NetworkInformationException)
        {
            // The computer name is still right.
        }

        return names;
    }

    /// <summary>Whether a client gave the token; compared in constant time, so that timing gives nothing away.</summary>
    internal static bool TokenMatches(string? given, string expected) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    /// <summary>A token for viewers when none was set: 128 random bits, in characters that need no escaping in a URL.</summary>
    internal static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Why a client that passed the origin check may not connect, for it and for the log; null if
    /// it may. The count is checked without a lock: two clients arriving together can take it one
    /// or two over the limit, which does no harm.
    /// </summary>
    internal string? Admit(string? token)
    {
        if (Settings.Token is { } expected && !TokenMatches(token, expected))
        {
            return token is null
                ? "This capture client needs a token. Open the address it shows at startup, which ends in ?token=..."
                : "The token in the address is not this capture client's. Open the address it shows at startup.";
        }

        return _connections.Count >= MaxClients
            ? $"The capture client already has {MaxClients} clients connected, the most it takes. Close a viewer window and try again."
            : null;
    }

    /// <summary>
    /// A client that has just connected (and passed the origin check): refused, told why and
    /// disconnected if <see cref="Admit"/> says so; otherwise it becomes a viewer, which gets the
    /// state, and a WebRTC offer if streaming in H.264 mode. Null if it was refused or could not be set up.
    /// </summary>
    internal ViewerConnection? Open(IViewerSocket socket)
    {
        if (Admit(socket.QueryValue("token")) is { } refusal)
        {
            // Said before closing, so that the viewer can show why and stop trying.
            AppLog.Warn($"Refused client {socket.RemoteEndPoint}: {refusal}");
            socket.SendText(ViewerProtocol.Error(refusal, code: ErrorCodes.Refused));
            socket.Disconnect();
            return null;
        }

        var connection = new ViewerConnection(this, socket);
        _connections[connection] = 0;
        AppLog.Info($"Client {connection.Name} connected. Clients: {_connections.Count}");

        try
        {
            connection.SendState(ViewerProtocol.Serialize(Control.GetState()));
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

    /// <summary>Answers a POST or OPTIONS request: for <see cref="ControlEndpoint.Path"/>, with <paramref name="serve"/>; anything else is not found.</summary>
    private void Answer(HttpRequestEventArgs request, Action<HttpRequestEventArgs, StreamServer> serve)
    {
        try
        {
            if (ControlEndpoint.Handles(request.Request.Url.AbsolutePath))
            {
                serve(request, this);
            }
            else
            {
                request.Response.StatusCode = 404;
                request.Response.Close();
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Serving {request.Request.HttpMethod} {request.Request.Url} failed: {ex.Message}");
        }
    }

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
    /// Where viewers can open the page of a server listening on <paramref name="listen"/> (its
    /// WebSocket is at the same address, ws:// in place of http://): that address, or for
    /// every address (0.0.0.0) this PC's own first, then each IPv4 address of each network adapter
    /// that is up, with the adapter's name.
    /// </summary>
    internal static IReadOnlyList<(string Url, string? Adapter)> ViewerAddresses(IPAddress listen, int port)
    {
        if (!listen.Equals(IPAddress.Any))
        {
            return [(PageUrl(listen, port), null)];
        }

        var found = new List<(string Url, string? Adapter)> { (PageUrl(IPAddress.Loopback, port), "this PC") };
        try
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation address in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                    {
                        found.Add((PageUrl(address.Address, port), adapter.Name));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // The adapters cannot be listed: this PC's own address is still right.
        }

        return found;
    }

    private static string PageUrl(IPAddress address, int port) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"http://[{address}]:{port}/" : $"http://{address}:{port}/";

    /// <summary>
    /// The address WebRTC media sockets are bound to for a listen address: that address when it
    /// names one adapter, otherwise none (all adapters). Loopback leaves them on all adapters as
    /// well: a browser on this PC may reach the media through any of its addresses.
    /// </summary>
    internal static IPAddress? MediaBindAddress(IPAddress listen) =>
        IPAddress.IsLoopback(listen) || listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.IPv6Any) ? null : listen;

    /// <summary>A WebRTC session for a viewer, with a track for each of the current streams.</summary>
    internal WebRtcPeer CreatePeer(int session, string viewer, Action<string> signal)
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
        if (MediaBindAddress(Settings.BindAddress) is { } bind)
        {
            configuration.X_BindAddress = bind;
        }

        if (Settings.StunServer is { } stun)
        {
            configuration.iceServers = [new RTCIceServer { urls = stun }];
        }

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
            configuration,
            $"level-asymmetry-allowed=1;packetization-mode=1;profile-level-id={profile}",
            viewer,
            signal,
            id => Find(id)?.RequestKeyFrame());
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
        bool allowed = IsOriginAllowed(origin, host, Settings.AllowedOrigins);
        if (!allowed)
        {
            AppLog.Warn($"Rejected a client from origin {origin}. Pass --allow-origin {origin} to allow it.");
        }

        return allowed;
    }
}
