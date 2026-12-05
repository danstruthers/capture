using System.Buffers.Binary;
using System.Text;
using Capture.Audio;
using Capture.Output;
using Capture.Video;
using static Capture.Output.FragmentedMp4Layout;

namespace Capture.Tests;

/// <summary>
/// The boxes of a fragmented MP4 file, walked one by one without Media Foundation: what the header
/// holds and where the lengths go, and how a fragment says where its samples are and how long each
/// lasts. (<see cref="RecordingRoundTripTests"/> check that Windows plays such files.)
/// </summary>
public sealed class FragmentedMp4LayoutTests
{
    private static readonly H264EncoderConfig Video = new(640, 360, 30, 2_000_000, 60, H264Profile.Baseline);
    private static readonly byte[] SequenceHeader = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps);

    [Fact]
    public void The_header_of_a_file_without_audio_has_one_track_and_its_lengths_go_where_it_says()
    {
        Header header = Header.Build(Video, SequenceHeader, audioChannels: 0);
        byte[] bytes = header.Bytes;

        Assert.Equal(["ftyp", "moov"], Children(bytes, Whole(bytes)).Select(box => box.Type));
        Box moov = Child(bytes, Whole(bytes), "moov");
        Assert.Equal(["mvhd", "trak", "mvex"], Children(bytes, moov).Select(box => box.Type));

        Box mvhd = Child(bytes, moov, "mvhd");
        Assert.Equal(MovieTimescale, U32(bytes, mvhd.Body + 4 + 16)); // after the version and flags, and two 64-bit times
        Assert.Equal(VideoTrack + 1, U32(bytes, mvhd.End - 4));     // the next track id

        Box stsd = Path(bytes, moov, "trak", "mdia", "minf", "stbl", "stsd");
        Box avc1 = Child(bytes, stsd with { Body = stsd.Body + 8 }, "avc1"); // after the version, flags and entry count
        Box avcC = Child(bytes, avc1 with { Body = avc1.Body + 78 }, "avcC"); // after the visual sample entry's fields
        Assert.Equal(TestNals.Sps[1], bytes[avcC.Body + 1]); // the profile, from the SPS

        // Two seconds of video: the movie's length in its timescale, the track's media length in ticks.
        (int Offset, ulong Value)[] lengths = [.. header.Lengths(videoEnd: 2 * (ulong)MediaClock.TicksPerSecond, audioEnd: null)];
        Assert.Equal(4, lengths.Length);
        byte[] finished = Patched(bytes, lengths);
        Assert.Equal(2000UL, U64(finished, mvhd.Body + 4 + 16 + 4));
        Assert.Equal(2000UL, U64(finished, Path(finished, moov, "mvex", "mehd").Body + 4));
        Assert.Equal(2UL * (ulong)MediaClock.TicksPerSecond, U64(finished, Path(finished, moov, "trak", "mdia", "mdhd").Body + 4 + 16 + 4));
    }

    [Fact]
    public void The_header_of_a_file_with_audio_has_an_AAC_track_whose_length_is_in_samples()
    {
        Header header = Header.Build(Video, SequenceHeader, audioChannels: 1);
        Box moov = Child(header.Bytes, Whole(header.Bytes), "moov");
        Assert.Equal(["mvhd", "trak", "trak", "mvex"], Children(header.Bytes, moov).Select(box => box.Type));
        Assert.Equal(AudioTrack + 1, U32(header.Bytes, Child(header.Bytes, moov, "mvhd").End - 4));

        // The audio is longer than the video: the movie lasts as long as the audio.
        ulong samples = 3 * PcmFormat.SampleRate;
        byte[] finished = Patched(header.Bytes, header.Lengths(videoEnd: (ulong)MediaClock.TicksPerSecond, audioEnd: samples));
        Assert.Equal(3000UL, U64(finished, Child(finished, moov, "mvhd").Body + 4 + 16 + 4));
        Box audioTrack = Children(finished, moov).Where(box => box.Type == "trak").Last();
        Assert.Equal(samples, U64(finished, Path(finished, audioTrack, "mdia", "mdhd").Body + 4 + 16 + 4));
    }

    [Theory]
    [InlineData(1, 96_000)]
    [InlineData(2, 192_000)]
    public void The_audio_track_says_how_many_channels_it_has_and_its_bit_rate(int channels, uint bitrate)
    {
        byte[] bytes = Header.Build(Video, SequenceHeader, audioChannels: channels).Bytes;
        Box moov = Child(bytes, Whole(bytes), "moov");
        Box audioTrack = Children(bytes, moov).Where(box => box.Type == "trak").Last();
        Box stsd = Path(bytes, audioTrack, "mdia", "minf", "stbl", "stsd");

        // The sample entry: after six reserved bytes, the data reference and eight more reserved
        // bytes, the channel count; the sample rate (16.16) after the sample size and four reserved.
        Box mp4a = Child(bytes, stsd with { Body = stsd.Body + 8 }, "mp4a");
        Assert.Equal(channels, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(mp4a.Body + 16)));
        Assert.Equal((uint)PcmFormat.SampleRate << 16, U32(bytes, mp4a.Body + 24));

        // The decoder configuration: the bit rate (most and average), then the AudioSpecificConfig:
        // AAC-LC (object type 2), 48 kHz (frequency index 3) and the channel configuration.
        Box esds = Child(bytes, mp4a with { Body = mp4a.Body + 28 }, "esds");
        Assert.Equal(bitrate, U32(bytes, esds.Body + 16));
        Assert.Equal(bitrate, U32(bytes, esds.Body + 20));
        Assert.Equal((0x05, 2), (bytes[esds.Body + 24], bytes[esds.Body + 25]));
        byte[] config = bytes[(esds.Body + 26)..(esds.Body + 28)];
        Assert.Equal(AacEncoder.AudioSpecificConfig(channels), config);
        Assert.Equal((2, 3, channels), (config[0] >> 3, ((config[0] & 7) << 1) | (config[1] >> 7), (config[1] >> 3) & 0xF));
    }

    [Fact]
    public void A_fragment_says_when_its_tracks_start_where_each_sample_is_and_how_long_it_lasts()
    {
        long third = MediaClock.TicksPerSecond / 3;
        VideoSample[] video =
        [
            new([1, 1, 1], 10 * third, third, IsKeyFrame: true),
            new([2, 2], 11 * third, third, IsKeyFrame: false),
            new([3, 3, 3, 3], 12 * third + 5, third, IsKeyFrame: false), // a little late
        ];
        byte[][] audio = [[7, 7, 7, 7, 7], [8, 8, 8]];
        long until = 13 * third;

        byte[] bytes = BuildFragment(sequence: 4, video, until, audio, audioStart: 5 * AacEncoder.SamplesPerFrame);

        Assert.Equal(["moof", "mdat"], Children(bytes, Whole(bytes)).Select(box => box.Type));
        Box moof = Child(bytes, Whole(bytes), "moof");
        Box mdat = Child(bytes, Whole(bytes), "mdat");
        Assert.Equal(4u, U32(bytes, Child(bytes, moof, "mfhd").Body + 4));
        Box[] trafs = [.. Children(bytes, moof).Where(box => box.Type == "traf")];
        Assert.Equal(2, trafs.Length);

        // The video: each frame lasts until the next, the last until the frame after the fragment.
        (uint track, ulong start, (uint Duration, uint Size, uint Flags)[] samples, uint offset) = Track(bytes, trafs[0], withFlags: true);
        Assert.Equal(VideoTrack, track);
        Assert.Equal((ulong)(10 * third), start);
        Assert.Equal(
            [((uint)third, 3u, KeyFrameFlags), ((uint)third + 5, 2u, OtherFrameFlags), ((uint)third - 5, 4u, OtherFrameFlags)],
            samples);
        Assert.Equal(mdat.Body - moof.Start, (int)offset); // offsets are from the start of the moof
        Assert.Equal([1, 1, 1, 2, 2, 3, 3, 3, 3], bytes[(moof.Start + (int)offset)..][..9]);

        // The audio follows the video in the mdat.
        (track, start, samples, offset) = Track(bytes, trafs[1], withFlags: false);
        Assert.Equal(AudioTrack, track);
        Assert.Equal((ulong)(5 * AacEncoder.SamplesPerFrame), start);
        Assert.Equal([((uint)AacEncoder.SamplesPerFrame, 5u, 0u), ((uint)AacEncoder.SamplesPerFrame, 3u, 0u)], samples);
        Assert.Equal([7, 7, 7, 7, 7, 8, 8, 8], bytes[(moof.Start + (int)offset)..][..8]);
        Assert.Equal(mdat.End, moof.Start + (int)offset + 8);
    }

    [Fact]
    public void At_the_end_of_the_file_the_last_frame_lasts_as_long_as_it_says_and_a_fragment_can_be_audio_only()
    {
        byte[] last = BuildFragment(1, [new VideoSample([9], 0, 400_000, IsKeyFrame: true)], long.MaxValue, [], 0);
        Box moof = Child(last, Whole(last), "moof");
        Assert.Equal(400_000u, Track(last, Child(last, moof, "traf"), withFlags: true).Samples.Single().Duration);

        byte[] audioOnly = BuildFragment(2, [], long.MaxValue, [[1, 2]], 0);
        moof = Child(audioOnly, Whole(audioOnly), "moof");
        Assert.Equal(AudioTrack, Track(audioOnly, Child(audioOnly, moof, "traf"), withFlags: false).Track);
    }

    /// <summary>A box: its type, where it starts, where its contents start, and where it ends.</summary>
    private sealed record Box(string Type, int Start, int Body, int End);

    private static Box Whole(byte[] bytes) => new("file", 0, 0, bytes.Length);

    private static IEnumerable<Box> Children(byte[] bytes, Box parent)
    {
        for (int at = parent.Body; at < parent.End;)
        {
            int size = (int)U32(bytes, at);
            Assert.InRange(size, 8, parent.End - at);
            yield return new Box(Encoding.ASCII.GetString(bytes, at + 4, 4), at, at + 8, at + size);
            at += size;
        }
    }

    private static Box Child(byte[] bytes, Box parent, string type) => Assert.Single(Children(bytes, parent), box => box.Type == type);

    private static Box Path(byte[] bytes, Box from, params string[] types) => types.Aggregate(from, (box, type) => Child(bytes, box, type));

    /// <summary>What a traf says: its track, its start (tfdt), and each sample's duration, size and flags (0 without), and the data offset.</summary>
    private static (uint Track, ulong Start, (uint Duration, uint Size, uint Flags)[] Samples, uint Offset) Track(byte[] bytes, Box traf, bool withFlags)
    {
        Box tfhd = Child(bytes, traf, "tfhd");
        Assert.Equal(0x020000u, U32(bytes, tfhd.Body)); // offsets from the start of the moof
        Box tfdt = Child(bytes, traf, "tfdt");
        Assert.Equal(1, bytes[tfdt.Body]); // version 1: a 64-bit start
        Box trun = Child(bytes, traf, "trun");
        Assert.Equal(withFlags ? 0x000701u : 0x000301u, U32(bytes, trun.Body));
        int count = (int)U32(bytes, trun.Body + 4);
        int each = withFlags ? 12 : 8;
        Assert.Equal(trun.End, trun.Body + 12 + count * each);
        var samples = new (uint, uint, uint)[count];
        for (int i = 0; i < count; i++)
        {
            int at = trun.Body + 12 + i * each;
            samples[i] = (U32(bytes, at), U32(bytes, at + 4), withFlags ? U32(bytes, at + 8) : 0);
        }

        return (U32(bytes, tfhd.Body + 4), U64(bytes, tfdt.Body + 4), samples, U32(bytes, trun.Body + 8));
    }

    private static byte[] Patched(byte[] bytes, IEnumerable<(int Offset, ulong Value)> lengths)
    {
        byte[] copy = [.. bytes];
        foreach ((int offset, ulong value) in lengths)
        {
            BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan(offset), value);
        }

        return copy;
    }

    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));

    private static ulong U64(byte[] bytes, int at) => BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(at));
}
