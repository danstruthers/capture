using Capture.Audio;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Output;

/// <summary>
/// One MP4 file being written with a Media Foundation sink writer: H.264 video passed straight
/// through (no second encode), and optionally the audio, laid out as <see cref="ContainerFormat"/> says.
/// <para>
/// The MPEG-4 sink cannot store linear PCM, so the 8 kHz PCM is encoded to AAC-LC; the Microsoft
/// AAC encoder only runs at 44.1/48 kHz, so the audio is upsampled to 48 kHz first.
/// </para>
/// <para>
/// Times are on the file's own timeline, which starts at zero. Not thread-safe: the recorder
/// serializes the writes, and calls <see cref="Finish"/> once, after the last one.
/// </para>
/// </summary>
internal sealed unsafe class Mp4FileWriter : IRecordingFile
{
    private const int AacSampleRate = 48000;
    internal const int AacBytesPerSecond = 12000; // 96 kbit/s, the lowest rate the Microsoft AAC encoder offers
    private const int AacProfileLevel = 0x29;    // AAC-LC

    private readonly IMFByteStream* _file;
    private readonly IMFSinkWriter* _writer;
    private readonly uint _videoStream;
    private readonly uint _audioStream;
    private readonly AudioResampler? _upsampler;
    private readonly PcmHandler _writeAudioBlock;
    private long? _audioOrigin;
    private long _audioSamplesGiven;   // at 8 kHz: what the recorder handed in
    private long _audioSamplesWritten; // at 48 kHz: what came out of the upsampler, which holds a little back

    private Mp4FileWriter(string path, IMFByteStream* file, IMFSinkWriter* writer, uint videoStream, uint audioStream, AudioResampler? upsampler)
    {
        Path = path;
        _file = file;
        _writer = writer;
        _videoStream = videoStream;
        _audioStream = audioStream;
        _upsampler = upsampler;
        _writeAudioBlock = WriteAudioBlock;
    }

    public string Path { get; }

    /// <inheritdoc/>
    public long Duration { get; private set; }

    /// <inheritdoc/>
    public long AudioEnd => (_audioOrigin ?? 0) + _audioSamplesGiven * MediaClock.TicksPerSecond / PcmFormat.SampleRate;

    /// <summary>Where the audio written to the file so far ends: the time of the next block out of the upsampler.</summary>
    private long WrittenAudioEnd => (_audioOrigin ?? 0) + _audioSamplesWritten * MediaClock.TicksPerSecond / AacSampleRate;

    /// <summary>Creates the file; see <see cref="RecordingFileFactory"/>.</summary>
    public static Mp4FileWriter Create(string path, H264EncoderConfig video, byte[] sequenceHeader, bool withAudio, ContainerFormat format)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

        IMFByteStream* file = null;
        IMFSinkWriter* writer = null;
        AudioResampler? upsampler = null;
        IMFAttributes* attributes = Mf.CreateAttributes(2);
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
                Mf.Check(Mf.SetUInt32(attributes, MF_SINK_WRITER_DISABLE_THROTTLING, 1), "Set MF_SINK_WRITER_DISABLE_THROTTLING");

                // Fragmented: the writer adds a fragment, with its own index, every few frames, so
                // what is on disk plays even if Finish never runs.
                if (format == ContainerFormat.Fmp4)
                {
                    Mf.Check(Mf.SetGuid(attributes, MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType.MFTranscodeContainerType_FMPEG4), "Set MF_TRANSCODE_CONTAINERTYPE");
                }

                Mf.Check(MFCreateSinkWriterFromURL(url, file, attributes, &writer), $"Create the MP4 writer for {path}");
            }

            uint videoStream = AddVideoStream(writer, video, sequenceHeader);
            uint audioStream = withAudio ? AddAudioStream(writer, out upsampler) : uint.MaxValue;
            Mf.Check(writer->BeginWriting(), "Begin writing MP4");
            return new Mp4FileWriter(path, file, writer, videoStream, audioStream, upsampler);
        }
        catch
        {
            upsampler?.Dispose();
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

    public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
    {
        IMFSample* sample = Mf.CreateSample(data, time, duration);
        try
        {
            if (isKeyFrame)
            {
                Mf.Check(Mf.SetUInt32(sample, MFSampleExtension_CleanPoint, 1), "Mark key frame");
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
        _audioOrigin ??= time;
        _audioSamplesGiven += pcm.Length / 2;
        _upsampler!.Process(pcm, _writeAudioBlock);
    }

    /// <inheritdoc/>
    public bool PadAudioTo(long time)
    {
        _audioOrigin ??= 0;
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
            _audioSamplesGiven += count;
            _upsampler!.Process(silence.AsSpan(0, count * 2), _writeAudioBlock);
            samples -= count;
        }

        return true;
    }

    /// <summary>
    /// Writes the rest of the file (for <see cref="ContainerFormat.Mp4"/> the index that makes it
    /// playable; for <see cref="ContainerFormat.Fmp4"/> the last fragment and the index that
    /// speeds up seeking), and closes it. Logs the outcome rather than throwing: it runs in the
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
                error = $"{Mf.Describe(hr)}. The file may not be playable.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _upsampler?.Dispose();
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
        Log.Info($"Saved {Path} ({TimeSpan.FromTicks(Duration):hh\\:mm\\:ss\\.f}, {size / 1_048_576.0:0.0} MB)");
    }

    private static uint AddVideoStream(IMFSinkWriter* writer, H264EncoderConfig video, byte[] sequenceHeader)
    {
        IMFMediaType* type = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_H264, video.Width, video.Height, video.Fps);
        try
        {
            Mf.Check(Mf.SetUInt32(type, MF_MT_AVG_BITRATE, (uint)video.BitrateBps), "Set MF_MT_AVG_BITRATE");
            Mf.Check(Mf.SetUInt32(type, MF_MT_MPEG2_PROFILE, (uint)video.Profile), "Set MF_MT_MPEG2_PROFILE");
            Mf.Check(Mf.SetBlob(type, MF_MT_MPEG_SEQUENCE_HEADER, sequenceHeader), "Set MF_MT_MPEG_SEQUENCE_HEADER");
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

    private static uint AddAudioStream(IMFSinkWriter* writer, out AudioResampler upsampler)
    {
        IMFMediaType* aacType = Mf.CreateMediaType();
        IMFMediaType* pcmType = null;
        IMFMediaType* captureType = null;
        try
        {
            pcmType = Mf.CreatePcmType(AacSampleRate, PcmFormat.Channels);
            captureType = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);

            Mf.Check(Mf.SetGuid(aacType, MF_MT_MAJOR_TYPE, MFMediaType_Audio), "Set MF_MT_MAJOR_TYPE");
            Mf.Check(Mf.SetGuid(aacType, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_AAC), "Set MF_MT_SUBTYPE");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AUDIO_BITS_PER_SAMPLE, 16), "Set MF_MT_AUDIO_BITS_PER_SAMPLE");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AUDIO_SAMPLES_PER_SECOND, AacSampleRate), "Set MF_MT_AUDIO_SAMPLES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AUDIO_NUM_CHANNELS, PcmFormat.Channels), "Set MF_MT_AUDIO_NUM_CHANNELS");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AacBytesPerSecond), "Set MF_MT_AUDIO_AVG_BYTES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AAC_PAYLOAD_TYPE, 0), "Set MF_MT_AAC_PAYLOAD_TYPE");
            Mf.Check(Mf.SetUInt32(aacType, MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, AacProfileLevel), "Set MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION");

            uint stream = 0;
            Mf.Check(writer->AddStream(aacType, &stream), "Add MP4 audio stream");
            Mf.Check(writer->SetInputMediaType(stream, pcmType, null), "Set MP4 audio input type");

            upsampler = new AudioResampler(captureType, pcmType);
            return stream;
        }
        finally
        {
            Com.Release(aacType);
            Com.Release(pcmType);
            Com.Release(captureType);
        }
    }

    private void WriteAudioBlock(ReadOnlySpan<byte> pcm)
    {
        int samples = pcm.Length / 2;
        long duration = (long)samples * MediaClock.TicksPerSecond / AacSampleRate;

        IMFSample* sample = Mf.CreateSample(pcm, WrittenAudioEnd, duration);
        try
        {
            Mf.Check(_writer->WriteSample(_audioStream, sample), "Write audio sample");
        }
        finally
        {
            Com.Release(sample);
        }

        _audioSamplesWritten += samples;
    }
}
