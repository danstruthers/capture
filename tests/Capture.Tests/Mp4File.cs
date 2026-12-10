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
    private byte[] _lastFrame = [];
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
    public (int Blue, int Green, int Red) FirstFramePixel(int x, int y) => Pixel(_firstFrame, x, y);

    /// <summary>The same of the last decoded frame.</summary>
    public (int Blue, int Green, int Red) LastFramePixel(int x, int y) => Pixel(_lastFrame, x, y);

    /// <summary>The last decoded frame: top-down BGRX, <see cref="Width"/> * 4 bytes a row.</summary>
    public byte[] LastFrame => _lastFrame;

    private (int Blue, int Green, int Red) Pixel(byte[] frame, int x, int y)
    {
        int offset = y * _firstFrameStride + x * 4;
        return (frame[offset], frame[offset + 1], frame[offset + 2]);
    }

    /// <summary>Decodes the whole file: every video frame (keeping the first and the last one's pixels) and all of its audio.</summary>
    public static Mp4File Read(string path)
    {
        var file = new Mp4File();

        IMFAttributes* attributes = Mf.CreateAttributes(1);
        IMFSourceReader* reader = null;
        try
        {
            Mf.SetUInt32(attributes, MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1); // lets the reader hand out RGB; the simple video processing shears a width that is not a multiple of 16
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
        KeepEveryFrame(reader);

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
                _lastFrame = CopyFrame(sample);
                if (VideoFrames == 0)
                {
                    _firstFrame = _lastFrame;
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

    /// <summary>
    /// Stops the video processor the reader puts after the decoder from converting the frame rate.
    /// The file says no frame rate, so the processor works one out from the first frames' times and
    /// hands out frames evenly at that rate: a recording made on a busy PC, whose first frames came
    /// irregularly, read back at 4 fps whatever it held. With this every frame comes out, at its own time.
    /// </summary>
    private static void KeepEveryFrame(IMFSourceReader* reader)
    {
        IMFSourceReaderEx* readerEx = null;
        Mf.Check(reader->QueryInterface(__uuidof<IMFSourceReaderEx>(), (void**)&readerEx), "IMFSourceReaderEx");
        try
        {
            for (uint index = 0; ; index++)
            {
                Guid category;
                IMFTransform* transform = null;
                if (readerEx->GetTransformForStream(VideoStream, index, &category, &transform).FAILED)
                {
                    break;
                }

                IMFAttributes* attributes = null;
                if (transform->GetAttributes(&attributes).SUCCEEDED && attributes is not null)
                {
                    Mf.SetUInt32(attributes, MF_XVP_DISABLE_FRC, 1);
                    Com.Release(attributes);
                }

                Com.Release(transform);
            }
        }
        finally
        {
            Com.Release(readerEx);
        }
    }

    private byte[] CopyFrame(IMFSample* sample)
    {
        IMFMediaBuffer* buffer = null;
        Mf.Check(sample->ConvertToContiguousBuffer(&buffer), "ConvertToContiguousBuffer");
        try
        {
            _firstFrameStride = Width * 4;
            byte[] frame = new byte[_firstFrameStride * Height];

            // The decoder's rows can be wider than the picture (a width that is not a multiple of 16
            // is decoded into rows padded to one): a 2D buffer says how far apart they are.
            IMF2DBuffer* buffer2D = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);
            byte* memory = null;
            int stride = _decodedStride;
            if (buffer2D is not null)
            {
                Mf.Check(buffer2D->Lock2D(&memory, &stride), "IMF2DBuffer.Lock2D");
            }
            else
            {
                uint length = 0;
                Mf.Check(buffer->Lock(&memory, null, &length), "Lock");

                // Without one, the rows are as far apart as the picture's length says.
                if (length > (uint)(_firstFrameStride * Height) && length % (uint)Height == 0)
                {
                    stride = Math.Sign(stride) * (int)(length / (uint)Height);
                }

                memory = stride < 0 ? memory + (Height - 1) * -stride : memory; // a negative stride starts with the bottom row
            }

            try
            {
                // Lock2D hands over the top row whichever way up the rows are.
                for (int y = 0; y < Height; y++)
                {
                    new ReadOnlySpan<byte>(memory + y * stride, _firstFrameStride).CopyTo(frame.AsSpan(y * _firstFrameStride));
                }

                return frame;
            }
            finally
            {
                if (buffer2D is not null)
                {
                    buffer2D->Unlock2D();
                    Com.Release(buffer2D);
                }
                else
                {
                    buffer->Unlock();
                }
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
