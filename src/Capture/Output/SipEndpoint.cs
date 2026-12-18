using System.Collections.Concurrent;
using System.Net;
using Capture.Phone;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>A call to the capture client: a viewer page's (<see cref="SipViewerCall"/>) or a phone's (<see cref="SipPhoneCall"/>).</summary>
internal interface ISipCall
{
    /// <summary>Ends the call, once, whichever side or whatever ended it. Threads: any.</summary>
    void End(string reason);
}

/// <summary>
/// The capture client as a SIP user agent (--sip): it registers with a SIP server (such as
/// Kamailio) and answers the calls that reach it through it.
/// <para>
/// A viewer page calls with an offer of one WebRTC data channel and nothing else
/// (<see cref="SipViewerCall"/>). Once the channel is open the page talks over it exactly as it
/// would over the WebSocket of the capture client's own server: the state, its requests, and the
/// signaling of its media sessions, whose video and sound go directly between the two as they do
/// for any viewer. The server carries only the call's signaling, so a page served anywhere can
/// watch without reaching the capture client's web server.
/// </para>
/// <para>
/// A phone calls, through a PBX such as FreeSWITCH, with an offer of RTP sound
/// (<see cref="SipPhoneCall"/>): it hears the sound and, if it takes H.264, sees one stream.
/// </para>
/// <para>
/// The account's number is the capture client's phone too (<see cref="Line"/>). With a SIP server
/// trusted to decide who may call (--sip-trust), a call it passes on that is not to watch (no
/// <see cref="WatchHeader"/>, no token, and no data channel) rings at this PC instead, as a desk
/// phone would; and the phone places calls through the server.
/// </para>
/// <para>
/// The caller gives its token in a header (<see cref="TokenHeader"/>), and what it wants up front
/// in another (<see cref="QueryHeader"/>, the query string a WebSocket address would have). A call
/// the server would refuse a WebSocket for is refused before it is answered: 403 without a token
/// of this capture client's, 486 when it has as many clients as it takes.
/// </para>
/// <para>
/// Registration is over one TCP connection (unless the account says UDP), which the SIP server
/// sends calls back on, so neither NAT nor Docker in between stops them. It is renewed every
/// <see cref="RegistrationSeconds"/>, and retried while the server cannot be reached. An account
/// may say TLS instead, for a server on the internet: the connection is then made only to a server
/// whose certificate is trusted (<see cref="SipServerTrust"/>), and phones' calls have to be SRTP
/// (<see cref="SipMedia"/>).
/// </para>
/// </summary>
internal sealed class SipEndpoint : IDisposable
{
    /// <summary>The header a caller gives the token in: the same token as ?token= in a WebSocket's address.</summary>
    internal const string TokenHeader = "X-Capture-Token";

    /// <summary>The header with the rest of what a caller would put in a WebSocket's address: select=screen2&amp;audio=0&amp;video=vp8.</summary>
    internal const string QueryHeader = "X-Capture-Query";

    /// <summary>
    /// The header a SIP server trusted to name its callers (--sip-trust) names the viewer in, for
    /// the person at this PC: "Ada%20Admin", percent-encoded UTF-8 (<see cref="ViewerNames"/>).
    /// From anything else it is not believed.
    /// </summary>
    internal const string ViewerHeader = "X-Capture-Viewer";

    /// <summary>
    /// The header a trusted SIP server (--sip-trust) marks a call to watch with: "1". The server adds
    /// it to the calls of viewer pages that give a token, and to the *9 calls it bridges from phones,
    /// and strips it from anything a phone sends; a call from the server without it is a phone call,
    /// which rings (<see cref="PhoneLine"/>).
    /// </summary>
    internal const string WatchHeader = "X-Capture-Watch";

    /// <summary>
    /// How long a registration lasts before it is renewed: short, so that a capture client that
    /// stopped without unregistering (a crash, a power cut) is soon no longer called.
    /// </summary>
    internal const int RegistrationSeconds = 120;

    private readonly SipAccount _account;
    private readonly StreamServer _server;
    private readonly SIPTransport _transport = new();
    private readonly SipServerTrust? _trust; // over TLS
    private readonly SIPRegistrationUserAgent _registration;
    private readonly ConcurrentDictionary<ISipCall, byte> _calls = new();
    private volatile bool _disposed;
    private int _registered; // 1 while registered, so that each change is logged once

    /// <param name="account">Who to register as, and where. Throws <see cref="ArgumentException"/> if its <see cref="SipAccount.AuthorityFile"/> cannot be used.</param>
    /// <param name="server">The server whose viewers callers become.</param>
    public SipEndpoint(SipAccount account, StreamServer server)
    {
        _account = account;
        _server = server;
        IPAddress any = account.IsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        _trust = account.Transport == SipTransportKind.Tls ? new SipServerTrust(account) : null;
        _transport.AddSIPChannel(account.Transport switch
        {
            SipTransportKind.Udp => new SIPUDPChannel(new IPEndPoint(any, 0)),
            SipTransportKind.Tls => new SIPTLSChannel(new IPEndPoint(any, 0), remoteCertificateValidation: _trust!.Accept), // takes no connections, only makes its own
            _ => new SIPTCPChannel(new IPEndPoint(any, 0)),
        });
        _transport.SIPTransportRequestReceived += OnRequest;

        _registration = new SIPRegistrationUserAgent(
            _transport,
            account.User,
            account.Password,
            account.Server,
            RegistrationSeconds,
            maxRegistrationAttemptTimeout: 5,
            registerFailureRetryInterval: 10,
            maxRegisterAttempts: 3,
            exitOnUnequivocalFailure: false,
            sendUsernameInContactHeader: true);
        _registration.RegistrationSuccessful += (_, _) => OnRegistered();
        _registration.RegistrationFailed += (_, response, error) => OnNotRegistered(response, error);
        _registration.RegistrationTemporaryFailure += (_, response, error) => OnNotRegistered(response, error);

        Line = new PhoneLine(account, _transport, server, server.Phone, () => IsRegistered);
        server.AttachPhone(Line);
    }

    /// <summary>Whether the SIP server has the capture client registered now.</summary>
    public bool IsRegistered => _registration.IsRegistered;

    /// <summary>The capture client's phone, on the account's number.</summary>
    public PhoneLine Line { get; }

    /// <summary>Why the SIP server's certificate was refused (over TLS), so that it was sent nothing; null if it was not.</summary>
    public string? CertificateProblem => _trust?.Problem;

    /// <summary>Calls in progress: for tests.</summary>
    internal int CallCount => _calls.Count;

    /// <summary>Starts registering, and answering what comes.</summary>
    public void Start()
    {
        AppLog.Info($"Registering with the SIP server at {_account.Server} as {_account.AddressOfRecord}.");
        _registration.Start();
    }

    /// <summary>Hangs up every call, unregisters (without waiting long for the server) and closes the connection.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ISipCall call in _calls.Keys)
        {
            call.End("capture stopped");
        }

        _server.DetachPhone(Line);
        Line.Dispose();

        try
        {
            _registration.Stop();
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Unregistering from the SIP server: {ex.Message}");
        }

        _transport.Shutdown();
        _trust?.Dispose();
    }

    /// <summary>For a call: it is over.</summary>
    internal void Remove(ISipCall call) => _calls.TryRemove(call, out _);

    private void OnRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            AppLog.Info($"Registered with the SIP server as {_account.AddressOfRecord}: viewers can call {_account.User}.");
            Line.OnRegistrationChanged();
        }
    }

    private void OnNotRegistered(SIPResponse? response, string error)
    {
        if (_disposed)
        {
            return;
        }

        string why = response is null ? error : $"{(int)response.Status} {response.ReasonPhrase}";
        if (Interlocked.Exchange(ref _registered, 0) == 1)
        {
            AppLog.Warn($"No longer registered with the SIP server ({why}); viewers cannot call until it is reached again.");
            Line.OnRegistrationChanged();
        }
        else
        {
            AppLog.Debug($"Registering with the SIP server failed ({why}); trying again.");
        }
    }

    /// <summary>A request outside the calls in progress (each call's own user agent sees those of its dialog).</summary>
    private async Task OnRequest(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        try
        {
            if (_account.TrustsServer && request.Method is SIPMethodsEnum.INVITE or SIPMethodsEnum.OPTIONS && request.Header.To.ToTag is null && !FromServer(remote))
            {
                // With --sip-trust a call needs no token, as the server decides who may call: one that
                // did not come through it would be let in unchecked.
                AppLog.Warn($"Refused a SIP {request.Method} from {remote}: it did not come through the SIP server.");
                await Reply(request, SIPResponseStatusCodesEnum.Forbidden, "Call through the SIP server");
                return;
            }

            switch (request.Method)
            {
                case SIPMethodsEnum.INVITE when request.Header.To.ToTag is null:
                    await OnInvite(request);
                    break;
                case SIPMethodsEnum.OPTIONS when request.Header.To.ToTag is null:
                    await Reply(request, SIPResponseStatusCodesEnum.Ok);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not handle a SIP {request.Method} from {remote}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether a request came from the SIP server: from its address and port, over the transport
    /// registered on. Over TCP and TLS that is the connection the capture client registered on, which the
    /// server sends calls back on.
    /// </summary>
    private bool FromServer(SIPEndPoint remote) => IsServer(remote, _account, ResolveServer);

    /// <summary>Whether <paramref name="remote"/> is <paramref name="account"/>'s server, whose name <paramref name="resolve"/> gives the addresses of.</summary>
    internal static bool IsServer(SIPEndPoint remote, SipAccount account, Func<string, IPAddress[]> resolve)
    {
        SIPProtocolsEnum protocol = account.Transport switch
        {
            SipTransportKind.Udp => SIPProtocolsEnum.udp,
            SipTransportKind.Tls => SIPProtocolsEnum.tls,
            _ => SIPProtocolsEnum.tcp,
        };
        if (remote.Protocol != protocol || remote.Port != account.Port || remote.Address is null)
        {
            return false;
        }

        IPAddress address = Unmapped(remote.Address);
        try
        {
            return IPAddress.TryParse(account.Host, out IPAddress? literal)
                ? Unmapped(literal).Equals(address)
                : resolve(account.Host).Any(server => Unmapped(server).Equals(address));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IPAddress[] ResolveServer(string host) => Dns.GetHostAddresses(host);

    private static IPAddress Unmapped(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private async Task OnInvite(SIPRequest invite)
    {
        string caller = invite.Header.From?.FromURI?.ToString() ?? "a caller";
        if (_disposed)
        {
            await Reply(invite, SIPResponseStatusCodesEnum.ServiceUnavailable, "The capture client is stopping");
            return;
        }

        bool viewerPage = OffersDataChannel(invite.Body);
        if (!viewerPage && !SipMedia.OffersSound(invite.Body, _account.Encrypted))
        {
            bool plain = _account.Encrypted && SipMedia.OffersSound(invite.Body, encrypted: false);
            AppLog.Warn(plain
                ? $"Refused a SIP call from {caller}: its sound was not encrypted, which calls over TLS have to be (SRTP)."
                : $"Refused a SIP call from {caller}: it offered neither a WebRTC data channel (a viewer page) nor {(_account.Encrypted ? "SRTP" : "plain RTP")} sound (a phone).");
            await Reply(invite, SIPResponseStatusCodesEnum.NotAcceptableHere, plain ? "Calls here have to be encrypted (SRTP)" : "Only viewer pages and phones can call");
            return;
        }

        // Without a token, a caller the server passed on may watch (--sip-trust); otherwise a token is
        // needed. One the server passed on that is not to watch is a phone call, which rings.
        string? token = Header(invite, TokenHeader);
        if (_account.TrustsServer && !viewerPage && token is null && Header(invite, WatchHeader) is null)
        {
            await Line.Ring(invite, ViewerNames.FromServer(invite));
            return;
        }

        ClientIdentity who = token is null && _account.TrustsServer ? ClientIdentity.SipServer : ViewerAccess.IdentityOf(token, _server.Settings);
        if (_server.Admit(token, who) is { } refusal)
        {
            AppLog.Warn($"Refused a SIP call from {caller}: {refusal}");
            bool full = who.Rights != ViewerRights.None;
            await Reply(invite, full ? SIPResponseStatusCodesEnum.BusyHere : SIPResponseStatusCodesEnum.Forbidden, refusal);
            return;
        }

        string? query = Header(invite, QueryHeader);
        string viewer = ViewerName(invite, caller);
        if (viewerPage)
        {
            var call = new SipViewerCall(this, _server, _transport, invite, token, query, caller, token is null ? who : null, viewer);
            _calls[call] = 0;
            await call.AnswerAsync();
        }
        else
        {
            SipViewerCall.ParseQuery(query).TryGetValue("select", out string? select);
            var call = new SipPhoneCall(this, _server, _transport, invite, who, select, caller, viewer, _account.Encrypted);
            _calls[call] = 0;
            await call.AnswerAsync();
        }
    }

    /// <summary>
    /// Who the person at this PC is told is watching through a call: the name the SIP server gave
    /// (<see cref="ViewerHeader"/>), with --sip-trust, under which every call that gets this far came
    /// from the server (<see cref="OnRequest"/>); otherwise, or if it gave none that can be read, the
    /// caller's SIP user, or failing that "Someone" (<see cref="ViewerNames.ForCall"/>).
    /// </summary>
    private string ViewerName(SIPRequest invite, string caller)
    {
        string name = ViewerNames.ForCall(invite, headerTrusted: _account.TrustsServer);
        if (Header(invite, ViewerHeader) is not null)
        {
            if (!_account.TrustsServer)
            {
                AppLog.Debug($"The SIP call from {caller} names its viewer in {ViewerHeader}, which only a trusted SIP server may (--sip-trust): it is shown as {name}.");
            }
            else if (ViewerNames.FromServer(invite) is null)
            {
                AppLog.Warn($"The SIP server's {ViewerHeader} header on the call from {caller} could not be read (one header, its name percent-encoded as UTF-8, is expected): it is shown as {name}.");
            }
        }

        return name;
    }

    /// <summary>Whether an INVITE's SDP offers a WebRTC data channel, as a viewer page's does.</summary>
    internal static bool OffersDataChannel(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp))
        {
            return false;
        }

        try
        {
            return SDP.ParseSDPDescription(sdp).Media.Any(media => media.Media == SDPMediaTypesEnum.application && media.Transport.Contains("SCTP", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The value of a header SIPSorcery does not know (X-...), or null; the first, if there are more.</summary>
    internal static string? Header(SIPRequest request, string name) => Headers(request, name).FirstOrDefault();

    /// <summary>The value of each header of this name that SIPSorcery does not know (X-...), in order.</summary>
    internal static IEnumerable<string> Headers(SIPRequest request, string name)
    {
        foreach (string header in request.Header.UnknownHeaders)
        {
            int colon = header.IndexOf(':');
            if (colon > 0 && header.AsSpan(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                yield return header[(colon + 1)..].Trim();
            }
        }
    }

    private Task Reply(SIPRequest request, SIPResponseStatusCodesEnum status, string? reason = null) =>
        _transport.SendResponseAsync(SIPResponse.GetResponse(request, status, reason is null ? null : SipReason(reason)));

    /// <summary>A reason phrase from a message: one line (a line break becomes a space), without the characters a SIP reason phrase cannot hold.</summary>
    internal static string SipReason(string message) =>
        string.Join(' ', new string([.. message.Select(c => c is >= ' ' and <= '~' ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
