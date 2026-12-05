using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MF_SOURCE_READER_FLAG;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// Records from a recording device (microphone, line in) through a Media Foundation source reader
/// and resamples to 48 kHz mono 16-bit PCM, whatever format the device itself runs at.
/// </summary>
internal sealed unsafe class RecordingDeviceSource : IAudioSource
{
    private const uint AudioStream = unchecked((uint)MF_SOURCE_READER_FIRST_AUDIO_STREAM);

    private readonly long _systemTimeOffset;
    private readonly IMFMediaSource* _source;
    private readonly IMFSourceReader* _reader;
    private readonly AudioResampler _resampler;
    private readonly Thread _thread;
    private volatile bool _stopping;
    private bool _disposed;

    public RecordingDeviceSource(AudioDeviceInfo device, MediaClock clock)
    {
        // Device timestamps are on the Media Foundation system clock; this moves them to the session clock.
        _systemTimeOffset = MFGetSystemTime() - clock.Now;
        Name = device.Name;
        _source = AudioDevices.OpenInput(device);

        try
        {
            IMFSourceReader* reader = null;
            Mf.Check(MFCreateSourceReaderFromMediaSource(_source, null, &reader), "Create audio source reader");
            _reader = reader;
            Mf.Check(_reader->SetStreamSelection(unchecked((uint)MF_SOURCE_READER_ALL_STREAMS), BOOL.FALSE), "Deselect streams");
            Mf.Check(_reader->SetStreamSelection(AudioStream, BOOL.TRUE), "Select audio stream");

            // Take the device's own format and convert it explicitly, so the conversion to 48 kHz mono
            // (including the anti-aliasing filter) is the resampler MFT's and not driver-dependent.
            IMFMediaType* deviceType = null;
            IMFMediaType* outputType = null;
            try
            {
                Mf.Check(_reader->GetCurrentMediaType(AudioStream, &deviceType), "Read audio device format");
                outputType = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);
                Format = Describe(deviceType);
                _resampler = new AudioResampler(deviceType, outputType);
            }
            finally
            {
                Com.Release(deviceType);
                Com.Release(outputType);
            }
        }
        catch
        {
            Com.Release(_reader);
            _source->Shutdown();
            Com.Release(_source);
            throw;
        }

        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "recording-device-capture" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public string Name { get; }

    public AudioDeviceKind Kind => AudioDeviceKind.Input;

    public string Format { get; }

    /// <summary>How far behind real time a recording device is mixed, in 100 ns units: it delivers ~50 ms buffers shortly after they end.</summary>
    public static readonly long MixLatency = TimeSpan.FromMilliseconds(120).Ticks;

    /// <inheritdoc cref="MixLatency"/>
    public long Latency => MixLatency;

    public AudioTimeline Timeline { get; } = new();

    public Exception? Failure { get; private set; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;

        // Normally the read loop ends within one buffer (~50 ms). If the reader is blocked waiting
        // for a device that stopped delivering, shutting the source down unblocks it.
        bool stopped = _thread.Join(TimeSpan.FromSeconds(1));
        _source->Shutdown();
        stopped = stopped || Threads.Stop(_thread, TimeSpan.FromSeconds(2), $"leaving {Name}'s reader to be collected");
        if (!stopped)
        {
            return; // still inside the reader: releasing what it is using could crash it
        }

        _resampler.Dispose();
        Com.Release(_reader);
        Com.Release(_source);
    }

    private static string Describe(IMFMediaType* type)
    {
        Mf.GetGuid(type, MF_MT_SUBTYPE, out Guid subtype);
        Mf.GetUInt32(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint rate);
        Mf.GetUInt32(type, MF_MT_AUDIO_NUM_CHANNELS, out uint channels);
        Mf.GetUInt32(type, MF_MT_AUDIO_BITS_PER_SAMPLE, out uint bits);
        string format = subtype == MFAudioFormat.MFAudioFormat_Float ? "float" : subtype == MFAudioFormat.MFAudioFormat_PCM ? "PCM" : subtype.ToString();
        return PcmFormat.Describe((int)rate, (int)channels, (int)bits, format);
    }

    private void ReadLoop()
    {
        try
        {
            while (!_stopping)
            {
                uint flags = 0;
                long time = 0;
                IMFSample* sample = null;
                HRESULT hr = _reader->ReadSample(AudioStream, 0, null, &flags, &time, &sample);
                if (_stopping)
                {
                    Com.Release(sample);
                    return;
                }

                Mf.Check(hr, "Read audio");

                try
                {
                    if ((flags & (uint)(MF_SOURCE_READERF_ERROR | MF_SOURCE_READERF_ENDOFSTREAM)) != 0)
                    {
                        throw new InvalidOperationException("The recording device stopped delivering data.");
                    }

                    if ((flags & (uint)(MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED | MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)) != 0)
                    {
                        throw new InvalidOperationException("The recording device changed its format.");
                    }

                    if (sample is null)
                    {
                        continue;
                    }

                    _resampler.Process(sample, Timeline.WriterFrom(time - _systemTimeOffset));
                }
                finally
                {
                    Com.Release(sample);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                Failure = ex;
            }
        }
    }
}
