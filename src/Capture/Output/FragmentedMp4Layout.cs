using System.Buffers.Binary;
using System.Text;
using Capture.Audio;
using Capture.Video;

namespace Capture.Output;

/// <summary>
/// The boxes of a fragmented MP4 file (<see cref="FragmentedMp4Writer"/>), as bytes: the header
/// (<c>ftyp</c> and <c>moov</c>, with empty sample tables), and each fragment (<c>moof</c> and
/// <c>mdat</c>). Nothing here touches a file or an encoder, so the layout can be checked box by box.
/// <para>
/// Track 1 is the H.264 video, timed in session clock ticks; track 2, when there is one, is the
/// AAC audio, timed in samples. Each fragment says when each of its tracks starts (<c>tfdt</c>),
/// and its samples' offsets are from the start of its <c>moof</c>.
/// </para>
/// </summary>
internal static class FragmentedMp4Layout
{
    public const uint VideoTrack = 1;
    public const uint AudioTrack = 2;
    public const uint MovieTimescale = 1000;
    public const uint VideoTimescale = (uint)MediaClock.TicksPerSecond; // the file's times as they are
    public const uint AudioTimescale = PcmFormat.SampleRate;

    // Sample flags (ISO/IEC 14496-12, 8.8.3.1): a key frame depends on no other; any other frame
    // depends on others and is no place to start playing.
    public const uint KeyFrameFlags = 0x0200_0000;
    public const uint OtherFrameFlags = 0x0101_0000;

    /// <summary>A video frame waiting for its fragment: its NAL units, length-prefixed (<see cref="FragmentedMp4Writer.ToLengthPrefixed"/>).</summary>
    public sealed record VideoSample(byte[] Data, long Time, long Duration, bool IsKeyFrame);

    /// <summary>The file's header (ftyp and moov), and where in it the lengths go once they are known.</summary>
    public sealed record Header(
        byte[] Bytes,
        int MovieDurationAt,
        int FragmentedDurationAt,
        int VideoTrackDurationAt,
        int VideoMediaDurationAt,
        int AudioTrackDurationAt,
        int AudioMediaDurationAt)
    {
        /// <param name="sequenceHeader">The stream's SPS and PPS, in Annex B form (<see cref="AnnexB.BuildSequenceHeader"/>).</param>
        /// <param name="audioChannels">The audio track's channels: 1, 2 when the recordings are split, or 0 for a file without audio.</param>
        public static Header Build(H264EncoderConfig video, byte[] sequenceHeader, int audioChannels)
        {
            bool withAudio = audioChannels > 0;
            var box = new BoxWriter();

            int ftyp = box.Begin("ftyp");
            box.Ascii("isom");
            box.U32(0x200);
            foreach (string brand in new[] { "isom", "iso6", "avc1", "mp41" })
            {
                box.Ascii(brand);
            }

            box.End(ftyp);

            int moov = box.Begin("moov");
            int mvhd = box.BeginFull("mvhd", 1, 0);
            box.U64(0); // created
            box.U64(0); // modified
            box.U32(MovieTimescale);
            int movieDurationAt = box.Length;
            box.U64(0);
            box.U32(0x0001_0000); // rate 1.0
            box.U16(0x0100);      // volume 1.0
            box.Zeros(10);
            WriteMatrix(box);
            box.Zeros(24);
            box.U32(withAudio ? AudioTrack + 1 : VideoTrack + 1); // next track id
            box.End(mvhd);

            (int videoTrackAt, int videoMediaAt) = WriteVideoTrack(box, video, sequenceHeader);
            (int audioTrackAt, int audioMediaAt) = withAudio ? WriteAudioTrack(box, audioChannels) : (-1, -1);

            int mvex = box.Begin("mvex");
            int mehd = box.BeginFull("mehd", 1, 0);
            int fragmentedDurationAt = box.Length;
            box.U64(0);
            box.End(mehd);
            WriteTrex(box, VideoTrack);
            if (withAudio)
            {
                WriteTrex(box, AudioTrack);
            }

            box.End(mvex);
            box.End(moov);

            byte[] bytes = new byte[box.Length];
            box.CopyTo(bytes);
            return new Header(bytes, movieDurationAt, fragmentedDurationAt, videoTrackAt, videoMediaAt, audioTrackAt, audioMediaAt);
        }

        /// <summary>
        /// The lengths to write into the header once the file is finished, and where: the movie's,
        /// the fragmented movie's, and each track's (in the movie's timescale and in its own).
        /// </summary>
        /// <param name="videoEnd">Where the video ends, in its timescale (<see cref="VideoTimescale"/>).</param>
        /// <param name="audioEnd">Where the audio ends, in samples; null for a file without audio.</param>
        public IEnumerable<(int Offset, ulong Value)> Lengths(ulong videoEnd, ulong? audioEnd)
        {
            ulong movie = Math.Max(videoEnd * MovieTimescale / VideoTimescale, (audioEnd ?? 0) * MovieTimescale / AudioTimescale);
            yield return (MovieDurationAt, movie);
            yield return (FragmentedDurationAt, movie);
            yield return (VideoTrackDurationAt, videoEnd * MovieTimescale / VideoTimescale);
            yield return (VideoMediaDurationAt, videoEnd);
            if (audioEnd is { } audio)
            {
                yield return (AudioTrackDurationAt, audio * MovieTimescale / AudioTimescale);
                yield return (AudioMediaDurationAt, audio);
            }
        }

        private static (int TrackDurationAt, int MediaDurationAt) WriteVideoTrack(BoxWriter box, H264EncoderConfig video, byte[] sequenceHeader)
        {
            int trak = box.Begin("trak");
            int trackDurationAt = WriteTkhd(box, VideoTrack, volume: 0, video.Width, video.Height);
            int mdia = box.Begin("mdia");
            int mediaDurationAt = WriteMdhd(box, VideoTimescale);
            WriteHdlr(box, "vide", "VideoHandler");
            int minf = box.Begin("minf");
            int vmhd = box.BeginFull("vmhd", 0, 1);
            box.Zeros(8); // graphics mode, colour
            box.End(vmhd);
            WriteDinf(box);
            int stbl = box.Begin("stbl");
            int stsd = box.BeginFull("stsd", 0, 0);
            box.U32(1);

            int avc1 = box.Begin("avc1");
            box.Zeros(6);
            box.U16(1); // data reference
            box.Zeros(16);
            box.U16((ushort)video.Width);
            box.U16((ushort)video.Height);
            box.U32(0x0048_0000); // 72 dpi
            box.U32(0x0048_0000);
            box.U32(0);
            box.U16(1); // frames per sample
            box.Zeros(32); // compressor name
            box.U16(0x0018); // depth
            box.U16(0xFFFF);
            WriteAvcC(box, sequenceHeader);
            box.End(avc1);

            box.End(stsd);
            WriteEmptySampleTables(box);
            box.End(stbl);
            box.End(minf);
            box.End(mdia);
            box.End(trak);
            return (trackDurationAt, mediaDurationAt);
        }

        private static (int TrackDurationAt, int MediaDurationAt) WriteAudioTrack(BoxWriter box, int channels)
        {
            int trak = box.Begin("trak");
            int trackDurationAt = WriteTkhd(box, AudioTrack, volume: 0x0100, 0, 0);
            int mdia = box.Begin("mdia");
            int mediaDurationAt = WriteMdhd(box, AudioTimescale);
            WriteHdlr(box, "soun", "SoundHandler");
            int minf = box.Begin("minf");
            int smhd = box.BeginFull("smhd", 0, 0);
            box.Zeros(4); // balance
            box.End(smhd);
            WriteDinf(box);
            int stbl = box.Begin("stbl");
            int stsd = box.BeginFull("stsd", 0, 0);
            box.U32(1);

            int mp4a = box.Begin("mp4a");
            box.Zeros(6);
            box.U16(1); // data reference
            box.Zeros(8);
            box.U16((ushort)channels);
            box.U16(16);
            box.Zeros(4);
            box.U32(AudioTimescale << 16);
            WriteEsds(box, channels);
            box.End(mp4a);

            box.End(stsd);
            WriteEmptySampleTables(box);
            box.End(stbl);
            box.End(minf);
            box.End(mdia);
            box.End(trak);
            return (trackDurationAt, mediaDurationAt);
        }

        private static int WriteTkhd(BoxWriter box, uint track, ushort volume, int width, int height)
        {
            int tkhd = box.BeginFull("tkhd", 1, 0x000003); // enabled, in the movie
            box.U64(0);
            box.U64(0);
            box.U32(track);
            box.U32(0);
            int durationAt = box.Length;
            box.U64(0);
            box.Zeros(8);
            box.U16(0); // layer
            box.U16(0); // alternate group
            box.U16(volume);
            box.U16(0);
            WriteMatrix(box);
            box.U32((uint)width << 16);
            box.U32((uint)height << 16);
            box.End(tkhd);
            return durationAt;
        }

        private static int WriteMdhd(BoxWriter box, uint timescale)
        {
            int mdhd = box.BeginFull("mdhd", 1, 0);
            box.U64(0);
            box.U64(0);
            box.U32(timescale);
            int durationAt = box.Length;
            box.U64(0);
            box.U16(0x55C4); // "und"
            box.U16(0);
            box.End(mdhd);
            return durationAt;
        }

        private static void WriteHdlr(BoxWriter box, string handler, string name)
        {
            int hdlr = box.BeginFull("hdlr", 0, 0);
            box.U32(0);
            box.Ascii(handler);
            box.Zeros(12);
            box.Ascii(name);
            box.U8(0);
            box.End(hdlr);
        }

        private static void WriteDinf(BoxWriter box)
        {
            int dinf = box.Begin("dinf");
            int dref = box.BeginFull("dref", 0, 0);
            box.U32(1);
            int url = box.BeginFull("url ", 0, 1); // the samples are in this file
            box.End(url);
            box.End(dref);
            box.End(dinf);
        }

        /// <summary>The sample tables of a fragmented file's header are empty: the samples are in the fragments.</summary>
        private static void WriteEmptySampleTables(BoxWriter box)
        {
            foreach (string table in new[] { "stts", "stsc", "stco" })
            {
                int empty = box.BeginFull(table, 0, 0);
                box.U32(0);
                box.End(empty);
            }

            int stsz = box.BeginFull("stsz", 0, 0);
            box.U32(0);
            box.U32(0);
            box.End(stsz);
        }

        private static void WriteTrex(BoxWriter box, uint track)
        {
            int trex = box.BeginFull("trex", 0, 0);
            box.U32(track);
            box.U32(1); // sample description
            box.U32(0);
            box.U32(0);
            box.U32(0);
            box.End(trex);
        }

        private static void WriteMatrix(BoxWriter box)
        {
            foreach (uint value in new uint[] { 0x0001_0000, 0, 0, 0, 0x0001_0000, 0, 0, 0, 0x4000_0000 })
            {
                box.U32(value);
            }
        }

        /// <summary>The H.264 decoder configuration (ISO/IEC 14496-15, 5.3.3.1): the SPS and PPS of the stream.</summary>
        private static void WriteAvcC(BoxWriter box, byte[] sequenceHeader)
        {
            (_, _, byte[]? sps, byte[]? pps, _) = AnnexB.Inspect(sequenceHeader);
            if (sps is not { Length: >= 4 } || pps is null)
            {
                throw new ArgumentException("The sequence header has no SPS or no PPS.", nameof(sequenceHeader));
            }

            int avcC = box.Begin("avcC");
            box.U8(1);      // version
            box.U8(sps[1]); // profile
            box.U8(sps[2]); // compatibility
            box.U8(sps[3]); // level
            box.U8(0xFF);   // 4-byte NAL lengths
            box.U8(0xE1);   // one SPS
            box.U16((ushort)sps.Length);
            box.Bytes(sps);
            box.U8(1);      // one PPS
            box.U16((ushort)pps.Length);
            box.Bytes(pps);
            if (sps[1] is 100 or 110 or 122 or 144)
            {
                // The High profiles also say how the colour is sampled: 4:2:0, 8 bits.
                box.U8(0xFD);
                box.U8(0xF8);
                box.U8(0xF8);
                box.U8(0);
            }

            box.End(avcC);
        }

        /// <summary>The AAC decoder configuration (ISO/IEC 14496-1 descriptors around the AudioSpecificConfig).</summary>
        private static void WriteEsds(BoxWriter box, int channels)
        {
            byte[] config = AacEncoder.AudioSpecificConfig(channels);
            int esds = box.BeginFull("esds", 0, 0);
            box.U8(0x03);                       // ES_Descriptor
            box.U8((byte)(3 + 2 + 13 + 2 + config.Length + 3));
            box.U16(0);                         // ES id
            box.U8(0);
            box.U8(0x04);                       // DecoderConfigDescriptor
            box.U8((byte)(13 + 2 + config.Length));
            box.U8(0x40);                       // MPEG-4 audio
            box.U8(0x15);                       // audio stream
            box.U8(0);
            box.U16(0);                         // buffer size
            box.U32((uint)AacEncoder.BytesPerSecond(channels) * 8);
            box.U32((uint)AacEncoder.BytesPerSecond(channels) * 8);
            box.U8(0x05);                       // DecoderSpecificInfo
            box.U8((byte)config.Length);
            box.Bytes(config);
            box.U8(0x06);                       // SLConfigDescriptor
            box.U8(1);
            box.U8(0x02);
            box.End(esds);
        }
    }

    /// <summary>
    /// A fragment: a <c>moof</c> saying where the samples are and how long each lasts, then an
    /// <c>mdat</c> with the video's samples and then the audio's.
    /// </summary>
    /// <param name="sequence">The fragment's number, from 1.</param>
    /// <param name="video">
    /// The video frames, in order. Each lasts until the next one starts (so a frame that was dropped
    /// leaves no gap in the timeline), the last one until <paramref name="until"/>, or, when that is
    /// long.MaxValue (the end of the file), as long as it says.
    /// </param>
    /// <param name="until">When the frame that begins the next fragment starts; long.MaxValue at the end of the file.</param>
    /// <param name="audio">The AAC frames, of <see cref="AacEncoder.SamplesPerFrame"/> samples each.</param>
    /// <param name="audioStart">When the first of them starts, in samples.</param>
    public static byte[] BuildFragment(uint sequence, IReadOnlyList<VideoSample> video, long until, IReadOnlyList<byte[]> audio, long audioStart)
    {
        var moof = new BoxWriter();
        int moofAt = moof.Begin("moof");
        int header = moof.BeginFull("mfhd", 0, 0);
        moof.U32(sequence);
        moof.End(header);

        // The video: each frame lasts until the next one starts (so a frame that was dropped
        // leaves no gap in the timeline), the last one until the frame that begins the next
        // fragment, or, at the end of the file, as long as it says.
        int videoOffsetAt = -1;
        if (video.Count > 0)
        {
            int traf = moof.Begin("traf");
            WriteTfhd(moof, VideoTrack);
            WriteTfdt(moof, (ulong)video[0].Time);
            int trun = moof.BeginFull("trun", 0, 0x000701); // data offset; duration, size and flags of each
            moof.U32((uint)video.Count);
            videoOffsetAt = moof.Length;
            moof.U32(0);
            for (int i = 0; i < video.Count; i++)
            {
                VideoSample sample = video[i];
                long duration = i + 1 < video.Count ? video[i + 1].Time - sample.Time
                    : until != long.MaxValue ? until - sample.Time
                    : sample.Duration;
                moof.U32((uint)Math.Max(1, duration));
                moof.U32((uint)sample.Data.Length);
                moof.U32(sample.IsKeyFrame ? KeyFrameFlags : OtherFrameFlags);
            }

            moof.End(trun);
            moof.End(traf);
        }

        int audioOffsetAt = -1;
        if (audio.Count > 0)
        {
            int traf = moof.Begin("traf");
            WriteTfhd(moof, AudioTrack);
            WriteTfdt(moof, (ulong)audioStart);
            int trun = moof.BeginFull("trun", 0, 0x000301); // data offset; duration and size of each
            moof.U32((uint)audio.Count);
            audioOffsetAt = moof.Length;
            moof.U32(0);
            foreach (byte[] frame in audio)
            {
                moof.U32(AacEncoder.SamplesPerFrame);
                moof.U32((uint)frame.Length);
            }

            moof.End(trun);
            moof.End(traf);
        }

        moof.End(moofAt);

        // The samples follow the moof, in an mdat: the video, then the audio. Their offsets are
        // from the start of the moof (the tfhd says so).
        long videoBytes = video.Sum(sample => (long)sample.Data.Length);
        long audioBytes = audio.Sum(frame => (long)frame.Length);
        byte[] fragment = new byte[moof.Length + 8 + videoBytes + audioBytes];
        moof.CopyTo(fragment);
        if (videoOffsetAt >= 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(videoOffsetAt), (uint)(moof.Length + 8));
        }

        if (audioOffsetAt >= 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(audioOffsetAt), (uint)(moof.Length + 8 + videoBytes));
        }

        int at = moof.Length;
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(at), (uint)(8 + videoBytes + audioBytes));
        Encoding.ASCII.GetBytes("mdat", fragment.AsSpan(at + 4));
        at += 8;
        foreach (VideoSample sample in video)
        {
            sample.Data.CopyTo(fragment, at);
            at += sample.Data.Length;
        }

        foreach (byte[] frame in audio)
        {
            frame.CopyTo(fragment, at);
            at += frame.Length;
        }

        return fragment;
    }

    private static void WriteTfhd(BoxWriter box, uint track)
    {
        int tfhd = box.BeginFull("tfhd", 0, 0x020000); // the sample offsets are from the start of the moof
        box.U32(track);
        box.End(tfhd);
    }

    private static void WriteTfdt(BoxWriter box, ulong start)
    {
        int tfdt = box.BeginFull("tfdt", 1, 0);
        box.U64(start);
        box.End(tfdt);
    }

    /// <summary>Builds boxes in memory: big-endian numbers, and sizes filled in when a box ends.</summary>
    private sealed class BoxWriter
    {
        private byte[] _bytes = new byte[4096];

        /// <summary>How many bytes have been written so far, in bytes; also where the next one goes.</summary>
        public int Length { get; private set; }

        /// <summary>Starts a box; returns where it starts, for <see cref="End"/>.</summary>
        public int Begin(string type)
        {
            int at = Length;
            U32(0);
            Ascii(type);
            return at;
        }

        /// <summary>Starts a box with a version and flags.</summary>
        public int BeginFull(string type, byte version, uint flags)
        {
            int at = Begin(type);
            U32(((uint)version << 24) | flags);
            return at;
        }

        /// <summary>Ends the box that starts at <paramref name="at"/>: writes its size, everything written since, into its first four bytes.</summary>
        public void End(int at) => BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(at), (uint)(Length - at));

        /// <summary>Appends one byte.</summary>
        public void U8(byte value) => Room(1)[0] = value;

        /// <summary>Appends a 16-bit number, big-endian.</summary>
        public void U16(ushort value) => BinaryPrimitives.WriteUInt16BigEndian(Room(2), value);

        /// <summary>Appends a 32-bit number, big-endian.</summary>
        public void U32(uint value) => BinaryPrimitives.WriteUInt32BigEndian(Room(4), value);

        /// <summary>Appends a 64-bit number, big-endian.</summary>
        public void U64(ulong value) => BinaryPrimitives.WriteUInt64BigEndian(Room(8), value);

        /// <summary>Appends the text as ASCII, one byte a character, with no length and no terminator.</summary>
        public void Ascii(string text) => Encoding.ASCII.GetBytes(text, Room(text.Length));

        /// <summary>Appends the bytes as they are.</summary>
        public void Bytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Room(bytes.Length));

        /// <summary>Appends this many zero bytes.</summary>
        public void Zeros(int count) => Room(count).Clear();

        /// <summary>Copies everything written so far, <see cref="Length"/> bytes, to the start of <paramref name="destination"/>.</summary>
        public void CopyTo(byte[] destination) => _bytes.AsSpan(0, Length).CopyTo(destination);

        private Span<byte> Room(int count)
        {
            if (Length + count > _bytes.Length)
            {
                Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, Length + count));
            }

            Span<byte> room = _bytes.AsSpan(Length, count);
            Length += count;
            return room;
        }
    }
}
