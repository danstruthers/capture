using System.Net;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The stream server's checks that need no network: who may connect, the addresses it names, and reading its own WebRTC offers.</summary>
public sealed class StreamServerTests : IDisposable
{
    private static readonly IReadOnlySet<string> ThisPc = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CAPTURE-PC", "capture-pc.home.example" };

    private readonly TestStreamServers _servers = new();

    public void Dispose() => _servers.Dispose();

    /// <param name="host">How the browser reached the capture client: the request's Host header.</param>
    [Theory]
    [InlineData(null, "localhost:8081", true)]                                  // not a browser: no Origin header
    [InlineData("http://localhost:8081", "localhost:8081", true)]               // the page this capture client served
    [InlineData("http://LocalHost:8081", "localhost:8081", true)]
    [InlineData("http://127.0.0.1:8081", "127.0.0.1:8081", true)]
    [InlineData("http://[::1]:8081", "[::1]:8081", true)]
    [InlineData("http://192.168.1.20:8081", "192.168.1.20:8081", true)]         // from another PC, by address
    [InlineData("http://capture-pc:8081", "capture-pc:8081", true)]             // ... or by this PC's name
    [InlineData("http://capture-pc.home.example:8081", "capture-pc.home.example:8081", true)]
    [InlineData("http://evil.example:8081", "evil.example:8081", false)]        // a site whose name was pointed at this PC
    [InlineData("http://loopback:8081", "loopback:8081", false)]                // another machine could answer to that name
    [InlineData("http://localhost:5174", "localhost:8081", false)]              // another page on this PC
    [InlineData("https://localhost:8081", "localhost:8081", false)]             // not what this capture client serves
    [InlineData("http://localhost:8081", null, false)]
    [InlineData("null", "localhost:8081", false)]                               // a sandboxed page
    [InlineData("file:///C:/viewer/index.html", "localhost:8081", false)]
    public void Only_the_page_this_capture_client_serves_may_connect_unless_allowed(string? origin, string? host, bool allowed)
    {
        Assert.Equal(allowed, ViewerAccess.IsOriginAllowed(origin, host, [], ThisPc));
    }

    [Fact]
    public void Other_origins_can_be_allowed_one_by_one_or_all_at_once()
    {
        Assert.True(ViewerAccess.IsOriginAllowed("http://192.168.1.20:8000", "192.168.1.20:8081", ["http://192.168.1.20:8000"], ThisPc));
        Assert.True(ViewerAccess.IsOriginAllowed("HTTP://192.168.1.20:8000", "192.168.1.20:8081", ["http://192.168.1.20:8000"], ThisPc));
        Assert.False(ViewerAccess.IsOriginAllowed("http://192.168.1.21:8000", "192.168.1.20:8081", ["http://192.168.1.20:8000"], ThisPc));
        Assert.True(ViewerAccess.IsOriginAllowed("https://anywhere.example", "localhost:8081", ["*"], ThisPc));
        Assert.True(ViewerAccess.IsOriginAllowed("http://evil.example:8081", "evil.example:8081", ["http://evil.example:8081"], ThisPc));
    }

    [Theory]
    [InlineData("https://localhost:8081", "localhost:8081", true)]
    [InlineData("https://192.168.1.20:8081", "192.168.1.20:8081", true)]
    [InlineData("https://capture-pc:8081", "capture-pc:8081", true)]
    [InlineData("http://localhost:8081", "localhost:8081", false)]          // not what this capture client serves now
    [InlineData("https://evil.example:8081", "evil.example:8081", false)]
    public void Served_over_https_the_page_is_its_own_by_its_https_origin(string origin, string host, bool allowed)
    {
        Assert.Equal(allowed, ViewerAccess.IsOriginAllowed(origin, host, [], ThisPc, secure: true));
    }

    [Fact]
    public void The_full_token_gives_every_right_and_the_view_only_token_watching()
    {
        StreamSettings both = Settings(token: "full-token-0123", viewToken: "view-token-4567");
        Assert.Equal(ViewerRights.Control, ViewerAccess.IdentityOf("full-token-0123", both).Rights);
        Assert.Equal(ViewerRights.Watch, ViewerAccess.IdentityOf("view-token-4567", both).Rights);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf(null, both).Rights);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf("view-token-456", both).Rights);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf(string.Empty, both).Rights);

        // Without tokens anyone who passes the other checks may do everything, as before.
        Assert.Equal(ViewerRights.Control, ViewerAccess.IdentityOf(null, Settings(token: null, viewToken: null)).Rights);
        Assert.Equal(ViewerRights.Control, ViewerAccess.IdentityOf("anything", Settings(token: null, viewToken: null)).Rights);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf(null, Settings(token: "full-token-0123", viewToken: null)).Rights);
    }

    [Fact]
    public void The_view_only_token_lets_a_client_in()
    {
        StreamServer server = _servers.Create(token: "full-token-0123", viewToken: "view-token-4567");

        Assert.Null(server.Admit("full-token-0123"));
        Assert.Null(server.Admit("view-token-4567"));
        Assert.Contains("needs a token", server.Admit(null));
        Assert.Contains("not this capture client's", server.Admit("view-token-4567x"));
    }

    private static StreamSettings Settings(string? token, string? viewToken) =>
        new(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: true, token, viewToken);

    [Fact]
    public void This_pc_is_known_by_its_computer_name()
    {
        Assert.Contains(Environment.MachineName, ViewerAccess.ThisPcNames);
    }

    [Theory]
    [InlineData("/", "text/html")]
    [InlineData("/index.html", "text/html")]
    [InlineData("/viewer.js", "text/javascript")]
    [InlineData("/protocol.js", "text/javascript")]
    [InlineData("/viewer.css", "text/css")]
    [InlineData("/theme.css", "text/css")]
    [InlineData("/theme.js", "text/javascript")]
    [InlineData("/overview", "text/html")]
    [InlineData("/overview.html", "text/html")]
    [InlineData("/overview.js", "text/javascript")]
    public void The_viewer_page_is_built_in(string path, string contentType)
    {
        var file = ViewerPage.Find(path);
        Assert.NotNull(file);
        Assert.StartsWith(contentType, file.Value.ContentType);
        Assert.NotEmpty(file.Value.Content);
    }

    [Fact]
    public void Every_file_of_the_page_is_built_in_and_nothing_else_is_served()
    {
        // Each module the page loads has to be there, or the page breaks only in the browser.
        string[] onDisk = [.. Directory.GetFiles(Path.Combine(SourceFolder(), "src", "Capture", "wwwroot")).Select(Path.GetFileName).Order()!];
        Assert.Equal(onDisk, ViewerPage.Names.Order());

        Assert.Null(ViewerPage.Find("/capture.json"));
        Assert.Null(ViewerPage.Find("/../capture.dll"));
        Assert.Null(ViewerPage.Find("/missing.js"));
    }

    private static string SourceFolder()
    {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Capture.sln")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The source folder (with Capture.sln) was not found above the test's folder.");
    }

    [Fact]
    public void With_a_token_only_clients_that_give_it_are_let_in()
    {
        StreamServer open = _servers.Create(token: null, mode: VideoMode.H264);
        StreamServer guarded = _servers.Create(token: "s3cret-token", mode: VideoMode.H264);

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
        string[] tokens = [.. Enumerable.Range(0, 20).Select(_ => ViewerAccess.NewToken())];

        Assert.Equal(tokens.Length, tokens.Distinct().Count());
        Assert.All(tokens, token => Assert.Matches("^[A-Za-z0-9_-]{22}$", token)); // 128 bits
        Assert.All(tokens, token => Assert.Equal(token, Uri.EscapeDataString(token)));
    }

    [Fact]
    public void Listening_on_every_address_names_each_one_viewers_can_use()
    {
        Assert.Equal(new (string, string?)[] { ("http://127.0.0.1:8081/", null) }, ServerAddresses.ViewerAddresses(IPAddress.Loopback, 8081));
        Assert.Equal(new (string, string?)[] { ("http://192.168.1.20:8081/", null) }, ServerAddresses.ViewerAddresses(IPAddress.Parse("192.168.1.20"), 8081));

        IReadOnlyList<(string Url, string? Adapter)> all = ServerAddresses.ViewerAddresses(IPAddress.Any, 8081);
        Assert.Equal(("http://127.0.0.1:8081/", "this PC"), all[0]);
        Assert.All(all.Skip(1), address => Assert.Matches(@"^http://\d+\.\d+\.\d+\.\d+:8081/$", address.Url));
        Assert.All(all.Skip(1), address => Assert.False(string.IsNullOrEmpty(address.Adapter)));

        // With a certificate the page is served over HTTPS only, and the addresses say so.
        Assert.Equal(new (string, string?)[] { ("https://192.168.1.20:8081/", null) }, ServerAddresses.ViewerAddresses(IPAddress.Parse("192.168.1.20"), 8081, secure: true));
        Assert.All(ServerAddresses.ViewerAddresses(IPAddress.Any, 8081, secure: true), address => Assert.StartsWith("https://", address.Url));
    }

    [Fact]
    public void Media_goes_through_the_one_adapter_the_server_listens_on_and_otherwise_through_any()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.20"), ServerAddresses.MediaBindAddress(IPAddress.Parse("192.168.1.20")));
        Assert.Null(ServerAddresses.MediaBindAddress(IPAddress.Any));
        Assert.Null(ServerAddresses.MediaBindAddress(IPAddress.IPv6Any));
        Assert.Null(ServerAddresses.MediaBindAddress(IPAddress.Loopback)); // a browser on this PC may use any of its addresses
    }

    [Fact]
    public void Offer_sdp_maps_each_video_section_to_its_payload_type()
    {
        // The shape of an offer the capture client makes for two screens and audio (abridged).
        const string sdp = "v=0\r\n" +
            "a=group:BUNDLE 0 1 2\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111 0 101\r\n" +
            "a=mid:0\r\n" +
            "a=rtpmap:111 OPUS/48000/2\r\n" +
            "a=fmtp:111 minptime=10;useinbandfec=1\r\n" +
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
