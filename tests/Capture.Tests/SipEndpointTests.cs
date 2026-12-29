using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// The capture client as a SIP user agent (<see cref="SipEndpoint"/>): it registers with a stand-in
/// SIP server, and a viewer page's call, made by a SIPSorcery caller in its place, becomes a
/// viewer over the call's data channel (<see cref="SipViewerCall"/>).
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class SipEndpointTests : IDisposable
{
    private const string Token = "sip-test-token-1";

    private readonly TestStreamServers _servers = new();
    private readonly StandInRegistrar _registrar = new();
    private readonly FakeTalkBackOutput _talkBack = new();

    public void Dispose()
    {
        _servers.Dispose();
        _registrar.Dispose();
    }

    [Theory]
    [InlineData("capture@10.1.10.39", "capture", "10.1.10.39", 5060, "Tcp")]
    [InlineData("sip:600123@sip.example.com:5070", "600123", "sip.example.com", 5070, "Tcp")]
    [InlineData("pc-7@10.0.0.2;transport=udp", "pc-7", "10.0.0.2", 5060, "Udp")]
    [InlineData("capture@[fd00::1]:5062;transport=TCP", "capture", "fd00::1", 5062, "Tcp")]
    [InlineData("600123@sip.example.com;transport=tls", "600123", "sip.example.com", 5061, "Tls")]
    [InlineData("sip:600123@sip.example.com:9061;transport=TLS", "600123", "sip.example.com", 9061, "Tls")]
    [InlineData("600123@[fd00::1];transport=tls", "600123", "fd00::1", 5061, "Tls")]
    public void An_account_is_a_user_at_a_server_over_tcp_unless_told_udp_or_tls(string text, string user, string host, int port, string transport)
    {
        SipAccount account = SipAccount.Parse(text);
        Assert.Equal(new SipAccount(user, host, port, Enum.Parse<SipTransportKind>(transport)), account);
        Assert.Equal(host.Contains(':'), account.IsIPv6);
        Assert.Equal(transport == "Tls", account.Encrypted);
    }

    [Theory]
    [InlineData("10.1.10.39", "a user")]
    [InlineData("@10.1.10.39", "a user")]
    [InlineData("cap ture@10.1.10.39", "may have only")]
    [InlineData("capture@", "not a host name")]
    [InlineData("capture@10.1.10.39:0", "the port")]
    [InlineData("capture@10.1.10.39:x", "the port")]
    [InlineData("capture@10.1.10.39;transport=sctp", "transport=tls")]
    [InlineData("capture@[fd00::1", "IPv6 address")]
    public void An_account_with_a_mistake_says_what_it_is(string text, string mistake)
    {
        FormatException error = Assert.Throws<FormatException>(() => SipAccount.Parse(text));
        Assert.Contains(mistake, error.Message);
    }

    [Fact]
    public void An_account_names_its_address_and_server_as_sip_needs_them()
    {
        SipAccount account = SipAccount.Parse("capture@[fd00::1]:5062;transport=udp");
        Assert.Equal("sip:capture@[fd00::1]:5062", account.AddressOfRecord);
        Assert.Equal("[fd00::1]:5062;transport=udp", account.Server);

        account = SipAccount.Parse("600123@sip.example.com;transport=tls");
        Assert.Equal("sip:600123@sip.example.com:5061", account.AddressOfRecord);
        Assert.Equal("sip.example.com:5061;transport=tls", account.Server);
    }

    [Fact]
    public void A_call_is_a_viewer_page_only_if_it_offers_a_data_channel()
    {
        Assert.True(SipEndpoint.OffersDataChannel("v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP4 0.0.0.0\r\n"));
        Assert.False(SipEndpoint.OffersDataChannel("v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\nc=IN IP4 127.0.0.1\r\n"));
        Assert.False(SipEndpoint.OffersDataChannel(null));
        Assert.False(SipEndpoint.OffersDataChannel("not SDP"));

        Assert.Equal(262144, SipViewerCall.MaxMessageSize("m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\na=max-message-size:262144\r\n"));
        Assert.Equal(65536, SipViewerCall.MaxMessageSize("m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n"));
        Assert.Equal(new Dictionary<string, string> { ["select"] = "screen2", ["audio"] = "0" }, SipViewerCall.ParseQuery("select=screen2&audio=0"));
        Assert.Empty(SipViewerCall.ParseQuery(null));
        Assert.Equal("Too many: 16", SipEndpoint.SipReason("Too many:\r\n16"));
    }

    [Fact]
    public void Registers_and_a_viewer_pages_call_becomes_a_viewer_over_its_data_channel_until_it_hangs_up()
    {
        StreamServer server = Server();
        using var endpoint = Start(server);

        using var caller = new StandInCaller(_registrar);
        Assert.True(caller.Call(token: Token, query: "select=screen2"), caller.Failure);

        // The page is sent the state over the channel, as over a WebSocket, and its requests are handled.
        caller.NextOfType("state");
        WaitUntil(() => server.ClientCount == 1, "the caller to become a viewer");
        ViewerConnection viewer = Assert.Single(server.Connections);
        Assert.Contains("via SIP", viewer.Address);
        Assert.False(viewer.IsSelected("screen1")); // ?select=screen2, from the query header
        Assert.True(viewer.IsSelected("screen2"));
        caller.Send(JsonSerializer.Serialize(new { type = "select", sources = new[] { "screen1" } }));
        WaitUntil(() => viewer.IsSelected("screen1") && !viewer.IsSelected("screen2"), "the viewer's select to be handled");

        caller.HangUp();
        WaitUntil(() => server.ClientCount == 0 && endpoint.CallCount == 0, "the viewer to leave once the page hung up");
    }

    [Fact]
    public void A_viewer_page_is_told_the_address_the_stun_server_sees_however_long_it_took_to_ask()
    {
        // SIP has no way to send an address found later, and a relay (TURN) the page goes through lets
        // in only the addresses it was told: this PC's own on the internet has to be in the answer.
        using var stun = new StandInStunServer(answersAfter: TimeSpan.FromMilliseconds(500));
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, stun: stun.Url);
        using var endpoint = Start(server);

        using var caller = new StandInCaller(_registrar);
        Assert.True(caller.Call(token: Token), caller.Failure);
        Assert.Contains($"{StandInStunServer.Mapped.Address} {StandInStunServer.Mapped.Port} typ srflx", caller.Answer, StringComparison.Ordinal);
        Assert.Contains("typ host", caller.Answer, StringComparison.Ordinal);
        caller.NextOfType("state");
    }

    [Fact]
    public void A_stun_server_that_never_answers_holds_up_a_viewer_page_only_for_a_moment()
    {
        using var stun = new StandInStunServer(answersAfter: null);
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, stun: stun.Url);
        using var endpoint = Start(server);

        using var caller = new StandInCaller(_registrar);
        long started = Environment.TickCount64;
        Assert.True(caller.Call(token: Token), caller.Failure);
        long took = Environment.TickCount64 - started;
        Assert.True(stun.Requests > 1, $"The STUN server was asked {stun.Requests} times: the answer did not wait for it.");
        Assert.InRange(took, 0, TestTimeouts.Patience.TotalMilliseconds);
        Assert.DoesNotContain("typ srflx", caller.Answer, StringComparison.Ordinal);
        caller.NextOfType("state");
    }

    [Fact]
    public void A_viewer_let_go_by_the_capture_client_is_hung_up_on()
    {
        StreamServer server = Server();
        using var endpoint = Start(server);
        using var caller = new StandInCaller(_registrar);
        Assert.True(caller.Call(token: Token), caller.Failure);
        caller.NextOfType("state");
        WaitUntil(() => server.ClientCount == 1, "the caller to become a viewer");

        Assert.Single(server.Connections).Close("test");
        WaitUntil(() => caller.HungUp, "the capture client to hang up");
        WaitUntil(() => endpoint.CallCount == 0, "the call to be over");
    }

    [Fact]
    public void A_call_without_the_token_or_without_a_data_channel_is_refused_before_it_is_answered()
    {
        StreamServer server = Server();
        using var endpoint = Start(server);

        using (var caller = new StandInCaller(_registrar))
        {
            Assert.False(caller.Call(token: "not-the-token"));
            Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, caller.FailureStatus);
            Assert.Contains("not this capture client's", caller.Failure);
        }

        using (var caller = new StandInCaller(_registrar))
        {
            Assert.False(caller.Call(token: null)); // without --sip-trust, the server's word is not enough
            Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, caller.FailureStatus);
            Assert.Contains("needs a token", caller.Failure);
        }

        using (var caller = new StandInCaller(_registrar, dataChannel: false))
        {
            Assert.False(caller.Call(token: Token));
            Assert.Equal(SIPResponseStatusCodesEnum.NotAcceptableHere, caller.FailureStatus);
        }

        Assert.Equal(0, server.ClientCount);
        Assert.Equal(0, endpoint.CallCount);
    }

    [Fact]
    public void A_phones_call_hears_the_sound_and_sees_the_first_screen_from_its_live_encoder()
    {
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true);
        using var endpoint = Start(server);
        using var phone = new StandInPhone(_registrar);
        Assert.True(phone.Call(Token), phone.Failure);
        WaitUntil(() => server.ClientCount == 1, "the phone to become a client");

        // Its stream is captured, and encoded by the live encoder at a phone's bit rate.
        Assert.True(server.WantsH264("screen1"));
        Assert.False(server.WantsH264("screen2"));
        Assert.True(server.WantsAudio);
        Assert.Equal(SipPhoneCall.VideoBitrateBps, server.LiveTargets()["screen1"]);
        Assert.Equal(1, server.ViewerCount);

        // The sound, in G.711 (all this phone takes), and the video, from a key frame on.
        server.SendAudio(new Capture.Audio.AudioFrame { Samples = new short[Capture.Audio.PcmFormat.SamplesPerFrame], Timestamp = 0 });
        RTPPacket audio = phone.NextPacket(SDPMediaTypesEnum.audio);
        Assert.Equal(0, audio.Header.PayloadType); // PCMU
        Assert.Equal(160, audio.Payload.Length);

        byte[] slice = [0x41, 0x9A, 0x01, 0x02];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(slice), Timestamp = 0, Duration = 1, IsKeyFrame = false }, VideoEncoding.Reduced);
        byte[] key = [0x65, 0x88, 0x01, 0x02];
        byte[] fullKey = [0x65, 0x88, 0xFF, 0xFF];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, fullKey), Timestamp = 1, Duration = 1, IsKeyFrame = true }, VideoEncoding.Full);
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, key), Timestamp = 2, Duration = 1, IsKeyFrame = true }, VideoEncoding.Reduced);
        // The live encoder's key frame (its SPS, its PPS, its picture), not the frame before it nor the full encoding's.
        Assert.Equal(7, phone.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);
        Assert.Equal(8, phone.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);
        Assert.Equal(key, phone.NextPacket(SDPMediaTypesEnum.video).Payload);

        phone.HangUp();
        WaitUntil(() => server.ClientCount == 0 && endpoint.CallCount == 0, "the phone to be no longer a client");
        Assert.False(server.WantsH264("screen1"));
        Assert.Empty(server.LiveTargets());
    }

    [Fact]
    public void A_phones_call_is_answered_both_ways_and_what_the_phone_sends_is_played_and_shown_at_this_pc()
    {
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, talkBack: _talkBack);
        using var endpoint = Start(server);
        using var phone = new StandInPhone(_registrar, from: "400001");
        Assert.True(phone.Call(Token), phone.Failure);
        WaitUntil(() => server.ClientCount == 1, "the phone to become a client");

        // The answer sends and receives both the sound and the video.
        Assert.All(phone.Answer!.Media, media => Assert.Equal(MediaStreamStatusEnum.SendRecv, media.MediaStreamStatus));
        long id = Assert.Single(server.Watchers).Id;

        byte[] spoken = [.. Enumerable.Repeat(SIPSorcery.Media.MuLawEncoder.LinearToMuLawSample(2000), 160)];
        for (int i = 0; i < 3; i++)
        {
            phone.SendAudio(spoken);
        }

        (long caller, short[] samples) = _talkBack.NextSound();
        Assert.Equal((id, Capture.Audio.PcmFormat.SamplesPerFrame), (caller, samples.Length));

        foreach (EncodedVideoFrame frame in H264Frames(5))
        {
            phone.SendVideo(frame.Data);
        }

        (long shownFor, string name, DecodedPicture picture) = _talkBack.NextPicture();
        Assert.Equal((id, "400001"), (shownFor, name));
        Assert.Equal((TestFrames.Width, TestFrames.Height), (picture.Width, picture.Height));

        // It goes on speaking: on a busy PC the picture can take longer to come than a caller may be silent for.
        WaitUntil(
            () =>
            {
                phone.SendAudio(spoken);
                return Assert.Single(server.Watchers).TalkingBack is { Sound: true, Video: true };
            },
            "the phone to be heard and seen");

        phone.HangUp();
        WaitUntil(() => server.ClientCount == 0, "the phone to hang up");
        Assert.Contains(id, _talkBack.Closed);
    }

    [Theory]
    [InlineData(SDPWellKnownMediaFormatsEnum.PCMA, 8)]
    [InlineData(SDPWellKnownMediaFormatsEnum.G722, 9)]
    public void A_phone_that_offers_only_A_law_or_G722_hears_and_is_heard_in_it(SDPWellKnownMediaFormatsEnum codec, int payloadType)
    {
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, talkBack: _talkBack);
        using var endpoint = Start(server);
        using var phone = new StandInPhone(_registrar, video: false, audio: codec);
        Assert.True(phone.Call(Token), phone.Failure);
        WaitUntil(() => server.ClientCount == 1, "the phone to become a client");

        // 20 ms of the mix: 160 bytes either way (G.722 is 16 kHz at 4 bits a sample, on an 8 kHz RTP clock).
        short[] tone = [.. Enumerable.Range(0, Capture.Audio.PcmFormat.SamplesPerFrame).Select(n => (short)(8000 * Math.Sin(2 * Math.PI * 440 * n / Capture.Audio.PcmFormat.SampleRate)))];
        server.SendAudio(new Capture.Audio.AudioFrame { Samples = tone, Timestamp = 0 });
        server.SendAudio(new Capture.Audio.AudioFrame { Samples = tone, Timestamp = Capture.Audio.PcmFormat.FrameDuration });
        RTPPacket first = phone.NextPacket(SDPMediaTypesEnum.audio);
        RTPPacket second = phone.NextPacket(SDPMediaTypesEnum.audio);
        Assert.Equal(payloadType, first.Header.PayloadType);
        Assert.Equal(160, first.Payload.Length);
        Assert.Equal(160u, unchecked(second.Header.Timestamp - first.Header.Timestamp));

        // What the phone sends back is decoded and played.
        phone.SendAudio(first.Payload);
        Assert.Equal(Capture.Audio.PcmFormat.SamplesPerFrame, _talkBack.NextSound().Samples.Length);
    }

    /// <summary>H.264 of the test frames, from the software encoder, a key frame first.</summary>
    private static unsafe List<EncodedVideoFrame> H264Frames(int count)
    {
        var frames = new List<EncodedVideoFrame>();
        using (H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config))
        using (VideoConverter converter = TestFrames.Nv12Converter())
        {
            encoder.FrameEncoded += frame =>
            {
                lock (frames)
                {
                    frames.Add(frame);
                }
            };
            for (int i = 0; i < count; i++)
            {
                encoder.Encode(TestFrames.CreateNv12(converter, i));
            }
        }

        return frames;
    }

    [Fact]
    public void A_phone_without_video_or_without_the_token_hears_only_the_sound_or_nothing()
    {
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true);
        using var endpoint = Start(server);

        using (var phone = new StandInPhone(_registrar))
        {
            Assert.False(phone.Call("wrong-token-12"));
            Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, phone.FailureStatus);
        }

        using (var phone = new StandInPhone(_registrar, video: false))
        {
            Assert.True(phone.Call(Token), phone.Failure);
            WaitUntil(() => server.ClientCount == 1, "the phone to become a client");
            Assert.False(server.WantsH264("screen1"));
            Assert.Empty(server.LiveTargets());
            Assert.True(server.WantsAudio);
        }

        WaitUntil(() => server.ClientCount == 0, "the phone to hang up");
    }

    [Fact]
    public void Trusting_the_server_a_call_it_passes_on_without_a_token_may_watch_and_one_with_a_token_gets_its_rights()
    {
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true);
        using var endpoint = Start(server, trustsServer: true);

        // A viewer page without a token: let in, to watch only.
        using (var caller = new StandInCaller(_registrar))
        {
            Assert.True(caller.Call(token: null), caller.Failure);
            caller.NextOfType("state");
            WaitUntil(() => server.ClientCount == 1, "the caller to become a viewer");
            ViewerConnection viewer = Assert.Single(server.Connections);
            Assert.Same(ClientIdentity.SipServer, viewer.Identity);
            Assert.False(viewer.MayControl);
        }

        WaitUntil(() => server.ClientCount == 0, "the viewer to hang up");

        // With the full token, all it allows; with a wrong one, refused as before.
        using (var caller = new StandInCaller(_registrar))
        {
            Assert.True(caller.Call(token: Token), caller.Failure);
            caller.NextOfType("state");
            WaitUntil(() => server.ClientCount == 1, "the caller to become a viewer");
            Assert.True(Assert.Single(server.Connections).MayControl);
        }

        WaitUntil(() => server.ClientCount == 0, "the viewer to hang up");
        using (var caller = new StandInCaller(_registrar))
        {
            Assert.False(caller.Call(token: "not-the-token"));
            Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, caller.FailureStatus);
        }

        // A phone without a token, as a PBX bridges its *9 call (marked to watch): it hears the sound.
        using (var phone = new StandInPhone(_registrar, video: false))
        {
            Assert.True(phone.Call(null, watch: true), phone.Failure);
            WaitUntil(() => server.ClientCount == 1, "the phone to become a client");
            server.SendAudio(new Capture.Audio.AudioFrame { Samples = new short[Capture.Audio.PcmFormat.SamplesPerFrame], Timestamp = 0 });
            Assert.Equal(0, phone.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
        }

        WaitUntil(() => server.ClientCount == 0 && endpoint.CallCount == 0, "the phone to hang up");
    }

    [Fact]
    public void Trusting_the_server_each_viewer_is_known_by_the_name_it_gives_while_their_call_lasts()
    {
        // JPEG pictures, so that a viewer page is watching without a WebRTC session of its own.
        StreamServer server = _servers.Create(token: Token, hasAudio: true);
        using var endpoint = Start(server, trustsServer: true);
        Assert.Empty(server.Watchers);

        using var page = new StandInCaller(_registrar);
        Assert.True(page.Call(token: null, viewer: "Ada%20Admin"), page.Failure);
        page.NextOfType("state");
        WaitUntil(() => server.Watchers.Count == 1, "the page to be watching");
        Assert.Equal(("Ada Admin", ViewerKind.Browser), Watching(server)[0]);
        Assert.Contains("Ada Admin", Assert.Single(server.Connections).Name); // the log names them too

        using (var phone = new StandInPhone(_registrar, video: false, from: "400001"))
        {
            Assert.True(phone.Call(null, viewer: "Front%20desk%20(400001)", watch: true), phone.Failure);
            WaitUntil(() => server.Watchers.Count == 2, "the phone to be watching");
            Assert.Equal([("Ada Admin", ViewerKind.Browser), ("Front desk (400001)", ViewerKind.Phone)], Watching(server));
        }

        WaitUntil(() => server.Watchers.Count == 1 && server.ClientCount == 1, "the phone's call to end");

        // A phone the server does not name yet, or names in a header that cannot be read: its number.
        foreach ((string from, string? viewer) in new[] { ("400002", (string?)null), ("400003", "<b>The boss</b>"), ("400004", string.Concat(Enumerable.Repeat("%41", 2000))) })
        {
            using (var phone = new StandInPhone(_registrar, video: false, from: from))
            {
                Assert.True(phone.Call(null, viewer: viewer, watch: true), phone.Failure);
                WaitUntil(() => server.Watchers.Count == 2, $"the phone {from} to be watching");
                Assert.Equal(("Ada Admin", ViewerKind.Browser), Watching(server)[0]);
                Assert.Equal((from, ViewerKind.Phone), Watching(server)[1]);
            }

            WaitUntil(() => server.Watchers.Count == 1 && server.ClientCount == 1, $"the phone {from}'s call to end");
        }

        page.HangUp();
        WaitUntil(() => server.Watchers.Count == 0 && server.ClientCount == 0 && endpoint.CallCount == 0, "nobody to be watching");
    }

    [Fact]
    public void Without_trusting_the_server_the_name_in_its_header_is_not_believed()
    {
        StreamServer server = _servers.Create(token: Token, hasAudio: true);
        using var endpoint = Start(server);

        using (var page = new StandInCaller(_registrar, from: "viewer"))
        {
            Assert.True(page.Call(token: Token, viewer: "Ada%20Admin"), page.Failure);
            page.NextOfType("state");
            WaitUntil(() => server.Watchers.Count == 1, "the page to be watching");
            Assert.Equal(("viewer", ViewerKind.Browser), Assert.Single(Watching(server)));
        }

        WaitUntil(() => server.Watchers.Count == 0, "the page to hang up");
        using (var phone = new StandInPhone(_registrar, video: false, from: "400001"))
        {
            Assert.True(phone.Call(Token, viewer: "The%20boss"), phone.Failure);
            WaitUntil(() => server.Watchers.Count == 1, "the phone to be watching");
            Assert.Equal(("400001", ViewerKind.Phone), Assert.Single(Watching(server)));
        }

        WaitUntil(() => server.Watchers.Count == 0 && server.ClientCount == 0, "nobody to be watching");
    }

    [Fact]
    public async Task Trusting_the_server_a_call_that_did_not_come_through_it_is_refused()
    {
        StreamServer server = Server();
        using var endpoint = Start(server, trustsServer: true);
        SIPURI contact = _registrar.Contact ?? throw new InvalidOperationException("The capture client gave no contact.");

        // Straight to the capture client's own port, from a transport of its own: not the server.
        var transport = new SIPTransport();
        transport.AddSIPChannel(new SIPTCPChannel(new IPEndPoint(IPAddress.Loopback, 0)));
        try
        {
            using var agent = new SIPUserAgent(transport, null);
            SIPResponseStatusCodesEnum? status = null;
            agent.ClientCallFailed += (_, _, response) => status = response?.Status;
            using var peer = new RTCPeerConnection(new RTCConfiguration { X_BindAddress = IPAddress.Loopback });
            await peer.createDataChannel(SipViewerCall.ChannelLabel);
            var call = new SIPCallDescriptor($"sip:capture@127.0.0.1:{contact.ToSIPEndPoint().Port};transport=tcp", null)
            {
                CustomHeaders = [$"{SipEndpoint.ViewerHeader}: Ada%20Admin"], // naming itself, as only the server may
            };
            Assert.False(await agent.Call(call, peer));
            Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, status);
        }
        finally
        {
            transport.Shutdown();
        }

        Assert.Equal(0, server.ClientCount);
        Assert.Equal(0, endpoint.CallCount);
        Assert.Empty(server.Watchers);

        // Only the server's address and port, over the transport registered on, are the server.
        var account = new SipAccount("capture", "sip.example.com", 5060, SipTransportKind.Tcp, TrustsServer: true);
        Func<string, IPAddress[]> resolve = _ => [IPAddress.Parse("10.0.0.2")];
        Assert.True(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.2"), 5060), account, resolve));
        Assert.True(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.2").MapToIPv6(), 5060), account, resolve));
        Assert.False(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.2"), 5070), account, resolve));
        Assert.False(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.udp, IPAddress.Parse("10.0.0.2"), 5060), account, resolve));
        Assert.False(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.3"), 5060), account, resolve));
        Assert.False(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.2"), 5060), account, _ => throw new System.Net.Sockets.SocketException()));

        SipAccount overTls = account with { Port = 5061, Transport = SipTransportKind.Tls };
        Assert.True(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tls, IPAddress.Parse("10.0.0.2"), 5061), overTls, resolve));
        Assert.False(SipEndpoint.IsServer(new SIPEndPoint(SIPProtocolsEnum.tcp, IPAddress.Parse("10.0.0.2"), 5061), overTls, resolve));
    }

    private StreamServer Server() => _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264);

    /// <summary>Who the server lists as watching, by name and how.</summary>
    private static (string Name, ViewerKind Kind)[] Watching(StreamServer server) => [.. server.Watchers.Select(watcher => (watcher.Name, watcher.Kind))];

    private SipEndpoint Start(StreamServer server, bool trustsServer = false)
    {
        var endpoint = new SipEndpoint(new SipAccount("capture", "127.0.0.1", _registrar.Port, SipTransportKind.Tcp, TrustsServer: trustsServer), server);
        endpoint.Start();
        WaitUntil(() => _registrar.Registered is not null && endpoint.IsRegistered, "the capture client to register");
        return endpoint;
    }

    /// <summary>A viewer page in the call's place: a SIPSorcery peer with a data channel, calling through the registrar's connection.</summary>
    internal sealed class StandInCaller : IDisposable
    {
        private readonly StandInRegistrar _registrar;
        private readonly RTCPeerConnection _peer = new(new RTCConfiguration { X_BindAddress = IPAddress.Loopback });
        private readonly SIPUserAgent _agent;
        private readonly BlockingCollection<string> _messages = [];
        private readonly bool _dataChannel;
        private readonly string _from;
        private RTCDataChannel? _channel;

        /// <param name="from">The user of the page's SIP address, in the call's From header (sip-socket.js says viewer).</param>
        public StandInCaller(StandInRegistrar registrar, bool dataChannel = true, string from = "viewer")
        {
            _registrar = registrar;
            _dataChannel = dataChannel;
            _from = from;
            _agent = new SIPUserAgent(registrar.Transport, registrar.Registered);
            _agent.ClientCallFailed += (_, error, response) =>
            {
                Failure = error;
                FailureStatus = response?.Status;
            };
            _agent.OnCallHungup += _ => HungUp = true;
        }

        public string? Failure { get; private set; }

        public SIPResponseStatusCodesEnum? FailureStatus { get; private set; }

        public bool HungUp { get; private set; }

        /// <summary>The capture client's answer (SDP), once the call was answered.</summary>
        public string Answer => _peer.remoteDescription.sdp.ToString();

        /// <summary>Calls the capture client; true once answered with its channel open, false if refused.</summary>
        /// <param name="viewer">What the server would name the page's user in <see cref="SipEndpoint.ViewerHeader"/>, as it is sent; null for no header.</param>
        public bool Call(string? token, string? query = null, string? viewer = null)
        {
            if (_dataChannel)
            {
                _channel = _peer.createDataChannel(SipViewerCall.ChannelLabel).GetAwaiter().GetResult();
                _channel.onmessage += (_, _, data) => _messages.Add(Encoding.UTF8.GetString(data));
            }
            else
            {
                _peer.addTrack(new MediaStreamTrack(new SIPSorceryMedia.Abstractions.AudioFormat(SIPSorceryMedia.Abstractions.SDPWellKnownMediaFormatsEnum.PCMU), MediaStreamStatusEnum.SendRecv));
            }

            var call = new SIPCallDescriptor("sip:capture@127.0.0.1", null)
            {
                From = $"<sip:{_from}@127.0.0.1>",
                CustomHeaders = Headers(token, query, viewer),
            };
            if (!_agent.Call(call, _peer).GetAwaiter().GetResult())
            {
                return false;
            }

            DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
            while (_channel?.readyState != RTCDataChannelState.open)
            {
                Assert.True(DateTime.UtcNow < deadline, "The call's data channel did not open.");
                Thread.Sleep(20);
            }

            return true;
        }

        public void Send(string text) => _channel!.send(text);

        /// <summary>The next message of this type the capture client sent over the channel.</summary>
        public JsonElement NextOfType(string type)
        {
            DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
            while (_messages.TryTake(out string? text, deadline - DateTime.UtcNow > TimeSpan.Zero ? deadline - DateTime.UtcNow : TimeSpan.Zero))
            {
                JsonElement message = JsonDocument.Parse(text).RootElement;
                if (message.TryGetProperty("type", out JsonElement kind) && kind.GetString() == type)
                {
                    return message;
                }
            }

            throw new TimeoutException($"No {type} message came.");
        }

        public void HangUp() => _agent.Hangup();

        public void Dispose()
        {
            if (_agent.IsCallActive)
            {
                _agent.Hangup();
            }

            _peer.Close("test over");
            _peer.Dispose();
            _agent.Dispose();
        }
    }
}
