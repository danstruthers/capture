using System.Net;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>Makes stream servers for tests, never started and offering screen1 and screen2, and disposes of every one it made.</summary>
internal sealed class TestStreamServers : IDisposable
{
    private readonly List<StreamServer> _servers = [];

    /// <summary>A server for 127.0.0.1:8081, streaming, whose capture side is <paramref name="control"/> or else a <see cref="FakeRemoteControl"/>.</summary>
    public StreamServer Create(
        string? token = null,
        bool remoteControl = true,
        VideoMode mode = VideoMode.Jpeg,
        bool hasAudio = false,
        IRemoteControl? control = null,
        TimeSpan? stuckSendLimit = null)
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, remoteControl, token);
        var server = new StreamServer(settings, control ?? new FakeRemoteControl(), StreamingState.Streaming, mode, hasAudio)
        {
            StuckSendLimit = stuckSendLimit ?? TimeSpan.FromSeconds(10),
        };
        server.SetSources([TestFrames.Stream("screen1", 1), TestFrames.Stream("screen2", 2)]);
        _servers.Add(server);
        return server;
    }

    public void Dispose()
    {
        foreach (StreamServer server in _servers)
        {
            server.Dispose();
        }
    }
}
