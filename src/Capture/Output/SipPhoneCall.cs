using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// A phone's call through the SIP server (<see cref="SipEndpoint"/>), as FreeSWITCH bridges one:
/// RTP (<see cref="SipMedia"/>), no WebRTC. The phone hears the sound (Opus, G.711 mu-law or A-law, or G.722, as the
/// call agrees) and, if it offered H.264 video, sees one stream: the one its
/// <see cref="SipEndpoint.QueryHeader"/> selects, or else the first screen. That video comes from
/// the stream's live encoder at <see cref="VideoBitrateBps"/>, which makes the picture smaller to
/// suit (a 2560x1440 screen becomes 1280x720), since a phone takes far less than the recording.
/// <para>
/// The call is two-way: the phone's sound and its camera's H.264, if it sends them, go to its
/// <see cref="CallerFeed"/>, to be played and shown at this PC and nowhere else (talking back); a
/// frame of its camera that cannot be decoded asks it for a key frame. The call ends when either
/// side hangs up or the phone's media stop coming.
/// </para>
/// </summary>
internal sealed class SipPhoneCall : ISipCall
{
    /// <summary>The bit rate of a phone's video, which the stream's live encoder is set to.</summary>
    internal const int VideoBitrateBps = 1_500_000;

    /// <summary>The payload type the capture client gives H.264 in its answer, when the offer leaves it free.</summary>
    private const int H264PayloadType = 96;

    /// <summary>The H.264 the capture client sends a phone: packetization mode 1 (FU-A), Constrained Baseline, level 3.1.</summary>
    internal const string H264Parameters = "packetization-mode=1;profile-level-id=42e01f";

    private const int VideoClockRate = 90000;

    private readonly SipEndpoint _endpoint;
    private readonly StreamServer _server;
    private readonly SIPRequest _invite;
    private readonly SIPUserAgent _agent;
    private readonly RTPSession _session;
    private readonly object _sendLock = new();
    private readonly uint _audioTimestampBase = (uint)Random.Shared.Next();
    private readonly uint _videoTimestampBase = (uint)Random.Shared.Next();
    private int _audioPayloadType = -1;
    private WebRtcAudioCodec _audioCodec = WebRtcAudioCodec.None;
    private int _videoPayloadType = -1;
    private bool _waitingForKeyFrame = true;
    private volatile bool _connected;
    private int _ended;
    private volatile CallerFeed? _feed;
    private uint _cameraSsrc; // the SSRC the phone's camera comes with, once it has come

    /// <param name="endpoint">The endpoint the call came to, which is told when it ends.</param>
    /// <param name="server">The server whose video and sound the phone gets.</param>
    /// <param name="transport">The SIP transport the call came on.</param>
    /// <param name="invite">The INVITE, with the phone's offer (<see cref="SipMedia.OffersSound"/>).</param>
    /// <param name="identity">Who the phone's token makes it.</param>
    /// <param name="select">The stream it asked for (select= in <see cref="SipEndpoint.QueryHeader"/>), or null for the first screen.</param>
    /// <param name="caller">Who called, by SIP address, for the log.</param>
    /// <param name="viewer">Who is watching, for the person at this PC: the name the SIP server gave, or the phone's number (<see cref="ViewerNames.ForCall"/>).</param>
    /// <param name="encrypted">Whether its media are SRTP, as its offer has them, rather than plain RTP.</param>
    public SipPhoneCall(SipEndpoint endpoint, StreamServer server, SIPTransport transport, SIPRequest invite, ClientIdentity identity, string? select, string caller, string viewer = ViewerNames.Someone, bool encrypted = false)
    {
        _session = SipMedia.Session(encrypted);
        if (encrypted)
        {
            _ = new SipKeepAlive(_session, _sendLock); // which ends with the session
        }

        _endpoint = endpoint;
        _server = server;
        _invite = invite;
        Identity = identity;
        Caller = caller;
        CallerName = viewer;
        _agent = new SIPUserAgent(transport, null);

        IReadOnlyList<EncodedStream> sources = server.Sources;
        EncodedStream? source = select is null
            ? sources.FirstOrDefault(stream => !stream.Id.StartsWith("camera", StringComparison.Ordinal)) ?? sources.FirstOrDefault()
            : sources.FirstOrDefault(stream => stream.Id == select.Split(',')[0].Trim());
        bool video = OffersH264(invite.Body);
        SourceId = video ? source?.Id : null;

        // Both ways: what the phone sends is played and shown here. With no stream to send, its
        // camera can still come.
        _session.addTrack(new MediaStreamTrack(WebRtcAudio.PhoneFormats(), MediaStreamStatusEnum.SendRecv));
        if (video)
        {
            var format = new VideoFormat(VideoCodecsEnum.H264, H264PayloadType, VideoClockRate, H264Parameters);
            _session.addTrack(new MediaStreamTrack(format, SourceId is null ? MediaStreamStatusEnum.RecvOnly : MediaStreamStatusEnum.SendRecv));
        }

        _session.OnAudioFrameReceived += frame => _feed?.Audio(WebRtcAudio.CodecOf(frame.AudioFormat), frame.EncodedAudio);
        _session.OnVideoFrameReceived += (_, _, frame, format) => _feed?.Video(format.Codec, frame);
        _session.OnRtpPacketReceived += (_, media, packet) =>
        {
            if (media == SDPMediaTypesEnum.video)
            {
                _cameraSsrc = packet.Header.SyncSource;
            }
        };
        _session.OnReceiveReport += (_, media, report) => OnRtcpReport(media, report);
        _session.OnTimeout += media => End($"its {media} stopped coming");
        _session.OnRtpClosed += reason => End($"the call ended ({reason})");
        _agent.OnCallHungup += _ => End("it hung up");
    }

    /// <summary>Who the phone's token makes it.</summary>
    public ClientIdentity Identity { get; }

    /// <summary>Who called, by SIP address.</summary>
    public string Caller { get; }

    /// <summary>Who called, as the SIP server named them, or by their number (<see cref="ViewerNames.ForCall"/>).</summary>
    public string CallerName { get; }

    /// <summary>Who is watching, for the person at this PC: the person in the people file whose token the phone gave, or else <see cref="CallerName"/>.</summary>
    public string WatcherName => ViewerNames.Clean(Identity.Name) ?? CallerName;

    /// <summary>The stream the phone sees; null for sound only (it offered no H.264, or there is no stream).</summary>
    public string? SourceId { get; }

    /// <summary>Where what the phone sends goes (<see cref="TalkBackCallers"/>): set as the server takes the call on (<see cref="StreamServer.AddPhone"/>).</summary>
    internal CallerFeed? Feed
    {
        get => _feed;
        set
        {
            _feed = value;
            if (value is not null)
            {
                value.KeyFrameWanted += AskForKeyFrame;
            }
        }
    }

    /// <summary>The codec the phone hears the sound in, once answered.</summary>
    public WebRtcAudioCodec AudioCodec => _audioCodec;

    /// <summary>Answers; once answered, the phone is one of the server's clients.</summary>
    public async Task AnswerAsync()
    {
        SIPServerUserAgent incoming = _agent.AcceptCall(_invite);
        bool answered;
        try
        {
            answered = await _agent.Answer(incoming, _session);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not answer the phone call from {Caller}: {ex.Message}");
            answered = false;
        }

        if (!answered || Volatile.Read(ref _ended) == 1)
        {
            End("it could not be answered");
            return;
        }

        lock (_sendLock)
        {
            if (_session.AudioStream?.GetSendingFormat() is { } audio && audio.ID >= 0)
            {
                _audioPayloadType = audio.ID;
                _audioCodec = WebRtcAudio.CodecOf(audio.ToAudioFormat());
            }

            if (SourceId is not null && _session.VideoStream?.GetSendingFormat() is { } video && video.ID >= 0)
            {
                _videoPayloadType = video.ID;
            }

            _connected = true;
        }

        _server.AddPhone(this);
        string watching = _videoPayloadType >= 0 ? $"{SourceId} and the sound" : "the sound only";
        AppLog.Info($"Phone call from {WatcherName} ({Caller}): it gets {watching} ({_audioCodec}). Clients: {_server.ClientCount}");
        if (SourceId is not null)
        {
            _server.RequestKeyFrame(SourceId, VideoEncoding.Reduced);
        }
    }

    /// <summary>
    /// Sends a frame of the phone's stream from its live encoder (<see cref="VideoEncoding.Reduced"/>),
    /// starting at a key frame. Called on the live encoder's thread.
    /// </summary>
    public void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding)
    {
        if (!_connected || encoding != VideoEncoding.Reduced || sourceId != SourceId || _videoPayloadType < 0)
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                if (_waitingForKeyFrame && !frame.IsKeyFrame)
                {
                    return;
                }

                _waitingForKeyFrame = false;
                uint timestamp = unchecked(_videoTimestampBase + (uint)(frame.Timestamp * VideoClockRate / TimeSpan.TicksPerSecond));
                foreach ((byte[] payload, bool marker) in H264Packetizer.Packetize(frame.Data))
                {
                    _session.SendRtpRaw(SDPMediaTypesEnum.video, payload, timestamp, marker ? 1 : 0, _videoPayloadType);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Video send to the phone {Caller} failed: {ex.Message}");
        }
    }

    /// <summary>Sends 20 ms of sound, if it is in the codec the phone agreed on. Called on the mixer's thread.</summary>
    public void SendAudio(WebRtcAudioCodec codec, byte[] payload, long captureTime)
    {
        if (!_connected || codec != _audioCodec || _audioPayloadType < 0)
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                _session.SendRtpRaw(SDPMediaTypesEnum.audio, payload, WebRtcAudio.RtpTimestamp(codec, _audioTimestampBase, captureTime), 0, _audioPayloadType);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Audio send to the phone {Caller} failed: {ex.Message}");
        }
    }

    /// <summary>Ends the call, once: the phone is no longer a client, the call is hung up (unless the phone did) and its media closed.</summary>
    public void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        _connected = false;
        _endpoint.Remove(this);
        if (_server.RemovePhone(this))
        {
            AppLog.Info($"Phone call from {WatcherName} ({Caller}) ended ({reason}). Clients: {_server.ClientCount}");
        }

        try
        {
            if (_agent.IsCallActive)
            {
                _agent.Hangup();
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Hanging up the phone call from {Caller}: {ex.Message}");
        }

        try
        {
            _session.Close(reason);
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Closing the media of the phone call from {Caller}: {ex.Message}");
        }
    }

    /// <summary>A phone that lost video asks for a key frame (PLI or FIR): of the live encoder its stream comes from.</summary>
    private void OnRtcpReport(SDPMediaTypesEnum media, RTCPCompoundPacket report)
    {
        if (media == SDPMediaTypesEnum.video && SourceId is not null
            && report.Feedback is { } feedback
            && feedback.Header.PacketType == RTCPReportTypesEnum.PSFB
            && feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
        {
            _server.RequestKeyFrame(SourceId, VideoEncoding.Reduced);
        }
    }

    /// <summary>The phone's camera could not be decoded: asks it for a key frame (a PLI), once its camera has come.</summary>
    private void AskForKeyFrame()
    {
        uint ssrc = _cameraSsrc;
        if (ssrc == 0 || !_connected)
        {
            return;
        }

        try
        {
            _session.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(_session.VideoStream?.LocalTrack?.Ssrc ?? 0, ssrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Asking the phone {Caller} for a key frame of its camera failed: {ex.Message}");
        }
    }

    /// <summary>Whether an offer has video that takes H.264.</summary>
    internal static bool OffersH264(string? sdp)
    {
        try
        {
            return !string.IsNullOrEmpty(sdp) && SDP.ParseSDPDescription(sdp).Media.Any(media =>
                media.Media == SDPMediaTypesEnum.video && media.Port != 0
                && media.MediaFormats.Values.Any(format => format.Name()?.Equals("H264", StringComparison.OrdinalIgnoreCase) == true));
        }
        catch (Exception)
        {
            return false;
        }
    }
}
