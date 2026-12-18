using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;
using Capture.Phone;
using Capture.TalkBack;
using Capture.Video;

namespace Capture.Tests;

/// <summary>Makes stream servers for tests, not started unless the test starts them and offering screen1 and screen2, and disposes of every one it made.</summary>
internal sealed class TestStreamServers : IDisposable
{
    private readonly List<StreamServer> _servers = [];

    /// <summary>A server for 127.0.0.1 (port 8081 unless given), streaming, whose capture side is <paramref name="control"/> or else a <see cref="FakeRemoteControl"/>.</summary>
    /// <param name="viewToken">The view-only token, if there is one.</param>
    /// <param name="certificate">The certificate to serve HTTPS and WSS with, if any.</param>
    /// <param name="allowedOrigins">The origins given with --allow-origin; none unless given.</param>
    /// <param name="people">The people file, if there is one.</param>
    /// <param name="congestion">How WebRTC sessions cope with slow networks; as they do unless given.</param>
    /// <param name="talkBack">Where what viewers and phones send back would be played and shown; kept and forgotten unless given.</param>
    /// <param name="phone">What the capture client's phone plays, shows and listens with; nothing unless given.</param>
    /// <param name="stun">The STUN server (--stun), if there is one.</param>
    public StreamServer Create(
        string? token = null,
        bool remoteControl = true,
        VideoMode mode = VideoMode.Jpeg,
        bool hasAudio = false,
        IRemoteControl? control = null,
        TimeSpan? stuckSendLimit = null,
        int port = 8081,
        string? viewToken = null,
        X509Certificate2? certificate = null,
        IReadOnlyList<string>? allowedOrigins = null,
        PeopleFile? people = null,
        CongestionSettings? congestion = null,
        ITalkBackOutput? talkBack = null,
        PhoneDevices? phone = null,
        string? stun = null)
    {
        var settings = new StreamSettings(IPAddress.Loopback, port, allowedOrigins ?? [], stun, H264Profile.Baseline, remoteControl, token, viewToken, certificate, people, congestion);
        var server = new StreamServer(settings, control ?? new FakeRemoteControl(), StreamingState.Streaming, mode, hasAudio)
        {
            StuckSendLimit = stuckSendLimit ?? TimeSpan.FromSeconds(10),
            TalkBack = new TalkBackCallers(talkBack ?? new FakeTalkBackOutput()),
            Phone = phone ?? PhoneDevices.None,
        };
        server.SetSources([TestFrames.Stream("screen1", 1), TestFrames.Stream("screen2", 2)]);
        _servers.Add(server);
        return server;
    }

    /// <summary>A TCP port on 127.0.0.1 that nothing listens on just now.</summary>
    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        foreach (StreamServer server in _servers)
        {
            server.Dispose();
        }
    }
}
