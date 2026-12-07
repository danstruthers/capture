using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// The pacing of one viewer's video (<see cref="VideoPacer"/>): a frame spread out at the pacing
/// rate, and frames that would wait too long dropped, their track to start again from a key frame.
/// The test moves the time itself.
/// </summary>
public sealed class VideoPacerTests
{
    private const int Payload = H264Packetizer.MaxPayload;
    private const int OnTheWire = Payload + VideoPacer.PacketOverhead;

    [Fact]
    public void A_key_frame_goes_out_spread_over_time_at_the_pacing_rate_not_in_one_burst()
    {
        long now = 0;
        const double rate = 1_000_000; // bits a second: 125,000 bytes, about 100 packets
        var pacer = new VideoPacer(rate, now);
        Assert.Equal(PacedFrame.Queued, pacer.Enqueue("screen1", keyFrame: true, 1, Packets(50)));
        Assert.Equal(50, pacer.Count);
        Assert.InRange(pacer.QueueDelay.TotalMilliseconds, 495, 505); // 50 packets of 1250 bytes at 125,000 bytes a second

        var due = new List<PacedPacket>();
        var sentAt = new List<long>();
        while (pacer.Count > 0)
        {
            pacer.TakeDue(now, due);
            sentAt.AddRange(due.Select(_ => now));
            Assert.True(due.Count <= 2, $"{due.Count} packets went out at once"); // 10 ms' worth is under 2 packets at this rate
            TimeSpan? next = pacer.NextDue(now);
            now += Math.Max(next?.Ticks ?? 0, TimeSpan.TicksPerMillisecond);
        }

        // The last packet goes about half a second after the first: 50 of them at 1 Mbit/s.
        Assert.Equal(50, sentAt.Count);
        Assert.InRange(TimeSpan.FromTicks(sentAt[^1] - sentAt[0]).TotalMilliseconds, 470, 520);
        Assert.Null(pacer.NextDue(now));
    }

    [Fact]
    public void Packets_keep_their_order_marker_and_time()
    {
        var pacer = new VideoPacer(100_000_000, 0);
        pacer.Enqueue("screen1", keyFrame: true, 90, [([1], false), ([2], true)]);
        pacer.Enqueue("screen2", keyFrame: true, 180, [([3], true)]);

        var due = new List<PacedPacket>();
        pacer.TakeDue(0, due);

        Assert.Equal(
            [new PacedPacket("screen1", [1], 90, false), new PacedPacket("screen1", [2], 90, true), new PacedPacket("screen2", [3], 180, true)],
            due,
            (a, b) => a.Track == b.Track && a.Payload.SequenceEqual(b.Payload) && a.Timestamp == b.Timestamp && a.Marker == b.Marker);
    }

    [Fact]
    public void A_frame_that_would_wait_too_long_is_dropped_with_what_its_track_has_waiting()
    {
        var pacer = new VideoPacer(1_000_000, 0);
        pacer.Enqueue("screen1", keyFrame: true, 1, Packets(60)); // 600 ms of it: more than may wait
        pacer.Enqueue("screen2", keyFrame: true, 1, Packets(2));

        Assert.Equal(PacedFrame.Dropped, pacer.Enqueue("screen1", keyFrame: false, 2, Packets(3)));
        Assert.Equal(2, pacer.Count); // the rest of screen1's key frame is gone too; screen2's waits

        // With less waiting, a frame is queued again.
        Assert.Equal(PacedFrame.Queued, pacer.Enqueue("screen1", keyFrame: false, 3, Packets(3)));
        Assert.Equal(5, pacer.Count);
    }

    [Fact]
    public void A_key_frame_is_never_dropped_and_takes_the_place_of_what_its_track_has_waiting()
    {
        var pacer = new VideoPacer(1_000_000, 0);
        pacer.Enqueue("screen1", keyFrame: true, 1, Packets(60));
        pacer.Enqueue("screen2", keyFrame: true, 1, Packets(60)); // over a second waits

        Assert.Equal(PacedFrame.Queued, pacer.Enqueue("screen1", keyFrame: true, 2, Packets(10)));
        Assert.Equal(70, pacer.Count);

        Assert.All(Drain(pacer).Where(packet => packet.Track == "screen1"), packet => Assert.Equal(2u, packet.Timestamp));
    }

    /// <summary>Everything queued, in the order it goes out.</summary>
    private static List<PacedPacket> Drain(VideoPacer pacer)
    {
        var all = new List<PacedPacket>();
        var due = new List<PacedPacket>();
        for (long now = 0; pacer.Count > 0; now += TimeSpan.TicksPerMillisecond)
        {
            pacer.TakeDue(now, due);
            all.AddRange(due);
        }

        return all;
    }

    [Fact]
    public void A_lower_rate_spreads_the_same_frame_wider()
    {
        TimeSpan At(double rate)
        {
            var pacer = new VideoPacer(rate, 0);
            pacer.Enqueue("screen1", keyFrame: true, 1, Packets(20));
            return pacer.QueueDelay;
        }

        Assert.InRange(At(500_000) / At(1_000_000), 1.99, 2.01);
        Assert.InRange(At(1_000_000).TotalMilliseconds, 20 * OnTheWire * 8 / 1000.0 - 1, (20 * OnTheWire * 8 / 1000.0) + 1);
    }

    private static List<(byte[] Payload, bool Marker)> Packets(int count) =>
        [.. Enumerable.Range(0, count).Select(i => (new byte[Payload], i == count - 1))];
}
