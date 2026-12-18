using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// Keeps the way open for what the far end of a SIP call sends, for a server on the internet: a
/// router in between (NAT) lets packets in only where one went out lately, and the server (its
/// rtpengine, say) sends to where it has had packets from. So a medium on which this end sends
/// nothing would never come either: an announcement before the call is answered, or the video of a
/// call that sends none.
/// <para>
/// As the call's media start, and then on each medium nothing was sent on for a while, one RTP
/// packet goes out with a payload type neither side has agreed on, which a receiver has to ignore
/// (RFC 6263, 4.6 and RFC 3550, 5.1); or, where no RTP may be sent (the far end holds the call), a
/// datagram that is not RTP. At first that is every second: the first packets of a call the capture
/// client answers are there before its answer is, and the server drops what it does not yet know of.
/// It ends with the session.
/// </para>
/// </summary>
internal sealed class SipKeepAlive : IDisposable
{
    /// <summary>How long a medium may be idle: what RFC 6263 advises, half of what the most impatient routers allow.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>As the media start: how long between packets, and how many times.</summary>
    private static readonly (TimeSpan Every, int Times) Opening = (TimeSpan.FromSeconds(1), 5);

    private static readonly byte[] Nothing = [.. "\r\n\r\n"u8];

    private readonly RTPSession _session;
    private readonly object _sending;
    private readonly TimeSpan? _every;
    private readonly Timer _timer;
    private uint _audioSent;
    private uint _videoSent;
    private int _opened; // how many times, of Opening's
    private volatile bool _ended;

    /// <param name="session">The call's media, not started yet.</param>
    /// <param name="sending">What the call locks while it sends on them.</param>
    /// <param name="every">How long a medium may be idle, from the start: as above unless given.</param>
    public SipKeepAlive(RTPSession session, object sending, TimeSpan? every = null)
    {
        _session = session;
        _sending = sending;
        _every = every;
        _timer = new Timer(_ => TickAgain(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        session.OnStarted += TickAgain;
        session.OnClosed += Dispose;
    }

    /// <summary>Sends a packet on each medium on which nothing was sent since the last time. Threads: any, one at a time.</summary>
    internal void Tick()
    {
        if (_ended)
        {
            return;
        }

        try
        {
            lock (_sending)
            {
                KeepOpen(_session.AudioStream, ref _audioSent);
                KeepOpen(_session.VideoStream, ref _videoSent);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Keeping a SIP call's media open failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _ended = true;
        _timer.Dispose();
    }

    private void TickAgain()
    {
        Tick();
        try
        {
            _timer.Change(_every ?? (_opened++ < Opening.Times ? Opening.Every : Interval), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // It has ended meanwhile.
        }
    }

    private void KeepOpen(MediaStream? stream, ref uint sentBefore)
    {
        if (stream is not { IsClosed: false, LocalTrack: { } track, RtcpSession: { } rtcp, DestinationEndPoint: { Port: > 0 } destination } || !stream.HasRtpChannel())
        {
            return; // not part of the call
        }

        if (rtcp.PacketsSentCount == sentBefore)
        {
            if (track.StreamStatus is MediaStreamStatusEnum.SendRecv or MediaStreamStatusEnum.SendOnly && stream.IsSecurityContextReady())
            {
                _session.SendRtpRaw(stream.MediaType, Nothing, rtcp.LastRtpTimestampSent, 0, UnusedPayloadType());
            }
            else
            {
                stream.GetRTPChannel().Send(RTPChannelSocketsEnum.RTP, destination, Nothing);
            }
        }

        sentBefore = rtcp.PacketsSentCount;
    }

    /// <summary>A payload type that means nothing in this call: in neither side's description.</summary>
    private int UnusedPayloadType()
    {
        HashSet<int> used = [.. new[] { _session.AudioStream?.LocalTrack, _session.VideoStream?.LocalTrack }
            .SelectMany(track => track?.Capabilities ?? [])
            .Concat(_session.RemoteDescription?.Media.SelectMany(media => media.MediaFormats.Values) ?? [])
            .Select(format => format.ID)];
        return Enumerable.Range(96, 32).Reverse().First(type => !used.Contains(type));
    }
}
