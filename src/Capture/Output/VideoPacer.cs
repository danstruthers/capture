namespace Capture.Output;

/// <summary>One RTP packet of a video track waiting to be sent: its payload, RTP time and marker.</summary>
/// <param name="Track">The stream id of the track it belongs to.</param>
internal readonly record struct PacedPacket(string Track, byte[] Payload, uint Timestamp, bool Marker);

/// <summary>What became of a frame handed to <see cref="VideoPacer.Enqueue"/>.</summary>
internal enum PacedFrame
{
    /// <summary>It waits its turn.</summary>
    Queued,

    /// <summary>It would have waited too long: it was dropped, with what its track had waiting, and the track has to start again from a key frame.</summary>
    Dropped,
}

/// <summary>
/// The packets of one viewer's video, sent at a steady rate a little above what its network takes
/// rather than each frame in one burst (a key frame can be dozens of packets), which a slow link
/// would answer by losing the end of it.
/// <list type="bullet">
/// <item>A token bucket: <see cref="RateBps"/> worth of bytes a second become available, at most
/// 10 ms' worth (and two packets) at a time, and each packet sent uses up its size and
/// <see cref="PacketOverhead"/>.</item>
/// <item>A frame that would wait longer than <see cref="MaxQueueDelay"/> behind what is queued is
/// dropped, with whatever of its track is still waiting: the track has to wait for a key frame,
/// which the caller asks for. A key frame is never dropped: it takes the place of whatever of its
/// track is waiting, which it makes useless.</item>
/// </list>
/// <para>Pure: the time is passed in (100-ns ticks on a clock that only goes forward). Not thread-safe: the caller locks.</para>
/// </summary>
internal sealed class VideoPacer
{
    /// <summary>The pacing rate over the estimate: a little above it, so that the queue empties between frames.</summary>
    public const double PacingFactor = 1.5;

    /// <summary>What a packet takes on the wire besides its payload: RTP, SRTP, UDP and IP headers, about.</summary>
    public const int PacketOverhead = 50;

    /// <summary>The longest a frame may wait behind those queued before it before it is dropped.</summary>
    public static readonly TimeSpan MaxQueueDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>The most that can go out at once after a quiet spell, as a time at the pacing rate.</summary>
    private static readonly TimeSpan MaxBurst = TimeSpan.FromMilliseconds(10);

    private readonly LinkedList<PacedPacket> _queue = new();
    private double _budget;  // bytes that may go now; below 0 after a packet larger than what was left
    private long _budgetAt;
    private long _queuedBytes;
    private double _rateBps;

    /// <param name="rateBps">The pacing rate to begin with, in bits per second.</param>
    /// <param name="now">The time now, in 100-ns ticks.</param>
    public VideoPacer(double rateBps, long now)
    {
        _rateBps = Math.Max(rateBps, 1);
        _budgetAt = now;
        _budget = BurstBytes;
    }

    /// <summary>The pacing rate, in bits per second: <see cref="PacingFactor"/> times what the network takes.</summary>
    public double RateBps
    {
        get => _rateBps;
        set => _rateBps = Math.Max(value, 1);
    }

    /// <summary>Packets waiting.</summary>
    public int Count => _queue.Count;

    /// <summary>How long what is waiting takes to go out at the pacing rate.</summary>
    public TimeSpan QueueDelay => TimeSpan.FromSeconds(_queuedBytes * 8 / _rateBps);

    private double BurstBytes => Math.Max(_rateBps / 8 * MaxBurst.TotalSeconds, 2 * (H264Packetizer.MaxPayload + PacketOverhead));

    /// <summary>
    /// Queues the packets of one frame of a track, unless it would wait too long (see the class
    /// remarks); a key frame takes the place of what its track has waiting.
    /// </summary>
    public PacedFrame Enqueue(string track, bool keyFrame, uint timestamp, IEnumerable<(byte[] Payload, bool Marker)> packets)
    {
        if (keyFrame)
        {
            Purge(track);
        }
        else if (QueueDelay > MaxQueueDelay)
        {
            Purge(track);
            return PacedFrame.Dropped;
        }

        foreach ((byte[] payload, bool marker) in packets)
        {
            _queue.AddLast(new PacedPacket(track, payload, timestamp, marker));
            _queuedBytes += payload.Length + PacketOverhead;
        }

        return PacedFrame.Queued;
    }

    /// <summary>Drops whatever of a track is waiting: after a pause, or when it switches to another encoder.</summary>
    public void Purge(string track)
    {
        for (LinkedListNode<PacedPacket>? node = _queue.First; node is not null;)
        {
            LinkedListNode<PacedPacket>? next = node.Next;
            if (node.Value.Track == track)
            {
                _queuedBytes -= node.Value.Payload.Length + PacketOverhead;
                _queue.Remove(node);
            }

            node = next;
        }
    }

    /// <summary>Takes the packets that may go out now, in order, into <paramref name="due"/> (which is cleared first).</summary>
    public void TakeDue(long now, List<PacedPacket> due)
    {
        due.Clear();
        Refill(now);
        while (_budget > 0 && _queue.First is { } first)
        {
            _queue.RemoveFirst();
            int size = first.Value.Payload.Length + PacketOverhead;
            _queuedBytes -= size;
            _budget -= size;
            due.Add(first.Value);
        }
    }

    /// <summary>How long until the next packet may go (zero: now); null when nothing waits.</summary>
    public TimeSpan? NextDue(long now)
    {
        if (_queue.Count == 0)
        {
            return null;
        }

        Refill(now);
        return _budget > 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_budget * 8 / _rateBps);
    }

    private void Refill(long now)
    {
        if (now > _budgetAt)
        {
            _budget = Math.Min(_budget + (_rateBps / 8 * (now - _budgetAt) / TimeSpan.TicksPerSecond), BurstBytes);
            _budgetAt = now;
        }
    }
}
