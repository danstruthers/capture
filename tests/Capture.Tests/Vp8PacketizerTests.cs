using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// RTP packetization of VP8 (RFC 7741): each payload's descriptor (X, S and the partition index in
/// the first byte, I in the second, a 15-bit picture ID), S on the first packet of a frame only,
/// the marker on the last, pieces that fit the payload size and rebuild the frame, and the picture ID.
/// </summary>
public sealed class Vp8PacketizerTests
{
    private static byte[] Frame(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7))];

    [Fact]
    public void A_small_frame_goes_out_in_one_packet_that_starts_partition_0_and_ends_the_frame()
    {
        byte[] frame = Frame(300);

        (byte[] payload, bool marker) = Assert.Single(Vp8Packetizer.Packetize(frame, pictureId: 0x1234));

        Assert.True(marker);
        Assert.Equal(0x90, payload[0]); // X, S, partition 0
        Assert.Equal(0x80, payload[1]); // I: a picture ID follows
        Assert.Equal(0x80 | 0x12, payload[2]); // M: 15 bits
        Assert.Equal(0x34, payload[3]);
        Assert.Equal(frame, payload[Vp8Packetizer.DescriptorLength..]);
    }

    [Fact]
    public void A_large_frame_is_split_at_the_payload_size_into_packets_that_rebuild_it_with_s_on_the_first_and_the_marker_on_the_last()
    {
        byte[] frame = Frame(2500);

        var packets = Vp8Packetizer.Packetize(frame, pictureId: 7, maxPayload: 1000).ToList();

        Assert.Equal(3, packets.Count); // 996 bytes of the frame in each but the last
        Assert.All(packets, packet => Assert.True(packet.Payload.Length <= 1000));
        Assert.Equal([1000, 1000, 2500 - (2 * 996) + Vp8Packetizer.DescriptorLength], packets.Select(packet => packet.Payload.Length));
        Assert.Equal([0x90, 0x80, 0x80], packets.Select(packet => (int)packet.Payload[0])); // S only on the first; the partition index stays 0
        Assert.All(packets, packet => Assert.Equal([0x80, 0x80, 7], packet.Payload[1..4]));
        Assert.Equal([false, false, true], packets.Select(packet => packet.Marker));
        Assert.Equal(frame, packets.SelectMany(packet => packet.Payload.Skip(Vp8Packetizer.DescriptorLength)));
    }

    [Fact]
    public void By_default_a_packet_is_no_larger_than_an_h264_one_so_that_both_fit_a_network_packet()
    {
        var packets = Vp8Packetizer.Packetize(Frame(5000), pictureId: 0).ToList();

        Assert.All(packets[..^1], packet => Assert.Equal(H264Packetizer.MaxPayload, packet.Payload.Length));
        Assert.True(packets[^1].Payload.Length <= H264Packetizer.MaxPayload);
    }

    [Fact]
    public void The_picture_id_has_15_bits_and_goes_round()
    {
        byte[] payload = Vp8Packetizer.Packetize(Frame(10), pictureId: Vp8Packetizer.PictureIdModulo + 5).Single().Payload;
        Assert.Equal((0x80, 5), (payload[2], payload[3]));

        payload = Vp8Packetizer.Packetize(Frame(10), pictureId: 0x7FFF).Single().Payload;
        Assert.Equal((0xFF, 0xFF), (payload[2], payload[3]));
    }

    [Fact]
    public void An_empty_frame_sends_nothing()
    {
        Assert.Empty(Vp8Packetizer.Packetize([], pictureId: 1));
    }
}
