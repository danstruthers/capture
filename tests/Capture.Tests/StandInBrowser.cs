using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>
/// A SIPSorcery peer on 127.0.0.1 in a browser's place: it answers a viewer's offer with an audio
/// track that takes Opus and G.711, or G.711 only, and as many H.264 (or VP8) video tracks as asked,
/// trades ICE candidates over the viewer's socket, and keeps the audio and video packets it receives.
/// </summary>
internal sealed class StandInBrowser : IDisposable
{
    private readonly RTCPeerConnection _peer = new(new RTCConfiguration { X_BindAddress = IPAddress.Loopback });
    private readonly BlockingCollection<RTPPacket> _audio = [];
    private readonly BlockingCollection<RTPPacket> _video = [];
    private readonly CancellationTokenSource _stop = new();
    private Task? _pump;
    private readonly bool _talksOpus;
    private uint _audioTimestamp;

    /// <param name="takesOpus">Whether its audio track takes Opus as well as G.711.</param>
    /// <param name="audio">Whether it has an audio track at all.</param>
    /// <param name="videoTracks">How many video tracks it receives: as many as the offer has.</param>
    /// <param name="videoCodec">What its video tracks take: H.264 unless VP8 is given.</param>
    /// <param name="talks">Whether it sends its microphone back (as Opus, or G.711 if it takes no Opus): its audio track sends as well as receives.</param>
    /// <param name="sendsVideo">The codec of its camera, sent back on a video track of its own after those it receives; none unless given.</param>
    public StandInBrowser(bool takesOpus = true, bool audio = true, int videoTracks = 0, VideoCodecsEnum videoCodec = VideoCodecsEnum.H264, bool talks = false, VideoCodecsEnum? sendsVideo = null)
    {
        _talksOpus = takesOpus;
        if (audio)
        {
            List<AudioFormat> formats = takesOpus
                ? [new AudioFormat(AudioCodecsEnum.OPUS, WebRtcAudio.OpusPayloadType, 48000, 2, WebRtcAudio.OpusParameters), new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)]
                : [new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)];
            _peer.addTrack(new MediaStreamTrack(formats, talks ? MediaStreamStatusEnum.SendRecv : MediaStreamStatusEnum.RecvOnly));
        }

        for (int i = 0; i < videoTracks; i++)
        {
            VideoFormat format = videoCodec == VideoCodecsEnum.VP8 ? new VideoFormat(VideoCodecsEnum.VP8, 96, 90000) : new VideoFormat(VideoCodecsEnum.H264, 96, 90000, "packetization-mode=1");
            _peer.addTrack(new MediaStreamTrack(format, MediaStreamStatusEnum.RecvOnly));
        }

        if (sendsVideo is { } camera)
        {
            VideoFormat format = camera == VideoCodecsEnum.VP8 ? new VideoFormat(VideoCodecsEnum.VP8, 96, 90000) : new VideoFormat(VideoCodecsEnum.H264, 96, 90000, "packetization-mode=1");
            _peer.addTrack(new MediaStreamTrack(format, MediaStreamStatusEnum.SendOnly));
        }

        _peer.OnRtpPacketReceived += (_, media, packet) => (media == SDPMediaTypesEnum.audio ? _audio : _video).Add(packet);
    }

    /// <summary>The SDP of the offer it last answered.</summary>
    public string? OfferSdp { get; private set; }

    /// <summary>The SDP of its last answer.</summary>
    public string? AnswerSdp { get; private set; }

    /// <summary>Answers the offer, and returns once both sides of the session are connected.</summary>
    public void Connect(ViewerConnection connection, FakeViewerSocket socket)
    {
        JsonElement offer = socket.NextOfType("offer");
        int session = offer.GetProperty("session").GetInt32();
        OfferSdp = offer.GetProperty("sdp").GetString();
        Assert.Equal(SetDescriptionResultEnum.OK, _peer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = OfferSdp }));

        _peer.onicecandidate += candidate =>
        {
            if (candidate is not null)
            {
                connection.HandleMessage(ViewerProtocol.Candidate(candidate.toJSON(), session));
            }
        };

        RTCSessionDescriptionInit answer = _peer.createAnswer();
        _peer.setLocalDescription(answer).GetAwaiter().GetResult();
        AnswerSdp = answer.sdp;
        connection.HandleMessage(JsonSerializer.Serialize(new { type = "answer", sdp = answer.sdp, session }));

        // The capture client's candidates, as they come.
        _pump = Task.Run(() =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    JsonElement message = socket.NextText(200);
                    if (message.TryGetProperty("candidate", out _) && RTCIceCandidateInit.TryParse(message.GetRawText(), out RTCIceCandidateInit? init))
                    {
                        _peer.addIceCandidate(init);
                    }
                }
                catch (TimeoutException)
                {
                }
            }
        });

        DateTime deadline = DateTime.UtcNow + TestTimeouts.Patience;
        while (connection.Peer is not { IsConnected: true } || _peer.connectionState != RTCPeerConnectionState.connected)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The WebRTC session did not connect (capture client: {(connection.Peer?.IsConnected == true ? "connected" : "not connected")}, browser: {_peer.connectionState}).");
            Thread.Sleep(20);
        }
    }

    /// <summary>The first <paramref name="count"/> audio packets received.</summary>
    public RTPPacket[] WaitForAudio(int count)
    {
        var packets = new List<RTPPacket>();
        while (packets.Count < count)
        {
            Assert.True(_audio.TryTake(out RTPPacket? packet, TimeSpan.FromSeconds(5)), $"Only {packets.Count} audio packets arrived.");
            packets.Add(packet);
        }

        return [.. packets];
    }

    /// <summary>The next video packet received, or null if none comes within <paramref name="timeout"/>.</summary>
    public RTPPacket? NextVideo(TimeSpan timeout) => _video.TryTake(out RTPPacket? packet, timeout) ? packet : null;

    /// <summary>Sends 20 ms of its microphone, in Opus if it takes that (as browsers do) or else G.711. (SIPSorcery's own SendAudio would pick G.711.)</summary>
    public void SendAudio(byte[] payload, uint duration = 960)
    {
        _peer.SendRtpRaw(SDPMediaTypesEnum.audio, payload, _audioTimestamp, 0, _talksOpus ? WebRtcAudio.OpusPayloadType : 0);
        _audioTimestamp += duration;
    }

    /// <summary>Sends a frame of its camera, 1/30 s after the one before, on its own video track (the last).</summary>
    public void SendVideo(byte[] frame) => _peer.VideoStreamList[^1].SendVideo(3000, frame);

    public void Dispose()
    {
        _stop.Cancel();
        _pump?.Wait(TimeSpan.FromSeconds(2));
        _peer.Close("test over");
        _peer.Dispose();
    }
}

/// <summary>
/// The tests that connect a <see cref="StandInBrowser"/> run one at a time: several WebRTC sessions
/// setting up at once on a busy machine can take longer than the tests wait.
/// </summary>
[CollectionDefinition(Name)]
public sealed class StandInBrowserCollection
{
    public const string Name = "Stand-in browser";
}
