using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Capture.Audio;
using Capture.Output;
using Capture.Phone;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// SIP over TLS (--sip ...;transport=tls), as a SIP server on the internet takes it: the capture
/// client registers only with a server whose certificate it trusts and that is the server it asked
/// for (<see cref="SipServerTrust"/>), and the calls' sound and video are SRTP, never plain RTP.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class SipTlsTests : IDisposable
{
    private const string Token = "sip-test-token-1";

    private readonly string _folder = Directory.CreateTempSubdirectory("capture-sip-tls-").FullName;
    private readonly TestAuthority _authority = new();
    private readonly X509Certificate2 _certificate;
    private readonly TestStreamServers _servers = new();
    private readonly StandInRegistrar _registrar;
    private readonly FakeTalkBackOutput _output = new();
    private readonly FakeMicrophone _microphone = new();

    public SipTlsTests()
    {
        _certificate = _authority.Issue("127.0.0.1");
        _registrar = new StandInRegistrar(_certificate);
    }

    private string AuthorityFile => _authority.WritePem(Path.Combine(_folder, "root.crt"));

    public void Dispose()
    {
        _servers.Dispose();
        _registrar.Dispose();
        _certificate.Dispose();
        _authority.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Registers_over_tls_with_a_server_its_authority_vouches_for()
    {
        using SipEndpoint endpoint = Start(Server());
        Assert.Equal(SIPProtocolsEnum.tls, _registrar.Registered!.Protocol);
        Assert.Equal(SIPProtocolsEnum.tls, _registrar.Contact!.Protocol);
    }

    [Theory]
    [InlineData("windows")] // no --sip-ca: the test's authority is not one Windows trusts
    [InlineData("another authority")]
    [InlineData("another name")]
    public void A_server_whose_certificate_is_not_trusted_is_sent_nothing(string what)
    {
        using X509Certificate2 elsewhere = _authority.Issue("sip.example.com");
        using var impostor = new StandInRegistrar(elsewhere);
        using var other = new TestAuthority("another authority");
        (int port, string? authority) = what switch
        {
            "another authority" => (_registrar.Port, other.WritePem(Path.Combine(_folder, "other.crt"))),
            "another name" => (impostor.Port, AuthorityFile),
            _ => (_registrar.Port, null),
        };

        using var endpoint = new SipEndpoint(Account(port, authority), Server());
        endpoint.Start();
        WaitUntil(() => endpoint.CertificateProblem is not null, "the server's certificate to be refused");
        Assert.False(endpoint.IsRegistered);
        Assert.Equal(0, _registrar.Requests + impostor.Requests);
        Assert.Contains(what switch
        {
            "another name" => "for sip.example.com, not 127.0.0.1",
            "another authority" => "--sip-ca",
            _ => "Windows",
        }, endpoint.CertificateProblem);
    }

    [Fact]
    public void The_authority_a_file_names_is_the_only_one_believed_and_dates_and_names_still_count()
    {
        using var trust = new SipServerTrust(Account(5061, AuthorityFile));
        Assert.Null(Check(trust, _certificate));

        using X509Certificate2 expired = _authority.Issue("127.0.0.1", notAfter: DateTimeOffset.Now.AddHours(-1));
        Assert.Contains("expired", Check(trust, expired));
        Assert.Contains("gave no certificate", trust.Check(null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
        Assert.Contains("not 127.0.0.1", Check(trust, _certificate, SslPolicyErrors.RemoteCertificateNameMismatch));

        // One Windows itself would accept is not the file's authority's.
        using var other = new TestAuthority("another authority");
        using X509Certificate2 others = other.Issue("127.0.0.1");
        Assert.Contains("--sip-ca", Check(trust, others, SslPolicyErrors.None));

        // Without a file, what Windows says counts.
        using var windows = new SipServerTrust(Account(5061, null));
        Assert.Null(Check(windows, _certificate, SslPolicyErrors.None));
        Assert.Contains("Windows", Check(windows, _certificate));
    }

    [Fact]
    public void The_authorities_come_from_a_pem_or_a_cer_file_and_one_that_cannot_be_used_says_so()
    {
        using var second = new TestAuthority("another authority");
        string both = Path.Combine(_folder, "both.pem");
        File.WriteAllText(both, $"# two authorities\n{_authority.Pem}\n{second.Pem}\n");
        Assert.Equal(2, SipServerTrust.LoadAuthorities(both).Count);

        string der = Path.Combine(_folder, "root.cer");
        File.WriteAllBytes(der, _authority.Der);
        Assert.Single(SipServerTrust.LoadAuthorities(der));

        string missing = Path.Combine(_folder, "missing.crt");
        Assert.Contains("--sip-ca: ", Assert.Throws<ArgumentException>(() => SipServerTrust.LoadAuthorities(missing)).Message);
        Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => SipServerTrust.LoadAuthorities(missing)).Message);

        string nothing = Path.Combine(_folder, "nothing.crt");
        File.WriteAllText(nothing, "not a certificate");
        Assert.Contains("no certificate", Assert.Throws<ArgumentException>(() => SipServerTrust.LoadAuthorities(nothing)).Message);
    }

    [Fact]
    public void A_phone_that_watches_has_its_media_encrypted_both_ways()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        using var phone = new StandInPhone(_registrar, from: "400001");
        Assert.True(phone.Call(Token), phone.Failure);
        WaitUntil(() => server.ClientCount == 1, "the phone to become a client");
        AssertEncrypted(phone.Answer!, "audio", "video");
        WaitUntil(() => phone.Datagrams.For(SDPMediaTypesEnum.audio).Count > 0 && phone.Datagrams.For(SDPMediaTypesEnum.video).Count > 0, "the way to be opened for what the phone sends");

        server.SendAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = 0 });
        Assert.Equal(160, phone.NextPacket(SDPMediaTypesEnum.audio).Payload.Length);
        byte[] key = [0x65, 0x88, 0x01, 0x02];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, key), Timestamp = 2, Duration = 1, IsKeyFrame = true }, VideoEncoding.Reduced);
        Assert.Equal(7, phone.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);

        for (int i = 0; i < 3; i++)
        {
            phone.SendAudio(Spoken);
        }

        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSound().Samples.Length);

        phone.HangUp();
        WaitUntil(() => server.ClientCount == 0 && endpoint.CallCount == 0, "the phone to be no longer a client");
    }

    [Fact]
    public void A_call_with_plain_rtp_is_refused_whether_to_watch_or_to_ring()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        foreach (bool watch in new[] { true, false })
        {
            using var phone = new StandInPhone(_registrar, from: "400001", encrypted: false);
            Assert.False(phone.Call(token: null, watch: watch));
            Assert.Equal(SIPResponseStatusCodesEnum.NotAcceptableHere, phone.FailureStatus);
            Assert.Contains("encrypted", phone.Failure);
        }

        Assert.Equal(0, server.ClientCount);
        Assert.Empty(endpoint.Line.State.Calls);
    }

    [Fact]
    public async Task A_call_that_rings_is_encrypted_both_ways_and_stays_so_through_holds()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
        line.Answer();
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        AssertEncrypted(caller.Answer!, "audio", "video");
        BothWays(line, caller);

        line.Hold();
        WaitUntil(() => caller.Held, "the caller to be put on hold");
        line.Resume();
        WaitUntil(() => !caller.Held, "the caller to be taken off hold");
        BothWays(line, caller);

        caller.Hold(true);
        WaitUntil(() => line.State.Calls is [{ HeldByOther: true }], "the hold to be seen");
        caller.Hold(false);
        WaitUntil(() => line.State.Calls is [{ HeldByOther: false }], "the hold to end");
        BothWays(line, caller);
    }

    [Fact]
    public void A_call_placed_offers_only_srtp_and_plays_early_media()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var callee = new StandInCallee(_registrar);

        Assert.True(line.Dial("400002"));
        callee.EarlyMedia();
        Assert.Equal(1, callee.Challenges);
        AssertEncrypted(callee.Offer!, "audio", "video");
        Assert.Equal(SIPProtocolsEnum.tls, callee.Invite!.URI.Protocol);

        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Calling, Alerting: true }], "the call's early media");
        WaitUntil(() => callee.Datagrams.For(SDPMediaTypesEnum.audio).Count > 0 && callee.Datagrams.For(SDPMediaTypesEnum.video).Count > 0, "the way to be opened for the early media");
        long id = line.State.Calls[0].Id;
        for (int i = 0; i < 3; i++)
        {
            callee.SendAudio(Spoken);
        }

        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(id).Length);
    }

    [Fact]
    public void A_call_placed_is_encrypted_both_ways_once_answered()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var callee = new StandInCallee(_registrar);

        Assert.True(line.Dial("400002"));
        callee.Ring();
        callee.Answer();
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Connected }], "the call to be answered");
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        _microphone.Speak(Tone());
        Assert.Equal(160, callee.NextPacket(SDPMediaTypesEnum.audio).Payload.Length);

        line.SendDigit('5');
        Assert.True(callee.Tones.TryTake(out byte digit, TestTimeouts.Patience), "The key did not come.");
        Assert.Equal(5, digit);
    }

    [Fact]
    public void The_way_is_opened_more_than_once_as_the_first_packets_may_come_before_the_server_knows_of_the_answer()
    {
        using SipEndpoint endpoint = Start(Server());
        using var phone = new StandInPhone(_registrar, from: "400001");
        Assert.True(phone.Call(Token), phone.Failure);

        // Well before the first interval is over.
        WaitUntil(() => phone.Datagrams.For(SDPMediaTypesEnum.video).Count >= 3, "the way to be opened again");
    }

    [Fact]
    public void A_medium_nothing_is_sent_on_is_kept_open_with_packets_the_far_end_ignores()
    {
        var sending = new object();
        using RTPSession near = SipMedia.Session(encrypted: true);
        using RTPSession far = Media(encrypted: true, IPAddress.Loopback);
        foreach (RTPSession session in new[] { near, far })
        {
            session.addTrack(new MediaStreamTrack(PhoneCall.AudioFormats(), MediaStreamStatusEnum.SendRecv));
            session.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 96, 90000, SipPhoneCall.H264Parameters), MediaStreamStatusEnum.SendRecv));
        }

        var datagrams = new Datagrams(far);
        int understood = 0;
        far.OnRtpPacketReceived += (_, _, _) => understood++;
        IReadOnlyList<byte[]> Came(SDPMediaTypesEnum media) => datagrams.For(media);
        void Expect(int audio, int video)
        {
            WaitUntil(() => Came(SDPMediaTypesEnum.audio).Count >= audio && Came(SDPMediaTypesEnum.video).Count >= video, "the packets to come");
            Thread.Sleep(50);
            Assert.Equal((audio, video), (Came(SDPMediaTypesEnum.audio).Count, Came(SDPMediaTypesEnum.video).Count));
        }

        using var keepAlive = new SipKeepAlive(near, sending, every: Timeout.InfiniteTimeSpan);
        SDP offer = far.CreateOffer(IPAddress.Loopback);
        Assert.Equal(SetDescriptionResultEnum.OK, far.SetLocalDescription(SdpType.offer, offer));
        Assert.Equal(SetDescriptionResultEnum.OK, near.SetRemoteDescription(SdpType.offer, offer));
        SDP answer = near.CreateAnswer(IPAddress.Loopback);
        Assert.Equal(SetDescriptionResultEnum.OK, near.SetLocalDescription(SdpType.answer, answer));
        Assert.Equal(SetDescriptionResultEnum.OK, far.SetRemoteDescription(SdpType.answer, answer));
        far.Start();
        Expect(0, 0);

        // One for each medium as they start, of a payload type neither side has agreed on.
        near.Start();
        Expect(1, 1);
        foreach (SDPMediaTypesEnum media in new[] { SDPMediaTypesEnum.audio, SDPMediaTypesEnum.video })
        {
            int payloadType = Came(media)[0][1] & 0x7F;
            Assert.InRange(payloadType, 96, 127);
            Assert.DoesNotContain(payloadType, far.AudioStream.LocalTrack.Capabilities.Concat(far.VideoStream.LocalTrack.Capabilities).Select(format => format.ID));
        }

        // Then one for a medium on which nothing was sent since.
        near.SendRtpRaw(SDPMediaTypesEnum.audio, new byte[160], 160, 0, 0);
        Expect(2, 1);
        keepAlive.Tick();
        Expect(2, 2);
        keepAlive.Tick();
        Expect(3, 3);
        Assert.Equal(1, understood); // the sound, and none of the others

        // Also while the far end holds the call, when no RTP may be sent: a datagram too short to be any,
        // which a session does not show, but a bare socket does.
        using var port = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)) { Client = { ReceiveTimeout = (int)TestTimeouts.Brief.TotalMilliseconds } };
        near.AudioStream.SetDestination((IPEndPoint)port.Client.LocalEndPoint!, near.AudioStream.ControlDestinationEndPoint);
        near.SetMediaStreamStatus(SDPMediaTypesEnum.audio, MediaStreamStatusEnum.RecvOnly);
        keepAlive.Tick();
        IPEndPoint? from = null;
        Assert.Equal("\r\n\r\n"u8.ToArray(), port.Receive(ref from));
        Assert.Equal(near.AudioStream.GetRTPChannel().RTPPort, from.Port);
        Expect(3, 4);

        near.Close("test over");
        keepAlive.Tick();
        Expect(3, 4);
        far.Close("test over");
    }

    private static byte[] Spoken => [.. Enumerable.Repeat(SIPSorcery.Media.MuLawEncoder.LinearToMuLawSample(2000), 160)];

    private static short[] Tone() =>
        [.. Enumerable.Range(0, PcmFormat.SamplesPerFrame).Select(n => (short)(8000 * Math.Sin(2 * Math.PI * 440 * n / PcmFormat.SampleRate)))];

    /// <summary>That the microphone reaches the caller and the caller's sound is played here.</summary>
    private void BothWays(PhoneLine line, StandInPhone caller)
    {
        caller.Drain();
        _microphone.Speak(Tone());
        Assert.Equal(160, caller.NextPacket(SDPMediaTypesEnum.audio).Payload.Length);

        for (int i = 0; i < 3; i++)
        {
            caller.SendAudio(Spoken);
        }

        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(line.State.Calls[0].Id).Length);
    }

    /// <summary>That the description has these media and no others, each SRTP with its keys in it.</summary>
    private static void AssertEncrypted(SDP description, params string[] kinds)
    {
        Assert.Equal(kinds, description.Media.Select(media => media.Media.ToString()));
        Assert.All(description.Media, media =>
        {
            Assert.Equal("RTP/SAVP", media.Transport);
            Assert.NotEmpty(media.SecurityDescriptions);
        });
    }

    /// <summary>What <paramref name="trust"/> says of a certificate, with Windows' verdict beside it.</summary>
    private static string? Check(SipServerTrust trust, X509Certificate2 certificate, SslPolicyErrors windows = SslPolicyErrors.RemoteCertificateChainErrors)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.Build(certificate);
        return trust.Check(certificate, chain, windows);
    }

    private SipAccount Account(int port, string? authority) =>
        new("capture", "127.0.0.1", port, SipTransportKind.Tls, "secret-1", TrustsServer: true, AuthorityFile: authority);

    private StreamServer Server() =>
        _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, talkBack: _output, phone: new PhoneDevices(_output, _ => _microphone.Open()));

    private SipEndpoint Start(StreamServer server)
    {
        var endpoint = new SipEndpoint(Account(_registrar.Port, AuthorityFile), server);
        endpoint.Start();
        WaitUntil(() => _registrar.Registered is not null && endpoint.IsRegistered, "the capture client to register");
        return endpoint;
    }
}
