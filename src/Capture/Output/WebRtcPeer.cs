using System.Diagnostics;
using Capture.Audio;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Capture.Output;

/// <summary>How a viewer's WebRTC session copes with a slow network (see <see cref="WebRtcPeer"/>).</summary>
/// <param name="Enabled">Whether it does at all (--no-congestion-control turns it off): without it, each frame goes out as it comes, in full.</param>
/// <param name="ForcedLoss">
/// For tests only (--test-rtcp-loss): each receiver report counts as saying at least this share of
/// the packets (0 to 1) was lost, as on a network that loses them.
/// </param>
internal sealed record CongestionSettings(bool Enabled = true, double ForcedLoss = 0)
{
    /// <summary>Congestion control as it is unless turned off.</summary>
    public static CongestionSettings Default { get; } = new();

    /// <summary>
    /// The clock the estimate and the switching between encoders go by: the system's, unless a test
    /// moves one itself. The pacing always goes by real time.
    /// </summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Whether a viewer on this PC gets it too. Unless it does, such a viewer gets each frame as it
    /// comes, in full: no network lies between them, so what its browser reports lost was lost to a
    /// busy PC, and a second encoder would only make the PC busier. Tests turn it on, as does
    /// <see cref="ForcedLoss"/>, which stands in for a network that loses packets.
    /// </summary>
    public bool ThisPcToo { get; init; }

    /// <summary>
    /// For tests only (--test-drop-video): the share of video packets (0 to 1) that never go out,
    /// each still taking its sequence number, as on a network that loses them, so that the browser
    /// sees the gap, cannot decode what follows, and asks for a key frame. Congestion control or not.
    /// </summary>
    public double DroppedVideo { get; init; }

    /// <summary>The settings for one viewer: off for a viewer on this PC, unless <see cref="ThisPcToo"/>.</summary>
    public CongestionSettings For(bool viewerOnThisPc) => viewerOnThisPc && Enabled && !ThisPcToo ? this with { Enabled = false } : this;
}

/// <summary>The video codec of a viewer's WebRTC session: one for all its tracks, offered alone.</summary>
internal enum WebRtcVideoCodec
{
    /// <summary>H.264, from the stream's own encoder (the recording's) or its live encoder for slow networks.</summary>
    H264,

    /// <summary>VP8, from the stream's VP8 encoder for viewers (<see cref="VideoMode.Vp8"/>).</summary>
    Vp8,
}

/// <summary>Which of a stream's encodings a frame is, or a key frame is asked of.</summary>
internal enum VideoEncoding
{
    /// <summary>H.264 of the stream's own encoder, as it is recorded.</summary>
    Full,

    /// <summary>H.264 of the stream's live encoder for viewers on slow networks (<see cref="VideoPipeline.SetLiveTarget"/>).</summary>
    Reduced,

    /// <summary>VP8 of the stream's VP8 encoder, for viewers that get VP8 (<see cref="VideoPipeline.SetVp8Target"/>).</summary>
    Vp8,
}

/// <summary>How one stream reaches one WebRTC viewer, for the state (<see cref="StateMessage.WebRtc"/>).</summary>
/// <param name="Source">The stream's id.</param>
/// <param name="EstimateKbps">How much of the viewer's network is this stream's, in kbit/s: its share of the estimate.</param>
/// <param name="Reduced">
/// Whether the viewer gets less than the stream as it is recorded: in H.264, from a live encoder for
/// slow networks; in VP8, at a lower bit rate than the stream's own, as its VP8 encoder follows the
/// slowest of its viewers' networks.
/// </param>
/// <param name="Width">The size of what it gets.</param>
/// <param name="Height">The size of what it gets.</param>
/// <param name="FrameRate">The frame rate of what it gets.</param>
/// <param name="BitrateKbps">The bit rate of what it gets, in kbit/s.</param>
/// <param name="Codec">What it gets: H.264 or VP8.</param>
internal sealed record WebRtcStreamInfo(string Source, int EstimateKbps, bool Reduced, int Width, int Height, int FrameRate, int BitrateKbps, WebRtcVideoCodec Codec = WebRtcVideoCodec.H264);

/// <summary>
/// One viewer's WebRTC session, offered from this side: one video track per stream, all H.264 or
/// all VP8 (<see cref="Codec"/>; the offer has that codec only), and an audio track that offers Opus
/// at 48 kHz and, for a browser that does not take that, G.711 mu-law at 8 kHz
/// (<see cref="WebRtcAudio"/>). The browser's answer chooses, and the session is sent only packets
/// of the codec it chose. Each video track gets its own payload type, which is what ties the
/// browser's tracks (known to it by mid) back to the streams.
/// <para>
/// A viewer that talks back (<see cref="TalkBackRequest"/>) sends its microphone on the audio track,
/// which then sends and receives (or only receives, when the capture client has no sound), and its
/// camera on a video track of its own after the streams', which only receives and takes VP8 or
/// H.264. What it sends goes to its <see cref="CallerFeed"/>, and nowhere else; a camera frame that
/// cannot be decoded asks the browser for a key frame (a PLI).
/// </para>
/// <para>
/// An H.264 session carries the stream's own encoder, or its live encoder for slow networks
/// (<see cref="TrackSwitch"/>, below). A VP8 session carries the stream's one VP8 encoder, whose bit
/// rate follows the slowest of its VP8 viewers (<see cref="Vp8TargetBps"/>): a VP8 track never
/// switches, and only waits for a key frame when it has to start afresh. Key frames asked for a VP8
/// track are always the VP8 encoder's, never the recording's.
/// </para>
/// <para>
/// Congestion control (unless turned off): what the browser reports about the video it receives
/// (RTCP receiver reports: the share of packets lost, and the round trip) drives an estimate of
/// what its network takes (<see cref="CongestionController"/>). The video goes out paced to it
/// (<see cref="VideoPacer"/>): a frame that would wait too long is dropped, and its track waits for
/// a key frame, which is asked for. When the network cannot take the streams as they are
/// recorded, each track of an H.264 session goes over to the stream's live encoder
/// (<see cref="VideoPipeline.SetLiveTarget"/>) at its next key frame, and back at a key frame of
/// the full stream once the network has recovered (<see cref="TrackSwitch"/>); the server works
/// out from <see cref="LiveTargets"/> what each live encoder should make, and from
/// <see cref="Vp8TargetBps"/> what each VP8 encoder should.
/// </para>
/// <para>
/// Threads: SIPSorcery raises connection events and RTCP reports on its own threads; video and
/// audio come from the encoder and mixer threads; the paced video goes out on a thread of the
/// session's own. <c>_sendLock</c> lets one RTP send through at a time and guards the tracks' state
/// (which encoding each carries, whether it waits for a key frame), the pacer and the estimate. The
/// ICE candidates gathered before the offer has gone out wait in <c>_earlyCandidates</c>, which
/// also guards <c>_offerSent</c>.
/// </para>
/// </summary>
internal sealed class WebRtcPeer
{
    /// <summary>What the sound is reckoned to take of the viewer's network, in bits per second: Opus at about 48 kbit/s, with its packets' headers.</summary>
    internal const long AudioAllowanceBps = 64_000;

    private const int FirstVideoPayloadType = 96;
    private const int TelephoneEventPayloadType = 101; // taken by the audio track, as is WebRtcAudio.OpusPayloadType
    private const int VideoClockRate = 90000;

    /// <summary>The H.264 a viewer's camera may come in: packetization mode 1 (FU-A), Constrained Baseline as browsers send it, any level.</summary>
    private const string CameraH264Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f";

    /// <summary>A stream (or the sound) not sent for this long no longer counts towards what the viewer receives.</summary>
    private static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(2);

    /// <summary>NTP time (RFC 3550's sender and receiver reports) counts from here.</summary>
    private static readonly DateTimeOffset NtpEpoch = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly RTCPeerConnection _connection;
    private readonly Dictionary<string, VideoTrack> _videos = []; // by stream id
    private readonly Dictionary<int, string> _sourceByPayloadType = [];
    private readonly bool _hasAudio;
    private readonly string _viewer;
    private readonly Action<string> _signal;
    private readonly Action<string, VideoEncoding> _requestKeyFrame;
    private readonly object _sendLock = new();
    private readonly List<string> _earlyCandidates = [];
    private readonly uint _audioTimestampBase = (uint)Random.Shared.Next();
    private readonly CongestionSettings _congestionSettings;
    private readonly TimeProvider _time;
    private readonly CongestionController? _congestion; // null without congestion control
    // Wakes the pacing thread. Never disposed: a frame sent as the session ends can still set it, and
    // its handle is let go when the peer is collected.
    private readonly AutoResetEvent _paceSignal = new(false);
    private readonly CallerFeed? _feed;      // where what the viewer sends back goes, if it talks back
    private readonly int _cameraIndex = -1;  // the viewer's camera's track among the video tracks, if it sends it
    private VideoPacer? _pacer;      // made once connected, with congestion control
    private long _audioSentAt = long.MinValue;
    private bool _offerSent;
    private int _audioPayloadType;
    private volatile WebRtcAudioCodec _audioCodec;
    private volatile bool _connected;
    private volatile bool _pacing;
    private int _ended;
    private uint _cameraSsrc; // the SSRC the viewer's camera comes with, once it has come

    /// <param name="session">The session's number among the viewer's (see <see cref="OfferMessage"/>).</param>
    /// <param name="viewer">Names the viewer in the log.</param>
    /// <param name="signal">Sends a text message (the offer, an ICE candidate) to the viewer.</param>
    /// <param name="h264Parameters">The H.264 format's parameters in the offer (fmtp); not used for VP8.</param>
    /// <param name="requestKeyFrame">
    /// Asks the stream with this id for a key frame: of its own encoder, its live encoder or its VP8
    /// encoder. Looked up when asked rather than kept: a stream can be replaced while this session
    /// goes on, when this viewer does not watch it.
    /// </param>
    /// <param name="congestion">Whether, and how, it copes with a slow network; as it is unless given.</param>
    /// <param name="codec">The video codec it offers, alone: H.264 unless given.</param>
    /// <param name="talkBack">What the viewer sends back on the session: nothing unless given.</param>
    /// <param name="feed">Where what it sends back goes: needed if it talks back.</param>
    public WebRtcPeer(
        int session,
        IReadOnlyList<EncodedStream> sources,
        bool hasAudio,
        RTCConfiguration configuration,
        string h264Parameters,
        string viewer,
        Action<string> signal,
        Action<string, VideoEncoding> requestKeyFrame,
        CongestionSettings? congestion = null,
        WebRtcVideoCodec codec = WebRtcVideoCodec.H264,
        TalkBackRequest talkBack = default,
        CallerFeed? feed = null)
    {
        Session = session;
        Codec = codec;
        TalkBack = feed is null ? default : talkBack;
        _feed = feed;
        _requestKeyFrame = requestKeyFrame;
        _hasAudio = hasAudio;
        _viewer = viewer;
        _signal = signal;
        _congestionSettings = congestion ?? CongestionSettings.Default;
        _time = _congestionSettings.Time;
        _connection = new RTCPeerConnection(configuration);

        int payloadType = FirstVideoPayloadType;
        int NextPayloadType()
        {
            int taken = payloadType;
            do
            {
                payloadType++;
            }
            while (payloadType is TelephoneEventPayloadType or WebRtcAudio.OpusPayloadType);
            return taken;
        }

        foreach (EncodedStream source in sources)
        {
            int taken = NextPayloadType();
            VideoFormat format = codec == WebRtcVideoCodec.Vp8
                ? new VideoFormat(VideoCodecsEnum.VP8, taken, VideoClockRate)
                : new VideoFormat(VideoCodecsEnum.H264, taken, VideoClockRate, h264Parameters);
            var track = new MediaStreamTrack(format, MediaStreamStatusEnum.SendOnly);
            _connection.addTrack(track);
            _videos[source.Id] = new VideoTrack(source, track, taken);
            _sourceByPayloadType[taken] = source.Id;
        }

        if (hasAudio || TalkBack.Audio)
        {
            MediaStreamStatusEnum direction = !TalkBack.Audio ? MediaStreamStatusEnum.SendOnly : hasAudio ? MediaStreamStatusEnum.SendRecv : MediaStreamStatusEnum.RecvOnly;
            _connection.addTrack(new MediaStreamTrack(WebRtcAudio.Formats(), direction));
        }

        if (TalkBack.Video)
        {
            // The viewer's camera: VP8 first, which every browser sends, then H.264.
            _cameraIndex = sources.Count;
            List<VideoFormat> camera =
            [
                new VideoFormat(VideoCodecsEnum.VP8, NextPayloadType(), VideoClockRate),
                new VideoFormat(VideoCodecsEnum.H264, NextPayloadType(), VideoClockRate, CameraH264Parameters),
            ];
            _connection.addTrack(new MediaStreamTrack(camera, MediaStreamStatusEnum.RecvOnly));
        }

        if (_congestionSettings.Enabled)
        {
            _congestion = new CongestionController(Ceiling(Now), Now);
        }

        _connection.onicecandidate += OnIceCandidate;
        _connection.onconnectionstatechange += OnConnectionStateChanged;
        _connection.OnReceiveReportByIndex += (_, _, media, report) => OnRtcpReport(media, report);
        if (feed is not null && TalkBack.Any)
        {
            _connection.OnRtpPacketReceivedByIndex += OnRtpReceived;
            _connection.OnVideoFrameReceivedByIndex += OnVideoFrameReceived;
            feed.KeyFrameWanted += AskForCameraKeyFrame;
        }
    }

    /// <summary>What the viewer sends back on this session: nothing, its microphone, its camera, or both.</summary>
    public TalkBackRequest TalkBack { get; }

    /// <summary>Raised once, when media can flow.</summary>
    public event Action<WebRtcPeer>? Connected;

    /// <summary>Raised once, when the connection failed (true) or was closed (false), including by <see cref="Close"/>.</summary>
    public event Action<WebRtcPeer, bool>? Ended;

    /// <summary>
    /// Raised, on an RTCP thread, when congestion control comes to want the reduced streams for
    /// this viewer, or the full ones again: what the live encoders should make has changed.
    /// Never in a VP8 session, which has the one encoding: its VP8 encoder's bit rate follows the
    /// estimate through the capture session's update about once a second (<see cref="Vp8TargetBps"/>).
    /// </summary>
    public event Action? CongestionChanged;

    /// <summary>Whether the session has connected, so that media can flow; it stays true after the session ends.</summary>
    public bool IsConnected => _connected;

    /// <summary>
    /// The audio codec the viewer agreed on in its answer, known once the session is connected;
    /// <see cref="WebRtcAudioCodec.None"/> until then, and in a session without audio.
    /// </summary>
    public WebRtcAudioCodec AudioCodec => _audioCodec;

    /// <summary>The session's number among the viewer's.</summary>
    public int Session { get; }

    /// <summary>The video codec of every track of the session.</summary>
    public WebRtcVideoCodec Codec { get; }

    /// <summary>What the viewer's network is reckoned to take, in bits per second; null without congestion control.</summary>
    internal long? EstimateBps
    {
        get
        {
            lock (_sendLock)
            {
                return _congestion?.EstimateBps;
            }
        }
    }

    /// <summary>The time now, in 100-ns ticks, on the clock congestion control goes by (<see cref="CongestionSettings.Time"/>).</summary>
    private long Now => (long)(_time.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / _time.TimestampFrequency));

    /// <summary>The time now for the pacer, in 100-ns ticks: real time always, as its thread waits in real time.</summary>
    private static long PacerNow => (long)(Stopwatch.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));

    /// <summary>Whether this session has a track for exactly this stream: the same one, not one since put in its place.</summary>
    public bool Carries(EncodedStream source) => _videos.TryGetValue(source.Id, out VideoTrack? video) && video.Source == source;

    /// <summary>The SSRC of the track of a stream, which the browser's reports about it name.</summary>
    internal uint SsrcOf(string sourceId) => _videos[sourceId].Track.Ssrc;

    /// <summary>The H.264 or VP8 payload type of each video section of an SDP description, by the section's media id (mid).</summary>
    internal static Dictionary<string, int> VideoPayloadTypesByMid(string sdp)
    {
        var result = new Dictionary<string, int>();
        bool video = false;
        string? mid = null;
        int? payloadType = null;

        void EndSection()
        {
            if (video && mid is not null && payloadType is not null)
            {
                result[mid] = payloadType.Value;
            }
        }

        foreach (string rawLine in sdp.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                EndSection();
                video = line.StartsWith("m=video", StringComparison.Ordinal);
                mid = null;
                payloadType = null;
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                mid = line["a=mid:".Length..].Trim();
            }
            else if (payloadType is null && line.StartsWith("a=rtpmap:", StringComparison.Ordinal)
                && (line.Contains(" H264/", StringComparison.OrdinalIgnoreCase) || line.Contains(" VP8/", StringComparison.OrdinalIgnoreCase)))
            {
                int space = line.IndexOf(' ');
                if (int.TryParse(line.AsSpan("a=rtpmap:".Length, space - "a=rtpmap:".Length), out int value))
                {
                    payloadType = value;
                }
            }
        }

        EndSection();
        return result;
    }

    /// <summary>
    /// An offer (SDP) with, for each H.264 or VP8 format of its video sections, the RTCP feedback a
    /// browser needs before it asks for a key frame: <c>nack pli</c> (Picture Loss Indication) and
    /// <c>ccm fir</c> (Full Intra Request), where the offer has not got them. Without them a browser
    /// that lost a packet cannot say so, and shows a broken or frozen picture until the next key
    /// frame the stream makes by itself. Generic <c>nack</c> (asking for packets again) is not
    /// offered, and is taken out where SIPSorcery offers it (as 10.0.21 does): nothing here sends a
    /// packet twice, and a browser waiting for one would only show the loss later.
    /// </summary>
    internal static string WithKeyFrameRequests(string sdp)
    {
        string newline = sdp.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = sdp.Split(newline);
        var result = new List<string>(lines.Length + 8);
        bool video = false;
        HashSet<string> keyed = []; // the payload types of the current video section's H.264 and VP8 formats
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                video = line.StartsWith("m=video ", StringComparison.Ordinal);
                keyed.Clear();
            }
            else if (video && line.StartsWith("a=rtcp-fb:", StringComparison.Ordinal) && line.EndsWith(" nack", StringComparison.Ordinal)
                && keyed.Contains(line["a=rtcp-fb:".Length..line.IndexOf(' ')]))
            {
                continue; // asking for packets again
            }

            result.Add(line);
            if (video && line.StartsWith("a=rtpmap:", StringComparison.Ordinal)
                && (line.Contains(" H264/", StringComparison.OrdinalIgnoreCase) || line.Contains(" VP8/", StringComparison.OrdinalIgnoreCase)))
            {
                string payloadType = line["a=rtpmap:".Length..line.IndexOf(' ')];
                keyed.Add(payloadType);
                foreach (string feedback in (string[])["nack pli", "ccm fir"])
                {
                    string attribute = $"a=rtcp-fb:{payloadType} {feedback}";
                    if (!lines.Contains(attribute))
                    {
                        result.Add(attribute);
                    }
                }
            }
        }

        return string.Join(newline, result);
    }

    /// <summary>
    /// Makes the offer and sends it, followed by the ICE candidates gathered meanwhile. If the
    /// offer cannot be made, closes the connection and throws.
    /// </summary>
    public void Offer()
    {
        RTCSessionDescriptionInit offer;
        try
        {
            offer = _connection.createOffer();
            _connection.setLocalDescription(offer).GetAwaiter().GetResult();
        }
        catch
        {
            Close("the offer could not be made");
            throw;
        }

        // What the browser is offered also asks it for key frame requests, which SIPSorcery
        // cannot be told to offer; it handles them all the same (OnRtcpReport).
        offer.sdp = WithKeyFrameRequests(offer.sdp);

        Log.Debug($"SDP offer for {_viewer}:\n{offer.sdp}");

        Dictionary<string, string> sourceByMid = [];
        foreach ((string mid, int payloadType) in VideoPayloadTypesByMid(offer.sdp))
        {
            if (_sourceByPayloadType.TryGetValue(payloadType, out string? sourceId))
            {
                sourceByMid[mid] = sourceId;
            }
        }

        // A browser rejects a candidate that arrives ahead of the offer it belongs to.
        lock (_earlyCandidates)
        {
            _signal(ViewerProtocol.Serialize(new OfferMessage(Session, offer.sdp, sourceByMid)));
            _offerSent = true;
            _earlyCandidates.ForEach(_signal);
            _earlyCandidates.Clear();
        }
    }

    /// <summary>Uses the viewer's answer; says why not if it cannot be used.</summary>
    public SetDescriptionResultEnum Answer(RTCSessionDescriptionInit answer)
    {
        Log.Debug($"SDP {answer.type} from {_viewer}:\n{answer.sdp}");
        return _connection.setRemoteDescription(answer);
    }

    /// <summary>Adds an ICE candidate from the viewer. Called on the viewer's socket receive loop.</summary>
    public void AddIceCandidate(RTCIceCandidateInit candidate) => _connection.addIceCandidate(candidate);

    /// <summary>
    /// Sends a frame of a stream: in an H.264 session, of its own encoder (<see cref="VideoEncoding.Full"/>)
    /// or of its live encoder for slow networks (<see cref="VideoEncoding.Reduced"/>); in a VP8
    /// session, of its VP8 encoder (<see cref="VideoEncoding.Vp8"/>). A frame of the other codec is
    /// not this session's, and is ignored. Nothing goes out on a track until it has had a key frame,
    /// and an H.264 track carries one of its two encodings at a time (<see cref="TrackSwitch"/>).
    /// With congestion control the frame is queued for the pacing thread.
    /// </summary>
    public void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding = VideoEncoding.Full)
    {
        bool vp8 = encoding == VideoEncoding.Vp8;
        bool reduced = encoding == VideoEncoding.Reduced;
        if (!_connected || !_videos.TryGetValue(sourceId, out VideoTrack? video) || video.Stream is not { } stream
            || vp8 != (Codec == WebRtcVideoCodec.Vp8) || (reduced && _congestion is null))
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                long now = Now;
                video.OfferedAt = now;

                // A VP8 track has the one encoding, the VP8 encoder's: its switch never wants the
                // reduced one, so it only ever sends, or waits for a key frame.
                switch (video.Switch.Offer(now, reduced, frame.IsKeyFrame, liveRunning: vp8 || video.Source.LiveConfig is not null))
                {
                    case TrackFrame.Skip:
                        return;
                    case TrackFrame.SkipAskCurrent:
                        AskForKeyFrame(video, Carried(video), now);
                        return;
                    case TrackFrame.SkipAskOther:
                        AskForKeyFrame(video, encoding, now);
                        return;
                    case TrackFrame.Switch:
                        _pacer?.Purge(sourceId);
                        LogSwitch(video, now);
                        break;
                }

                uint timestamp = video.RtpTimestamp(frame.Timestamp);
                IEnumerable<(byte[] Payload, bool Marker)> packets = vp8 ? Vp8Packetizer.Packetize(frame.Data, video.NextPictureId()) : H264Packetizer.Packetize(frame.Data);
                if (_pacer is null)
                {
                    foreach ((byte[] payload, bool marker) in packets)
                    {
                        SendPacket(video, stream, payload, timestamp, marker);
                    }
                }
                else if (_pacer.Enqueue(sourceId, frame.IsKeyFrame, timestamp, packets) == PacedFrame.Dropped)
                {
                    // Too much waits already: the track starts again from a key frame.
                    video.Switch.WaitingForKeyFrame = true;
                    AskForKeyFrame(video, Carried(video), now);
                }
                else
                {
                    _paceSignal.Set();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Video send to {_viewer} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends 20 ms of audio captured at <paramref name="captureTime"/>, encoded in
    /// <paramref name="codec"/>: one Opus packet, or 160 bytes of G.711 mu-law. Nothing is sent
    /// unless that is the codec the viewer agreed on (<see cref="AudioCodec"/>). It is not paced.
    /// </summary>
    public void SendAudio(WebRtcAudioCodec codec, byte[] payload, long captureTime)
    {
        if (!_connected || codec == WebRtcAudioCodec.None || codec != _audioCodec)
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                _audioSentAt = Now;
                uint timestamp = WebRtcAudio.RtpTimestamp(codec, _audioTimestampBase, captureTime);
                _connection.SendRtpRaw(SDPMediaTypesEnum.audio, payload, timestamp, 0, _audioPayloadType);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Audio send to {_viewer} failed: {ex.Message}");
        }
    }

    /// <summary>Holds a stream back until its next key frame: the viewer has not been receiving it, and has to start decoding afresh.</summary>
    public void WaitForKeyFrame(string sourceId)
    {
        lock (_sendLock)
        {
            if (_videos.TryGetValue(sourceId, out VideoTrack? video))
            {
                video.Switch.WaitingForKeyFrame = true;
                _pacer?.Purge(sourceId);
            }
        }
    }

    /// <summary><see cref="WaitForKeyFrame"/> for every stream, after a pause.</summary>
    public void WaitForKeyFrames()
    {
        lock (_sendLock)
        {
            foreach (VideoTrack video in _videos.Values)
            {
                video.Switch.WaitingForKeyFrame = true;
                _pacer?.Purge(video.Source.Id);
            }
        }
    }

    /// <summary>
    /// For each stream this viewer receives and should get reduced: the stream, and the bit rate its
    /// share of the viewer's network takes. Empty without congestion control, and in a VP8 session
    /// (<see cref="Vp8TargetBps"/>).
    /// </summary>
    public IReadOnlyList<(EncodedStream Source, int BitrateBps)> LiveTargets()
    {
        lock (_sendLock)
        {
            if (_congestion is null || !_connected || Codec != WebRtcVideoCodec.H264)
            {
                return [];
            }

            long now = Now;
            return [.. Received(now).Where(video => video.Switch.WantsReduced).Select(video => (video.Source, (int)ShareBps(video, now)))];
        }
    }

    /// <summary>
    /// What the VP8 encoder of a stream should make for this viewer, in a VP8 session: the stream's
    /// share of what the viewer's network takes, never more than the stream's own bit rate; the
    /// stream's own without congestion control, or before the session has connected. The server
    /// gives each stream's VP8 encoder the lowest of its viewers'.
    /// </summary>
    public int Vp8TargetBps(EncodedStream source)
    {
        int own = source.Config.BitrateBps;
        lock (_sendLock)
        {
            if (_congestion is null || !_connected || !_videos.TryGetValue(source.Id, out VideoTrack? video) || video.Source != source)
            {
                return own;
            }

            return (int)Math.Min(own, ShareBps(video, Now));
        }
    }

    /// <summary>How each stream this viewer receives reaches it, for the state; null without congestion control.</summary>
    public IReadOnlyList<WebRtcStreamInfo>? DescribeVideo()
    {
        lock (_sendLock)
        {
            if (_congestion is null)
            {
                return null;
            }

            long now = Now;
            var streams = new List<WebRtcStreamInfo>();
            foreach (VideoTrack video in _connected ? Received(now) : [])
            {
                H264EncoderConfig full = video.Source.Config;
                (H264EncoderConfig config, bool reduced) = Codec == WebRtcVideoCodec.Vp8
                    ? video.Source.Vp8Config is { } vp8 ? (vp8, vp8.BitrateBps < full.BitrateBps) : (full, false)
                    : video.Switch.Reduced && video.Source.LiveConfig is { } live ? (live, true) : (full, video.Switch.Reduced);
                streams.Add(new WebRtcStreamInfo(video.Source.Id, (int)(ShareBps(video, now) / 1000), reduced, config.Width, config.Height, config.Fps, config.BitrateBps / 1000, Codec));
            }

            return streams;
        }
    }

    /// <summary>
    /// Closes the session, which raises <see cref="Ended"/> (not failed) unless it has ended already.
    /// Never throws: a failure to close is logged at debug level.
    /// </summary>
    public void Close(string reason)
    {
        StopPacing();
        if (_feed is not null)
        {
            _feed.KeyFrameWanted -= AskForCameraKeyFrame;
        }

        try
        {
            _connection.Close(reason);
        }
        catch (Exception ex)
        {
            Log.Debug($"Closing the WebRTC connection to {_viewer}: {ex.Message}");
        }
    }

    /// <summary>A packet from the viewer: its microphone, which goes to its feed; or its camera, whose SSRC is noted for asking it for key frames. Called on SIPSorcery's thread.</summary>
    private void OnRtpReceived(int index, System.Net.IPEndPoint from, SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (media == SDPMediaTypesEnum.audio && TalkBack.Audio)
        {
            WebRtcAudioCodec codec = packet.Header.PayloadType switch
            {
                WebRtcAudio.OpusPayloadType => WebRtcAudioCodec.Opus,
                0 => WebRtcAudioCodec.G711, // PCMU's static payload type
                _ => WebRtcAudioCodec.None, // comfort noise, a telephone event
            };
            if (codec != WebRtcAudioCodec.None)
            {
                _feed!.Audio(codec, packet.Payload);
            }
        }
        else if (media == SDPMediaTypesEnum.video && index == _cameraIndex)
        {
            _cameraSsrc = packet.Header.SyncSource;
        }
    }

    /// <summary>A frame of the viewer's camera, put together from its packets: to its feed. Called on SIPSorcery's thread.</summary>
    private void OnVideoFrameReceived(int index, System.Net.IPEndPoint from, uint timestamp, byte[] frame, VideoFormat format)
    {
        if (index == _cameraIndex)
        {
            _feed!.Video(format.Codec, frame);
        }
    }

    /// <summary>The viewer's camera could not be decoded: asks its browser for a key frame (a PLI), once its camera has come.</summary>
    private void AskForCameraKeyFrame()
    {
        uint ssrc = _cameraSsrc;
        if (ssrc == 0 || _cameraIndex < 0 || Volatile.Read(ref _ended) != 0)
        {
            return;
        }

        try
        {
            VideoStream camera = _connection.VideoStreamList[_cameraIndex];
            camera.SendRtcpFeedback(new RTCPFeedback(camera.LocalTrack?.Ssrc ?? 0, ssrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch (Exception ex)
        {
            Log.Debug($"Asking {_viewer} for a key frame of its camera failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Acts on an RTCP report from the browser: a viewer that lost packets asks for a new key frame
    /// with a PLI or FIR; its receiver reports (the share of packets lost, the round trip) drive
    /// congestion control. Called on SIPSorcery's thread, or by a test.
    /// </summary>
    internal void OnRtcpReport(SDPMediaTypesEnum media, RTCPCompoundPacket report)
    {
        if (media == SDPMediaTypesEnum.video
            && report.Feedback is { } feedback
            && feedback.Header.PacketType == RTCPReportTypesEnum.PSFB
            && feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
        {
            // The feedback names the stream by its SSRC; if it cannot be matched, refresh them all.
            VideoTrack[] videos = [.. _videos.Values];
            VideoTrack[] matched = [.. videos.Where(video => video.Track.Ssrc == feedback.MediaSSRC)];
            foreach (VideoTrack video in matched.Length > 0 ? matched : videos)
            {
                Log.Debug($"Client {_viewer} requested a key frame of {video.Source.Id}.");
                lock (_sendLock)
                {
                    // Of the encoder the track carries, with congestion control or without; no more
                    // often than a viewer that drops frames asks, as each costs the recording (or
                    // the VP8 viewers) a key frame, and a browser on a lossy network asks often.
                    AskForKeyFrame(video, Carried(video), Now);
                }
            }
        }

        if (_congestion is not null && UpdateEstimate(report))
        {
            CongestionChanged?.Invoke();
        }
    }

    /// <summary>
    /// The round trip a receiver report shows (RFC 3550, 6.4.1): from when this side's sender report
    /// it names went out (LSR) to when the report came back (<paramref name="now"/>), less the time
    /// the browser held it (DLSR), all in 1/65536 s; in milliseconds, or null when the report names
    /// no sender report or the result makes no sense.
    /// </summary>
    internal static double? RoundTripMs(uint lastSenderReport, uint delaySinceLastSenderReport, DateTimeOffset now)
    {
        if (lastSenderReport == 0)
        {
            return null;
        }

        double seconds = (now - NtpEpoch).Ticks / (double)TimeSpan.TicksPerSecond;
        uint arrived = (uint)((ulong)(seconds * 65536) & 0xFFFFFFFF); // the middle 32 bits of the 64-bit NTP time
        uint roundTrip = unchecked(arrived - lastSenderReport - delaySinceLastSenderReport);
        return roundTrip > 10 * 65536 ? null : roundTrip * 1000.0 / 65536;
    }

    private void OnIceCandidate(RTCIceCandidate? candidate)
    {
        if (candidate is null)
        {
            return;
        }

        lock (_earlyCandidates)
        {
            if (_offerSent)
            {
                _signal(ViewerProtocol.Candidate(candidate.toJSON(), Session));
            }
            else
            {
                _earlyCandidates.Add(ViewerProtocol.Candidate(candidate.toJSON(), Session));
            }
        }
    }

    private void OnConnectionStateChanged(RTCPeerConnectionState state)
    {
        Log.Debug($"Client {_viewer}: WebRTC {state}");

        if (state == RTCPeerConnectionState.connected && !_connected)
        {
            lock (_sendLock)
            {
                foreach (VideoTrack video in _videos.Values)
                {
                    video.Stream = _connection.VideoStreamList.Find(stream => ReferenceEquals(stream.LocalTrack, video.Track));
                    video.PayloadType = video.Stream?.GetSendingFormat().ID ?? video.PayloadType;
                    video.Switch.WaitingForKeyFrame = true;
                }

                if (_hasAudio && _connection.AudioStream?.GetSendingFormat() is { } audio)
                {
                    _audioPayloadType = audio.ID;
                    _audioCodec = WebRtcAudio.CodecOf(audio.ToAudioFormat());
                    Log.Debug($"Client {_viewer}: audio as {_audioCodec}, payload type {_audioPayloadType}");
                }

                if (_congestion is not null && Interlocked.CompareExchange(ref _ended, 0, 0) == 0)
                {
                    _pacer = new VideoPacer(PacingRate(Now), PacerNow);
                    _pacing = true;
                    new Thread(PaceLoop) { IsBackground = true, Name = "webrtc-pacer" }.Start();
                }
            }

            _connected = true;
            Connected?.Invoke(this);
        }
        else if ((state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed) && Interlocked.Exchange(ref _ended, 1) == 0)
        {
            StopPacing();
            Ended?.Invoke(this, state == RTCPeerConnectionState.failed);
        }
    }

    /// <summary>
    /// Takes what the browser reports into the estimate, and decides from it the pacing rate and
    /// which encoding each track should carry. True when that changed for any track.
    /// </summary>
    private bool UpdateEstimate(RTCPCompoundPacket report)
    {
        List<ReceptionReportSample> samples = [.. report.ReceiverReport?.ReceptionReports ?? [], .. report.SenderReport?.ReceptionReports ?? []];

        bool changed = false;
        lock (_sendLock)
        {
            long now = Now;
            CongestionController congestion = _congestion!;
            // A pause in what the viewer is sent (still pictures send next to nothing) leaves the
            // ceiling as it was: else it would become every track's sum, the estimate would look
            // far short of it, and the viewer would be reduced for no reason of its network.
            if (Received(now).Any())
            {
                congestion.SetCeiling(Ceiling(now), now);
            }

            DateTimeOffset wallClock = _time.GetUtcNow();
            // One observation per report, however many of the viewer's tracks it covers: the worst
            // loss among them, with that track's round trip (or another's, when it has none). Fed
            // one track at a time, a clean track after a lossy one would reset the count of lossy
            // reports in a row, and the estimate would never be cut while one stream lost much.
            (double Lost, double? RoundTripMs)? worst = null;
            foreach (ReceptionReportSample sample in samples)
            {
                if (!_videos.Values.Any(video => video.Track.Ssrc == sample.SSRC))
                {
                    continue;
                }

                double lost = Math.Max(sample.FractionLost / 256.0, _congestionSettings.ForcedLoss);
                double? roundTrip = RoundTripMs(sample.LastSenderReportTimestamp, sample.DelaySinceLastSenderReport, wallClock);
                if (worst is not { } so || lost > so.Lost)
                {
                    worst = (lost, roundTrip ?? worst?.RoundTripMs);
                }
                else if (so.RoundTripMs is null && roundTrip is not null)
                {
                    worst = (so.Lost, roundTrip);
                }
            }

            if (worst is not { } observed)
            {
                return false;
            }

            congestion.OnReport(now, observed.Lost, observed.RoundTripMs);

            if (_pacer is not null)
            {
                _pacer.RateBps = PacingRate(now);
            }

            // An H.264 track goes over to the reduced encoding, or back; a VP8 track has the one,
            // whose bit rate follows the estimate (Vp8TargetBps).
            foreach (VideoTrack video in Codec == WebRtcVideoCodec.H264 ? _videos.Values : Enumerable.Empty<VideoTrack>())
            {
                if (video.Switch.WantsReduced != congestion.Reduced)
                {
                    video.Switch.WantsReduced = congestion.Reduced;
                    AskForKeyFrame(video, congestion.Reduced ? VideoEncoding.Reduced : VideoEncoding.Full, now);
                    changed = true;
                }
            }

            if (changed)
            {
                Log.Debug($"Client {_viewer}: its network takes about {congestion.EstimateBps / 1000} kbit/s of {congestion.CeilingBps / 1000}; {(congestion.Reduced ? "the reduced streams" : "the full streams")} from here.");
            }
        }

        return changed;
    }

    /// <summary>The video tracks this viewer is being sent now (a stream it stopped watching is not). Under <c>_sendLock</c>.</summary>
    private IEnumerable<VideoTrack> Received(long now) => _videos.Values.Where(video => now - video.OfferedAt <= IdleAfter.Ticks);

    /// <summary>Whether the viewer is being sent the sound. Under <c>_sendLock</c>.</summary>
    private bool AudioReceived(long now) => now - _audioSentAt <= IdleAfter.Ticks;

    /// <summary>
    /// What the viewer gets in full: the bit rate of each stream it is sent (of every stream in the
    /// session, before any is), and the sound's. Under <c>_sendLock</c>, or in the constructor.
    /// </summary>
    private long Ceiling(long now)
    {
        VideoTrack[] received = [.. Received(now)];
        long video = (received.Length > 0 ? received : [.. _videos.Values]).Sum(track => (long)track.Source.Config.BitrateBps);
        return video + (_hasAudio && (AudioReceived(now) || received.Length == 0) ? AudioAllowanceBps : 0);
    }

    /// <summary>What the viewer's network takes for video: the estimate, less the sound. Under <c>_sendLock</c>.</summary>
    private long VideoBudget(long now)
    {
        long estimate = _congestion?.EstimateBps ?? Ceiling(now);
        return Math.Max(estimate - (_hasAudio && AudioReceived(now) ? AudioAllowanceBps : 0), CongestionController.FloorBps / 2);
    }

    /// <summary>A stream's share of the video budget: in proportion to its bit rate among those the viewer is sent. Under <c>_sendLock</c>.</summary>
    private long ShareBps(VideoTrack video, long now)
    {
        long total = Received(now).Sum(track => (long)track.Source.Config.BitrateBps);
        long own = video.Source.Config.BitrateBps;
        return total <= 0 ? VideoBudget(now) : VideoBudget(now) * own / Math.Max(total, own);
    }

    private double PacingRate(long now) => VideoPacer.PacingFactor * VideoBudget(now);

    /// <summary>The encoding a track carries now: the VP8 encoder's in a VP8 session, otherwise the full or the reduced H.264. Under <c>_sendLock</c>.</summary>
    private VideoEncoding Carried(VideoTrack video) =>
        Codec == WebRtcVideoCodec.Vp8 ? VideoEncoding.Vp8 : video.Switch.Reduced ? VideoEncoding.Reduced : VideoEncoding.Full;

    /// <summary>
    /// Sends one RTP packet of a track; with <see cref="CongestionSettings.DroppedVideo"/> (tests
    /// only), some never go, each still taking its sequence number. Under <c>_sendLock</c>.
    /// </summary>
    private void SendPacket(VideoTrack video, VideoStream stream, byte[] payload, uint timestamp, bool marker)
    {
        if (_congestionSettings.DroppedVideo > 0 && Random.Shared.NextDouble() < _congestionSettings.DroppedVideo)
        {
            video.Track.GetNextSeqNum(); // lost on the way: the browser sees the gap
            return;
        }

        stream.SendRtpRaw(payload, timestamp, marker ? 1 : 0, video.PayloadType);
    }

    /// <summary>
    /// Asks for a key frame of one of a stream's encodings for a track, unless one was asked for
    /// lately for it: of the recording's encoder at most every <see cref="ViewerKeyFrames.FullInterval"/>, of an
    /// encoder that serves only viewers (the live and VP8 encoders) every <see cref="ViewerKeyFrames.LiveInterval"/>.
    /// The server holds all the stream's viewers together to the same (<see cref="ViewerKeyFrames"/>).
    /// Under <c>_sendLock</c>.
    /// </summary>
    private void AskForKeyFrame(VideoTrack video, VideoEncoding encoding, long now)
    {
        bool full = encoding == VideoEncoding.Full;
        long askedAt = full ? video.FullKeyFrameAskedAt : video.LiveKeyFrameAskedAt;
        if (now - askedAt < (full ? ViewerKeyFrames.FullInterval : ViewerKeyFrames.LiveInterval).Ticks)
        {
            return;
        }

        if (full)
        {
            video.FullKeyFrameAskedAt = now;
        }
        else
        {
            video.LiveKeyFrameAskedAt = now;
        }

        _requestKeyFrame(video.Source.Id, encoding);
    }

    /// <summary>Logs that an H.264 track went over to the other encoding: once each way, not at each change of bit rate. Under <c>_sendLock</c>.</summary>
    private void LogSwitch(VideoTrack video, long now)
    {
        string id = video.Source.Id;
        if (video.Switch.Reduced && video.Source.LiveConfig is { } live)
        {
            Log.Info($"Client {_viewer}: its network takes about {ShareBps(video, now) / 1000} kbit/s of {id}, which it now gets reduced: {live.Width}x{live.Height}, {live.Fps} fps, {live.BitrateBps / 1000} kbit/s.");
        }
        else if (!video.Switch.Reduced)
        {
            Log.Info($"Client {_viewer}: gets {id} in full again.");
        }
    }

    /// <summary>Sends the queued video as the pacer lets it go, until the session ends.</summary>
    private void PaceLoop()
    {
        TerraFX.Interop.Windows.Windows.timeBeginPeriod(1); // so that short waits end on time
        try
        {
            var due = new List<PacedPacket>();
            while (_pacing)
            {
                TimeSpan? wait;
                lock (_sendLock)
                {
                    VideoPacer pacer = _pacer!;
                    long now = PacerNow;
                    pacer.TakeDue(now, due);
                    foreach (PacedPacket packet in due)
                    {
                        if (_videos.TryGetValue(packet.Track, out VideoTrack? video) && video.Stream is { } stream)
                        {
                            try
                            {
                                SendPacket(video, stream, packet.Payload, packet.Timestamp, packet.Marker);
                            }
                            catch (Exception ex)
                            {
                                Log.Debug($"Video send to {_viewer} failed: {ex.Message}");
                            }
                        }
                    }

                    wait = pacer.NextDue(now);
                }

                _paceSignal.WaitOne(wait is { } time ? Math.Max(1, (int)Math.Ceiling(time.TotalMilliseconds)) : 1000);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Pacing the video to {_viewer} failed: {ex.Message}", ex);
        }
        finally
        {
            TerraFX.Interop.Windows.Windows.timeEndPeriod(1);
        }
    }

    private void StopPacing()
    {
        _pacing = false;
        _paceSignal.Set();
    }

    /// <summary>One stream's video track.</summary>
    private sealed class VideoTrack(EncodedStream source, MediaStreamTrack track, int payloadType)
    {
        private long _lastRtpTime = long.MinValue;
        private int _pictureId = Random.Shared.Next(Vp8Packetizer.PictureIdModulo); // VP8 only: RFC 7741 lets it start anywhere

        /// <summary>The stream the track carries: this one, not one put in its place since.</summary>
        public EncodedStream Source { get; } = source;

        /// <summary>The track in the session.</summary>
        public MediaStreamTrack Track { get; } = track;

        /// <summary>Known once connected.</summary>
        public VideoStream? Stream { get; set; }

        /// <summary>The one offered, then the one the browser agreed to.</summary>
        public int PayloadType { get; set; } = payloadType;

        /// <summary>A random offset, in 90 kHz units, added to every RTP timestamp of the track, as RTP asks.</summary>
        public uint TimestampBase { get; } = (uint)Random.Shared.Next();

        /// <summary>
        /// Which encoding of the stream it carries, and whether it waits for a key frame. Under
        /// <c>_sendLock</c>. A VP8 track's never switches: it carries the VP8 encoder's frames only,
        /// and congestion control never asks it for the reduced encoding.
        /// </summary>
        public TrackSwitch Switch { get; } = new();

        /// <summary>When a frame of the stream was last offered for the viewer (it receives the stream); under <c>_sendLock</c>.</summary>
        public long OfferedAt { get; set; } = long.MinValue / 2;

        /// <summary>When a key frame was last asked of the stream's own encoder for this track; under <c>_sendLock</c>.</summary>
        public long FullKeyFrameAskedAt { get; set; } = long.MinValue / 2;

        /// <summary>When a key frame was last asked of the stream's live encoder (or, for a VP8 track, its VP8 encoder) for this track; under <c>_sendLock</c>.</summary>
        public long LiveKeyFrameAskedAt { get; set; } = long.MinValue / 2;

        /// <summary>The VP8 picture ID of the next frame (<see cref="Vp8Packetizer"/>), going round at 2^15. Under <c>_sendLock</c>.</summary>
        public int NextPictureId()
        {
            int id = _pictureId;
            _pictureId = (_pictureId + 1) % Vp8Packetizer.PictureIdModulo;
            return id;
        }

        /// <summary>
        /// The RTP time of a frame captured at <paramref name="captureTime"/> (session clock): the
        /// capture time, so that it stays true across late frames, dropped frames and pauses. Only
        /// ever forward: the first frames after a switch to a live encoder that lags the stream's own
        /// go out a tick after the frame before. Under <c>_sendLock</c>.
        /// </summary>
        public uint RtpTimestamp(long captureTime)
        {
            long rtpTime = captureTime * VideoClockRate / MediaClock.TicksPerSecond;
            if (rtpTime <= _lastRtpTime)
            {
                rtpTime = _lastRtpTime + 1;
            }

            _lastRtpTime = rtpTime;
            return unchecked(TimestampBase + (uint)rtpTime);
        }
    }
}
