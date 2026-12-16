using SIPSorcery.Media;

namespace Capture.Audio;

/// <summary>
/// Encodes the mix as G.722 for phones whose call agreed on it: each 20 ms frame cut down to 16 kHz
/// (<see cref="StreamDownsampler"/>) becomes 160 bytes at 64 kbit/s, made once and sent to every
/// such phone. The encoder is SIPSorcery's. It carries its state from one frame to the next, and
/// starts again after a gap, as <see cref="OpusStreamEncoder"/> does. Not thread-safe: the mixer's
/// thread calls it.
/// </summary>
internal sealed class G722StreamEncoder
{
    private const int BitRate = 64000;

    private readonly StreamDownsampler _downsampler = new(StreamDownsampler.Wideband);
    private readonly G722Codec _codec = new();
    private G722CodecState _state = new(BitRate, G722Flags.None);
    private long _nextTimestamp = long.MinValue;

    /// <summary>The frame as one G.722 payload: half a byte a sample at 16 kHz.</summary>
    public byte[] Encode(AudioFrame frame)
    {
        if (frame.Timestamp != _nextTimestamp)
        {
            _state = new G722CodecState(BitRate, G722Flags.None);
        }

        _nextTimestamp = frame.Timestamp + frame.Duration;
        short[] samples = _downsampler.Process(frame);
        byte[] payload = new byte[samples.Length / 2];
        int length = _codec.Encode(_state, payload, samples, samples.Length);
        return length == payload.Length ? payload : payload[..length];
    }
}
