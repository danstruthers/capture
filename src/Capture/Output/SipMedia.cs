using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace Capture.Output;

/// <summary>
/// The sound and video of a SIP call with a phone, directly or through a PBX: RTP as desk phones
/// have it, with a port for each and no multiplexing. For an account reached over TLS
/// (<see cref="SipAccount.Encrypted"/>) they are SRTP, with the keys in the SDP (RTP/SAVP and
/// a=crypto, RFC 4568), which is safe because the SDP goes inside TLS; for any other they are plain
/// RTP. A call is one or the other, as its account is: never a choice the far end makes.
/// </summary>
internal static class SipMedia
{
    private const string PlainProfile = "RTP/AVP";
    private const string EncryptedProfile = "RTP/SAVP";

    /// <summary>A call's media session, with no tracks yet.</summary>
    public static RTPSession Session(bool encrypted) => new CallSession(new RtpSessionConfig
    {
        RtpSecureMediaOption = encrypted ? RtpSecureMediaOptionEnum.SdpCryptoNegotiation : RtpSecureMediaOptionEnum.None,
    });

    /// <summary>
    /// Whether an INVITE's SDP offers sound, as a phone's does, that a session made by
    /// <see cref="Session"/> can take: plain RTP; or, if <paramref name="encrypted"/>, SRTP with
    /// its keys, for the sound and for any video with it.
    /// </summary>
    public static bool OffersSound(string? sdp, bool encrypted)
    {
        if (string.IsNullOrEmpty(sdp))
        {
            return false;
        }

        try
        {
            SDPMediaAnnouncement[] media = [.. SDP.ParseSDPDescription(sdp).Media.Where(media => media.Port != 0)];
            return encrypted
                ? media.Any(IsSound) && media.All(medium => HasProfile(medium, EncryptedProfile) && medium.SecurityDescriptions.Count > 0)
                : media.Any(medium => IsSound(medium) && HasProfile(medium, PlainProfile));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Leaves each format's number (its RTP payload type) in an offer to either the sound or the
    /// video. An offer may use one number for both, as each comes to a port of its own (FreeSWITCH
    /// does for a browser's call: Opus and H.264 both 102), but SIPSorcery goes by the number alone
    /// where the SDP names no SSRCs, and takes it all for sound: the camera is heard, as noise, and
    /// never seen. The sound gives the number up if it has a codec by another (G.722, G.711);
    /// otherwise the video does, and is turned down if it has no other.
    /// </summary>
    internal static void KeepApart(SDP offer)
    {
        SDPMediaAnnouncement? sound = offer.Media.FirstOrDefault(IsSound);
        SDPMediaAnnouncement? video = offer.Media.FirstOrDefault(medium => medium.Media == SDPMediaTypesEnum.video && medium.Port != 0);
        if (sound is null || video is null)
        {
            return;
        }

        int[] shared = [.. sound.MediaFormats.Keys.Intersect(video.MediaFormats.Keys)];
        bool otherCodec = sound.MediaFormats.Any(format => !shared.Contains(format.Key) && IsCodec(format.Value));
        foreach (int number in shared)
        {
            if (otherCodec || !IsCodec(sound.MediaFormats[number]))
            {
                sound.MediaFormats.Remove(number);
            }
            else if (video.MediaFormats.Count > 1)
            {
                video.MediaFormats.Remove(number);
            }
            else
            {
                video.Port = 0; // as an offer of no video says it (RFC 3264, 5.1), which keeps a format too
            }
        }
    }

    /// <summary>Whether a format of the sound is one a call can be held in (<see cref="WebRtcAudio.CodecOf"/>), not telephone events or a codec there is none for.</summary>
    private static bool IsCodec(SDPAudioVideoMediaFormat format) => WebRtcAudio.CodecOf(format.ToAudioFormat()) != WebRtcAudioCodec.None;

    private static bool IsSound(SDPMediaAnnouncement medium) => medium.Media == SDPMediaTypesEnum.audio;

    private static bool HasProfile(SDPMediaAnnouncement medium, string profile) => medium.Transport.Trim().Equals(profile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A call's media session. It keeps the formats of each offer apart (<see cref="KeepApart"/>): the
    /// one that begins the call, and any that changes it. And a description from the far end and a
    /// change of direction (hold, resume) go one at a time: SIPSorcery (11.0.1) works out the new
    /// directions first and sets them after, so a change in between was lost. A call resumed just as
    /// the far end answered the hold then stayed on hold, though the phone showed it resumed.
    /// </summary>
    private sealed class CallSession(RtpSessionConfig config) : RTPSession(config), IMediaSession
    {
        private readonly object _directions = new();

        /// <summary>As the user agent asks for a direction, on the thread that holds or resumes the call.</summary>
        void IMediaSession.SetMediaStreamStatus(SDPMediaTypesEnum kind, MediaStreamStatusEnum status)
        {
            lock (_directions)
            {
                SetMediaStreamStatus(kind, status);
            }
        }

        public override SetDescriptionResultEnum SetRemoteDescription(SdpType sdpType, SDP sessionDescription)
        {
            if (sdpType == SdpType.offer)
            {
                KeepApart(sessionDescription);
            }

            lock (_directions)
            {
                return base.SetRemoteDescription(sdpType, sessionDescription);
            }
        }
    }
}
