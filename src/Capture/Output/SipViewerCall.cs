using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// One viewer page's call through the SIP server (<see cref="SipEndpoint"/>): a WebRTC connection
/// with one data channel, over which the page is a viewer like any other
/// (<see cref="DataChannelViewerSocket"/>). The call ends when either side hangs up, the channel
/// or the connection closes, or the viewer is let go; each of those ends the others.
/// </summary>
internal sealed class SipViewerCall : ISipCall
{
    /// <summary>The label of the data channel a viewer page opens.</summary>
    internal const string ChannelLabel = "viewer";

    /// <summary>How long an answered call may take to open its channel before it is hung up.</summary>
    internal static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long an answer waits for the STUN server (--stun) to say what this PC's address on the
    /// internet is: the page cannot be told it later, as SIP has no way to.
    /// </summary>
    internal static readonly TimeSpan StunPatience = TimeSpan.FromSeconds(3);

    /// <summary>The largest message a peer takes when its SDP does not say (RFC 8841).</summary>
    private const int DefaultMaxMessageSize = 65536;

    private readonly SipEndpoint _endpoint;
    private readonly StreamServer _server;
    private readonly SIPRequest _invite;
    private readonly string? _token;
    private readonly ClientIdentity? _withoutToken;
    private readonly IReadOnlyDictionary<string, string> _query;
    private readonly string _caller;
    private readonly string _viewerName;
    private readonly SIPUserAgent _agent;
    private readonly RTCPeerConnection _connection;
    private readonly int _maxMessageSize;
    private ViewerConnection? _viewer;
    private int _ended;

    /// <param name="endpoint">The endpoint the call came to, which is told when it ends.</param>
    /// <param name="server">The server whose viewer the caller becomes.</param>
    /// <param name="transport">The SIP transport the call came on.</param>
    /// <param name="invite">The INVITE, with the page's offer.</param>
    /// <param name="token">The token the caller gave (<see cref="SipEndpoint.TokenHeader"/>).</param>
    /// <param name="query">What else it gave (<see cref="SipEndpoint.QueryHeader"/>): a query string, or null.</param>
    /// <param name="caller">Who called, by SIP address, for the log.</param>
    /// <param name="withoutToken">Who the caller is when it gave no token: the SIP server vouched for it (--sip-trust); null when a token is needed.</param>
    /// <param name="viewer">Who is watching, for the person at this PC: the name the SIP server gave, or the caller's SIP user (<see cref="ViewerNames.ForCall"/>).</param>
    public SipViewerCall(SipEndpoint endpoint, StreamServer server, SIPTransport transport, SIPRequest invite, string? token, string? query, string caller, ClientIdentity? withoutToken = null, string viewer = ViewerNames.Someone)
    {
        _endpoint = endpoint;
        _server = server;
        _invite = invite;
        _token = token;
        _withoutToken = withoutToken;
        _query = ParseQuery(query);
        _caller = caller;
        _viewerName = viewer;
        _maxMessageSize = MaxMessageSize(invite.Body);
        _agent = new SIPUserAgent(transport, null);
        _connection = new RTCPeerConnection(server.IceConfiguration());
        _connection.ondatachannel += OnChannel;
        _connection.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
            {
                End($"its connection {state}");
            }
        };
        _agent.OnCallHungup += _ => End("it hung up");
    }

    /// <summary>The viewer the caller became, once its channel opened: for tests.</summary>
    internal ViewerConnection? Viewer => _viewer;

    /// <summary>Answers with the capture client's side of the connection; hangs up if the channel does not open in time.</summary>
    public async Task AnswerAsync()
    {
        SIPServerUserAgent incoming = _agent.AcceptCall(_invite);
        bool answered;
        try
        {
            await WaitForAddressesAsync();
            answered = await _agent.Answer(incoming, _connection);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not answer the SIP call from {_caller}: {ex.Message}");
            answered = false;
        }

        if (!answered)
        {
            End("it could not be answered");
            return;
        }

        // Looked for in the answer itself, as the wait for it can end in more than one way: the
        // server answered, refused, or was given up, by the library or here.
        if (_server.Settings.StunServer is not null && !HasInternetAddress(_connection.localDescription))
        {
            AppLog.Warn($"The STUN server (--stun) did not say what this PC's address on the internet is: {_caller}, calling through the SIP server, may not reach this PC from another network.");
        }

        AppLog.Debug($"Answered the SIP call from {_caller}; waiting for its data channel.");
        _ = Task.Delay(OpenTimeout).ContinueWith(_ =>
        {
            if (Volatile.Read(ref _viewer) is null)
            {
                End($"its data channel did not open within {OpenTimeout.TotalSeconds:0} s");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Whether a description names an address a STUN server saw (a server reflexive candidate).</summary>
    private static bool HasInternetAddress(RTCSessionDescription? description) =>
        description?.sdp?.ToString().Contains(" typ srflx", StringComparison.Ordinal) == true;

    /// <summary>
    /// Waits until this PC's addresses are known, so that the answer has them all: at once without a
    /// STUN server, and with one until it answered or SIPSorcery gave it up (after 25 requests, 1.25 s
    /// or more), or for <see cref="StunPatience"/>. A page on
    /// another network needs the one the STUN server sees, above all if it comes through a relay
    /// (TURN), which lets in only the addresses the page names to it.
    /// </summary>
    private async Task WaitForAddressesAsync()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnGathering(RTCIceGatheringState state)
        {
            if (state == RTCIceGatheringState.complete)
            {
                complete.TrySetResult();
            }
        }

        _connection.onicegatheringstatechange += OnGathering;
        try
        {
            OnGathering(_connection.iceGatheringState); // complete already
            await complete.Task.WaitAsync(StunPatience);
        }
        catch (TimeoutException)
        {
            // The answer goes without it; AnswerAsync says so.
        }
        finally
        {
            _connection.onicegatheringstatechange -= OnGathering;
        }
    }

    /// <summary>
    /// Ends the call, once: lets the viewer go, hangs up (unless the caller did) and closes the
    /// connection. Threads: any.
    /// </summary>
    public void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        _endpoint.Remove(this);
        if (Volatile.Read(ref _viewer) is { } viewer)
        {
            viewer.Close(reason == "it hung up" ? "client disconnected" : reason);
        }
        else
        {
            AppLog.Info($"SIP call from {_caller} ended ({reason}).");
        }

        try
        {
            if (_agent.IsCallActive)
            {
                _agent.Hangup();
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Hanging up the SIP call from {_caller}: {ex.Message}");
        }

        try
        {
            _connection.close();
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Closing the connection of the SIP call from {_caller}: {ex.Message}");
        }
    }

    private void OnChannel(RTCDataChannel channel)
    {
        if (channel.label != ChannelLabel || Volatile.Read(ref _viewer) is not null || Volatile.Read(ref _ended) == 1)
        {
            channel.close();
            return;
        }

        var socket = new DataChannelViewerSocket(this, channel, _token, _query, RemoteAddress(), _maxMessageSize) { CallerName = _viewerName };
        channel.onclose += () => End("its data channel closed");
        ViewerConnection? viewer = _server.Open(socket, _withoutToken);
        if (viewer is null)
        {
            End("it was refused");
            return;
        }

        Volatile.Write(ref _viewer, viewer);
        channel.onmessage += (_, protocol, data) =>
        {
            // Binary messages mean nothing from a viewer, as on a WebSocket.
            if (protocol is DataChannelPayloadProtocols.WebRTC_String or DataChannelPayloadProtocols.WebRTC_String_Empty)
            {
                viewer.HandleMessage(Encoding.UTF8.GetString(data));
            }
        };

        if (Volatile.Read(ref _ended) == 1)
        {
            viewer.Close("client disconnected");
        }
    }

    /// <summary>Where the page's side of the connection is, as ICE settled on it; the caller's SIP address if it cannot be told.</summary>
    private (string Text, IPAddress? Address) RemoteAddress()
    {
        try
        {
            if (_connection.GetRtpChannel()?.NominatedEntry?.RemoteCandidate is { } candidate)
            {
                string address = candidate.address;
                return ($"{(address.Contains(':') ? $"[{address}]" : address)}:{candidate.port} via SIP", IPAddress.TryParse(address, out IPAddress? ip) ? ip : null);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"The address of the SIP caller {_caller}: {ex.Message}");
        }

        return (_caller, null);
    }

    /// <summary>The query string of <see cref="SipEndpoint.QueryHeader"/>, by name; the last value of a name repeated.</summary>
    internal static IReadOnlyDictionary<string, string> ParseQuery(string? query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach ((string name, Microsoft.Extensions.Primitives.StringValues value) in QueryHelpers.ParseQuery(query.Trim()))
            {
                if (value.Count > 0 && value[^1] is { } last)
                {
                    values[name] = last;
                }
            }
        }

        return values;
    }

    /// <summary>The largest message the page takes, as its offer says (a=max-message-size); 0 for no limit.</summary>
    internal static int MaxMessageSize(string? sdp)
    {
        const string Attribute = "a=max-message-size:";
        foreach (string line in (sdp ?? string.Empty).Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith(Attribute, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(trimmed.AsSpan(Attribute.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                return size > int.MaxValue ? int.MaxValue : (int)size;
            }
        }

        return DefaultMaxMessageSize;
    }

    /// <summary>Whether an address is this PC's own: loopback, or one of its network adapters'.</summary>
    internal static bool IsThisPc(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Any(unicast => unicast.Address.Equals(address));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The data channel of a viewer page's SIP call, as its viewer connection sees a WebSocket:
    /// the token and the query come from the INVITE's headers, and closing it ends the call.
    /// </summary>
    private sealed class DataChannelViewerSocket : IViewerSocket
    {
        private readonly SipViewerCall _call;
        private readonly RTCDataChannel _channel;
        private readonly string? _token;
        private readonly IReadOnlyDictionary<string, string> _query;
        private readonly int _maxMessageSize;
        private int _toldTooLarge;

        public DataChannelViewerSocket(SipViewerCall call, RTCDataChannel channel, string? token, IReadOnlyDictionary<string, string> query, (string Text, IPAddress? Address) remote, int maxMessageSize)
        {
            _call = call;
            _channel = channel;
            _token = token;
            _query = query;
            _maxMessageSize = maxMessageSize;
            RemoteEndPoint = remote.Text;
            FromThisPc = IsThisPc(remote.Address);
        }

        public string RemoteEndPoint { get; }

        public bool FromThisPc { get; }

        public string? CallerName { get; init; }

        /// <summary>The token from its header (never from the query, which a WebSocket's address would hold it in); anything else from the query.</summary>
        public string? QueryValue(string name) =>
            name == "token" ? _token : _query.TryGetValue(name, out string? value) ? value : null;

        public bool SendText(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (TooLarge(bytes.Length))
            {
                return false; // a message the page cannot take: the connection cannot go on without it
            }

            return Send(() => _channel.send(text));
        }

        /// <summary>A picture or sound the page cannot take (larger than its max-message-size) is left out; the next may fit.</summary>
        public bool SendBytes(byte[] data) => TooLarge(data.Length) || Send(() => _channel.send(data));

        public void Disconnect(bool withoutWaiting = false) => _call.End("let go by the capture client");

        private bool TooLarge(int length)
        {
            if (_maxMessageSize <= 0 || length <= _maxMessageSize)
            {
                return false;
            }

            if (Interlocked.Exchange(ref _toldTooLarge, 1) == 0)
            {
                AppLog.Warn($"A message of {length / 1024} KB is more than the viewer page calling from {RemoteEndPoint} takes ({_maxMessageSize / 1024} KB); such messages are left out.");
            }

            return true;
        }

        private bool Send(Action send)
        {
            if (_channel.readyState != RTCDataChannelState.open)
            {
                return false;
            }

            try
            {
                send();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Debug($"Sending to the viewer page calling from {RemoteEndPoint} failed: {ex.Message}");
                return false;
            }
        }
    }
}
