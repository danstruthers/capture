using System.Text.Json;
using Capture.Output;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>
/// Viewers that get VP8 over WebRTC (<see cref="VideoMode.Vp8"/>): their sessions offer VP8 alone,
/// and H.264 viewers' sessions H.264 alone; a VP8 viewer and an H.264 viewer at once each get their
/// own codec, packetized as it should be; a new VP8 viewer, its PLI and a frame its pacer drops ask
/// the stream's VP8 encoder for a key frame, never the recording's; and the VP8 encoder's bit rate
/// follows the lowest estimate among the VP8 viewers. With SIPSorcery peers on 127.0.0.1 in the
/// browsers' place, and congestion control's clock moved by the test.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class WebRtcVp8Tests : IDisposable
{
    private const uint BrowserSsrc = 0x12345678;

    private readonly ManualClock _clock = new(MediaClock.FromSeconds(100));
    private readonly TestStreamServers _servers = new();
    private readonly H264EncoderConfig _vp8 = TestFrames.Config with { BitrateBps = 600_000 };
    private int _fullKeyFramesAsked;
    private int _liveKeyFramesAsked;
    private int _vp8KeyFramesAsked;

    public void Dispose() => _servers.Dispose();

    [Fact]
    public void A_vp8_session_offers_vp8_alone_and_an_h264_session_h264_alone()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264);
        var vp8Socket = new FakeViewerSocket("video=vp8");
        var h264Socket = new FakeViewerSocket();
        ViewerConnection vp8Viewer = server.Open(vp8Socket)!;
        ViewerConnection h264Viewer = server.Open(h264Socket)!;

        JsonElement vp8Offer = vp8Socket.NextOfType("offer");
        JsonElement h264Offer = h264Socket.NextOfType("offer");
        string[] vp8Codecs = VideoCodecs(vp8Offer.GetProperty("sdp").GetString()!);
        string[] h264Codecs = VideoCodecs(h264Offer.GetProperty("sdp").GetString()!);

        Assert.Equal(["VP8", "VP8"], vp8Codecs); // one track for each of screen1 and screen2
        Assert.Equal(["H264", "H264"], h264Codecs);
        Assert.Equal(WebRtcVideoCodec.Vp8, vp8Viewer.Peer!.Codec);
        Assert.Equal(WebRtcVideoCodec.H264, h264Viewer.Peer!.Codec);

        // Each video section's mid is tied to its stream, whichever the codec.
        Assert.Equal(["screen1", "screen2"], vp8Offer.GetProperty("sources").EnumerateObject().Select(source => source.Value.GetString()).Order());

        // Either way the browser is asked to say when it has lost a picture, for each video format.
        foreach ((string sdp, string codec) in (IEnumerable<(string, string)>)[(vp8Offer.GetProperty("sdp").GetString()!, "VP8"), (h264Offer.GetProperty("sdp").GetString()!, "H264")])
        {
            string[] lines = sdp.Split("\r\n");
            int[] payloadTypes = [.. lines.Where(line => line.StartsWith("a=rtpmap:", StringComparison.Ordinal) && line.Contains($" {codec}/", StringComparison.Ordinal)).Select(line => int.Parse(line["a=rtpmap:".Length..line.IndexOf(' ')]))];
            Assert.Equal(2, payloadTypes.Length);
            Assert.All(payloadTypes, payloadType =>
            {
                Assert.Single(lines, $"a=rtcp-fb:{payloadType} nack pli");
                Assert.Single(lines, $"a=rtcp-fb:{payloadType} ccm fir");
                Assert.DoesNotContain($"a=rtcp-fb:{payloadType} nack", lines); // no asking for packets again: none is sent twice
            });
        }

        vp8Viewer.Close("test");
        h264Viewer.Close("test");
    }

    [Fact]
    public void Without_congestion_control_a_browser_that_asks_often_gets_a_key_frame_of_the_recordings_encoder_every_two_seconds_at_most()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings(Enabled: false) { Time = _clock });
        server.SetSources([Stream()]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 1);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);
        WebRtcPeer peer = connection.Peer!;
        uint ssrc = peer.SsrcOf("screen1");
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _fullKeyFramesAsked) > 0, TestTimeouts.Brief), "no key frame was asked for the new viewer");
        int asked = Volatile.Read(ref _fullKeyFramesAsked);

        byte[] pli = new RTCPFeedback(BrowserSsrc, ssrc, PSFBFeedbackTypesEnum.PLI).GetBytes();
        byte[] fir = new RTCPFeedback(BrowserSsrc, ssrc, PSFBFeedbackTypesEnum.FIR).GetBytes();
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. pli]));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. pli]));
        _clock.Advance(TimeSpan.FromSeconds(1));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. fir]));
        Assert.Equal(asked + 1, Volatile.Read(ref _fullKeyFramesAsked));

        _clock.Advance(TimeSpan.FromSeconds(1));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. pli]));
        Assert.Equal(asked + 2, Volatile.Read(ref _fullKeyFramesAsked));
        Assert.Equal(0, Volatile.Read(ref _liveKeyFramesAsked));
        connection.Close("test");
    }

    [Fact]
    public void Two_browsers_that_ask_at_once_get_one_key_frame_of_the_recordings_encoder_between_them()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings(Enabled: false) { Time = _clock });
        server.SetSources([Stream()]);
        var peers = new List<(WebRtcPeer Peer, uint Ssrc, ViewerConnection Connection, StandInBrowser Browser)>();
        for (int i = 0; i < 2; i++)
        {
            var browser = new StandInBrowser(audio: false, videoTracks: 1);
            var socket = new FakeViewerSocket();
            ViewerConnection connection = server.Open(socket)!;
            browser.Connect(connection, socket);
            peers.Add((connection.Peer!, connection.Peer!.SsrcOf("screen1"), connection, browser));
        }

        // Each new viewer had one; then both lose a picture, twice two seconds apart.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _fullKeyFramesAsked) >= 2, TestTimeouts.Brief), "no key frame was asked for the new viewers");
        int asked = Volatile.Read(ref _fullKeyFramesAsked);
        for (int round = 1; round <= 2; round++)
        {
            foreach ((WebRtcPeer peer, uint ssrc, _, _) in peers)
            {
                peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. new RTCPFeedback(BrowserSsrc, ssrc, PSFBFeedbackTypesEnum.PLI).GetBytes()]));
            }

            Assert.Equal(asked + round, Volatile.Read(ref _fullKeyFramesAsked));
            _clock.Advance(ViewerKeyFrames.FullInterval);
        }

        foreach ((_, _, ViewerConnection connection, StandInBrowser browser) in peers)
        {
            connection.Close("test");
            browser.Dispose();
        }
    }

    [Fact]
    public void Key_frame_requests_are_added_to_each_video_format_once_and_nowhere_else()
    {
        string offer = string.Join("\r\n",
            "v=0",
            "m=audio 9 UDP/TLS/RTP/SAVP 111",
            "a=rtpmap:111 OPUS/48000/2",
            "m=video 9 UDP/TLS/RTP/SAVP 100",
            "a=rtpmap:100 H264/90000",
            "a=rtcp-fb:100 nack pli",
            "a=fmtp:100 packetization-mode=1",
            "m=video 9 UDP/TLS/RTP/SAVP 101",
            "a=rtpmap:101 VP8/90000",
            "");

        string with = WebRtcPeer.WithKeyFrameRequests(offer);

        Assert.Equal(
            string.Join("\r\n",
                "v=0",
                "m=audio 9 UDP/TLS/RTP/SAVP 111",
                "a=rtpmap:111 OPUS/48000/2",
                "m=video 9 UDP/TLS/RTP/SAVP 100",
                "a=rtpmap:100 H264/90000",
                "a=rtcp-fb:100 ccm fir",
                "a=rtcp-fb:100 nack pli",
                "a=fmtp:100 packetization-mode=1",
                "m=video 9 UDP/TLS/RTP/SAVP 101",
                "a=rtpmap:101 VP8/90000",
                "a=rtcp-fb:101 nack pli",
                "a=rtcp-fb:101 ccm fir",
                ""),
            with);
        Assert.Equal(with, WebRtcPeer.WithKeyFrameRequests(with));
    }

    [Fact]
    public void Video_dropped_for_a_test_leaves_gaps_in_the_sequence_numbers_as_a_lossy_network_does()
    {
        StreamServer server = _servers.Create(mode: VideoMode.Vp8, congestion: new CongestionSettings(Enabled: false) { DroppedVideo = 0.5 });
        server.SetSources([Stream()]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 1, videoCodec: VideoCodecsEnum.VP8);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);

        // 40 packets' worth, without pacing: about half arrive, numbered as if all had been sent.
        server.SendVideo("screen1", new EncodedVideoFrame { Data = new byte[40 * 1000], Timestamp = 0, Duration = 1, IsKeyFrame = true }, VideoEncoding.Vp8);
        var received = new List<RTPPacket>();
        while (browser.NextVideo(TimeSpan.FromMilliseconds(500)) is { } packet)
        {
            received.Add(packet);
        }

        Assert.InRange(received.Count, 5, 35);
        int span = (ushort)(received[^1].Header.SequenceNumber - received[0].Header.SequenceNumber) + 1;
        Assert.True(span > received.Count, $"{received.Count} packets, numbered across {span}: no gap");
        connection.Close("test");
    }

    [Fact]
    public void A_viewer_that_gets_vp8_is_told_of_a_stream_whose_vp8_encoder_failed_and_one_that_gets_h264_is_not()
    {
        var control = new FakeRemoteControl();
        SourceInfo screen = new("screen1", 1, SourceKind.Screen, "Screen 1", [1], true, 0, 0, 1920, 1080, 1920, 1080, 30, 4000, true, 2, "GDI", "Microsoft H264 Encoder MFT", false, null, Vp8Failed: true);
        control.State = control.State with { Sources = [screen] };
        StreamServer server = _servers.Create(mode: VideoMode.H264, control: control);
        var h264 = new FakeViewerSocket();
        var vp8 = new FakeViewerSocket();
        server.Open(h264);
        server.Open(vp8)!.HandleMessage("""{"type":"select","video":"vp8"}""");

        h264.Drain();
        vp8.Drain();
        server.BroadcastState();
        JsonElement told = vp8.NextOfType("state").GetProperty("sources")[0];
        Assert.Equal(StreamServer.Vp8FailedProblem, told.GetProperty("problem").GetString());
        Assert.False(told.TryGetProperty("vp8Failed", out _)); // what it means is said in the problem

        JsonElement notTold = h264.NextOfType("state").GetProperty("sources")[0];
        Assert.Equal(JsonValueKind.Null, notTold.GetProperty("problem").ValueKind);

        // A problem with the capture itself comes first: it is why there are no pictures at all.
        control.State = control.State with { Sources = [screen with { Problem = "the PC is locked or showing a secure prompt" }] };
        vp8.Drain();
        server.BroadcastState();
        Assert.Equal("the PC is locked or showing a secure prompt", vp8.NextOfType("state").GetProperty("sources")[0].GetProperty("problem").GetString());
    }

    [Fact]
    public void A_viewer_that_chooses_vp8_gets_a_new_session_in_vp8_and_one_in_h264_again_when_it_chooses_that()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        JsonElement first = socket.NextOfType("offer");
        Assert.Equal(["H264", "H264"], VideoCodecs(first.GetProperty("sdp").GetString()!));

        connection.HandleMessage("""{"type":"select","video":"vp8"}""");
        Assert.Equal(first.GetProperty("session").GetInt32(), socket.NextOfType("close").GetProperty("session").GetInt32());
        JsonElement second = socket.NextOfType("offer");
        Assert.Equal(["VP8", "VP8"], VideoCodecs(second.GetProperty("sdp").GetString()!));
        Assert.Equal(VideoMode.Vp8, connection.Mode);

        connection.HandleMessage("""{"type":"select","video":null}""");
        Assert.Equal(["H264", "H264"], VideoCodecs(socket.NextOfType("offer").GetProperty("sdp").GetString()!));
        connection.Close("test");
    }

    [Fact]
    public void A_vp8_viewer_and_an_h264_viewer_at_once_each_get_their_own_codec()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings { Time = _clock });
        server.SetSources([Stream()]);
        using var vp8Browser = new StandInBrowser(audio: false, videoTracks: 1, videoCodec: VideoCodecsEnum.VP8);
        using var h264Browser = new StandInBrowser(audio: false, videoTracks: 1);
        var vp8Socket = new FakeViewerSocket("video=vp8");
        var h264Socket = new FakeViewerSocket();
        ViewerConnection vp8Viewer = server.Open(vp8Socket)!;
        ViewerConnection h264Viewer = server.Open(h264Socket)!;
        vp8Browser.Connect(vp8Viewer, vp8Socket);
        h264Browser.Connect(h264Viewer, h264Socket);
        Assert.Equal(["VP8"], VideoCodecs(vp8Browser.AnswerSdp!));
        Assert.Equal(["H264"], VideoCodecs(h264Browser.AnswerSdp!));

        // The stream's own H.264 and its VP8, as the pipeline hands them on; each viewer gets its own.
        byte[] vp8Frame = [.. Enumerable.Range(0, 3000).Select(i => (byte)i)];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit([0x65, 1, 2, 3]), Timestamp = 0, Duration = 1, IsKeyFrame = true });
        server.SendVideo("screen1", new EncodedVideoFrame { Data = vp8Frame, Timestamp = 0, Duration = 1, IsKeyFrame = true }, VideoEncoding.Vp8);
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit([0x41, 4, 5, 6]), Timestamp = 3000, Duration = 1, IsKeyFrame = false });

        RTPPacket[] h264 = Packets(h264Browser, 2);
        Assert.Equal([0x65, 0x41], h264.Select(packet => (int)packet.Payload[0]));
        Assert.Equal(PayloadType(h264Browser.AnswerSdp!, "H264"), h264[0].Header.PayloadType);

        RTPPacket[] vp8 = Packets(vp8Browser, 3); // 3000 bytes: three packets of at most 1200
        Assert.Equal(PayloadType(vp8Browser.AnswerSdp!, "VP8"), vp8[0].Header.PayloadType);
        Assert.Equal([0x90, 0x80, 0x80], vp8.Select(packet => (int)packet.Payload[0])); // the descriptor, S on the first only
        Assert.Equal([0, 0, 1], vp8.Select(packet => packet.Header.MarkerBit));
        Assert.Equal(vp8Frame, vp8.SelectMany(packet => packet.Payload.Skip(Vp8Packetizer.DescriptorLength)));
        Assert.Single(vp8.Select(packet => packet.Header.Timestamp).Distinct());

        // A second VP8 frame carries the next picture ID.
        server.SendVideo("screen1", new EncodedVideoFrame { Data = [1, 2, 3], Timestamp = 3000, Duration = 1, IsKeyFrame = false }, VideoEncoding.Vp8);
        RTPPacket next = Assert.Single(Packets(vp8Browser, 1));
        Assert.Equal((PictureId(vp8[0].Payload) + 1) % Vp8Packetizer.PictureIdModulo, PictureId(next.Payload));

        vp8Viewer.Close("test");
        h264Viewer.Close("test");
    }

    [Fact]
    public void A_new_vp8_viewer_its_pli_and_a_frame_its_pacer_drops_ask_the_vp8_encoder_for_a_key_frame_never_the_recordings()
    {
        StreamServer server = _servers.Create(mode: VideoMode.Vp8, congestion: new CongestionSettings { Time = _clock });
        server.SetSources([Stream()]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 1, videoCodec: VideoCodecsEnum.VP8);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);
        WebRtcPeer peer = connection.Peer!;
        uint ssrc = peer.SsrcOf("screen1");

        // Connected: a key frame of the VP8 encoder, so that it has pictures straight away.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _vp8KeyFramesAsked) > 0, TestTimeouts.Brief), "no key frame was asked of the VP8 encoder for the new viewer");

        // The browser lost a frame and asks for a key frame.
        int asked = Volatile.Read(ref _vp8KeyFramesAsked);
        _clock.Advance(TimeSpan.FromSeconds(1));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket([.. ReceiverReport(ssrc, 0), .. new RTCPFeedback(BrowserSsrc, ssrc, PSFBFeedbackTypesEnum.PLI).GetBytes()]));
        Assert.Equal(asked + 1, Volatile.Read(ref _vp8KeyFramesAsked));

        // A network that takes little: a frame that would wait too long behind a large key frame is
        // dropped, and the track starts again from a key frame of the VP8 encoder.
        for (int i = 0; i < 10; i++)
        {
            Report(peer, ReceiverReport(ssrc, lost: 0.5));
        }

        Assert.Equal(CongestionController.FloorBps, peer.EstimateBps);
        asked = Volatile.Read(ref _vp8KeyFramesAsked);
        server.SendVideo("screen1", new EncodedVideoFrame { Data = new byte[30_000], Timestamp = 0, Duration = 1, IsKeyFrame = true }, VideoEncoding.Vp8);
        server.SendVideo("screen1", new EncodedVideoFrame { Data = new byte[5_000], Timestamp = 3000, Duration = 1, IsKeyFrame = false }, VideoEncoding.Vp8);
        Assert.Equal(asked + 1, Volatile.Read(ref _vp8KeyFramesAsked));

        Assert.Equal(0, Volatile.Read(ref _fullKeyFramesAsked));
        Assert.Equal(0, Volatile.Read(ref _liveKeyFramesAsked));
        Assert.Empty(server.LiveTargets()); // a VP8 viewer never wants the live H.264 encoder
        connection.Close("test");
    }

    [Fact]
    public void The_vp8_encoder_follows_the_lowest_estimate_among_the_vp8_viewers_whatever_the_h264_viewers_take()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings { Time = _clock });
        server.SetSources([Stream()]);
        using var slowBrowser = new StandInBrowser(audio: false, videoTracks: 1, videoCodec: VideoCodecsEnum.VP8);
        using var localBrowser = new StandInBrowser(audio: false, videoTracks: 1, videoCodec: VideoCodecsEnum.VP8);
        var slowSocket = new FakeViewerSocket("video=vp8");
        var localSocket = new FakeViewerSocket("video=vp8") { FromThisPc = true }; // no congestion control: it takes the stream's own
        ViewerConnection slow = server.Open(slowSocket)!;
        ViewerConnection local = server.Open(localSocket)!;
        ViewerConnection h264 = server.Open(new FakeViewerSocket())!; // its session's estimate is enough here: it needs no browser
        slowBrowser.Connect(slow, slowSocket);
        localBrowser.Connect(local, localSocket);

        // At the start every viewer is reckoned to take the stream in full.
        Assert.Equal(TestFrames.Config.BitrateBps, Assert.Single(server.Vp8Targets()).Value);

        // The slow viewer's network loses packets: the VP8 encoder is to make what it takes.
        uint ssrc = slow.Peer!.SsrcOf("screen1");
        Report(slow.Peer, ReceiverReport(ssrc, lost: 0.25));
        Report(slow.Peer, ReceiverReport(ssrc, lost: 0.25));
        Assert.Equal(875_000, slow.Peer.EstimateBps);
        Assert.Equal(875_000, Assert.Single(server.Vp8Targets()).Value);

        // An H.264 viewer on a worse network changes nothing for VP8.
        uint h264Ssrc = h264.Peer!.SsrcOf("screen1");
        for (int i = 0; i < 4; i++)
        {
            Report(h264.Peer, ReceiverReport(h264Ssrc, lost: 0.5));
        }

        Assert.True(h264.Peer.EstimateBps < 600_000);
        Assert.Equal(875_000, Assert.Single(server.Vp8Targets()).Value);
        Assert.Null(local.Peer!.EstimateBps);

        // The state tells the slow viewer its stream comes in VP8, reduced, at the VP8 encoder's rate.
        WebRtcStreamInfo info = Describe(slow);
        Assert.Equal((WebRtcVideoCodec.Vp8, true, 600), (info.Codec, info.Reduced, info.BitrateKbps));

        // Once the slow viewer has gone, the one left takes the stream in full.
        slow.Close("test");
        Assert.Equal(TestFrames.Config.BitrateBps, Assert.Single(server.Vp8Targets()).Value);

        // And once none watches in VP8, no VP8 encoder is wanted.
        local.Close("test");
        Assert.Empty(server.Vp8Targets());
        h264.Close("test");
    }

    /// <summary>
    /// A stream whose live encoder and VP8 encoder (as a pipeline's would be) make what they make
    /// here (<see cref="_vp8"/> for VP8), counting the key frames asked of each of its encoders.
    /// </summary>
    private EncodedStream Stream() => new(
        "screen1",
        1,
        () => TestFrames.Config,
        () => Interlocked.Increment(ref _fullKeyFramesAsked),
        () => TestFrames.Config with { BitrateBps = 300_000 },
        () => Interlocked.Increment(ref _liveKeyFramesAsked),
        () => _vp8,
        () => Interlocked.Increment(ref _vp8KeyFramesAsked));

    /// <summary>How a stream reaches a viewer, once a frame of it has been offered (the state lists only the streams a viewer is being sent).</summary>
    private WebRtcStreamInfo Describe(ViewerConnection viewer)
    {
        viewer.SendVideo("screen1", new EncodedVideoFrame { Data = [1], Timestamp = 0, Duration = 1, IsKeyFrame = true }, VideoEncoding.Vp8);
        return Assert.Single(viewer.DescribeWebRtc()!);
    }

    /// <summary>The codecs of the video sections of an SDP description, in order: the first of each section's rtpmap lines.</summary>
    private static string[] VideoCodecs(string sdp)
    {
        var codecs = new List<string>();
        bool video = false;
        bool found = false;
        foreach (string line in sdp.Split('\n').Select(line => line.TrimEnd('\r')))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                video = line.StartsWith("m=video", StringComparison.Ordinal);
                found = false;
            }
            else if (video && !found && line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
            {
                codecs.Add(line.Split(' ')[1].Split('/')[0].ToUpperInvariant());
                found = true;
            }
        }

        return [.. codecs];
    }

    /// <summary>The payload type an SDP description gives a codec.</summary>
    private static int PayloadType(string sdp, string codec) =>
        int.Parse(sdp.Split('\n').First(line => line.StartsWith("a=rtpmap:", StringComparison.Ordinal) && line.Contains($" {codec}/", StringComparison.OrdinalIgnoreCase))["a=rtpmap:".Length..].Split(' ')[0]);

    /// <summary>The 15-bit picture ID of a VP8 payload descriptor.</summary>
    private static int PictureId(byte[] payload) => ((payload[2] & 0x7F) << 8) | payload[3];

    /// <summary>The next <paramref name="count"/> video packets, and then no more.</summary>
    private static RTPPacket[] Packets(StandInBrowser browser, int count)
    {
        var packets = new RTPPacket[count];
        for (int i = 0; i < count; i++)
        {
            packets[i] = browser.NextVideo(TestTimeouts.Patience) ?? throw new Xunit.Sdk.XunitException($"only {i} of {count} video packets arrived");
        }

        Assert.Null(browser.NextVideo(TimeSpan.FromMilliseconds(200)));
        return packets;
    }

    /// <summary>The report as SIPSorcery hands it on, a second after the last.</summary>
    private void Report(WebRtcPeer peer, byte[] compound)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket(compound));
    }

    /// <summary>A receiver report from the browser about one stream: the share of its packets lost since the last.</summary>
    private static byte[] ReceiverReport(uint ssrc, double lost) =>
        new RTCPReceiverReport(BrowserSsrc, [new ReceptionReportSample(ssrc, (byte)Math.Round(lost * 256), 10, 1000, 0, 0, 0)]).GetBytes();
}
