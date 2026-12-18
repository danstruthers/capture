using SIPSorcery.Net;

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
    public static RTPSession Session(bool encrypted) => new(new RtpSessionConfig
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

    private static bool IsSound(SDPMediaAnnouncement medium) => medium.Media == SDPMediaTypesEnum.audio;

    private static bool HasProfile(SDPMediaAnnouncement medium, string profile) => medium.Transport.Trim().Equals(profile, StringComparison.OrdinalIgnoreCase);
}
