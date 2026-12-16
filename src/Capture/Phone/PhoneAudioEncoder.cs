using Capture.Audio;
using Capture.Output;

namespace Capture.Phone;

/// <summary>
/// Encodes what the microphone says for one call, in the codec the call agreed on: Opus, G.711
/// mu-law or A-law, or G.722, each 20 ms a packet. A call has one of its own, as each codec keeps
/// what it heard last.
/// </summary>
internal sealed class PhoneAudioEncoder
{
    private readonly StreamDownsampler _downsampler = new();
    private OpusStreamEncoder? _opus;
    private G722StreamEncoder? _g722;

    /// <summary>20 ms of <paramref name="frame"/> in <paramref name="codec"/>; null for a codec there is no encoding in.</summary>
    public byte[]? Encode(WebRtcAudioCodec codec, AudioFrame frame) => codec switch
    {
        WebRtcAudioCodec.Opus => (_opus ??= new OpusStreamEncoder()).Encode(frame),
        WebRtcAudioCodec.G711 => StreamServer.MuLaw(_downsampler.Process(frame)),
        WebRtcAudioCodec.G711ALaw => StreamServer.ALaw(_downsampler.Process(frame)),
        WebRtcAudioCodec.G722 => (_g722 ??= new G722StreamEncoder()).Encode(frame),
        _ => null,
    };
}
