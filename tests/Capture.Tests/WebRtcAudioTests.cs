using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Concentus.Structs;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Capture.Tests;

/// <summary>
/// The sound viewers get over WebRTC: Opus at 48 kHz (<see cref="OpusStreamEncoder"/>), offered
/// ahead of G.711, and each session sent the codec it agreed on.
/// </summary>
public sealed class WebRtcAudioTests : IDisposable
{
    private const double Amplitude = 6_000; // of each of the two tones

    private readonly TestStreamServers _servers = new();

    public void Dispose() => _servers.Dispose();

    [Fact]
    public void Each_frame_becomes_one_opus_packet_that_decodes_back_to_the_same_sound()
    {
        var encoder = new OpusStreamEncoder();
#pragma warning disable CS0618 // Concentus's managed decoder, as the encoder is its managed encoder
        var decoder = new OpusDecoder(PcmFormat.SampleRate, PcmFormat.Channels);
#pragma warning restore CS0618
        const int frames = 25; // half a second
        short[] input = Chord(frames * PcmFormat.SamplesPerFrame);
        short[] output = new short[input.Length];

        for (int i = 0; i < frames; i++)
        {
            var frame = new AudioFrame
            {
                Samples = input[(i * PcmFormat.SamplesPerFrame)..((i + 1) * PcmFormat.SamplesPerFrame)],
                Timestamp = i * PcmFormat.FrameDuration,
            };
            byte[] packet = encoder.Encode(frame);

            // About 48 kbit/s: 120 bytes for 20 ms, give or take what variable bit rate does.
            Assert.InRange(packet.Length, 20, 400);
            Assert.Equal(PcmFormat.SamplesPerFrame, decoder.Decode(packet, output.AsSpan(i * PcmFormat.SamplesPerFrame), PcmFormat.SamplesPerFrame));
        }

        // Past the first frames, the decoded sound is the same at the same level, delayed by the
        // codec's look-ahead (6.5 ms, 312 samples, in this mode).
        int start = 5 * PcmFormat.SamplesPerFrame;
        int lag = Enumerable.Range(0, 480).MaxBy(lag => Correlation(output, input, start, lag));
        Assert.InRange(lag, 250, 400);
        Assert.InRange(Correlation(output, input, start, lag), 0.98, 1.0);
        double level = Rms(output.AsSpan(start)) / Rms(input.AsSpan(start - lag, input.Length - start));
        Assert.InRange(level, 0.9, 1.1);
    }

    [Fact]
    public void Rtp_time_advances_960_a_frame_in_opus_and_160_in_g711_and_wraps()
    {
        const uint timestampBase = uint.MaxValue - 1000;
        for (int i = 0; i < 4; i++)
        {
            long time = i * PcmFormat.FrameDuration;
            long next = time + PcmFormat.FrameDuration;
            Assert.Equal(960u, unchecked(WebRtcAudio.RtpTimestamp(WebRtcAudioCodec.Opus, timestampBase, next) - WebRtcAudio.RtpTimestamp(WebRtcAudioCodec.Opus, timestampBase, time)));
            Assert.Equal(160u, unchecked(WebRtcAudio.RtpTimestamp(WebRtcAudioCodec.G711, timestampBase, next) - WebRtcAudio.RtpTimestamp(WebRtcAudioCodec.G711, timestampBase, time)));
        }
    }

    [Fact]
    public void The_offer_lists_opus_at_48_khz_first_and_g711_after_it()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        string sdp = socket.NextOfType("offer").GetProperty("sdp").GetString()!;
        connection.Close("test");

        string[] lines = [.. sdp.Split("\r\n")];
        string audio = Assert.Single(lines, line => line.StartsWith("m=audio ", StringComparison.Ordinal));
        string[] payloadTypes = audio.Split(' ')[3..];
        Assert.Equal("111", payloadTypes[0]);
        Assert.Equal("0", payloadTypes[1]);
        Assert.Contains(lines, line => line.Equals("a=rtpmap:111 opus/48000/2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("a=fmtp:111 minptime=10;useinbandfec=1", lines);
        Assert.Contains("a=rtpmap:0 PCMU/8000", lines);

        // The video tracks' payload types go round Opus's and telephone-event's.
        Assert.DoesNotContain(111, WebRtcPeer.VideoPayloadTypesByMid(sdp).Values);
    }

    [Fact]
    public void The_video_payload_types_go_round_the_audio_ones_however_many_streams_there_are()
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true);
        server.SetSources([.. Enumerable.Range(1, 20).Select(n => TestFrames.Stream($"screen{n}", n))]);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;
        string sdp = socket.NextOfType("offer").GetProperty("sdp").GetString()!;
        connection.Close("test");

        int[] video = [.. WebRtcPeer.VideoPayloadTypesByMid(sdp).Values.Order()];
        Assert.Equal(20, video.Length);
        Assert.DoesNotContain(WebRtcAudio.OpusPayloadType, video);
        Assert.DoesNotContain(101, video);
        Assert.Equal(video.Length, video.Distinct().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_session_is_sent_the_codec_its_browser_agreed_on(bool browserTakesOpus)
    {
        StreamServer server = _servers.Create(mode: VideoMode.H264, hasAudio: true);
        server.SetSources([]); // only the audio, so the stand-in browser need not answer for video
        using var browser = new StandInBrowser(browserTakesOpus);
        var socket = new FakeViewerSocket();
        ViewerConnection connection = server.Open(socket)!;

        browser.Connect(connection, socket);
        WebRtcAudioCodec expected = browserTakesOpus ? WebRtcAudioCodec.Opus : WebRtcAudioCodec.G711;
        Assert.Equal(expected, connection.WebRtcAudioCodec);

        short[] chord = Chord(10 * PcmFormat.SamplesPerFrame);
        for (int i = 0; i < 10; i++)
        {
            server.SendAudio(new AudioFrame
            {
                Samples = chord[(i * PcmFormat.SamplesPerFrame)..((i + 1) * PcmFormat.SamplesPerFrame)],
                Timestamp = (i + 50) * PcmFormat.FrameDuration,
            });
        }

        RTPPacket[] packets = browser.WaitForAudio(10);
        connection.Close("test");

        Assert.All(packets, packet => Assert.Equal(browserTakesOpus ? WebRtcAudio.OpusPayloadType : 0, packet.Header.PayloadType));
        uint step = unchecked(packets[1].Header.Timestamp - packets[0].Header.Timestamp);
        Assert.Equal(browserTakesOpus ? 960u : 160u, step);
        if (browserTakesOpus)
        {
            Assert.All(packets, packet => Assert.InRange(packet.Payload.Length, 20, 400));
        }
        else
        {
            Assert.All(packets, packet => Assert.Equal(StreamFormat.SamplesPerFrame, packet.Payload.Length));
        }
    }

    /// <summary>
    /// 440 Hz and 1 kHz together: unlike one tone, the sum repeats only every 25 ms, so the delay
    /// through the codec can be found by matching the two.
    /// </summary>
    private static short[] Chord(int samples) =>
        [.. Enumerable.Range(0, samples).Select(n => (short)Math.Round(Amplitude * (Math.Sin(2 * Math.PI * 440 * n / PcmFormat.SampleRate) + Math.Sin(2 * Math.PI * 1000 * n / PcmFormat.SampleRate))))];

    private static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }

    /// <summary>The normalized correlation of the output from <paramref name="start"/> with the input <paramref name="lag"/> samples earlier.</summary>
    private static double Correlation(short[] output, short[] input, int start, int lag)
    {
        double product = 0;
        double outputEnergy = 0;
        double inputEnergy = 0;
        for (int n = start; n < output.Length; n++)
        {
            product += (double)output[n] * input[n - lag];
            outputEnergy += (double)output[n] * output[n];
            inputEnergy += (double)input[n - lag] * input[n - lag];
        }

        return product / Math.Sqrt(outputEnergy * inputEnergy);
    }

    /// <summary>
    /// A SIPSorcery peer on 127.0.0.1 in the browser's place: it answers the viewer's offer with an
    /// audio track that takes Opus and G.711, or G.711 only, trades ICE candidates over the
    /// viewer's socket, and keeps the audio packets it receives.
    /// </summary>
    private sealed class StandInBrowser : IDisposable
    {
        private readonly RTCPeerConnection _peer = new(new RTCConfiguration { X_BindAddress = IPAddress.Loopback });
        private readonly BlockingCollection<RTPPacket> _audio = [];
        private readonly CancellationTokenSource _stop = new();
        private Task? _pump;

        public StandInBrowser(bool takesOpus)
        {
            List<AudioFormat> formats = takesOpus
                ? [new AudioFormat(AudioCodecsEnum.OPUS, WebRtcAudio.OpusPayloadType, 48000, 2, WebRtcAudio.OpusParameters), new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)]
                : [new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU)];
            _peer.addTrack(new MediaStreamTrack(formats, MediaStreamStatusEnum.RecvOnly));
            _peer.OnRtpPacketReceived += (_, media, packet) =>
            {
                if (media == SDPMediaTypesEnum.audio)
                {
                    _audio.Add(packet);
                }
            };
        }

        /// <summary>Answers the offer, and returns once the viewer's session knows which codec was agreed.</summary>
        public void Connect(ViewerConnection connection, FakeViewerSocket socket)
        {
            JsonElement offer = socket.NextOfType("offer");
            int session = offer.GetProperty("session").GetInt32();
            Assert.Equal(SetDescriptionResultEnum.OK, _peer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offer.GetProperty("sdp").GetString() }));

            _peer.onicecandidate += candidate =>
            {
                if (candidate is not null)
                {
                    connection.HandleMessage(ViewerProtocol.Candidate(candidate.toJSON(), session));
                }
            };

            RTCSessionDescriptionInit answer = _peer.createAnswer();
            _peer.setLocalDescription(answer).GetAwaiter().GetResult();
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
            while (connection.WebRtcAudioCodec == WebRtcAudioCodec.None || _peer.connectionState != RTCPeerConnectionState.connected)
            {
                Assert.True(DateTime.UtcNow < deadline, $"The WebRTC session did not connect (capture client: {connection.WebRtcAudioCodec}, browser: {_peer.connectionState}).");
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

        public void Dispose()
        {
            _stop.Cancel();
            _pump?.Wait(TimeSpan.FromSeconds(2));
            _peer.Close("test over");
            _peer.Dispose();
        }
    }
}
