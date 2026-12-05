using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Capture.Audio;
using Capture.Video;

namespace Capture.Output;

/// <summary>
/// One fragmented MP4 file (<see cref="ContainerFormat.Fmp4"/>), written box by box: H.264 video
/// passed straight through, and the audio encoded to AAC-LC (<see cref="AacEncoder"/>).
/// <para>
/// The file starts with the header (<c>ftyp</c>, <c>moov</c>), and then holds a fragment (<c>moof</c>
/// and <c>mdat</c>) about every third of a second, so that a file that is never finished (the
/// process killed, a crash) plays up to its last fragment. Each fragment starts with a key frame
/// whenever there is one: a new fragment begins at every key frame, as well as when a third of a
/// second has gone by. And each says when it starts (<c>tfdt</c>). Media Foundation's own
/// fragmented writer did neither, and Windows' MP4 reader, which Windows' players use, times a
/// fragment wrongly that has a key frame part way through it and no start time of its own: its
/// frames played late from there on, out of step with the sound.
/// </para>
/// <para>
/// When the file is finished, its length is written into the header. Writes to the disk happen on
/// a thread of the file's own, so that a slow disk does not hold the encoders up; a write that
/// fails makes the next call throw.
/// </para>
/// <para>
/// Times are on the file's own timeline, which starts at zero. Not thread-safe: the recorder
/// serializes the calls, and calls <see cref="Finish"/> once, after the last one.
/// </para>
/// </summary>
internal sealed class FragmentedMp4Writer : IRecordingFile
{
    /// <summary>A new fragment begins once the one being gathered holds this much video.</summary>
    public static readonly long FragmentLength = MediaClock.TicksPerSecond / 3;

    private const uint VideoTrack = 1;
    private const uint AudioTrack = 2;
    private const uint MovieTimescale = 1000;
    private const uint VideoTimescale = (uint)MediaClock.TicksPerSecond; // the file's times as they are
    private const uint AudioTimescale = PcmFormat.SampleRate;

    // Sample flags (ISO/IEC 14496-12, 8.8.3.1): a key frame depends on no other; any other frame
    // depends on others and is no place to start playing.
    private const uint KeyFrameFlags = 0x0200_0000;
    private const uint OtherFrameFlags = 0x0101_0000;

    private readonly FileStream _file;
    private readonly BlockingCollection<byte[]> _writes = [];
    private readonly Thread _writer;
    private readonly AacEncoder? _aac;
    private readonly List<VideoSample> _video = [];
    private readonly List<byte[]> _audio = [];     // encoded, not yet in a fragment
    private readonly Header _header;
    private volatile Exception? _writeError;
    private long _audioOrigin = -1;                // where the audio starts, in samples
    private long _audioSamples;                    // PCM samples given to the encoder
    private long _audioFramesWritten;              // AAC frames in fragments already
    private long _audioFramesEncoded;
    private uint _sequence;

    private FragmentedMp4Writer(string path, FileStream file, Header header, bool withAudio)
    {
        Path = path;
        _file = file;
        _header = header;
        _aac = withAudio ? new AacEncoder() : null;
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "mp4-writer" };
        _writer.Start();
        _writes.Add(header.Bytes);
    }

    public string Path { get; }

    /// <inheritdoc/>
    public long Duration { get; private set; }

    /// <inheritdoc/>
    public long AudioEnd => (_audioOrigin < 0 ? 0 : _audioOrigin + _audioSamples) * MediaClock.TicksPerSecond / PcmFormat.SampleRate;

    /// <summary>Creates the file and writes its header; see <see cref="RecordingFileFactory"/>.</summary>
    /// <param name="sequenceHeader">The stream's SPS and PPS, in Annex B form (<see cref="AnnexB.BuildSequenceHeader"/>).</param>
    public static FragmentedMp4Writer Create(string path, H264EncoderConfig video, byte[] sequenceHeader, bool withAudio)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        Header header = Header.Build(video, sequenceHeader, withAudio);

        // Shared for reading while it is written: a recording being made can be copied.
        var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return new FragmentedMp4Writer(path, file, header, withAudio);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
    {
        ThrowIfWriteFailed();

        // A key frame begins a fragment; so does a third of a second's worth of video.
        if (_video.Count > 0 && (isKeyFrame || time - _video[0].Time >= FragmentLength))
        {
            WriteFragment(time);
        }

        _video.Add(new VideoSample(ToLengthPrefixed(data), Math.Max(0, time), duration, isKeyFrame));
        Duration = time + duration;
    }

    /// <inheritdoc/>
    public void WriteAudio(long time, ReadOnlySpan<byte> pcm)
    {
        ThrowIfWriteFailed();
        if (_aac is null)
        {
            return;
        }

        if (_audioOrigin < 0)
        {
            _audioOrigin = time * PcmFormat.SampleRate / MediaClock.TicksPerSecond;
        }

        Encode(pcm);
    }

    /// <inheritdoc/>
    public bool PadAudioTo(long time)
    {
        if (_aac is null)
        {
            return false;
        }

        if (_audioOrigin < 0)
        {
            _audioOrigin = 0;
        }

        long gap = time - AudioEnd;
        if (gap < 0)
        {
            return false;
        }

        long samples = gap * PcmFormat.SampleRate / MediaClock.TicksPerSecond;
        byte[] silence = new byte[Math.Min(samples, PcmFormat.SampleRate) * 2];
        while (samples > 0)
        {
            int count = (int)Math.Min(samples, silence.Length / 2);
            Encode(silence.AsSpan(0, count * 2));
            samples -= count;
        }

        return true;
    }

    /// <summary>
    /// Writes the last fragment, with the rest of the audio, and the file's length into its header,
    /// and closes it. Logs the outcome rather than throwing: it runs in the background, and there is
    /// nobody to throw to.
    /// </summary>
    public void Finish()
    {
        string? error = null;
        try
        {
            _aac?.Drain(frame => AddAudioFrame(frame));
            WriteFragment(long.MaxValue);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _aac?.Dispose();
            _writes.CompleteAdding();
            _writer.Join();
        }

        error ??= _writeError?.Message;
        try
        {
            if (error is null)
            {
                WriteLength();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _file.Dispose();
            _writes.Dispose();
        }

        if (error is not null)
        {
            Log.Error($"Could not finish {Path}: {error} It plays up to its last fragment.");
            return;
        }

        long size = new FileInfo(Path).Length;
        Log.Info($"Saved {Path} ({TimeSpan.FromTicks(Duration):hh\\:mm\\:ss\\.f}, {size / 1_048_576.0:0.0} MB)");
    }

    /// <summary>
    /// Turns an access unit from Annex B form (start codes) into the form an MP4 file stores it in:
    /// each NAL unit preceded by its length (4 bytes). The parameter sets are in the header, and
    /// the access unit delimiter is not needed, so those are left out.
    /// </summary>
    internal static byte[] ToLengthPrefixed(ReadOnlySpan<byte> accessUnit)
    {
        List<AnnexB.Nal> nals = AnnexB.FindNals(accessUnit);
        nals.RemoveAll(nal => nal.Type is AnnexB.NalSps or AnnexB.NalPps or AnnexB.NalAccessUnitDelimiter);
        byte[] sample = new byte[nals.Sum(nal => 4 + nal.Length)];
        int at = 0;
        foreach (AnnexB.Nal nal in nals)
        {
            BinaryPrimitives.WriteInt32BigEndian(sample.AsSpan(at), nal.Length);
            accessUnit.Slice(nal.Offset, nal.Length).CopyTo(sample.AsSpan(at + 4));
            at += 4 + nal.Length;
        }

        return sample;
    }

    private void Encode(ReadOnlySpan<byte> pcm)
    {
        _audioSamples += pcm.Length / 2;
        _aac!.Encode(pcm, frame => AddAudioFrame(frame));
    }

    private void AddAudioFrame(byte[] frame)
    {
        _audio.Add(frame);
        _audioFramesEncoded++;
    }

    /// <summary>The time an AAC frame starts at, in the audio track's units (samples).</summary>
    private long AudioFrameStart(long frame) => Math.Max(0, _audioOrigin) + frame * AacEncoder.SamplesPerFrame;

    /// <summary>
    /// Writes a fragment of the video gathered so far, and the audio that starts before
    /// <paramref name="until"/> (the video that comes next); long.MaxValue for all of it.
    /// </summary>
    private void WriteFragment(long until)
    {
        int audioFrames = 0;
        long untilSamples = until == long.MaxValue ? long.MaxValue : until * PcmFormat.SampleRate / MediaClock.TicksPerSecond;
        while (audioFrames < _audio.Count && AudioFrameStart(_audioFramesWritten + audioFrames) < untilSamples)
        {
            audioFrames++;
        }

        if (_video.Count == 0 && audioFrames == 0)
        {
            return;
        }

        var moof = new BoxWriter();
        int moofAt = moof.Begin("moof");
        int header = moof.BeginFull("mfhd", 0, 0);
        moof.U32(++_sequence);
        moof.End(header);

        // The video: each frame lasts until the next one starts (so a frame that was dropped
        // leaves no gap in the timeline), the last one until the frame that begins the next
        // fragment, or, at the end of the file, as long as it says.
        int videoOffsetAt = -1;
        if (_video.Count > 0)
        {
            int traf = moof.Begin("traf");
            WriteTfhd(moof, VideoTrack);
            WriteTfdt(moof, (ulong)_video[0].Time);
            int trun = moof.BeginFull("trun", 0, 0x000701); // data offset; duration, size and flags of each
            moof.U32((uint)_video.Count);
            videoOffsetAt = moof.Position;
            moof.U32(0);
            for (int i = 0; i < _video.Count; i++)
            {
                VideoSample sample = _video[i];
                long duration = i + 1 < _video.Count ? _video[i + 1].Time - sample.Time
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
        if (audioFrames > 0)
        {
            int traf = moof.Begin("traf");
            WriteTfhd(moof, AudioTrack);
            WriteTfdt(moof, (ulong)AudioFrameStart(_audioFramesWritten));
            int trun = moof.BeginFull("trun", 0, 0x000301); // data offset; duration and size of each
            moof.U32((uint)audioFrames);
            audioOffsetAt = moof.Position;
            moof.U32(0);
            for (int i = 0; i < audioFrames; i++)
            {
                moof.U32(AacEncoder.SamplesPerFrame);
                moof.U32((uint)_audio[i].Length);
            }

            moof.End(trun);
            moof.End(traf);
        }

        moof.End(moofAt);

        // The samples follow the moof, in an mdat: the video, then the audio. Their offsets are
        // from the start of the moof (the tfhd says so).
        long videoBytes = _video.Sum(sample => (long)sample.Data.Length);
        long audioBytes = _audio.Take(audioFrames).Sum(frame => (long)frame.Length);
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
        foreach (VideoSample sample in _video)
        {
            sample.Data.CopyTo(fragment, at);
            at += sample.Data.Length;
        }

        for (int i = 0; i < audioFrames; i++)
        {
            _audio[i].CopyTo(fragment, at);
            at += _audio[i].Length;
        }

        _video.Clear();
        _audio.RemoveRange(0, audioFrames);
        _audioFramesWritten += audioFrames;
        _writes.Add(fragment);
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

    /// <summary>Puts the file's length into the header: the movie's, each track's, and the fragmented movie's.</summary>
    private void WriteLength()
    {
        ulong videoEnd = (ulong)Math.Max(0, Duration);
        ulong audioEnd = _aac is null ? 0 : (ulong)AudioFrameStart(_audioFramesWritten);
        ulong movie = Math.Max(videoEnd * MovieTimescale / VideoTimescale, audioEnd * MovieTimescale / AudioTimescale);

        byte[] value = new byte[8];
        void Patch(long offset, ulong number)
        {
            BinaryPrimitives.WriteUInt64BigEndian(value, number);
            _file.Seek(offset, SeekOrigin.Begin);
            _file.Write(value);
        }

        Patch(_header.MovieDurationAt, movie);
        Patch(_header.FragmentedDurationAt, movie);
        Patch(_header.VideoTrackDurationAt, videoEnd * MovieTimescale / VideoTimescale);
        Patch(_header.VideoMediaDurationAt, videoEnd);
        if (_aac is not null)
        {
            Patch(_header.AudioTrackDurationAt, audioEnd * MovieTimescale / AudioTimescale);
            Patch(_header.AudioMediaDurationAt, audioEnd);
        }

        _file.Flush();
    }

    private void ThrowIfWriteFailed()
    {
        if (_writeError is { } error)
        {
            throw new IOException($"Writing {Path} failed: {error.Message}", error);
        }
    }

    private void WriteLoop()
    {
        foreach (byte[] bytes in _writes.GetConsumingEnumerable())
        {
            if (_writeError is not null)
            {
                continue; // nothing more can be written after a failure; the queue is only emptied
            }

            try
            {
                _file.Write(bytes);
                _file.Flush(); // to Windows, so that what is written so far survives the process
            }
            catch (Exception ex)
            {
                _writeError = ex;
            }
        }
    }

    /// <summary>A video frame waiting for its fragment: its NAL units, length-prefixed.</summary>
    private sealed record VideoSample(byte[] Data, long Time, long Duration, bool IsKeyFrame);

    /// <summary>The file's header (ftyp and moov), and where in it the lengths go once they are known.</summary>
    private sealed record Header(
        byte[] Bytes,
        int MovieDurationAt,
        int FragmentedDurationAt,
        int VideoTrackDurationAt,
        int VideoMediaDurationAt,
        int AudioTrackDurationAt,
        int AudioMediaDurationAt)
    {
        public static Header Build(H264EncoderConfig video, byte[] sequenceHeader, bool withAudio)
        {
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
            int movieDurationAt = box.Position;
            box.U64(0);
            box.U32(0x0001_0000); // rate 1.0
            box.U16(0x0100);      // volume 1.0
            box.Zeros(10);
            WriteMatrix(box);
            box.Zeros(24);
            box.U32(withAudio ? AudioTrack + 1 : VideoTrack + 1); // next track id
            box.End(mvhd);

            (int videoTrackAt, int videoMediaAt) = WriteVideoTrack(box, video, sequenceHeader);
            (int audioTrackAt, int audioMediaAt) = withAudio ? WriteAudioTrack(box) : (-1, -1);

            int mvex = box.Begin("mvex");
            int mehd = box.BeginFull("mehd", 1, 0);
            int fragmentedDurationAt = box.Position;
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

        private static (int TrackDurationAt, int MediaDurationAt) WriteAudioTrack(BoxWriter box)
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
            box.U16(PcmFormat.Channels);
            box.U16(16);
            box.Zeros(4);
            box.U32(AudioTimescale << 16);
            WriteEsds(box);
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
            int durationAt = box.Position;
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
            int durationAt = box.Position;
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
            byte[]? sps = null;
            byte[]? pps = null;
            foreach (AnnexB.Nal nal in AnnexB.FindNals(sequenceHeader))
            {
                if (nal.Type == AnnexB.NalSps)
                {
                    sps ??= sequenceHeader.AsSpan(nal.Offset, nal.Length).ToArray();
                }
                else if (nal.Type == AnnexB.NalPps)
                {
                    pps ??= sequenceHeader.AsSpan(nal.Offset, nal.Length).ToArray();
                }
            }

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
        private static void WriteEsds(BoxWriter box)
        {
            byte[] config = AacEncoder.AudioSpecificConfig;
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
            box.U32(AacEncoder.BytesPerSecond * 8);
            box.U32(AacEncoder.BytesPerSecond * 8);
            box.U8(0x05);                       // DecoderSpecificInfo
            box.U8((byte)config.Length);
            box.Bytes(config);
            box.U8(0x06);                       // SLConfigDescriptor
            box.U8(1);
            box.U8(0x02);
            box.End(esds);
        }
    }

    /// <summary>Builds boxes in memory: big-endian numbers, and sizes filled in when a box ends.</summary>
    private sealed class BoxWriter
    {
        private byte[] _bytes = new byte[4096];

        public int Length { get; private set; }

        public int Position => Length;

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

        public void End(int at) => BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(at), (uint)(Length - at));

        public void U8(byte value) => Room(1)[0] = value;

        public void U16(ushort value) => BinaryPrimitives.WriteUInt16BigEndian(Room(2), value);

        public void U32(uint value) => BinaryPrimitives.WriteUInt32BigEndian(Room(4), value);

        public void U64(ulong value) => BinaryPrimitives.WriteUInt64BigEndian(Room(8), value);

        public void Ascii(string text) => Encoding.ASCII.GetBytes(text, Room(text.Length));

        public void Bytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Room(bytes.Length));

        public void Zeros(int count) => Room(count).Clear();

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
