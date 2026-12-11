using Capture.Output;
using Capture.Video;
using SIPSorcery.Net;

namespace Capture.Tests;

/// <summary>
/// Congestion control in a viewer's WebRTC session (<see cref="WebRtcPeer"/>): RTCP receiver reports,
/// as the browser sends them, drive the estimate, with their loss and their round trip; and a track goes
/// over to the live encoder's frames only at a key frame of them, and back at a key frame of the
/// full stream once the network has recovered. With a SIPSorcery peer on 127.0.0.1 in the browser's
/// place, and congestion control's clock moved by the test.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class WebRtcCongestionTests : IDisposable
{
    private const uint BrowserSsrc = 0x12345678;

    private readonly ManualClock _clock = new(MediaClock.FromSeconds(100));
    private readonly TestStreamServers _servers = new();
    private readonly H264EncoderConfig _live = TestFrames.Config with { Width = 320, Height = 180, BitrateBps = 300_000 };
    private int _liveKeyFramesAsked;
    private int _fullKeyFramesAsked;

    public void Dispose() => _servers.Dispose();

    [Fact]
    public void Receiver_reports_with_loss_bring_the_estimate_down()
    {
        WebRtcPeer peer = NewPeer();
        uint ssrc = peer.SsrcOf("screen1");
        Assert.Equal(TestFrames.Config.BitrateBps, peer.EstimateBps); // a stream of 1 Mbit/s, no sound

        Report(peer, ReceiverReport(ssrc, lost: 0.25)); // a quarter lost, once: it might be a busy moment
        Assert.Equal(1_000_000, peer.EstimateBps);
        Report(peer, ReceiverReport(ssrc, lost: 0.25)); // and again: cut by an eighth
        Assert.Equal(875_000, peer.EstimateBps);
        Report(peer, ReceiverReport(ssrc, lost: 0.25));
        Assert.Equal(765_625, peer.EstimateBps);

        // A report about a stream this session does not have changes nothing.
        Report(peer, ReceiverReport(ssrc + 1, lost: 0.9));
        Assert.Equal(765_625, peer.EstimateBps);

        // No loss: it grows.
        Report(peer, ReceiverReport(ssrc, lost: 0));
        Assert.InRange(peer.EstimateBps!.Value, 826_870, 826_880); // by 8%
        peer.Close("test");
    }

    [Fact]
    public void One_stream_that_loses_much_brings_the_estimate_down_though_the_other_in_the_same_reports_loses_nothing()
    {
        WebRtcPeer peer = NewPeer(Stream("screen1", 1), Stream("screen2", 2));
        uint lossy = peer.SsrcOf("screen1");
        uint clean = peer.SsrcOf("screen2");
        long before = peer.EstimateBps!.Value;

        // Each report covers both: the lossy one first, then the clean one, as a browser may list them.
        Report(peer, ReceiverReport((lossy, 0.25), (clean, 0)));
        Assert.Equal(before, peer.EstimateBps);
        Report(peer, ReceiverReport((lossy, 0.25), (clean, 0))); // a quarter lost, twice in a row: cut by an eighth
        Assert.Equal(before * 7 / 8, peer.EstimateBps);

        // Both clean: it grows again.
        Report(peer, ReceiverReport((lossy, 0), (clean, 0)));
        Assert.True(peer.EstimateBps > before * 7 / 8);
        peer.Close("test");
    }

    [Fact]
    public void A_pause_in_what_a_viewer_is_sent_does_not_reduce_it()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings { Time = _clock });
        server.SetSources([Stream("screen1", 1), Stream("screen2", 2)]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 2);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);
        WebRtcPeer peer = connection.Peer!;
        uint ssrc = peer.SsrcOf("screen1");

        // Only the first stream is sent (the other's picture is still), and some of it lost: the
        // estimate comes down a little, not as far as the reduced streams.
        Send(server, Full, key: true);
        Report(peer, ReceiverReport(ssrc, lost: 0.25));
        Send(server, Full, key: false);
        Report(peer, ReceiverReport(ssrc, lost: 0.25));
        Assert.Equal(875_000, peer.EstimateBps);
        Assert.Empty(server.LiveTargets());

        // Then nothing at all for a while (the first one's picture is still too). The viewer's
        // network has shown nothing new: it stays on the full streams.
        _clock.Advance(TimeSpan.FromSeconds(3));
        Report(peer, ReceiverReport(ssrc, lost: 0));
        Assert.Empty(server.LiveTargets());
        Assert.True(peer.EstimateBps > 875_000);
        connection.Close("test");
    }

    [Fact]
    public void A_round_trip_that_grows_far_beyond_its_lowest_brings_the_estimate_down_without_loss()
    {
        WebRtcPeer peer = NewPeer();
        uint ssrc = peer.SsrcOf("screen1");

        Report(peer, ReceiverReportWithRoundTrip(ssrc, 20));
        Report(peer, ReceiverReportWithRoundTrip(ssrc, 30));
        Assert.Equal(TestFrames.Config.BitrateBps, peer.EstimateBps);

        // A queue builds up on the way: 400 ms where it was 20, in two reports in a row.
        Report(peer, ReceiverReportWithRoundTrip(ssrc, 400));
        Assert.Equal(TestFrames.Config.BitrateBps, peer.EstimateBps);
        Report(peer, ReceiverReportWithRoundTrip(ssrc, 400));
        Assert.Equal(850_000, peer.EstimateBps);
        peer.Close("test");
    }

    [Fact]
    public void A_viewer_whose_network_loses_packets_is_switched_to_the_live_encoder_at_its_key_frame_and_back_at_a_full_key_frame()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings { Time = _clock });
        server.SetSources([Stream()]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 1);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);
        WebRtcPeer peer = connection.Peer!;
        uint ssrc = peer.SsrcOf("screen1");

        // The full stream, from a key frame.
        Send(server, Full, key: true);
        Send(server, Full, key: false);
        Assert.Equal([Full, Full], Received(browser, 2));
        Assert.Empty(server.LiveTargets());

        // The browser reports heavy loss: the viewer should get the live encoder's frames, which are asked for.
        int asked = _liveKeyFramesAsked;
        Report(peer, ReceiverReport(ssrc, lost: 0.5));
        Assert.Empty(server.LiveTargets()); // one report is not enough
        Report(peer, ReceiverReport(ssrc, lost: 0.5));
        Assert.True(_liveKeyFramesAsked > asked, "no key frame was asked of the live encoder");
        int target = Assert.Single(server.LiveTargets()).Value;
        Assert.Equal(peer.EstimateBps, target);

        // Until the live encoder's key frame comes, the full stream goes on; then only the live encoder's.
        Send(server, Reduced, key: false);
        Send(server, Full, key: false);
        Assert.Equal([Full], Received(browser, 1));
        Send(server, Reduced, key: true); // a full frame still waiting to go out would be dropped here: the key frame makes it useless
        Send(server, Full, key: false);
        Send(server, Reduced, key: false);
        Send(server, Full, key: true);
        Send(server, Reduced, key: false);
        Assert.Equal([Reduced, Reduced, Reduced], Received(browser, 3));
        WebRtcStreamInfo info = Assert.Single(connection.DescribeWebRtc()!);
        Assert.Equal(("screen1", true, 320, 180, 300), (info.Source, info.Reduced, info.Width, info.Height, info.BitrateKbps));

        // The network recovers. Not at once: after the hold, and at a key frame of the full stream.
        for (int i = 0; i < 12; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            Send(server, Reduced, key: false); // the viewer still receives the stream
            Report(peer, ReceiverReport(ssrc, lost: 0));
        }

        Assert.All(Received(browser, 12), which => Assert.Equal(Reduced, which));
        Assert.Empty(server.LiveTargets());
        Send(server, Full, key: false);
        Send(server, Reduced, key: false);
        Assert.Equal([Reduced], Received(browser, 1));
        Send(server, Full, key: true);
        Send(server, Reduced, key: false);
        Send(server, Full, key: false);
        Assert.Equal([Full, Full], Received(browser, 2));
        Assert.False(Assert.Single(connection.DescribeWebRtc()!).Reduced);
        connection.Close("test");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_viewer_on_this_pc_gets_the_streams_in_full_however_much_its_browser_says_was_lost_unless_told_otherwise(bool thisPcToo)
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, congestion: new CongestionSettings { Time = _clock, ThisPcToo = thisPcToo });
        server.SetSources([Stream()]);
        using var browser = new StandInBrowser(audio: false, videoTracks: 1);
        var socket = new FakeViewerSocket { FromThisPc = true };
        ViewerConnection connection = server.Open(socket)!;
        browser.Connect(connection, socket);
        WebRtcPeer peer = connection.Peer!;
        uint ssrc = peer.SsrcOf("screen1");

        for (int i = 0; i < 5; i++)
        {
            Report(peer, ReceiverReport(ssrc, lost: 0.5));
        }

        if (thisPcToo)
        {
            Assert.True(peer.EstimateBps < TestFrames.Config.BitrateBps);
        }
        else
        {
            Assert.Null(peer.EstimateBps); // no estimate at all: each frame goes out as it comes, as with --no-congestion-control
        }

        connection.Close("test");
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("::1", "::1", true)]
    [InlineData("127.0.0.1", "192.168.1.10", true)]             // loopback, whatever it connected to
    [InlineData("192.168.1.10", "192.168.1.10", true)]          // this PC's own address
    [InlineData("::ffff:192.168.1.10", "192.168.1.10", true)]   // the same, through a dual-mode socket
    [InlineData("192.168.1.20", "192.168.1.10", false)]         // another PC
    [InlineData("fe80::1", "fe80::2", false)]
    public void A_client_is_on_this_pc_when_it_connects_from_loopback_or_from_the_address_it_connected_to(string remote, string local, bool expected)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = System.Net.IPAddress.Parse(local);
        Assert.Equal(expected, HttpRequests.FromThisPc(context));

        context.Connection.RemoteIpAddress = null;
        Assert.False(HttpRequests.FromThisPc(context));
    }

    private const byte Full = 0xF0;
    private const byte Reduced = 0xE0;

    /// <summary>A stream whose live encoder (as a pipeline's would be) makes <see cref="_live"/>, counting the key frames asked of either.</summary>
    private EncodedStream Stream(string id = "screen1", int number = 1) => new(
        id,
        number,
        () => TestFrames.Config,
        () => Interlocked.Increment(ref _fullKeyFramesAsked),
        () => _live,
        () => Interlocked.Increment(ref _liveKeyFramesAsked));

    /// <summary>A peer of its own, never connected: enough to take reports.</summary>
    private WebRtcPeer NewPeer(params EncodedStream[] streams) =>
        new(1, streams.Length > 0 ? streams : [Stream()], hasAudio: false, new RTCConfiguration(), "packetization-mode=1", "test viewer", _ => { }, (_, _) => { }, new CongestionSettings { Time = _clock });

    /// <summary>A frame of the stream's own encoder (<see cref="Full"/>) or of its live encoder (<see cref="Reduced"/>): one NAL unit whose second byte says which.</summary>
    private static void Send(StreamServer server, byte which, bool key)
    {
        byte[] nal = [(byte)(key ? 0x65 : 0x41), which, 1, 2, 3];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(nal), Timestamp = 0, Duration = 1, IsKeyFrame = key }, which == Reduced ? VideoEncoding.Reduced : VideoEncoding.Full);
    }

    /// <summary>Which encoding each of the next <paramref name="count"/> video packets came from.</summary>
    private static byte[] Received(StandInBrowser browser, int count)
    {
        var which = new byte[count];
        for (int i = 0; i < count; i++)
        {
            RTPPacket packet = browser.NextVideo(TestTimeouts.Patience) ?? throw new Xunit.Sdk.XunitException($"only {i} of {count} video packets arrived");
            which[i] = packet.Payload[1];
        }

        Assert.Null(browser.NextVideo(TimeSpan.FromMilliseconds(200)));
        return which;
    }

    /// <summary>The report as SIPSorcery hands it on: an RTCP compound packet read from its bytes, a second after the last.</summary>
    private void Report(WebRtcPeer peer, byte[] compound)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        peer.OnRtcpReport(SDPMediaTypesEnum.video, new RTCPCompoundPacket(compound));
    }

    /// <summary>A receiver report from the browser about one stream: the share of its packets lost since the last, and no sender report seen yet.</summary>
    private static byte[] ReceiverReport(uint ssrc, double lost) =>
        ReceiverReport((ssrc, lost));

    /// <summary>A receiver report from the browser about several streams at once, in this order.</summary>
    private static byte[] ReceiverReport(params (uint Ssrc, double Lost)[] streams) =>
        new RTCPReceiverReport(BrowserSsrc, [.. streams.Select(stream => new ReceptionReportSample(stream.Ssrc, (byte)Math.Round(stream.Lost * 256), 10, 1000, 0, 0, 0))]).GetBytes();

    /// <summary>
    /// A receiver report without loss that, arriving at <see cref="Report"/>'s time, shows a round
    /// trip of <paramref name="roundTripMs"/>: it names a sender report that went out that long
    /// before plus the quarter of a second the browser says it held it.
    /// </summary>
    private byte[] ReceiverReportWithRoundTrip(uint ssrc, double roundTripMs)
    {
        DateTimeOffset arrives = _clock.GetUtcNow() + TimeSpan.FromSeconds(1);
        DateTimeOffset sent = arrives - TimeSpan.FromMilliseconds(roundTripMs + 250);
        uint lsr = (uint)((ulong)((sent - new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).Ticks / (double)TimeSpan.TicksPerSecond * 65536) & 0xFFFFFFFF);
        return new RTCPReceiverReport(BrowserSsrc, [new ReceptionReportSample(ssrc, 0, 10, 1000, 0, lsr, 65536 / 4)]).GetBytes();
    }
}
