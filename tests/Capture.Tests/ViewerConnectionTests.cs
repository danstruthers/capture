using System.Net;
using System.Text.Json;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A viewer's connection, through a stand-in for its WebSocket: who is let in, what it is sent and
/// in which order, what it asks for, and when it is let go. JPEG mode unless a test is about WebRTC.
/// </summary>
public sealed class ViewerConnectionTests : IDisposable
{
    private readonly List<StreamServer> _servers = [];

    public void Dispose()
    {
        foreach (StreamServer server in _servers)
        {
            server.Dispose();
        }
    }

    [Fact]
    public void A_viewer_gets_the_state_as_soon_as_it_connects()
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();

        Assert.NotNull(server.Open(socket));

        Assert.Equal("state", socket.NextText().GetProperty("type").GetString());
        Assert.Equal(1, server.ClientCount);
    }

    [Theory]
    [InlineData("", "needs a token")]
    [InlineData("token=not-the-token", "not this capture client's")]
    public void A_client_without_the_right_token_is_told_why_and_let_go(string query, string why)
    {
        StreamServer server = Server(token: "the-right-token");
        var socket = new FakeViewerSocket(query);

        Assert.Null(server.Open(socket));

        JsonElement error = socket.NextText();
        Assert.Equal("error", error.GetProperty("type").GetString());
        Assert.Equal(ErrorCodes.Refused, error.GetProperty("code").GetString());
        Assert.Contains(why, error.GetProperty("message").GetString());
        Assert.True(socket.Disconnected);
        Assert.Equal(0, server.ClientCount);

        Assert.NotNull(server.Open(new FakeViewerSocket("token=the-right-token")));
    }

    [Fact]
    public void No_more_than_the_most_clients_are_let_in_at_once()
    {
        StreamServer server = Server();
        ViewerConnection[] connected = [.. Enumerable.Range(0, StreamServer.MaxClients).Select(_ => server.Open(new FakeViewerSocket())!)];

        var oneTooMany = new FakeViewerSocket();
        Assert.Null(server.Open(oneTooMany));
        Assert.Contains($"{StreamServer.MaxClients} clients", oneTooMany.NextText().GetProperty("message").GetString());

        // Once one leaves, there is room again.
        connected[0].Close("test");
        Assert.NotNull(server.Open(new FakeViewerSocket()));
    }

    [Fact]
    public void A_viewer_can_say_up_front_what_it_wants_and_change_it_later()
    {
        StreamServer server = Server();
        ViewerConnection connection = server.Open(new FakeViewerSocket("select=screen2&audio=0"))!;

        Assert.False(connection.Receives("screen1"));
        Assert.True(connection.Receives("screen2"));
        Assert.False(connection.ReceivesAudio);
        Assert.True(server.WantsJpeg("screen2"));
        Assert.False(server.WantsJpeg("screen1"));

        connection.HandleMessage("""{"type":"select","sources":["screen1"],"audio":true}""");

        Assert.True(connection.Receives("screen1"));
        Assert.False(connection.Receives("screen2"));
        Assert.True(connection.ReceivesAudio);
    }

    [Fact]
    public void A_slow_viewer_gets_the_newest_picture_of_each_stream_not_every_one()
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText(); // the state
        socket.Hold();
        socket.StickNextSend(server); // everything after it waits

        server.SendPicture("screen1", Picture(1));
        server.SendPicture("screen1", Picture(2));
        server.SendPicture("screen2", Picture(3));
        socket.Release();

        byte[][] pictures = [.. socket.Drain().OfType<byte[]>()];
        Assert.Equal(2, pictures.Length);
        Assert.Contains(pictures, picture => picture[^1] == 2);
        Assert.Contains(pictures, picture => picture[^1] == 3);
    }

    [Fact]
    public void A_slow_viewer_keeps_only_the_last_second_of_audio()
    {
        StreamServer server = Server(hasAudio: true);
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText(); // the state
        socket.Hold();
        socket.StickNextSend(server);

        for (int i = 0; i < 60; i++)
        {
            server.SendAudio(new Capture.Audio.AudioFrame { Samples = new short[160], Timestamp = i * 200_000L });
        }

        socket.Release();

        byte[][] audio = [.. socket.Drain().OfType<byte[]>()];
        Assert.Equal(50, audio.Length);
        Assert.Equal(59 * 200_000L, BitConverter.ToInt64(audio[^1], 2)); // the newest one is kept
    }

    [Fact]
    public void A_viewer_that_stops_reading_while_replies_pile_up_is_let_go()
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        socket.NextText(); // the state
        socket.Hold();
        socket.StickNextSend(server);

        for (int i = 0; i < ViewerConnection.MaxQueuedTextMessages + 10; i++)
        {
            connection.SendText("""{"type":"error","message":"filler"}""");
        }

        socket.Release();

        Assert.True(SpinWait.SpinUntil(() => socket.Disconnected, 5000));
        Assert.Equal(0, server.ClientCount);
    }

    [Fact]
    public void A_send_that_fails_ends_the_connection()
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText();

        socket.FailSends = true;
        server.BroadcastState();

        Assert.True(SpinWait.SpinUntil(() => server.ClientCount == 0, 5000));
        Assert.True(socket.Disconnected);
    }

    [Fact]
    public void Closing_twice_closes_once()
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.Close("test");
        connection.Close("test again");

        Assert.Equal(1, socket.Disconnects);
        Assert.Equal(0, server.ClientCount);
        Assert.False(connection.ReceivesAnything);
    }

    [Fact]
    public void With_remote_control_off_a_command_is_refused_and_says_which_request()
    {
        var control = new FakeRemoteControl();
        StreamServer server = Server(control: control, remoteControl: false);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage("""{"type":"command","target":"recording","action":"start","id":7}""");

        JsonElement error = socket.NextOfType("error");
        Assert.Equal(7, error.GetProperty("request").GetInt32());
        Assert.Contains("Remote control is turned off", error.GetProperty("message").GetString());
        Assert.Empty(control.Requests);
    }

    [Fact]
    public void A_command_reaches_the_capture_and_a_refusal_goes_back_with_its_id()
    {
        var control = new FakeRemoteControl();
        StreamServer server = Server(control: control);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage("""{"type":"command","target":"recording","action":"start","id":1}""");
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Start), Assert.Single(control.Requests));

        control.Refusal = "Recording is already running.";
        connection.HandleMessage("""{"type":"configure","frameRate":15,"id":2}""");

        JsonElement error = socket.NextOfType("error");
        Assert.Equal(2, error.GetProperty("request").GetInt32());
        Assert.Equal("Recording is already running.", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("""{"type":"dance"}""", "dance")]
    [InlineData("""{"type":"select","sources":"screen1"}""", "sources")]
    [InlineData("not json", "could not be read")]
    public void A_message_that_cannot_be_used_gets_an_error_and_changes_nothing(string message, string why)
    {
        StreamServer server = Server();
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage(message);

        JsonElement error = socket.NextOfType("error");
        Assert.Contains(why, error.GetProperty("message").GetString());
        Assert.True(connection.Receives("screen1")); // the selection is as it was: everything
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public void The_webrtc_offer_names_the_stream_of_every_video_section()
    {
        StreamServer server = Server(mode: VideoMode.H264, hasAudio: true);
        server.SetSources([Source("screen1", 1), Source("screen2", 2), Source("camera", 100)]);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        JsonElement offer = socket.NextOfType("offer");
        connection.Close("test");

        Dictionary<string, string> sources = offer.GetProperty("sources").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        Assert.Equal(["camera", "screen1", "screen2"], sources.Values.Order());

        // Each mid it names is a video section of the SDP with an H.264 payload type.
        Dictionary<string, int> video = WebRtcPeer.VideoPayloadTypesByMid(offer.GetProperty("sdp").GetString()!);
        Assert.Equal(sources.Keys.Order(), video.Keys.Order());
        Assert.Equal(1, offer.GetProperty("session").GetInt32());
    }

    private StreamServer Server(string? token = null, bool remoteControl = true, VideoMode mode = VideoMode.Jpeg, bool hasAudio = false, FakeRemoteControl? control = null)
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, remoteControl, token);
        var server = new StreamServer(settings, control ?? new FakeRemoteControl(), StreamingState.Streaming, mode, hasAudio);
        server.SetSources([Source("screen1", 1), Source("screen2", 2)]);
        _servers.Add(server);
        return server;
    }

    private static StreamSource Source(string id, int number) => new(id, number, () => { });

    private static JpegFrame Picture(byte marker) => new() { Data = [0xFF, 0xD8, marker], Timestamp = marker };
}
