namespace Capture.Video;

/// <summary>
/// The bit rate a live encoder for viewers encodes at (<see cref="LiveEncoder"/>,
/// <see cref="Vp8LiveEncoder"/>), following the target it is given: the first at once; after that
/// a new one at most every <see cref="Down"/> when lower and every <see cref="Up"/> when higher, and
/// only when it differs from the one in use by <see cref="Share"/> or more. A viewer's estimate
/// wanders a little all the time, and each change can cost a key frame or a new encoder.
/// <para>Not thread-safe: the encoder's own thread uses it.</para>
/// </summary>
/// <param name="time">The clock the waits go by: the system's, unless a test moves one itself.</param>
internal sealed class LiveBitrate(TimeProvider time)
{
    /// <summary>A new bit rate has to differ from the one in use by at least this share to be taken.</summary>
    internal const double Share = 0.2;

    /// <summary>The least time between two changes of bit rate, down...</summary>
    internal static readonly TimeSpan Down = TimeSpan.FromSeconds(2);

    /// <summary>... and up.</summary>
    internal static readonly TimeSpan Up = TimeSpan.FromSeconds(5);

    private DateTimeOffset _appliedAt;

    /// <summary>The bit rate in use; 0 before the first target.</summary>
    public int Applied { get; private set; }

    /// <summary>The bit rate to encode at now, given the one wanted: <paramref name="target"/>, or the one in use if it may not change yet.</summary>
    public int Follow(int target)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (Applied == 0 || (Math.Abs(target - Applied) >= Share * Applied && now - _appliedAt >= (target < Applied ? Down : Up)))
        {
            (Applied, _appliedAt) = (target, now);
        }

        return Applied;
    }
}
