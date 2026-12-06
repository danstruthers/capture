using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A viewer's connection, through a stand-in for its WebSocket: who is let in, what it is sent and
/// in which order, what it asks for, and when it is let go. JPEG mode unless a test is about WebRTC.
/// </summary>
public sealed class ViewerConnectionTests : IDisposable
{
    private readonly TestStreamServers _servers = new();

    public void Dispose() => _servers.Dispose();

    [Fact]
    public void A_viewer_gets_the_state_as_soon_as_it_connects()
    {
        StreamServer server = _servers.Create();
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
        StreamServer server = _servers.Create(token: "the-right-token");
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
        StreamServer server = _servers.Create();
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
        StreamServer server = _servers.Create();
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
        StreamServer server = _servers.Create();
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
    public void A_viewer_that_asks_for_fewer_pictures_gets_the_newest_one_at_its_rate()
    {
        StreamServer server = _servers.Create();
        var socket = new FakeViewerSocket("select=&audio=0&video=jpeg");
        ViewerConnection connection = server.Open(socket)!;
        socket.NextText(); // the state

        // Two pictures a second at most, as an overview of several PCs might ask.
        connection.HandleMessage("""{"type":"select","sources":["screen1"],"audio":false,"video":"jpeg","maxFps":2}""");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        server.SendPicture("screen1", Picture(1));
        Assert.Equal(1, NextPicture(socket)[^1]); // the first goes at once

        server.SendPicture("screen1", Picture(2));
        server.SendPicture("screen1", Picture(3));
        Assert.Equal(3, NextPicture(socket)[^1]); // the newest, when its turn comes; the one before it never
        Assert.InRange(clock.ElapsedMilliseconds, 400, 3000);
        Assert.DoesNotContain(socket.Drain(), message => message is byte[]);

        // Without maxFps, every picture goes as it comes again.
        connection.HandleMessage("""{"type":"select","sources":["screen1"],"audio":false,"video":"jpeg"}""");
        server.SendPicture("screen1", Picture(4));
        Assert.Equal(4, NextPicture(socket)[^1]);
        clock.Restart();
        server.SendPicture("screen1", Picture(5));
        Assert.Equal(5, NextPicture(socket)[^1]);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 300);
    }

    [Fact]
    public void A_slow_viewer_keeps_only_the_last_second_of_audio()
    {
        StreamServer server = _servers.Create(hasAudio: true);
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText(); // the state
        socket.Hold();
        socket.StickNextSend(server);

        for (int i = 0; i < 60; i++)
        {
            server.SendAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = i * PcmFormat.FrameDuration });
        }

        socket.Release();

        byte[][] audio = [.. socket.Drain().OfType<byte[]>()];
        Assert.Equal(50, audio.Length);
        Assert.Equal(59 * PcmFormat.FrameDuration, BitConverter.ToInt64(audio[^1], 2)); // the newest one is kept
        Assert.All(audio, message => Assert.Equal(ViewerProtocol.MediaHeaderLength + (StreamFormat.SamplesPerFrame * 2), message.Length)); // at 8 kHz
    }

    [Fact]
    public void A_viewer_that_stops_reading_while_replies_pile_up_is_let_go()
    {
        StreamServer server = _servers.Create();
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

        Assert.True(SpinWait.SpinUntil(() => socket.Disconnected, TestTimeouts.Brief));
        Assert.Equal(0, server.ClientCount);
    }

    [Fact]
    public void A_viewer_that_stops_taking_what_is_sent_is_let_go_though_its_connection_is_still_there()
    {
        StreamServer server = _servers.Create(stuckSendLimit: TimeSpan.FromMilliseconds(300));
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText(); // the state
        socket.Hold();
        socket.StickNextSend(server); // the send waits, as for a browser that stopped reading

        server.BroadcastState();
        Assert.Equal(1, server.ClientCount); // not after a moment

        Thread.Sleep(500);
        server.BroadcastState();
        Assert.Equal(0, server.ClientCount);
        Assert.True(socket.DisconnectedWithoutWaiting, "closing it would wait behind the stuck send");
        socket.Release();
    }

    [Fact]
    public void A_send_that_fails_ends_the_connection()
    {
        StreamServer server = _servers.Create();
        var socket = new FakeViewerSocket();
        server.Open(socket);
        socket.NextText();

        socket.FailSends = true;
        server.BroadcastState();

        Assert.True(SpinWait.SpinUntil(() => server.ClientCount == 0, TestTimeouts.Brief));
        Assert.True(socket.Disconnected);
    }

    [Fact]
    public void Closing_twice_closes_once()
    {
        StreamServer server = _servers.Create();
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
        StreamServer server = _servers.Create(control: control, remoteControl: false);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage("""{"type":"command","target":"recording","action":"start","id":7}""");

        JsonElement error = socket.NextOfType("error");
        Assert.Equal(7, error.GetProperty("request").GetInt32());
        Assert.Contains("Remote control is turned off", error.GetProperty("message").GetString());
        Assert.Empty(control.Requests);
    }

    [Fact]
    public void A_viewer_with_the_view_only_token_watches_and_is_told_it_cannot_control()
    {
        var control = new FakeRemoteControl();
        StreamServer server = _servers.Create(token: "the-full-token", viewToken: "the-view-token", control: control);
        var watcher = new FakeViewerSocket("token=the-view-token");
        var controller = new FakeViewerSocket("token=the-full-token");
        ViewerConnection watching = server.Open(watcher)!;
        Assert.True(server.Open(controller)!.MayControl);
        Assert.False(watching.MayControl);

        // Its state says it cannot control, so that its page shows no controls; every state after it too.
        Assert.False(watcher.NextOfType("state").GetProperty("remoteControl").GetBoolean());
        Assert.True(controller.NextOfType("state").GetProperty("remoteControl").GetBoolean());
        server.BroadcastState();
        Assert.False(watcher.NextOfType("state").GetProperty("remoteControl").GetBoolean());
        Assert.True(controller.NextOfType("state").GetProperty("remoteControl").GetBoolean());

        // It chooses what it watches, but a request to change the capture is refused.
        watching.HandleMessage("""{"type":"select","sources":["screen2"],"audio":false}""");
        watching.HandleMessage("""{"type":"redact","action":"clear","id":4}""");
        JsonElement error = watcher.NextOfType("error");
        Assert.Equal(4, error.GetProperty("request").GetInt32());
        Assert.Contains("view-only token", error.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("code").ValueKind); // refused, not turned away: it stays connected
        Assert.Empty(control.Requests);
        Assert.True(watching.Receives("screen2"));
        Assert.False(watching.Receives("screen1"));
        Assert.False(watcher.Disconnected);
    }

    [Fact]
    public void A_command_reaches_the_capture_and_a_refusal_goes_back_with_its_id()
    {
        var control = new FakeRemoteControl();
        StreamServer server = _servers.Create(control: control);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage("""{"type":"command","target":"recording","action":"start","id":1}""");
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Start), Assert.Single(control.Requests));

        control.Refusal = "Recording is already running.";
        connection.HandleMessage("""{"type":"configure","frameRate":15,"id":2}""");

        JsonElement error = socket.NextOfType("error");
        Assert.Equal(2, error.GetProperty("request").GetInt32());
        Assert.Equal("Recording is already running.", error.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("code").ValueKind); // understood, then refused
    }

    [Theory]
    [InlineData("""{"type":"dance"}""", "dance")]
    [InlineData("""{"type":"dance","id":4}""", "dance")]
    [InlineData("""{"type":"select","sources":"screen1"}""", "sources")]
    [InlineData("""{"type":"command","target":"kettle","action":"start","id":5}""", "kettle")]
    [InlineData("""{"type":"configure","frameRate":"fast"}""", "frame rate")]
    [InlineData("not json", "could not be read")]
    public void A_message_that_cannot_be_used_gets_an_invalid_error_and_changes_nothing(string message, string why)
    {
        var control = new FakeRemoteControl();
        StreamServer server = _servers.Create(control: control);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage(message);

        JsonElement error = socket.NextOfType("error");
        Assert.Contains(why, error.GetProperty("message").GetString());
        Assert.Equal(ErrorCodes.Invalid, error.GetProperty("code").GetString()); // with or without an id
        Assert.True(connection.Receives("screen1")); // the selection is as it was: everything
        Assert.Empty(control.Requests);
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public void Each_viewer_gets_its_video_in_its_own_mode_whatever_the_others_do()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true);
        var webrtc = new FakeViewerSocket();
        var pictures = new FakeViewerSocket("video=jpeg");
        ViewerConnection h264Viewer = server.Open(webrtc)!;
        ViewerConnection jpegViewer = server.Open(pictures)!;

        Assert.Equal(VideoMode.H264, h264Viewer.Mode);
        Assert.Equal(VideoMode.Jpeg, jpegViewer.Mode);
        webrtc.NextOfType("offer");

        // The JPEG viewer gets pictures and PCM over the WebSocket, and no WebRTC session.
        server.SendPicture("screen1", Picture(1));
        server.SendAudio(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = 0 });
        List<object> sent = pictures.Drain();
        Assert.Contains(sent, message => message is byte[] { Length: > 0 } bytes && bytes[0] == ViewerProtocol.PictureMessage);
        Assert.Contains(sent, message => message is byte[] { Length: > 0 } bytes && bytes[0] == ViewerProtocol.AudioMessage);
        Assert.DoesNotContain(sent, message => message is string text && text.Contains("\"offer\""));
        Assert.DoesNotContain(webrtc.Drain(), message => message is byte[]); // nothing over the WebSocket for the WebRTC viewer

        // Only the JPEG viewer's mode asks for pictures; the other's H.264 waits for its WebRTC session.
        Assert.True(server.WantsJpeg("screen1"));
        Assert.False(server.WantsH264("screen1"));
    }

    [Fact]
    public void A_viewer_can_switch_its_own_mode_and_back_and_the_servers_mode_is_the_default()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        JsonElement first = socket.NextOfType("offer");

        connection.HandleMessage("""{"type":"select","sources":["screen1"],"audio":true,"video":"jpeg"}""");
        Assert.Equal(VideoMode.Jpeg, connection.Mode);
        Assert.Equal(first.GetProperty("session").GetInt32(), socket.NextOfType("close").GetProperty("session").GetInt32()); // its WebRTC session ends
        Assert.True(server.WantsJpeg("screen1"));

        // Back to following the capture client: a new WebRTC session.
        connection.HandleMessage("""{"type":"select","sources":["screen1"],"audio":true,"video":null}""");
        Assert.Equal(VideoMode.H264, connection.Mode);
        Assert.Equal(first.GetProperty("session").GetInt32() + 1, socket.NextOfType("offer").GetProperty("session").GetInt32());
        connection.Close("test");

        // A viewer that says nothing follows the capture client's mode when it changes.
        StreamServer jpegServer = _servers.Create(mode: VideoMode.Jpeg);
        ViewerConnection follower = jpegServer.Open(new FakeViewerSocket())!;
        Assert.Equal(VideoMode.Jpeg, follower.Mode);
        jpegServer.SetMode(VideoMode.H264);
        Assert.Equal(VideoMode.H264, follower.Mode);
    }

    [Theory]
    [InlineData("""{"type":"select","video":"vp8"}""")]
    [InlineData("""{"type":"select","video":1}""")]
    public void A_video_mode_that_does_not_exist_is_refused(string message)
    {
        StreamServer server = _servers.Create();
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        connection.HandleMessage(message);

        Assert.Contains("video has to be", socket.NextOfType("error").GetProperty("message").GetString());
        Assert.Equal(VideoMode.Jpeg, connection.Mode);
    }

    [Fact]
    public void The_webrtc_offer_names_the_stream_of_every_video_section()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true);
        server.SetSources([TestFrames.Stream("screen1", 1), TestFrames.Stream("screen2", 2), TestFrames.Stream("camera", 100)]);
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

    private static JpegFrame Picture(byte marker) => new() { Data = [0xFF, 0xD8, marker], Timestamp = marker };

    /// <summary>The next picture sent to the viewer, skipping text messages; throws if none comes in time.</summary>
    private static byte[] NextPicture(FakeViewerSocket socket)
    {
        while (true)
        {
            if (socket.Next() is byte[] { Length: > 0 } message && message[0] == ViewerProtocol.PictureMessage)
            {
                return message;
            }
        }
    }
}
