using Capture.Audio;
using SIPSorceryMedia.Abstractions;

namespace Capture.Output;

/// <summary>The audio codec a viewer's WebRTC session, or a phone's call, agreed on.</summary>
internal enum WebRtcAudioCodec
{
    /// <summary>None (yet): the session has no audio, or is not connected.</summary>
    None,

    /// <summary>Opus at 48 kHz (<see cref="OpusStreamEncoder"/>): the mix as the recordings have it.</summary>
    Opus,

    /// <summary>G.711 mu-law (PCMU) at 8 kHz: the mix cut down to <see cref="StreamFormat"/>, for a browser that does not take Opus.</summary>
    G711,

    /// <summary>G.711 A-law (PCMA) at 8 kHz, as <see cref="G711"/>: for a phone that takes it rather than mu-law.</summary>
    G711ALaw,

    /// <summary>G.722 at 16 kHz (on an 8 kHz RTP clock, as RFC 3551 has it): for a phone that takes it.</summary>
    G722,
}

/// <summary>
/// The audio formats offered to viewers over WebRTC and taken from phones, and the RTP times of
/// their packets. Opus is offered first, so that a browser that takes it chooses it; G.711 follows
/// as the fallback. A phone may agree on A-law or G.722 as well (<see cref="PhoneFormats"/>).
/// </summary>
internal static class WebRtcAudio
{
    /// <summary>
    /// The payload type of Opus: dynamic, so any would do; 111 is the one browsers use for it. The
    /// video tracks' payload types go round it (<see cref="WebRtcPeer"/>).
    /// </summary>
    public const int OpusPayloadType = 111;

    /// <summary>
    /// Opus's format parameters: a 10 ms minimum packet time, and in-band forward error correction,
    /// which this side as a receiver could use (RFC 7587). They are what browsers offer themselves.
    /// </summary>
    public const string OpusParameters = "minptime=10;useinbandfec=1";

    /// <summary>
    /// The formats of the audio track, in order of preference: Opus, then G.711 mu-law. Opus is
    /// declared as "opus/48000/2" as RFC 7587 requires, though what is sent is one channel.
    /// </summary>
    public static List<AudioFormat> Formats() =>
    [
        new AudioFormat(AudioCodecsEnum.OPUS, OpusPayloadType, PcmFormat.SampleRate, 2, OpusParameters),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU),
    ];

    /// <summary>
    /// The formats a phone's call may agree on, in order of preference: those of
    /// <see cref="Formats"/>, then G.711 A-law and G.722, which phones and PBXs often prefer. Each is
    /// sent as well as received, as the call is two-way.
    /// </summary>
    public static List<AudioFormat> PhoneFormats() =>
    [
        .. Formats(),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.G722),
    ];

    /// <summary>Which of the codecs this format is: <see cref="WebRtcAudioCodec.None"/> for one that was not offered.</summary>
    public static WebRtcAudioCodec CodecOf(AudioFormat format) => format.Codec switch
    {
        AudioCodecsEnum.OPUS => WebRtcAudioCodec.Opus,
        AudioCodecsEnum.PCMU => WebRtcAudioCodec.G711,
        AudioCodecsEnum.PCMA => WebRtcAudioCodec.G711ALaw,
        AudioCodecsEnum.G722 => WebRtcAudioCodec.G722,
        _ => WebRtcAudioCodec.None,
    };

    /// <summary>The codec's RTP clock rate: 48 kHz for Opus whatever it carries (RFC 7587), 8 kHz for G.711, and for G.722 too (RFC 3551).</summary>
    public static int ClockRate(WebRtcAudioCodec codec) => codec == WebRtcAudioCodec.Opus ? PcmFormat.SampleRate : StreamFormat.SampleRate;

    /// <summary>
    /// The RTP timestamp of a packet captured at <paramref name="captureTime"/> (100 ns units on the
    /// session clock), counted from <paramref name="timestampBase"/> at the codec's clock rate: each
    /// 20 ms frame is 960 later in Opus, 160 in G.711 and G.722.
    /// </summary>
    public static uint RtpTimestamp(WebRtcAudioCodec codec, uint timestampBase, long captureTime) =>
        unchecked(timestampBase + (uint)(captureTime * ClockRate(codec) / MediaClock.TicksPerSecond));
}
