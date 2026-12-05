using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MF_SOURCE_READER_FLAG;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>What a recorded MP4 file contains, read back by decoding it with a Media Foundation source reader.</summary>
internal sealed unsafe class Mp4File
{
    private const uint VideoStream = unchecked((uint)MF_SOURCE_READER_FIRST_VIDEO_STREAM);
    private const uint AudioStream = unchecked((uint)MF_SOURCE_READER_FIRST_AUDIO_STREAM);

    private byte[] _firstFrame = [];
    private int _firstFrameStride;
    private int _decodedStride;

    private Mp4File()
    {
    }

    /// <summary>The width of the decoded video, in pixels.</summary>
    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>How many video frames decoded.</summary>
    public int VideoFrames { get; private set; }

    /// <summary>Where the video ends, in seconds: the end (start plus duration) of the frame that ends latest, not the number of frames times a frame's length.</summary>
    public double VideoSeconds { get; private set; }

    /// <summary>When the first video frame starts, in seconds.</summary>
    public double FirstVideoFrameStart { get; private set; }

    /// <summary>When the last video frame starts, and how long it lasts, in seconds: what the file says, for messages.</summary>
    public (double Start, double Duration) LastVideoFrame { get; private set; }

    /// <summary>Whether the file has an audio track that decodes to PCM.</summary>
    public bool HasAudio { get; private set; }

    public int AudioSampleRate { get; private set; }

    /// <summary>How many channels the audio track decodes to.</summary>
    public int AudioChannels { get; private set; }

    /// <summary>How much audio decoded, in seconds: the samples counted, at the track's rate.</summary>
    public double AudioSeconds { get; private set; }

    /// <summary>Root mean square of the decoded audio on a 16-bit scale, all of its channels together.</summary>
    public double AudioRms { get; private set; }

    /// <summary>Root mean square of each channel of the decoded audio on a 16-bit scale: left, then right.</summary>
    public double[] AudioChannelRms { get; private set; } = [];

    /// <summary>The blue, green and red values of a pixel of the first decoded frame; (0, 0) is the top-left corner.</summary>
    public (int Blue, int Green, int Red) FirstFramePixel(int x, int y)
    {
        int offset = y * _firstFrameStride + x * 4;
        return (_firstFrame[offset], _firstFrame[offset + 1], _firstFrame[offset + 2]);
    }

    /// <summary>Decodes the whole file: every video frame (keeping the first one's pixels) and all of its audio.</summary>
    public static Mp4File Read(string path)
    {
        var file = new Mp4File();

        IMFAttributes* attributes = Mf.CreateAttributes(1);
        IMFSourceReader* reader = null;
        try
        {
            Mf.SetUInt32(attributes, MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1); // lets the reader hand out RGB
            fixed (char* url = path)
            {
                Mf.Check(MFCreateSourceReaderFromURL(url, attributes, &reader), $"Open {path}");
            }

            file.ReadVideo(reader);
            file.ReadAudio(reader);
        }
        finally
        {
            Com.Release(reader);
            Com.Release(attributes);
        }

        return file;
    }

    private void ReadVideo(IMFSourceReader* reader)
    {
        IMFMediaType* rgb = Mf.CreateMediaType();
        Mf.SetGuid(rgb, MF_MT_MAJOR_TYPE, MFMediaType_Video);
        Mf.SetGuid(rgb, MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_RGB32);
        HRESULT decode = reader->SetCurrentMediaType(VideoStream, null, rgb);
        Com.Release(rgb);
        Mf.Check(decode, "Decode video to RGB32");

        IMFMediaType* current = null;
        Mf.Check(reader->GetCurrentMediaType(VideoStream, &current), "Read video format");
        Mf.GetSize(current, MF_MT_FRAME_SIZE, out int width, out int height);

        // The stride is how to get from one row to the next; negative means the buffer starts with the bottom row.
        int stride;
        if (Mf.GetUInt32(current, MF_MT_DEFAULT_STRIDE, out uint defaultStride).SUCCEEDED)
        {
            stride = (int)defaultStride;
        }
        else
        {
            int computed = 0;
            Mf.Check(MFGetStrideForBitmapInfoHeader((uint)TerraFX.Interop.DirectX.D3DFORMAT.D3DFMT_X8R8G8B8, (uint)width, &computed), "MFGetStrideForBitmapInfoHeader");
            stride = computed;
        }

        Com.Release(current);
        Width = width;
        Height = height;
        _decodedStride = stride;

        long end = 0;
        while (true)
        {
            uint flags = 0;
            long time = 0;
            IMFSample* sample = null;
            Mf.Check(reader->ReadSample(VideoStream, 0, null, &flags, &time, &sample), "Read video sample");
            if (sample is not null)
            {
                if (VideoFrames == 0)
                {
                    CopyFirstFrame(sample);
                }

                long duration = 0;
                sample->GetSampleDuration(&duration);
                end = Math.Max(end, time + duration);
                LastVideoFrame = (time / (double)MediaClock.TicksPerSecond, duration / (double)MediaClock.TicksPerSecond);
                if (VideoFrames == 0)
                {
                    FirstVideoFrameStart = time / (double)MediaClock.TicksPerSecond;
                }
                VideoFrames++;
                Com.Release(sample);
            }

            if ((flags & (uint)MF_SOURCE_READERF_ENDOFSTREAM) != 0)
            {
                break;
            }
        }

        VideoSeconds = end / (double)MediaClock.TicksPerSecond;
    }

    private void CopyFirstFrame(IMFSample* sample)
    {
        IMFMediaBuffer* buffer = null;
        Mf.Check(sample->ConvertToContiguousBuffer(&buffer), "ConvertToContiguousBuffer");
        try
        {
            _firstFrameStride = Width * 4;
            _firstFrame = new byte[_firstFrameStride * Height];

            byte* memory = null;
            Mf.Check(buffer->Lock(&memory, null, null), "Lock");
            try
            {
                int rowBytes = Math.Abs(_decodedStride);
                byte* topRow = _decodedStride < 0 ? memory + (Height - 1) * rowBytes : memory;
                for (int y = 0; y < Height; y++)
                {
                    new ReadOnlySpan<byte>(topRow + y * _decodedStride, _firstFrameStride).CopyTo(_firstFrame.AsSpan(y * _firstFrameStride));
                }
            }
            finally
            {
                buffer->Unlock();
            }
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    private void ReadAudio(IMFSourceReader* reader)
    {
        IMFMediaType* pcm = Mf.CreateMediaType();
        Mf.SetGuid(pcm, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        Mf.SetGuid(pcm, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_PCM);
        HRESULT hr = reader->SetCurrentMediaType(AudioStream, null, pcm);
        Com.Release(pcm);
        if (hr.FAILED)
        {
            return; // no audio stream
        }

        HasAudio = true;
        IMFMediaType* current = null;
        Mf.Check(reader->GetCurrentMediaType(AudioStream, &current), "Read audio format");
        Mf.GetUInt32(current, MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sampleRate);
        Mf.GetUInt32(current, MF_MT_AUDIO_NUM_CHANNELS, out uint channels);
        Com.Release(current);
        AudioSampleRate = (int)sampleRate;
        AudioChannels = (int)channels;

        long sampleCount = 0;
        double sumOfSquares = 0;
        double[] channelSums = new double[channels];
        while (true)
        {
            uint flags = 0;
            IMFSample* sample = null;
            Mf.Check(reader->ReadSample(AudioStream, 0, null, &flags, null, &sample), "Read audio sample");
            if (sample is not null)
            {
                IMFMediaBuffer* buffer = null;
                Mf.Check(sample->ConvertToContiguousBuffer(&buffer), "ConvertToContiguousBuffer");
                byte* pointer = null;
                uint length = 0;
                Mf.Check(buffer->Lock(&pointer, null, &length), "Lock");
                var samples = new ReadOnlySpan<short>(pointer, (int)length / 2);
                for (int i = 0; i < samples.Length; i++)
                {
                    double square = (double)samples[i] * samples[i];
                    sumOfSquares += square;
                    channelSums[i % channels] += square;
                }

                sampleCount += samples.Length;
                buffer->Unlock();
                Com.Release(buffer);
                Com.Release(sample);
            }

            if ((flags & (uint)MF_SOURCE_READERF_ENDOFSTREAM) != 0)
            {
                break;
            }
        }

        AudioSeconds = sampleCount / (double)(sampleRate * channels);
        AudioRms = sampleCount > 0 ? Math.Sqrt(sumOfSquares / sampleCount) : 0;
        AudioChannelRms = [.. channelSums.Select(sum => sampleCount > 0 ? Math.Sqrt(sum * channels / sampleCount) : 0)];
    }
}
