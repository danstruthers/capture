namespace Capture.Output;

/// <summary>
/// Packs VP8 frames into RTP payloads (RFC 7741). Each payload begins with the VP8 payload
/// descriptor, four bytes here:
/// <code>
///   X R N S R PID     (X: extensions follow; S: the start of a partition; PID 0: the first partition)
///   I L T K RSV       (I: a picture ID follows)
///   M PictureID       (M: the picture ID has 15 bits)
///   PictureID
/// </code>
/// then a piece of the frame. A frame is sent whole, as libvpx gives it (its partitions one after
/// the other): its first payload has S set, as the RFC requires of a frame's first packet, and the
/// partition index stays 0 throughout, which it allows; the rest go on from where the one before
/// ended, and the last has the RTP marker set. The picture ID, which goes up
/// by one for each frame of a track, lets the browser tell which frame a packet belongs to and
/// notice a frame that went missing.
/// <para>
/// SIPSorcery has a VP8 packetizer of its own, behind <c>SendVideo</c>, but that sends each frame
/// at once with RTP times of its own reckoning; this one hands the payloads to the pacer
/// (<see cref="VideoPacer"/>), as <see cref="H264Packetizer"/> does.
/// </para>
/// </summary>
internal static class Vp8Packetizer
{
    /// <summary>The descriptor's length: the required byte, the extension byte, and a 15-bit picture ID.</summary>
    public const int DescriptorLength = 4;

    /// <summary>X: an extension byte follows the first byte.</summary>
    internal const byte ExtensionBit = 0x80;

    /// <summary>S: the payload starts a partition.</summary>
    internal const byte StartBit = 0x10;

    /// <summary>I, in the extension byte: a picture ID follows.</summary>
    internal const byte PictureIdBit = 0x80;

    /// <summary>M, in the first byte of the picture ID: it has 15 bits rather than 7.</summary>
    internal const byte LongPictureIdBit = 0x80;

    /// <summary>The picture ID goes round after this.</summary>
    internal const int PictureIdModulo = 1 << 15;

    /// <summary>
    /// The RTP payloads for one VP8 frame, in order: each at most <paramref name="maxPayload"/>
    /// bytes, descriptor included, carrying <paramref name="pictureId"/> (taken modulo 2^15). The
    /// last has the marker set: it ends the frame.
    /// </summary>
    public static IEnumerable<(byte[] Payload, bool Marker)> Packetize(byte[] frame, int pictureId, int maxPayload = H264Packetizer.MaxPayload)
    {
        if (frame.Length == 0)
        {
            yield break;
        }

        int id = pictureId % PictureIdModulo;
        int room = maxPayload - DescriptorLength;
        for (int offset = 0; offset < frame.Length; offset += room)
        {
            int size = Math.Min(room, frame.Length - offset);
            byte[] payload = new byte[DescriptorLength + size];
            payload[0] = (byte)(ExtensionBit | (offset == 0 ? StartBit : 0)); // PID 0: the frame is one run of partitions
            payload[1] = PictureIdBit;
            payload[2] = (byte)(LongPictureIdBit | (id >> 8));
            payload[3] = (byte)id;
            Buffer.BlockCopy(frame, offset, payload, DescriptorLength, size);
            yield return (payload, offset + size == frame.Length);
        }
    }
}
