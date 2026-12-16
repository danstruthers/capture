using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>
/// A viewer page that talks back (select's "talkBack"): its WebRTC session takes its microphone
/// and camera as well, and what it sends is played and shown at this PC, and goes nowhere else.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class TalkBackWebRtcTests : IDisposable
{
    private readonly TestStreamServers _servers = new();
    private readonly FakeTalkBackOutput _output = new();

    public void Dispose() => _servers.Dispose();

    [Fact]
    public void A_viewer_that_talks_back_is_offered_sound_both_ways_and_a_section_for_its_camera()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true, talkBack: _output);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        // At first only sending: a section for each screen, and the sound.
        Assert.Equal([("audio", "sendonly"), ("video", "sendonly"), ("video", "sendonly")], Directions(socket.NextOfType("offer")));

        connection.HandleMessage("""{"type":"select","audio":true,"talkBack":{"audio":true,"video":true}}""");
        JsonElement offer = socket.NextOfType("offer");
        Assert.Equal([("audio", "sendrecv"), ("video", "sendonly"), ("video", "sendonly"), ("video", "recvonly")], Directions(offer));

        // The camera's section takes VP8 first, then H.264, and carries no stream of the capture client's.
        string camera = Sections(offer.GetProperty("sdp").GetString()!)[^1].Body;
        Assert.Matches("(?s)VP8/90000.*H264/90000", camera);
        Assert.Equal(2, offer.GetProperty("sources").EnumerateObject().Count());

        // Sound only: no section for a camera.
        connection.HandleMessage("""{"type":"select","audio":true,"talkBack":{"audio":true,"video":false}}""");
        Assert.Equal([("audio", "sendrecv"), ("video", "sendonly"), ("video", "sendonly")], Directions(socket.NextOfType("offer")));

        // No longer talking back: as it was at first.
        connection.HandleMessage("""{"type":"select","audio":true}""");
        Assert.Equal([("audio", "sendonly"), ("video", "sendonly"), ("video", "sendonly")], Directions(socket.NextOfType("offer")));
        connection.Close("test");
    }

    [Fact]
    public void A_capture_client_without_sound_still_takes_a_viewers_microphone()
    {
        StreamServer server = _servers.Create(mode: VideoMode.Vp8, hasAudio: false, talkBack: _output);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        Assert.Equal([("video", "sendonly"), ("video", "sendonly")], Directions(socket.NextOfType("offer")));

        connection.HandleMessage("""{"type":"select","audio":false,"talkBack":{"audio":true,"video":true}}""");
        JsonElement offer = socket.NextOfType("offer");
        Assert.Equal([("audio", "recvonly"), ("video", "sendonly"), ("video", "sendonly"), ("video", "recvonly")], Directions(offer));
        Assert.All(Sections(offer.GetProperty("sdp").GetString()!).Skip(1).Take(2), section => Assert.Contains("VP8/90000", section.Body));
        connection.Close("test");
    }

    [Theory]
    [InlineData("""{"type":"select","talkBack":true}""")]
    [InlineData("""{"type":"select","talkBack":{"audio":"yes"}}""")]
    [InlineData("""{"type":"select","talkBack":{"video":1}}""")]
    public void A_talk_back_that_is_not_two_true_or_false_is_refused(string message)
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true, talkBack: _output);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        connection.HandleMessage(message);
        Assert.Contains("talkBack", socket.NextOfType("error").GetProperty("message").GetString());
        connection.Close("test");
    }

    [Fact]
    public void What_a_viewer_sends_back_is_played_and_shown_and_makes_it_one_who_talks_back_until_it_stops()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true, talkBack: _output);
        server.SetSources([]); // only the sound goes out, so the stand-in need answer for no screens
        using var browser = new StandInBrowser(talks: true, sendsVideo: VideoCodecsEnum.VP8);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        socket.NextOfType("offer");
        connection.HandleMessage("""{"type":"select","audio":true,"talkBack":{"audio":true,"video":true}}""");
        browser.Connect(connection, socket);
        long id = Assert.Single(server.Watchers).Id;

        var encoder = new OpusStreamEncoder();
        for (int i = 0; i < 3; i++)
        {
            browser.SendAudio(encoder.Encode(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = i * PcmFormat.FrameDuration }));
        }

        (long caller, short[] samples) = _output.NextSound();
        Assert.Equal((id, PcmFormat.SamplesPerFrame), (caller, samples.Length));

        foreach (byte[] frame in TalkBackCallersTests.Vp8Frames(3))
        {
            browser.SendVideo(frame);
        }

        (long shownFor, string name, DecodedPicture picture) = _output.NextPicture();
        Assert.Equal((id, connection.WatcherName), (shownFor, name));
        Assert.Equal((64, 48), (picture.Width, picture.Height));

        TalkBackState talking = Assert.Single(server.Watchers).TalkingBack!;
        Assert.True(talking.Sound && talking.Video);

        // It stops: its window closes, and what it sent that has not been played yet is dropped.
        connection.HandleMessage("""{"type":"select","audio":true}""");
        Assert.Contains(id, _output.Closed);
        Assert.Contains(id, _output.Silenced);
        Assert.Null(server.TalkBack.StateOf(id));
        connection.Close("test");
    }

    /// <summary>The kind and direction of each media section of an offer, in order.</summary>
    private static (string Media, string Direction)[] Directions(JsonElement offer) =>
        [.. Sections(offer.GetProperty("sdp").GetString()!).Select(section => (section.Media, section.Direction))];

    private static List<(string Media, string Direction, string Body)> Sections(string sdp)
    {
        var sections = new List<(string Media, string Direction, string Body)>();
        foreach (string part in sdp.Split("\nm=").Skip(1))
        {
            string media = part[..part.IndexOf(' ')];
            string direction = new[] { "sendrecv", "sendonly", "recvonly", "inactive" }.FirstOrDefault(d => part.Contains($"a={d}", StringComparison.Ordinal)) ?? "sendrecv";
            sections.Add((media, direction, part));
        }

        return sections;
    }
}
