using System.Collections.Concurrent;
using System.Net;
using Capture.Output;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>What the SIP tests share: the headers of a call, and waiting for what other threads do.</summary>
internal static class SipTesting
{
    /// <summary>The headers of a call with this token, query and viewer's name, leaving out those that are null; and the watch header, if <paramref name="watch"/>.</summary>
    public static List<string> Headers(string? token, string? query, string? viewer, bool watch = false) =>
    [
        .. token is null ? Array.Empty<string>() : [$"{SipEndpoint.TokenHeader}: {token}"],
        .. query is null ? Array.Empty<string>() : [$"{SipEndpoint.QueryHeader}: {query}"],
        .. viewer is null ? Array.Empty<string>() : [$"{SipEndpoint.ViewerHeader}: {viewer}"],
        .. watch ? [$"{SipEndpoint.WatchHeader}: 1"] : Array.Empty<string>(),
    ];

    public static void WaitUntil(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Waited too long for {what}.");
            Thread.Sleep(20);
        }
    }
}

/// <summary>
/// A SIP server in Kamailio's place, on 127.0.0.1 over TCP: it takes any REGISTER, and keeps
/// the connection it came on, along which calls are sent to the capture client. A call the
/// capture client places comes to <see cref="Invites"/>, if a test is taking them.
/// </summary>
internal sealed class StandInRegistrar : IDisposable
{
    public StandInRegistrar()
    {
        Port = TestStreamServers.FreePort();
        Transport.AddSIPChannel(new SIPTCPChannel(new IPEndPoint(IPAddress.Loopback, Port)));
        Transport.SIPTransportRequestReceived += async (_, remote, request) =>
        {
            if (request.Method == SIPMethodsEnum.REGISTER)
            {
                SIPResponse ok = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.Ok, null);
                ok.Header.Contact = request.Header.Contact;
                ok.Header.Expires = request.Header.Expires;
                await Transport.SendResponseAsync(ok);
                Registered = remote;
                Contact = request.Header.Contact.FirstOrDefault()?.ContactURI;
            }
            else if (request.Method == SIPMethodsEnum.INVITE && request.Header.To.ToTag is null && Invites is { } invites)
            {
                await invites(request);
            }
        };
    }

    public SIPTransport Transport { get; } = new();

    public int Port { get; }

    /// <summary>Where the capture client registered from: the connection calls go along.</summary>
    public SIPEndPoint? Registered { get; private set; }

    /// <summary>Where the capture client said it takes requests: its own listening port, which SIP can be sent to without the server.</summary>
    public SIPURI? Contact { get; private set; }

    /// <summary>Takes each new call that comes to the server (an INVITE outside a dialog), as a callee or a challenge; null to leave them be.</summary>
    public Func<SIPRequest, Task>? Invites { get; set; }

    public void Dispose() => Transport.Shutdown();
}

/// <summary>
/// A phone in FreeSWITCH's place: plain RTP with G.711 sound (or another codec) and, unless told
/// not to, H.264 video, each both ways. It calls the capture client through the registrar.
/// </summary>
internal sealed class StandInPhone : IDisposable
{
    private readonly RTPSession _session = new(false, false, false, IPAddress.Loopback);
    private readonly SIPUserAgent _agent;
    private readonly BlockingCollection<(SDPMediaTypesEnum Media, RTPPacket Packet)> _packets = [];
    private readonly string _from;

    /// <param name="from">The phone's number: the user of its SIP address, in the call's From header.</param>
    /// <param name="audio">The one audio codec it offers: G.711 mu-law unless given.</param>
    public StandInPhone(StandInRegistrar registrar, bool video = true, string from = "400999", SDPWellKnownMediaFormatsEnum audio = SDPWellKnownMediaFormatsEnum.PCMU)
    {
        _from = from;
        _agent = new SIPUserAgent(registrar.Transport, registrar.Registered);
        _agent.ClientCallFailed += (_, error, response) =>
        {
            Failure = error;
            FailureStatus = response?.Status;
        };
        _agent.ClientCallRinging += (_, response) => Progress = response.Status;
        _agent.OnCallHungup += _ => HungUp = true;
        _agent.RemotePutOnHold += () => Held = true;
        _agent.RemoteTookOffHold += () => Held = false;
        _agent.OnDtmfTone += (key, _) => Tones.Add(key);
        _session.addTrack(new MediaStreamTrack(new AudioFormat(audio), MediaStreamStatusEnum.SendRecv));
        if (video)
        {
            _session.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 100, 90000, "packetization-mode=1"), MediaStreamStatusEnum.SendRecv));
        }

        _session.OnRtpPacketReceived += (_, media, packet) => _packets.Add((media, packet));
    }

    public string? Failure { get; private set; }

    public SIPResponseStatusCodesEnum? FailureStatus { get; private set; }

    /// <summary>The last provisional response the call had: 180 Ringing, once the capture client rings.</summary>
    public SIPResponseStatusCodesEnum? Progress { get; private set; }

    /// <summary>Whether the capture client hung up on it.</summary>
    public bool HungUp { get; private set; }

    /// <summary>Whether the capture client has put it on hold (a re-INVITE that only sends, or sends nothing).</summary>
    public bool Held { get; private set; }

    /// <summary>The DTMF digits that came as RFC 4733 telephone events, in order: 0-9, then 10 for *, 11 for #.</summary>
    public BlockingCollection<byte> Tones { get; } = [];

    /// <summary>Calls the capture client; true once answered, false if refused.</summary>
    /// <param name="viewer">What the server would name the phone in <see cref="SipEndpoint.ViewerHeader"/>, as it is sent; null for no header.</param>
    /// <param name="watch">Whether the call is to watch (<see cref="SipEndpoint.WatchHeader"/>), as the server marks a phone's *9 call.</param>
    public bool Call(string? token, string? viewer = null, bool watch = false) => CallAsync(token, viewer, watch).GetAwaiter().GetResult();

    /// <summary>As <see cref="Call"/>, without waiting for the answer.</summary>
    public Task<bool> CallAsync(string? token, string? viewer = null, bool watch = false, string? displayName = null) =>
        _agent.Call(new SIPCallDescriptor("sip:capture@127.0.0.1", null)
        {
            From = displayName is null ? $"<sip:{_from}@127.0.0.1>" : $"\"{displayName}\" <sip:{_from}@127.0.0.1>",
            CustomHeaders = SipTesting.Headers(token, null, viewer, watch),
        }, _session);

    /// <summary>Gives up calling before the answer (CANCEL).</summary>
    public void Cancel() => _agent.Cancel();

    public RTPPacket NextPacket(SDPMediaTypesEnum media)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
        while (_packets.TryTake(out (SDPMediaTypesEnum Media, RTPPacket Packet) received, TimeSpan.FromMilliseconds(200)) || DateTime.UtcNow < deadline)
        {
            if (received.Packet is not null && received.Media == media)
            {
                return received.Packet;
            }
        }

        throw new TimeoutException($"No {media} packet came.");
    }

    /// <summary>Forgets the packets that came so far.</summary>
    public void Drain()
    {
        while (_packets.TryTake(out _))
        {
        }
    }

    /// <summary>Whether any packet of <paramref name="media"/> comes within <paramref name="within"/>.</summary>
    public bool Receives(SDPMediaTypesEnum media, TimeSpan within)
    {
        DateTime deadline = DateTime.UtcNow + within;
        while (_packets.TryTake(out (SDPMediaTypesEnum Media, RTPPacket Packet) received, TimeSpan.FromMilliseconds(50)) || DateTime.UtcNow < deadline)
        {
            if (received.Packet is not null && received.Media == media)
            {
                return true;
            }
        }

        return false;
    }

    public void HangUp() => _agent.Hangup();

    /// <summary>Puts the capture client on hold (a re-INVITE that only sends), or takes it off.</summary>
    public void Hold(bool held)
    {
        if (held)
        {
            _agent.PutOnHold();
        }
        else
        {
            _agent.TakeOffHold();
        }
    }

    /// <summary>The capture client's answer, once the call is up.</summary>
    public SDP? Answer => _session.RemoteDescription;

    /// <summary>Sends 20 ms of its microphone, in the codec agreed (160 bytes of G.711 or G.722).</summary>
    public void SendAudio(byte[] payload) => _session.SendAudio(160, payload);

    /// <summary>Sends a frame of its camera (H.264, Annex B), 1/30 s after the one before.</summary>
    public void SendVideo(byte[] frame) => _session.SendVideo(3000, frame);

    public void Dispose()
    {
        if (_agent.IsCallActive)
        {
            _agent.Hangup();
        }

        _session.Close("test over");
        _agent.Dispose();
    }
}

/// <summary>
/// The far end of a call the capture client places, behind the registrar as a PBX would be: the
/// server challenges the call first (407, as Kamailio does) unless told not to, then hands it to a
/// SIPSorcery callee with plain RTP G.711 sound and H.264 video, which the test makes ring, play
/// early media, answer or refuse.
/// </summary>
internal sealed class StandInCallee : IDisposable
{
    /// <summary>The realm the stand-in server challenges in.</summary>
    public const string Realm = "capture.test";

    private readonly StandInRegistrar _registrar;
    private readonly bool _challenge;
    private readonly RTPSession _session = new(false, false, false); // on every address: the capture client offers its own on the network, as it would to a PBX elsewhere
    private readonly SIPUserAgent _agent;
    private readonly BlockingCollection<(SDPMediaTypesEnum Media, RTPPacket Packet)> _packets = [];
    private readonly TaskCompletionSource<SIPServerUserAgent> _call = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _challenges;

    public StandInCallee(StandInRegistrar registrar, bool challenge = true, bool video = true)
    {
        _registrar = registrar;
        _challenge = challenge;
        _agent = new SIPUserAgent(registrar.Transport, null);
        _agent.OnCallHungup += _ => HungUp = true;
        _agent.RemotePutOnHold += () => Held = true;
        _agent.RemoteTookOffHold += () => Held = false;
        _agent.OnDtmfTone += (key, _) => Tones.Add(key);
        _agent.ServerCallCancelled += (_, _) => Cancelled = true;
        _session.addTrack(new MediaStreamTrack(new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU), MediaStreamStatusEnum.SendRecv));
        if (video)
        {
            _session.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 100, 90000, "packetization-mode=1"), MediaStreamStatusEnum.SendRecv));
        }

        _session.OnRtpPacketReceived += (_, media, packet) => _packets.Add((media, packet));
        registrar.Invites = Take;
    }

    /// <summary>The INVITE that got through the challenge, once it has.</summary>
    public SIPRequest? Invite { get; private set; }

    /// <summary>How many times the call was challenged.</summary>
    public int Challenges => _challenges;

    public bool HungUp { get; private set; }

    public bool Cancelled { get; private set; }

    /// <summary>Whether the capture client has put it on hold.</summary>
    public bool Held { get; private set; }

    /// <summary>The DTMF digits that came as RFC 4733 telephone events, in order: 0-9, then 10 for *, 11 for #.</summary>
    public BlockingCollection<byte> Tones { get; } = [];

    /// <summary>The capture client's offer, once its call got through.</summary>
    public SDP? Offer => Invite is { } invite ? SDP.ParseSDPDescription(invite.Body) : null;

    /// <summary>Waits for the call to get through the challenge.</summary>
    public SIPServerUserAgent Arrived()
    {
        Assert.True(_call.Task.Wait(TestTimeouts.Patience), "The capture client's call did not come.");
        return _call.Task.Result;
    }

    /// <summary>Rings: 180, without media.</summary>
    public void Ring() => Arrived().Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);

    /// <summary>Plays early media: 183 with its answer, then its media begins.</summary>
    public void EarlyMedia()
    {
        SIPServerUserAgent call = Arrived();
        Assert.Equal(SetDescriptionResultEnum.OK, _session.SetRemoteDescription(SdpType.offer, Offer!));
        SDP answer = _session.CreateAnswer(null);
        call.Progress(SIPResponseStatusCodesEnum.SessionProgress, null, null, SDP.SDP_MIME_CONTENTTYPE, answer.ToString());
        _session.Start().GetAwaiter().GetResult();
    }

    /// <summary>Answers.</summary>
    public void Answer() => Assert.True(_agent.Answer(Arrived(), _session).GetAwaiter().GetResult(), "The callee could not answer.");

    /// <summary>Refuses the call, as the server does a number it will not call.</summary>
    public void Refuse(SIPResponseStatusCodesEnum status, string reason) => Arrived().Reject(status, reason, null);

    /// <summary>Sends 20 ms of its microphone (160 bytes of G.711).</summary>
    public void SendAudio(byte[] payload) => _session.SendAudio(160, payload);

    /// <summary>Sends a frame of its camera (H.264, Annex B).</summary>
    public void SendVideo(byte[] frame) => _session.SendVideo(3000, frame);

    public RTPPacket NextPacket(SDPMediaTypesEnum media)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
        while (_packets.TryTake(out (SDPMediaTypesEnum Media, RTPPacket Packet) received, TimeSpan.FromMilliseconds(200)) || DateTime.UtcNow < deadline)
        {
            if (received.Packet is not null && received.Media == media)
            {
                return received.Packet;
            }
        }

        throw new TimeoutException($"No {media} packet came.");
    }

    /// <summary>Whether any packet of <paramref name="media"/> comes within <paramref name="within"/>, after forgetting those that came before.</summary>
    public bool Receives(SDPMediaTypesEnum media, TimeSpan within)
    {
        while (_packets.TryTake(out _))
        {
        }

        DateTime deadline = DateTime.UtcNow + within;
        while (_packets.TryTake(out (SDPMediaTypesEnum Media, RTPPacket Packet) received, TimeSpan.FromMilliseconds(50)) || DateTime.UtcNow < deadline)
        {
            if (received.Packet is not null && received.Media == media)
            {
                return true;
            }
        }

        return false;
    }

    public void HangUp() => _agent.Hangup();

    /// <summary>Puts the capture client on hold, or takes it off.</summary>
    public void Hold(bool held)
    {
        if (held)
        {
            _agent.PutOnHold();
        }
        else
        {
            _agent.TakeOffHold();
        }
    }

    public void Dispose()
    {
        _registrar.Invites = null;
        if (_agent.IsCallActive)
        {
            _agent.Hangup();
        }

        _session.Close("test over");
        _agent.Dispose();
    }

    private async Task Take(SIPRequest invite)
    {
        bool credentials = invite.Header.AuthenticationHeaders.Any(header =>
            header.SIPDigest.AuthorisationType == SIPAuthorisationHeadersEnum.ProxyAuthorization && header.SIPDigest.Username is { Length: > 0 } && header.SIPDigest.Response is { Length: > 0 });
        if (_challenge && !credentials)
        {
            Interlocked.Increment(ref _challenges);
            SIPResponse challenge = SIPResponse.GetResponse(invite, SIPResponseStatusCodesEnum.ProxyAuthenticationRequired, null);
            challenge.Header.AuthenticationHeaders.Add(new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.ProxyAuthenticate, Realm, Guid.NewGuid().ToString("N")));
            await _registrar.Transport.SendResponseAsync(challenge);
            return;
        }

        Invite = invite;
        _call.TrySetResult(_agent.AcceptCall(invite));
    }
}
