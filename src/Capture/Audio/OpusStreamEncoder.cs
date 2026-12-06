using Concentus.Enums;
using Concentus.Structs;

namespace Capture.Audio;

/// <summary>
/// Encodes the mix as Opus for viewers over WebRTC: each 20 ms frame of 48 kHz mono PCM becomes
/// one Opus packet, made once and sent to every viewer whose session agreed on Opus. The encoder
/// is Concentus, the managed port of the Opus reference library, always its managed code (not a
/// native opus.dll that the PC may have), so that it does the same everywhere.
/// <para>
/// The encoder carries its state from one frame to the next; after a gap (nobody wanted Opus for a
/// while, or the audio stopped) it starts again from silence, as <see cref="StreamDownsampler"/>
/// does. Not thread-safe: the mixer's thread calls it.
/// </para>
/// </summary>
internal sealed class OpusStreamEncoder
{
    /// <summary>
    /// The bit rate: 48 kbit/s. For one channel of speech and music that is full band (20 kHz) and
    /// close to the AAC of the recordings, at a sixth of the 384 kbit/s that would be PCM sent as it
    /// is, and less than the 64 kbit/s of the G.711 it replaces.
    /// </summary>
    public const int BitRate = 48000;

    /// <summary>The largest packet Opus makes for one frame (RFC 6716).</summary>
    private const int MaxPacketBytes = 1275;

    private readonly OpusEncoder _encoder;
    private readonly byte[] _packet = new byte[MaxPacketBytes];
    private long _nextTimestamp = long.MinValue;

    /// <summary>Creates the encoder: managed Concentus, 48 kHz mono at <see cref="BitRate"/>, tuned for any audio rather than speech alone.</summary>
    public OpusStreamEncoder()
    {
        // Concentus marks its managed encoder's constructor obsolete to steer callers to
        // OpusCodecFactory, which loads a native opus.dll instead when it finds one. Here the
        // managed one is wanted: no native library of unknown origin is loaded into the process.
#pragma warning disable CS0618
        _encoder = new OpusEncoder(PcmFormat.SampleRate, PcmFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO)
#pragma warning restore CS0618
        {
            Bitrate = BitRate,
        };
    }

    /// <summary>The frame as one Opus packet, for the RTP payload as it is (RFC 7587).</summary>
    public byte[] Encode(AudioFrame frame)
    {
        if (frame.Samples.Length != PcmFormat.SamplesPerFrame)
        {
            throw new ArgumentException($"A frame has {PcmFormat.SamplesPerFrame} samples, not {frame.Samples.Length}.", nameof(frame));
        }

        if (frame.Timestamp != _nextTimestamp)
        {
            _encoder.ResetState();
        }

        _nextTimestamp = frame.Timestamp + frame.Duration;
        int length = _encoder.Encode(frame.Samples, PcmFormat.SamplesPerFrame, _packet, _packet.Length);
        return _packet[..length];
    }
}
