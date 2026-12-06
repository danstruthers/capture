using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// The stream server listening for real, on a port of 127.0.0.1: what it serves over HTTP and the
/// WebSocket, with a certificate over HTTPS and WSS only, and what each token lets a client do.
/// </summary>
public sealed class WebServerTests : IDisposable
{
    private const string Token = "full-token-0123";
    private const string ViewToken = "view-token-4567";

    private readonly TestStreamServers _servers = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("capture-web-").FullName;
    private readonly FakeRemoteControl _control = new();
    private readonly HttpClient _http;

    public WebServerTests()
    {
        // The test's certificate is its own, self-signed: trusted here and nowhere else.
        _http = new HttpClient(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _servers.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void The_page_the_status_and_the_websocket_share_one_port()
    {
        int port = Start();

        using HttpResponseMessage page = Get($"http://127.0.0.1:{port}/?token={Token}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());

        Assert.Equal(HttpStatusCode.OK, Status($"http://127.0.0.1:{port}/health?token={Token}"));
        Assert.Equal(HttpStatusCode.Forbidden, Status($"http://127.0.0.1:{port}/health"));
        Assert.Equal(HttpStatusCode.NotFound, Status($"http://127.0.0.1:{port}/missing.js"));
        Assert.Equal(HttpStatusCode.NotFound, Status($"http://127.0.0.1:{port}/other", HttpMethod.Post));
        Assert.Equal(HttpStatusCode.NotImplemented, Status($"http://127.0.0.1:{port}/", HttpMethod.Put));

        using ClientWebSocket socket = Connect($"ws://127.0.0.1:{port}/?token={Token}");
        Assert.Equal("state", NextOfType(socket, "state").GetProperty("type").GetString());
    }

    [Fact]
    public void The_overview_page_is_served_and_a_page_from_an_allowed_origin_may_read_the_status()
    {
        const string Overview = "http://supervisor-pc:8081";
        int port = TestStreamServers.FreePort();
        _servers.Create(token: Token, viewToken: ViewToken, control: _control, port: port, allowedOrigins: [Overview]).Start();

        using HttpResponseMessage page = Get($"http://127.0.0.1:{port}/overview");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);

        // The overview served by another capture client reads the free space from /health: allowed
        // only to the origins given with --allow-origin, and only with a token.
        using HttpResponseMessage allowed = GetFrom($"http://127.0.0.1:{port}/health?token={ViewToken}", Overview);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(Overview, allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using HttpResponseMessage otherSite = GetFrom($"http://127.0.0.1:{port}/health?token={ViewToken}", "http://elsewhere.example");
        Assert.Equal(HttpStatusCode.Forbidden, otherSite.StatusCode);
        Assert.False(otherSite.Headers.Contains("Access-Control-Allow-Origin"));

        using HttpResponseMessage noToken = GetFrom($"http://127.0.0.1:{port}/health", Overview);
        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
    }

    [Fact]
    public void A_client_without_the_token_is_told_why_and_disconnected()
    {
        int port = Start();

        using ClientWebSocket socket = Connect($"ws://127.0.0.1:{port}/?token=not-the-token");
        JsonElement error = NextOfType(socket, "error");
        Assert.Equal("refused", error.GetProperty("code").GetString());
        Assert.Contains("not this capture client's", error.GetProperty("message").GetString());
        Assert.Equal(WebSocketMessageType.Close, Receive(socket).MessageType);
    }

    [Fact]
    public void A_page_from_another_site_is_turned_away_before_the_handshake()
    {
        int port = Start();

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "http://evil.example");
        var refused = Assert.ThrowsAny<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token={Token}"), Timeout()).GetAwaiter().GetResult());
        Assert.Contains("403", refused.Message);

        using ClientWebSocket own = Connect($"ws://127.0.0.1:{port}/?token={Token}", origin: $"http://127.0.0.1:{port}");
        NextOfType(own, "state");
    }

    [Fact]
    public void A_port_in_use_is_said_plainly()
    {
        int port = Start();

        StreamServer second = _servers.Create(token: Token, port: port);
        var failed = Assert.Throws<ListenFailedException>(second.Start);
        Assert.Contains($"Port {port} on 127.0.0.1 is in use or not allowed", failed.Message);
        Assert.Contains($"capture --stop --port {port}", failed.Message);
    }

    [Fact]
    public void With_a_certificate_only_https_and_wss_are_served()
    {
        using X509Certificate2 certificate = SelfSignedCertificate();
        int port = Start(certificate);

        Assert.Equal(HttpStatusCode.OK, Status($"https://127.0.0.1:{port}/health?token={Token}"));
        Assert.Equal(HttpStatusCode.OK, Status($"https://127.0.0.1:{port}/"));
        Assert.ThrowsAny<HttpRequestException>(() => Status($"http://127.0.0.1:{port}/health?token={Token}"));

        // The page served over https is its own: its origin is https://.
        using ClientWebSocket socket = Connect($"wss://127.0.0.1:{port}/?token={Token}", origin: $"https://127.0.0.1:{port}");
        Assert.True(NextOfType(socket, "state").GetProperty("remoteControl").GetBoolean());

        var plain = new ClientWebSocket();
        Assert.ThrowsAny<WebSocketException>(() => plain.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token={Token}"), Timeout()).GetAwaiter().GetResult());

        var downgraded = new ClientWebSocket();
        downgraded.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        downgraded.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
        Assert.ThrowsAny<WebSocketException>(() => downgraded.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/?token={Token}"), Timeout()).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Wss_works_over_http2_too()
    {
        using X509Certificate2 certificate = SelfSignedCertificate();
        int port = Start(certificate);

        using var handler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } };
        using var invoker = new HttpMessageInvoker(handler);
        using var socket = new ClientWebSocket();
        socket.Options.HttpVersion = HttpVersion.Version20;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        socket.Options.CollectHttpResponseDetails = true;
        await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/?token={Token}"), invoker, Timeout());

        Assert.Equal(HttpStatusCode.OK, socket.HttpStatusCode); // HTTP/2 answers 200 where HTTP/1.1 switches protocols (101)
        NextOfType(socket, "state");
    }

    [Fact]
    public async Task The_view_only_token_lets_a_client_watch_but_not_control_or_download()
    {
        string file = Path.Combine(_folder, "take-screen1.mp4");
        File.WriteAllBytes(file, new byte[100]);
        _control.Recordings = (_folder, [new RecordedFile(1, file, DateTimeOffset.Now, Finished: true)]);
        int port = Start();

        using ClientWebSocket watcher = Connect($"ws://127.0.0.1:{port}/?token={ViewToken}");
        Assert.False(NextOfType(watcher, "state").GetProperty("remoteControl").GetBoolean());

        Send(watcher, """{"type":"select","sources":["screen1"],"audio":false}""");
        Send(watcher, """{"type":"command","target":"recording","action":"pause","id":3}""");
        JsonElement refused = NextOfType(watcher, "error");
        Assert.Equal(3, refused.GetProperty("request").GetInt32()); // the select was fine; the command was not
        Assert.Contains("view-only", refused.GetProperty("message").GetString());
        Assert.Empty(_control.Requests);

        using ClientWebSocket controller = Connect($"ws://127.0.0.1:{port}/?token={Token}");
        Assert.True(NextOfType(controller, "state").GetProperty("remoteControl").GetBoolean());

        // Over HTTP: the status with either token; the recordings and control requests with the full one only.
        Assert.Equal(HttpStatusCode.OK, Status($"http://127.0.0.1:{port}/health?token={ViewToken}"));
        Assert.Equal(HttpStatusCode.OK, Status($"http://127.0.0.1:{port}/metrics?token={ViewToken}"));
        Assert.Equal(HttpStatusCode.Forbidden, Status($"http://127.0.0.1:{port}/recordings?token={ViewToken}"));
        Assert.Equal(HttpStatusCode.Forbidden, Status($"http://127.0.0.1:{port}/recordings/1?token={ViewToken}"));
        Assert.Equal(HttpStatusCode.OK, Status($"http://127.0.0.1:{port}/recordings?token={Token}"));

        using HttpResponseMessage download = Get($"http://127.0.0.1:{port}/recordings/1?token={Token}");
        Assert.Equal(100, (await download.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal("video/mp4", download.Content.Headers.ContentType?.MediaType);

        const string Pause = """{"type":"command","target":"recording","action":"pause","reason":"pci"}""";
        Assert.Equal(HttpStatusCode.Forbidden, Post($"http://127.0.0.1:{port}/control?token={ViewToken}", Pause));
        Assert.Empty(_control.Requests);
        Assert.Equal(HttpStatusCode.NoContent, Post($"http://127.0.0.1:{port}/control?token={Token}", Pause));
        Assert.Single(_control.Requests);
    }

    [Fact]
    public void A_certificate_file_that_cannot_serve_https_is_refused_saying_why()
    {
        using X509Certificate2 created = CreateSelfSigned();
        string pfx = Path.Combine(_folder, "server.pfx");
        File.WriteAllBytes(pfx, created.Export(X509ContentType.Pfx, "right-password"));

        using (X509Certificate2 loaded = ServerCertificate.FromFile(pfx, "right-password"))
        {
            Assert.True(loaded.HasPrivateKey);
        }

        Assert.Contains("password", Assert.Throws<ArgumentException>(() => ServerCertificate.FromFile(pfx, "wrong-password")).Message);
        Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => ServerCertificate.FromFile(Path.Combine(_folder, "missing.pfx"), null)).Message);

        // The certificate alone, without its private key.
        string publicOnly = Path.Combine(_folder, "public.pfx");
        using (X509Certificate2 certificateOnly = X509CertificateLoader.LoadCertificate(created.RawData))
        {
            File.WriteAllBytes(publicOnly, new X509Certificate2Collection(certificateOnly).Export(X509ContentType.Pkcs12, "pw")!);
        }

        Assert.Contains("no private key", Assert.Throws<ArgumentException>(() => ServerCertificate.FromFile(publicOnly, "pw")).Message);
        Assert.Contains("no certificate with the thumbprint", Assert.Throws<ArgumentException>(() => ServerCertificate.FromStore(new string('0', 40))).Message);
    }

    [Fact]
    public void A_certificate_out_of_its_dates_is_warned_about()
    {
        using X509Certificate2 certificate = CreateSelfSigned();

        Assert.Null(ServerCertificate.DateWarning(certificate, DateTime.Now));
        Assert.Contains("expired", ServerCertificate.DateWarning(certificate, DateTime.Now.AddDays(60)));
        Assert.Contains("valid only from", ServerCertificate.DateWarning(certificate, DateTime.Now.AddDays(-60)));
    }

    /// <summary>Starts a server with both tokens on a free port, with the certificate if given; returns the port.</summary>
    private int Start(X509Certificate2? certificate = null)
    {
        int port = TestStreamServers.FreePort();
        _servers.Create(token: Token, viewToken: ViewToken, control: _control, port: port, certificate: certificate).Start();
        return port;
    }

    /// <summary>A certificate for 127.0.0.1 and localhost, loaded as the capture client loads one (from a .pfx file).</summary>
    private X509Certificate2 SelfSignedCertificate()
    {
        using X509Certificate2 created = CreateSelfSigned();
        string pfx = Path.Combine(_folder, $"{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(pfx, created.Export(X509ContentType.Pfx, "test-password"));
        return ServerCertificate.FromFile(pfx, "test-password");
    }

    private static X509Certificate2 CreateSelfSigned()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=capture test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false)); // server authentication
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
    }

    private static CancellationToken Timeout() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private HttpResponseMessage Get(string url) => _http.GetAsync(url).GetAwaiter().GetResult();

    /// <summary>A GET as a page from <paramref name="origin"/> makes it (fetch, across origins).</summary>
    private HttpResponseMessage GetFrom(string url, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Origin", origin);
        return _http.SendAsync(request).GetAwaiter().GetResult();
    }

    private HttpStatusCode Status(string url, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        using HttpResponseMessage response = _http.SendAsync(request).GetAwaiter().GetResult();
        return response.StatusCode;
    }

    private HttpStatusCode Post(string url, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpResponseMessage response = _http.PostAsync(url, content).GetAwaiter().GetResult();
        return response.StatusCode;
    }

    /// <param name="origin">The Origin header to send, as a browser would; none (as a program) unless given.</param>
    private static ClientWebSocket Connect(string url, string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        socket.ConnectAsync(new Uri(url), Timeout()).GetAwaiter().GetResult();
        return socket;
    }

    private static void Send(ClientWebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, Timeout()).GetAwaiter().GetResult();

    private static (WebSocketMessageType MessageType, byte[] Data) Receive(ClientWebSocket socket)
    {
        var message = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            WebSocketReceiveResult received = socket.ReceiveAsync(buffer, Timeout()).GetAwaiter().GetResult();
            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage || received.MessageType == WebSocketMessageType.Close)
            {
                return (received.MessageType, message.ToArray());
            }
        }
    }

    /// <summary>The next text message of a type ("state", "error"), skipping others and pictures.</summary>
    private static JsonElement NextOfType(ClientWebSocket socket, string type)
    {
        while (true)
        {
            (WebSocketMessageType kind, byte[] data) = Receive(socket);
            Assert.NotEqual(WebSocketMessageType.Close, kind);
            if (kind == WebSocketMessageType.Text)
            {
                JsonElement message = JsonDocument.Parse(data).RootElement.Clone();
                if (message.TryGetProperty("type", out JsonElement found) && found.GetString() == type)
                {
                    return message;
                }
            }
        }
    }
}
