using System.Buffers.Binary;
using System.Collections.Concurrent;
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
/// When the file is finished, its length is written into the header. The bytes go through an
/// <see cref="IRecordingSink"/>: to the disk as they are, or encrypted (--encrypt-to), where the
/// length goes into the file's last record instead. Writes to the disk happen on a thread of the
/// file's own, so that a slow disk does not hold the encoders up; a write that fails makes the next
/// call throw.
/// </para>
/// <para>
/// Times are on the file's own timeline, which starts at zero. Not thread-safe: the recorder
/// serializes the calls, and calls <see cref="Finish"/> once, after the last one.
/// </para>
/// </summary>
internal sealed class FragmentedMp4Writer : IRecordingFile
{
    /// <summary>A new fragment begins once the one being gathered holds this much video.</summary>
    private const long FragmentLength = MediaClock.TicksPerSecond / 3;

    private readonly IRecordingSink _sink;
    private readonly BlockingCollection<byte[]> _writes = [];
    private readonly Thread _writer;
    private readonly AacEncoder? _aac;
    private readonly List<FragmentedMp4Layout.VideoSample> _video = [];
    private readonly List<byte[]> _audio = [];     // encoded, not yet in a fragment
    private readonly FragmentedMp4Layout.Header _header;
    private volatile Exception? _writeError;
    private readonly PcmTrack _track;              // the PCM given to the encoder, on the file's timeline
    private long _audioFramesWritten;              // AAC frames in fragments already
    private uint _sequence;

    private FragmentedMp4Writer(string path, IRecordingSink sink, FragmentedMp4Layout.Header header, int audioChannels)
    {
        Path = path;
        _sink = sink;
        _header = header;
        _aac = audioChannels > 0 ? new AacEncoder(audioChannels) : null;
        _track = new PcmTrack(Math.Max(1, audioChannels));
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "mp4-writer" };
        _writer.Start();
        _writes.Add(header.Bytes);
    }

    /// <inheritdoc/>
    public string Path { get; }

    /// <inheritdoc/>
    public long Duration { get; private set; }

    /// <inheritdoc/>
    public long AudioEnd => _track.End;

    /// <summary>Creates the file and writes its header; see <see cref="RecordingFileFactory"/>.</summary>
    /// <param name="sequenceHeader">The stream's SPS and PPS, in Annex B form (<see cref="AnnexB.BuildSequenceHeader"/>).</param>
    /// <param name="encryptTo">The certificate to encrypt the file to (<see cref="EncryptedFile"/>), or null to write it as it is.</param>
    public static FragmentedMp4Writer Create(string path, H264EncoderConfig video, byte[] sequenceHeader, int audioChannels, EncryptionRecipient? encryptTo = null)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        FragmentedMp4Layout.Header header = FragmentedMp4Layout.Header.Build(video, sequenceHeader, audioChannels);

        // Shared for reading while it is written: a recording being made can be copied.
        var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        IRecordingSink? sink = null;
        try
        {
            sink = encryptTo is null ? new PlainFileSink(file) : new EncryptedFileSink(file, encryptTo);
            return new FragmentedMp4Writer(path, sink, header, audioChannels);
        }
        catch
        {
            sink?.Dispose();
            file.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
    {
        ThrowIfWriteFailed();

        // A key frame begins a fragment; so does a third of a second's worth of video.
        if (_video.Count > 0 && (isKeyFrame || time - _video[0].Time >= FragmentLength))
        {
            WriteFragment(time);
        }

        _video.Add(new FragmentedMp4Layout.VideoSample(ToLengthPrefixed(data), Math.Max(0, time), duration, isKeyFrame));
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

        _track.StartAt(time);
        Encode(pcm);
    }

    /// <inheritdoc/>
    public void PadAudioTo(long time)
    {
        ThrowIfWriteFailed();
        if (_aac is not null)
        {
            _track.PadTo(time, Encode);
        }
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
            _aac?.Drain(_audio.Add);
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
                _sink.Finish();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _sink.Dispose();
            _writes.Dispose();
        }

        if (error is not null)
        {
            Log.Error($"Could not finish {Path}: {error} It plays up to its last fragment.");
            return;
        }

        long size = new FileInfo(Path).Length;
        Log.Info($"Saved {Path} ({MediaClock.Describe(Duration, tenths: true)},{size / 1_048_576.0:0.0} MB)");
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
        _track.Add(pcm);
        _aac!.Encode(pcm, _audio.Add);
    }

    /// <summary>The time an AAC frame starts at, in the audio track's units (samples).</summary>
    private long AudioFrameStart(long frame) => _track.Origin + frame * AacEncoder.SamplesPerFrame;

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

        _writes.Add(FragmentedMp4Layout.BuildFragment(++_sequence, _video, until, _audio.GetRange(0, audioFrames), AudioFrameStart(_audioFramesWritten)));
        _video.Clear();
        _audio.RemoveRange(0, audioFrames);
        _audioFramesWritten += audioFrames;
    }

    /// <summary>Puts the file's length into the header: the movie's, each track's, and the fragmented movie's.</summary>
    private void WriteLength()
    {
        ulong? audioEnd = _aac is null ? null : (ulong)AudioFrameStart(_audioFramesWritten);
        byte[] value = new byte[8];
        foreach ((int offset, ulong number) in _header.Lengths((ulong)Math.Max(0, Duration), audioEnd))
        {
            BinaryPrimitives.WriteUInt64BigEndian(value, number);
            _sink.Patch(offset, value);
        }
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
                _sink.Append(bytes); // and to Windows, so that what is written so far survives the process
            }
            catch (Exception ex)
            {
                _writeError = ex;
            }
        }
    }

}
