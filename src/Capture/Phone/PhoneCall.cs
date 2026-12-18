using Capture.Audio;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace Capture.Phone;

/// <summary>
/// One call of the capture client's phone (<see cref="PhoneLine"/>), either way, through the SIP
/// server: RTP, as desk phones and FreeSWITCH have it (SRTP for an account reached over TLS: see
/// <see cref="SipMedia"/>), with sound both ways and H.264 video both ways. What the other side sends goes to its <see cref="CallerFeed"/>, to be played and
/// shown at this PC (never recorded: see <see cref="CallerPlayback"/>); what is sent is the
/// microphone (<see cref="SendAudio"/>) and the video of one stream from its live encoder
/// (<see cref="SendVideo"/>), as a phone that watches gets it.
/// <para>
/// A call to this PC rings (180) until it is answered or declined (486), or the caller gives up
/// (CANCEL). A call from it goes to sip:number@server, From the capture client's own number, and
/// answers the server's challenge (407) with the account's credentials; the far end may play
/// early media (183 with SDP: an announcement, a refusal) before it answers or refuses. Either
/// side may put the call on hold (a re-INVITE that only sends, or sends nothing); while it is, no
/// sound or video is sent, and nothing that comes is played.
/// </para>
/// </summary>
internal sealed class PhoneCall
{
    /// <summary>The payload type H.264 is offered with.</summary>
    private const int H264PayloadType = 96;

    private const int VideoClockRate = 90000;

    private readonly PhoneLine _line;
    private readonly SIPUserAgent _agent;
    private readonly RTPSession _session;
    private readonly object _lock = new();
    private readonly object _sendLock = new();
    private readonly PhoneAudioEncoder _encoder = new();
    private readonly uint _audioTimestampBase = (uint)Random.Shared.Next();
    private readonly uint _videoTimestampBase = (uint)Random.Shared.Next();
    private readonly CallerFeed _feed;
    private SIPServerUserAgent? _incoming; // a call to this PC, until it is answered or declined
    private PhoneCallInfo _info;
    private int _audioPayloadType = -1;
    private WebRtcAudioCodec _audioCodec = WebRtcAudioCodec.None;
    private int _videoPayloadType = -1;
    private string? _sending; // the stream whose video is sent
    private bool _waitingForKeyFrame = true;
    private bool _earlyMedia; // the far end sent sound before it answered
    private uint _cameraSsrc; // the SSRC the other side's camera comes with, once it has come
    private int _ended;
    private Task _keys = Task.CompletedTask; // under _sendLock: the keys sent so far, one after another

    private PhoneCall(PhoneLine line, SIPTransport transport, PhoneCallInfo info, CallerFeed feed, bool encrypted)
    {
        _session = SipMedia.Session(encrypted);
        if (encrypted)
        {
            _ = new SipKeepAlive(_session, _sendLock); // which ends with the session
        }

        _line = line;
        _info = info;
        _feed = feed;
        _feed.KeyFrameWanted += AskForKeyFrame;
        _agent = new SIPUserAgent(transport, null);

        _session.addTrack(new MediaStreamTrack(AudioFormats(), MediaStreamStatusEnum.SendRecv));
        _session.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, H264PayloadType, VideoClockRate, SipPhoneCall.H264Parameters), MediaStreamStatusEnum.SendRecv));

        _session.OnAudioFrameReceived += frame => _feed.Audio(WebRtcAudio.CodecOf(frame.AudioFormat), frame.EncodedAudio);
        _session.OnVideoFrameReceived += (_, _, frame, format) => _feed.Video(format.Codec, frame);
        _session.OnRtpPacketReceived += (_, media, packet) => OnPacket(media, packet);
        _session.OnReceiveReport += (_, media, report) => OnRtcpReport(media, report);
        _session.OnTimeout += media =>
        {
            // Sound that stops ends the call; video may stop for a camera turned off, and a call on
            // hold may send nothing.
            if (media == SDPMediaTypesEnum.audio && !Info.OnHold && !Info.HeldByOther)
            {
                End("its sound stopped coming");
            }
        };
        _session.OnRtpClosed += reason => End("hung up");
        _agent.OnCallHungup += _ => End("hung up");
        _agent.RemotePutOnHold += () => Update(info => info with { HeldByOther = true });
        _agent.RemoteTookOffHold += () => Update(info => info with { HeldByOther = false });
    }

    /// <summary>The call, as the phone window shows it.</summary>
    public PhoneCallInfo Info
    {
        get
        {
            lock (_lock)
            {
                return _info;
            }
        }
    }

    /// <summary>The call's number (<see cref="PhoneCallInfo.Id"/>).</summary>
    public long Id => _info.Id;

    /// <summary>Whether the far end of a call from this PC has sent sound before answering: its own ringing, or an announcement, which a ringback would drown.</summary>
    public bool HasEarlyMedia => Volatile.Read(ref _earlyMedia);

    /// <summary>
    /// The formats of the sound, in order of preference: G.722 (wideband, which desk phones take),
    /// then G.711 mu-law and A-law, then Opus. Telephone events (RFC 4733) go with them, for the
    /// dial pad.
    /// </summary>
    internal static List<AudioFormat> AudioFormats() =>
    [
        new AudioFormat(SDPWellKnownMediaFormatsEnum.G722),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
        new AudioFormat(AudioCodecsEnum.OPUS, WebRtcAudio.OpusPayloadType, PcmFormat.SampleRate, 2, WebRtcAudio.OpusParameters),
    ];

    /// <summary>A call to this PC, not ringing yet: <see cref="Ring"/> rings it.</summary>
    /// <param name="encrypted">Whether its media are SRTP, as its offer has them (<see cref="SipAccount.Encrypted"/>).</param>
    public static PhoneCall Incoming(PhoneLine line, SIPTransport transport, SIPRequest invite, PhoneCallInfo info, CallerFeed feed, bool encrypted)
    {
        var call = new PhoneCall(line, transport, info, feed, encrypted);
        SIPServerUserAgent incoming = call._agent.AcceptCall(invite);
        call._incoming = incoming;
        incoming.CallCancelled += (_, _) => call.End("missed");
        return call;
    }

    /// <summary>A call from this PC, not placed yet: <see cref="Place"/> places it.</summary>
    /// <param name="encrypted">Whether it offers SRTP, and nothing else (<see cref="SipAccount.Encrypted"/>).</param>
    public static PhoneCall Outgoing(PhoneLine line, SIPTransport transport, PhoneCallInfo info, CallerFeed feed, bool encrypted) => new(line, transport, info, feed, encrypted);

    /// <summary>Tells the caller that it rings (180 Ringing).</summary>
    public void Ring()
    {
        try
        {
            _incoming?.Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: telling {Info.Name} that it rings: {ex.Message}");
        }
    }

    /// <summary>Places the call to <paramref name="dialed"/>, from <paramref name="account"/>'s number; it ends by itself if it fails.</summary>
    public void Place(SipAccount account, string dialed) => _ = PlaceAsync(account, dialed);

    /// <summary>Answers a call that rings: true once it is answered.</summary>
    public async Task<bool> AnswerAsync()
    {
        SIPServerUserAgent? incoming;
        lock (_lock)
        {
            incoming = _info.State == PhoneCallState.Ringing ? _incoming : null;
            _incoming = null;
        }

        if (incoming is null)
        {
            return false;
        }

        bool answered;
        try
        {
            answered = await _agent.Answer(incoming, _session);
        }
        catch (Exception ex)
        {
            Log.Warn($"Phone: the call from {Info.Name} could not be answered: {ex.Message}");
            answered = false;
        }

        if (!answered || Volatile.Read(ref _ended) == 1)
        {
            End("could not be answered");
            return false;
        }

        Connected();
        return true;
    }

    /// <summary>Turns a call that rings away as busy (486 Busy Here).</summary>
    public void Decline()
    {
        SIPServerUserAgent? incoming;
        lock (_lock)
        {
            incoming = _incoming;
            _incoming = null;
        }

        try
        {
            incoming?.Reject(SIPResponseStatusCodesEnum.BusyHere, null, null);
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: declining the call from {Info.Name}: {ex.Message}");
        }

        End("declined");
    }

    /// <summary>Ends the call from this side: cancels one not answered yet, declines one that rings, hangs up one answered.</summary>
    public void HangUp()
    {
        switch (Info.State)
        {
            case PhoneCallState.Ringing:
                Decline();
                break;
            case PhoneCallState.Calling:
                End("cancelled"); // which cancels it
                break;
            default:
                End("hung up");
                break;
        }
    }

    /// <summary>Puts the call on hold (a re-INVITE that only sends) or takes it off (sends and receives), if it is answered.</summary>
    public void Hold(bool held)
    {
        if (Info.State != PhoneCallState.Connected || Info.OnHold == held)
        {
            return;
        }

        Update(info => info with { OnHold = held });
        try
        {
            if (held)
            {
                _agent.PutOnHold();
            }
            else
            {
                _agent.TakeOffHold();
                RequestKeyFrame(); // the far end has had no video for a while
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Phone: the call with {Info.Name} could not be {(held ? "put on hold" : "taken off hold")}: {ex.Message}");
        }
    }

    /// <summary>Sends a key of the dial pad as an RFC 4733 telephone event, if the call is answered and the key is one.</summary>
    public void SendDigit(char key)
    {
        if (Info.State != PhoneCallState.Connected || DialString.EventOf(key) is not { } tone)
        {
            return;
        }

        // One after another: an event is several packets over a while, and two at once would mix.
        lock (_sendLock)
        {
            _keys = _keys.ContinueWith(_ => Send(), TaskScheduler.Default).Unwrap();
        }

        async Task Send()
        {
            try
            {
                await _agent.SendDtmf(tone);
            }
            catch (Exception ex)
            {
                Log.Debug($"Phone: the key {key} could not be sent to {Info.Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Sends 20 ms of the microphone (silence if <paramref name="muted"/>), in the codec agreed, if
    /// the call is answered and neither side holds it. Called on the microphone's thread.
    /// </summary>
    public void SendAudio(AudioFrame frame, bool muted)
    {
        PhoneCallInfo info = Info;
        if (info.State != PhoneCallState.Connected || info.OnHold || info.HeldByOther)
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                if (_audioPayloadType < 0)
                {
                    return;
                }

                AudioFrame sent = muted ? new AudioFrame { Samples = new short[frame.Samples.Length], Timestamp = frame.Timestamp } : frame;
                if (_encoder.Encode(_audioCodec, sent) is { } payload)
                {
                    _session.SendRtpRaw(SDPMediaTypesEnum.audio, payload, WebRtcAudio.RtpTimestamp(_audioCodec, _audioTimestampBase, frame.Timestamp), 0, _audioPayloadType);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: sound to {info.Name} failed: {ex.Message}");
        }
    }

    /// <summary>The stream whose video the call sends now; null for none. Set by the phone, which asks the stream for a key frame.</summary>
    public string? Sending
    {
        get => Info.Sending;
        set
        {
            lock (_sendLock)
            {
                if (_sending == value)
                {
                    return;
                }

                _sending = value;
                _waitingForKeyFrame = true;
            }

            Update(info => info with { Sending = value });
        }
    }

    /// <summary>
    /// Sends a frame of the stream the call sends, from its live encoder (<see cref="VideoEncoding.Reduced"/>),
    /// starting at a key frame, if the call is answered and neither side holds it. Called on the live encoder's thread.
    /// </summary>
    public void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding)
    {
        PhoneCallInfo info = Info;
        if (encoding != VideoEncoding.Reduced || info.State != PhoneCallState.Connected || info.OnHold || info.HeldByOther)
        {
            return;
        }

        try
        {
            lock (_sendLock)
            {
                if (sourceId != _sending || _videoPayloadType < 0 || (_waitingForKeyFrame && !frame.IsKeyFrame))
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
            Log.Debug($"Phone: video to {info.Name} failed: {ex.Message}");
        }
    }

    /// <summary>Ends the call, once, whatever ended it: hangs up if it is still up, and closes its media. Threads: any.</summary>
    public void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        PhoneCallState was = Info.State;
        PhoneCallInfo ended = Update(info => info with { State = PhoneCallState.Ended, Ended = reason }, notify: false);
        try
        {
            if (was == PhoneCallState.Calling)
            {
                _agent.Cancel();
            }
            else if (_agent.IsCallActive)
            {
                _agent.Hangup();
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: hanging up the call with {ended.Name}: {ex.Message}");
        }

        try
        {
            _session.Close(reason);
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: closing the media of the call with {ended.Name}: {ex.Message}");
        }

        _line.OnEnded(this, ended);
        _feed.Dispose();

        // Not on this thread, which may be the user agent's own, telling of what ended the call.
        _ = Task.Run(() =>
        {
            try
            {
                _agent.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug($"Phone: letting go of the call with {ended.Name}: {ex.Message}");
            }
        });
    }

    /// <summary>Places the call, answering the server's challenge; ends it if it fails.</summary>
    private async Task PlaceAsync(SipAccount account, string dialed)
    {
        _agent.ClientCallRinging += (_, response) => Update(info => info.State == PhoneCallState.Calling ? info with { Alerting = true } : info);
        _agent.ClientCallFailed += (_, error, response) => End(response is null ? error : $"{(int)response.Status} {response.ReasonPhrase}".Trim());
        var call = new SIPCallDescriptor(
            account.User,
            account.Password,
            $"sip:{DialString.UserPart(dialed)}@{account.Server}",
            $"<{account.AddressOfRecord}>",
            null,
            null,
            null,
            null,
            SIPCallDirection.Out,
            SDP.SDP_MIME_CONTENTTYPE,
            null,
            null);

        bool answered;
        try
        {
            answered = await _agent.Call(call, _session);
        }
        catch (Exception ex)
        {
            Log.Warn($"Phone: the call to {dialed} could not be placed: {ex.Message}");
            answered = false;
        }

        if (answered && Volatile.Read(ref _ended) == 0)
        {
            Connected();
        }
        else
        {
            End("could not be placed");
        }
    }

    /// <summary>The call is answered: what it sends is agreed, and the phone told.</summary>
    private void Connected()
    {
        lock (_sendLock)
        {
            if (_session.AudioStream?.GetSendingFormat() is { } audio && audio.ID >= 0)
            {
                _audioPayloadType = audio.ID;
                _audioCodec = WebRtcAudio.CodecOf(audio.ToAudioFormat());
            }

            if (_session.VideoStream?.GetSendingFormat() is { } video && video.ID >= 0 && video.Name()?.Equals("H264", StringComparison.OrdinalIgnoreCase) == true)
            {
                _videoPayloadType = video.ID;
            }
        }

        PhoneCallInfo info = Update(info => info with { State = PhoneCallState.Connected, Alerting = false, ConnectedAt = Environment.TickCount64 });
        string media = $"{_audioCodec} sound, {(_videoPayloadType >= 0 ? "H.264 video" : "no video")}";
        Log.Info(info.Incoming ? $"Phone: answered the call from {Describe(info)} ({media})." : $"Phone: {Describe(info)} answered ({media}).");
        RequestKeyFrame();
    }

    /// <summary>Changes what the call is, under its lock, then tells the phone (unless <paramref name="notify"/> is false); returns the new state.</summary>
    private PhoneCallInfo Update(Func<PhoneCallInfo, PhoneCallInfo> change, bool notify = true)
    {
        PhoneCallInfo before;
        PhoneCallInfo after;
        lock (_lock)
        {
            before = _info;
            if (before.State == PhoneCallState.Ended)
            {
                return before;
            }

            after = _info = change(before);
        }

        if (notify && after != before)
        {
            _line.OnChanged(this);
        }

        return after;
    }

    private void OnPacket(SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (media == SDPMediaTypesEnum.video)
        {
            _cameraSsrc = packet.Header.SyncSource;
        }
        else if (media == SDPMediaTypesEnum.audio && !_earlyMedia && Info.State == PhoneCallState.Calling)
        {
            Volatile.Write(ref _earlyMedia, true);
            Update(info => info with { Alerting = true }, notify: false);
            _line.OnChanged(this); // the ringback stops, as the far end plays its own
        }
    }

    /// <summary>The other side lost video and asks for a key frame (PLI or FIR): of the stream sent.</summary>
    private void OnRtcpReport(SDPMediaTypesEnum media, RTCPCompoundPacket report)
    {
        if (media == SDPMediaTypesEnum.video
            && report.Feedback is { } feedback
            && feedback.Header.PacketType == RTCPReportTypesEnum.PSFB
            && feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
        {
            RequestKeyFrame();
        }
    }

    private void RequestKeyFrame()
    {
        if (Info.Sending is { } source)
        {
            _line.RequestKeyFrame(source);
        }
    }

    /// <summary>The other side's camera could not be decoded: asks it for a key frame (a PLI), once its camera has come.</summary>
    private void AskForKeyFrame()
    {
        uint ssrc = _cameraSsrc;
        if (ssrc == 0 || Info.State != PhoneCallState.Connected)
        {
            return;
        }

        try
        {
            _session.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(_session.VideoStream?.LocalTrack?.Ssrc ?? 0, ssrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch (Exception ex)
        {
            Log.Debug($"Phone: asking {Info.Name} for a key frame of their camera failed: {ex.Message}");
        }
    }

    /// <summary>"Front desk (400001)", or the number alone when that is all there is.</summary>
    internal static string Describe(PhoneCallInfo call) => call.Name == call.Number ? call.Number : $"{call.Name} ({call.Number})";
}
