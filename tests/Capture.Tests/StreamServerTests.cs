using System.Net;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The stream server's checks that need no network: who may connect, the addresses it names, and reading its own WebRTC offers.</summary>
public sealed class StreamServerTests
{
    [Theory]
    [InlineData(null, true)]                          // not a browser: no Origin header
    [InlineData("http://localhost:5174", true)]
    [InlineData("http://127.0.0.1:5174", true)]
    [InlineData("https://[::1]:8443", true)]
    [InlineData("http://LocalHost:5174", true)]
    [InlineData("http://127.0.0.2:5174", true)]       // all of 127.x is this PC
    [InlineData("http://localhost.example.com", false)] // looks local, is not
    [InlineData("http://loopback:5174", false)]       // a name: another machine could answer to it
    [InlineData("http://192.168.1.20:5174", false)]
    [InlineData("null", false)]                       // a sandboxed page
    [InlineData("file:///C:/viewer/index.html", false)]
    public void Only_pages_served_from_this_machine_may_connect_unless_allowed(string? origin, bool allowed)
    {
        Assert.Equal(allowed, StreamServer.IsOriginAllowed(origin, []));
    }

    [Fact]
    public void Other_origins_can_be_allowed_one_by_one_or_all_at_once()
    {
        Assert.True(StreamServer.IsOriginAllowed("http://192.168.1.20:5174", ["http://192.168.1.20:5174"]));
        Assert.True(StreamServer.IsOriginAllowed("HTTP://192.168.1.20:5174", ["http://192.168.1.20:5174"]));
        Assert.False(StreamServer.IsOriginAllowed("http://192.168.1.21:5174", ["http://192.168.1.20:5174"]));
        Assert.True(StreamServer.IsOriginAllowed("https://anywhere.example", ["*"]));
    }

    [Fact]
    public void With_a_token_only_clients_that_give_it_are_let_in()
    {
        StreamServer open = Server(token: null);
        StreamServer guarded = Server(token: "s3cret-token");

        Assert.Null(open.Admit(null));
        Assert.Null(open.Admit("anything"));
        Assert.Null(guarded.Admit("s3cret-token"));
        Assert.Contains("needs a token", guarded.Admit(null));
        Assert.Contains("not this capture client's", guarded.Admit("s3cret-tokeN"));
        Assert.Contains("not this capture client's", guarded.Admit("s3cret-token-and-more"));
        Assert.Contains("not this capture client's", guarded.Admit(string.Empty));
    }

    [Fact]
    public void A_made_up_token_is_long_new_each_time_and_fit_for_an_address()
    {
        string[] tokens = [.. Enumerable.Range(0, 20).Select(_ => StreamServer.NewToken())];

        Assert.Equal(tokens.Length, tokens.Distinct().Count());
        Assert.All(tokens, token => Assert.Matches("^[A-Za-z0-9_-]{22}$", token)); // 128 bits
        Assert.All(tokens, token => Assert.Equal(token, Uri.EscapeDataString(token)));
    }

    private static StreamServer Server(string? token) =>
        new(new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: true, token), null!, StreamingState.Streaming, VideoMode.H264, hasAudio: false);

    [Fact]
    public void Listening_on_every_address_names_each_one_viewers_can_use()
    {
        Assert.Equal(new (string, string?)[] { ("ws://127.0.0.1:8081/", null) }, StreamServer.ViewerAddresses(IPAddress.Loopback, 8081));
        Assert.Equal(new (string, string?)[] { ("ws://192.168.1.20:8081/", null) }, StreamServer.ViewerAddresses(IPAddress.Parse("192.168.1.20"), 8081));

        IReadOnlyList<(string Url, string? Adapter)> all = StreamServer.ViewerAddresses(IPAddress.Any, 8081);
        Assert.Equal(("ws://127.0.0.1:8081/", "this PC"), all[0]);
        Assert.All(all.Skip(1), address => Assert.Matches(@"^ws://\d+\.\d+\.\d+\.\d+:8081/$", address.Url));
        Assert.All(all.Skip(1), address => Assert.False(string.IsNullOrEmpty(address.Adapter)));
    }

    [Fact]
    public void Media_goes_through_the_one_adapter_the_server_listens_on_and_otherwise_through_any()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.20"), StreamServer.MediaBindAddress(IPAddress.Parse("192.168.1.20")));
        Assert.Null(StreamServer.MediaBindAddress(IPAddress.Any));
        Assert.Null(StreamServer.MediaBindAddress(IPAddress.IPv6Any));
        Assert.Null(StreamServer.MediaBindAddress(IPAddress.Loopback)); // a browser on this PC may use any of its addresses
    }

    [Fact]
    public void Offer_sdp_maps_each_video_section_to_its_payload_type()
    {
        // The shape of an offer the capture client makes for two screens and audio (abridged).
        const string sdp = "v=0\r\n" +
            "a=group:BUNDLE 0 1 2\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 0 101\r\n" +
            "a=mid:0\r\n" +
            "a=rtpmap:0 PCMU/8000\r\n" +
            "a=rtpmap:101 telephone-event/8000\r\n" +
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\n" +
            "a=mid:1\r\n" +
            "a=rtpmap:96 H264/90000\r\n" +
            "a=fmtp:96 packetization-mode=1\r\n" +
            "m=video 9 UDP/TLS/RTP/SAVPF 97\r\n" +
            "a=mid:2\r\n" +
            "a=rtpmap:97 H264/90000\r\n";

        Dictionary<string, int> payloadTypes = WebRtcPeer.VideoPayloadTypesByMid(sdp);

        Assert.Equal(2, payloadTypes.Count);
        Assert.Equal(96, payloadTypes["1"]);
        Assert.Equal(97, payloadTypes["2"]);
    }
}
