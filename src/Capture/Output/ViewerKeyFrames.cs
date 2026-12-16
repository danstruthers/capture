namespace Capture.Output;

/// <summary>
/// How often viewers' browsers may have a stream's encoders make a key frame (a PLI or FIR, or a
/// frame a viewer's pacer had to leave out): of the stream's own encoder, whose key frames go into
/// the recording too and make it larger, at most every <see cref="FullInterval"/>; of an encoder
/// that serves only viewers (a live encoder, the VP8 encoder) every <see cref="LiveInterval"/>.
/// However many viewers ask: each of them is held to that on its own too (<see cref="WebRtcPeer"/>),
/// but six viewers on poor networks would otherwise have the recording's encoder make three key
/// frames a second. Key frames the recording itself asks for (a new file) are not limited.
/// <para>Thread-safe.</para>
/// </summary>
/// <param name="time">The clock the intervals are measured on.</param>
internal sealed class ViewerKeyFrames(TimeProvider time)
{
    /// <summary>The least time between two key frames viewers ask of a stream's own encoder: they cost the recording.</summary>
    public static readonly TimeSpan FullInterval = TimeSpan.FromSeconds(2);

    /// <summary>The least time between two key frames viewers ask of a live encoder, or the VP8 encoder.</summary>
    public static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<(string SourceId, VideoEncoding Encoding), long> _askedAt = [];

    /// <summary>Whether a viewer may have this encoding of the stream make a key frame now; if so, counts it as asked.</summary>
    public bool Allow(string sourceId, VideoEncoding encoding)
    {
        long now = time.GetTimestamp();
        long interval = (long)((encoding == VideoEncoding.Full ? FullInterval : LiveInterval).TotalSeconds * time.TimestampFrequency);
        lock (_askedAt)
        {
            if (_askedAt.TryGetValue((sourceId, encoding), out long askedAt) && now - askedAt < interval)
            {
                return false;
            }

            _askedAt[(sourceId, encoding)] = now;
            return true;
        }
    }
}
