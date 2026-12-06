using Capture.Audio;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Output;

/// <summary>
/// One MP4 file in the usual layout (<see cref="ContainerFormat.Mp4"/>) being written with a Media
/// Foundation sink writer: H.264 video passed straight through (no second encode), and optionally
/// the audio. Fragmented files are written by <see cref="FragmentedMp4Writer"/>.
/// <para>
/// The MPEG-4 sink cannot store linear PCM, so the 48 kHz PCM of the recording (one channel or two) is encoded to AAC-LC
/// (the Microsoft AAC encoder takes 44.1 or 48 kHz, so it needs no converting first).
/// </para>
/// <para>
/// Times are on the file's own timeline, which starts at zero. Not thread-safe: the recorder
/// serializes the writes, and calls <see cref="Finish"/> once, after the last one.
/// </para>
/// </summary>
internal sealed unsafe class Mp4FileWriter : IRecordingFile
{
    private const uint NoAudio = uint.MaxValue;

    private readonly IMFByteStream* _file;
    private readonly IMFSinkWriter* _writer;
    private readonly uint _videoStream;
    private readonly uint _audioStream; // NoAudio for a file without an audio track
    private readonly PcmTrack _track;

    private Mp4FileWriter(string path, IMFByteStream* file, IMFSinkWriter* writer, uint videoStream, uint audioStream, int audioChannels)
    {
        Path = path;
        _file = file;
        _writer = writer;
        _videoStream = videoStream;
        _audioStream = audioStream;
        _track = new PcmTrack(Math.Max(1, audioChannels));
    }

    /// <inheritdoc/>
    public string Path { get; }

    /// <inheritdoc/>
    public long Duration { get; private set; }

    /// <inheritdoc/>
    public long AudioEnd => _track.End;

    /// <summary>Creates the file; see <see cref="RecordingFileFactory"/>.</summary>
    public static Mp4FileWriter Create(string path, H264EncoderConfig video, byte[] sequenceHeader, int audioChannels)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

        IMFByteStream* file = null;
        IMFSinkWriter* writer = null;
        IMFAttributes* attributes = Mf.CreateAttributes(1);
        try
        {
            fixed (char* url = path)
            {
                // Opened here rather than by the sink writer so that Finish can close it at a known
                // moment (see there). The writer still picks the container from the name's extension.
                Mf.Check(
                    MFCreateFile(MF_FILE_ACCESSMODE.MF_ACCESSMODE_READWRITE, MF_FILE_OPENMODE.MF_OPENMODE_DELETE_IF_EXIST, MF_FILE_FLAGS.MF_FILEFLAGS_NONE, url, &file),
                    $"Create {path}");

                // The input is live: never let the writer hold the capture threads back to pace them.
                Mf.Set(attributes, MF_SINK_WRITER_DISABLE_THROTTLING, 1);

                Mf.Check(MFCreateSinkWriterFromURL(url, file, attributes, &writer), $"Create the MP4 writer for {path}");
            }

            uint videoStream = AddVideoStream(writer, video, sequenceHeader);
            uint audioStream = audioChannels > 0 ? AddAudioStream(writer, audioChannels) : NoAudio;
            Mf.Check(writer->BeginWriting(), "Begin writing MP4");
            return new Mp4FileWriter(path, file, writer, videoStream, audioStream, audioChannels);
        }
        catch
        {
            Com.Release(writer);
            if (file is not null)
            {
                file->Close();
                Com.Release(file);
            }

            throw;
        }
        finally
        {
            Com.Release(attributes);
        }
    }

    /// <inheritdoc/>
    public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
    {
        IMFSample* sample = Mf.CreateSample(data, time, duration);
        try
        {
            if (isKeyFrame)
            {
                Mf.Set(sample, MFSampleExtension_CleanPoint, 1);
            }

            Mf.Check(_writer->WriteSample(_videoStream, sample), "Write video sample");
        }
        finally
        {
            Com.Release(sample);
        }

        Duration = time + duration;
    }

    /// <inheritdoc/>
    public void WriteAudio(long time, ReadOnlySpan<byte> pcm)
    {
        if (_audioStream != NoAudio)
        {
            _track.StartAt(time);
            WriteAudioBlock(pcm);
        }
    }

    /// <inheritdoc/>
    public void PadAudioTo(long time)
    {
        if (_audioStream != NoAudio)
        {
            _track.PadTo(time, WriteAudioBlock);
        }
    }

    /// <summary>
    /// Writes the index that makes the file playable, and closes it. Logs the outcome rather than throwing: it runs in the
    /// background, and there is nobody to throw to.
    /// </summary>
    public void Finish()
    {
        string? error = null;
        try
        {
            HRESULT hr = _writer->Finalize();
            if (hr.FAILED)
            {
                error = $"{HResults.Describe(hr)}. The file may not be playable.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            Com.Release(_writer);

            // Left to the writer, the file is closed a little later on a Media Foundation thread,
            // and until then it cannot be moved or deleted and lists as empty. Close it now, so
            // that "Saved" below means the file is ready to be copied or played.
            _file->Close();
            Com.Release(_file);
        }

        if (error is not null)
        {
            Log.Error($"Could not finalize {Path}: {error}");
            return;
        }

        long size = new FileInfo(Path).Length;
        Log.Info($"Saved {Path} ({MediaClock.Describe(Duration, tenths: true)},{size / 1_048_576.0:0.0} MB)");
    }

    private static uint AddVideoStream(IMFSinkWriter* writer, H264EncoderConfig video, byte[] sequenceHeader)
    {
        IMFMediaType* type = video.CreateMediaType();
        try
        {
            Mf.Set(type, MF_MT_MPEG_SEQUENCE_HEADER, sequenceHeader);
            Mf.SetYuvColorInfo(type, video.Bt709);

            uint stream = 0;
            Mf.Check(writer->AddStream(type, &stream), "Add MP4 video stream");

            // Input type == stream type: the samples are written as they are, without an encoder.
            Mf.Check(writer->SetInputMediaType(stream, type, null), "Set MP4 video input type");
            return stream;
        }
        finally
        {
            Com.Release(type);
        }
    }

    private static uint AddAudioStream(IMFSinkWriter* writer, int channels)
    {
        IMFMediaType* aacType = AacEncoder.CreateOutputType(channels);
        IMFMediaType* pcmType = null;
        try
        {
            pcmType = Mf.CreatePcmType(PcmFormat.SampleRate, channels);
            uint stream = 0;
            Mf.Check(writer->AddStream(aacType, &stream), "Add MP4 audio stream");
            Mf.Check(writer->SetInputMediaType(stream, pcmType, null), "Set MP4 audio input type");

            return stream;
        }
        finally
        {
            Com.Release(aacType);
            Com.Release(pcmType);
        }
    }

    private void WriteAudioBlock(ReadOnlySpan<byte> pcm)
    {
        long duration = _track.DurationOf(pcm);
        IMFSample* sample = Mf.CreateSample(pcm, AudioEnd, duration);
        try
        {
            Mf.Check(_writer->WriteSample(_audioStream, sample), "Write audio sample");
        }
        finally
        {
            Com.Release(sample);
        }

        _track.Add(pcm);
    }
}
