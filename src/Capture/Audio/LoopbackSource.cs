using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// Records what a playback device is playing ("desktop audio", for the default one), taken with a
/// WASAPI loopback stream and resampled to 48 kHz mono 16-bit PCM.
/// <para>
/// A loopback stream delivers nothing while nothing is playing. That is fine here: every packet is
/// placed on the timeline by its own timestamp, and the stretches in between read as silence.
/// </para>
/// </summary>
internal sealed unsafe class LoopbackSource : IAudioSource
{
    private const long DeviceBufferDuration = 2_000_000; // 200 ms, in 100 ns units
    private const int PollIntervalMs = 10;

    private readonly AudioDeviceInfo _device;
    private readonly MediaClock _clock;
    private readonly long _systemTimeOffset;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new(false);
    private Exception? _startError;
    private volatile bool _stopping;
    private bool _disposed;

    public LoopbackSource(AudioDeviceInfo device, MediaClock clock)
    {
        _device = device;
        _clock = clock;

        // Packet timestamps are performance-counter times, the same clock Media Foundation uses.
        _systemTimeOffset = MFGetSystemTime() - clock.Now;

        // Everything, including opening the device, happens on one multithreaded-apartment thread.
        _thread = new Thread(Run) { IsBackground = true, Name = "loopback-capture" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        // Starting can take seconds: a monitor's speakers have been seen to need nearly five to wake up.
        if (!_started.Wait(TimeSpan.FromSeconds(10)))
        {
            _stopping = true;
            throw new TimeoutException("The playback device did not respond.");
        }

        if (_startError is not null)
        {
            _thread.Join();
            throw new InvalidOperationException(_startError.Message, _startError);
        }
    }

    public string Name => _device.Name;

    public string Format { get; private set; } = string.Empty;

    /// <summary>The stream is polled every 10 ms.</summary>
    public long Latency => 60 * 10_000;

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
        Threads.Stop(_thread, TimeSpan.FromSeconds(2), "it frees what it uses once it ends");
        _started.Dispose();
    }

    private static void Check(HRESULT hr, string operation)
    {
        if (hr.FAILED)
        {
            string detail = hr.Value switch
            {
                Wasapi.E_NOTFOUND => "the device is not there",
                AUDCLNT.AUDCLNT_E_DEVICE_INVALIDATED => "the device was unplugged or turned off",
                _ => $"error 0x{hr.Value:X8}",
            };
            throw new InvalidOperationException($"{operation} failed: {detail}.");
        }
    }

    private static AudioResampler CreateResampler(Wasapi.WaveFormat format)
    {
        IMFMediaType* inputType = Mf.CreateMediaType();
        IMFMediaType* outputType = null;
        try
        {
            outputType = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);
            Mf.Check(Mf.SetGuid(inputType, MF_MT_MAJOR_TYPE, MFMediaType_Audio), "Set MF_MT_MAJOR_TYPE");
            Mf.Check(Mf.SetGuid(inputType, MF_MT_SUBTYPE, format.IsFloat ? MFAudioFormat.MFAudioFormat_Float : MFAudioFormat.MFAudioFormat_PCM), "Set MF_MT_SUBTYPE");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_NUM_CHANNELS, (uint)format.Channels), "Set MF_MT_AUDIO_NUM_CHANNELS");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)format.SampleRate), "Set MF_MT_AUDIO_SAMPLES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)format.BitsPerSample), "Set MF_MT_AUDIO_BITS_PER_SAMPLE");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)format.BlockAlign), "Set MF_MT_AUDIO_BLOCK_ALIGNMENT");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(format.SampleRate * format.BlockAlign)), "Set MF_MT_AUDIO_AVG_BYTES_PER_SECOND");
            Mf.Check(Mf.SetUInt32(inputType, MF_MT_ALL_SAMPLES_INDEPENDENT, 1), "Set MF_MT_ALL_SAMPLES_INDEPENDENT");

            if (format.ValidBitsPerSample != format.BitsPerSample)
            {
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_VALID_BITS_PER_SAMPLE, (uint)format.ValidBitsPerSample), "Set MF_MT_AUDIO_VALID_BITS_PER_SAMPLE");
            }

            if (format.ChannelMask != 0)
            {
                // Tells the resampler which speaker each channel is, so surround layouts fold down to mono sensibly.
                Mf.Check(Mf.SetUInt32(inputType, MF_MT_AUDIO_CHANNEL_MASK, (uint)format.ChannelMask), "Set MF_MT_AUDIO_CHANNEL_MASK");
            }

            return new AudioResampler(inputType, outputType);
        }
        finally
        {
            Com.Release(inputType);
            Com.Release(outputType);
        }
    }

    private void Run()
    {
        IMMDeviceEnumerator* enumerator = null;
        IMMDevice* device = null;
        IAudioClient* audioClient = null;
        IAudioCaptureClient* captureClient = null;
        WAVEFORMATEX* mixFormat = null;
        AudioResampler? resampler = null;

        try
        {
            Wasapi.WaveFormat format;
            try
            {
                Check(Wasapi.CreateDeviceEnumerator(out enumerator), "Opening the audio device list");
                Check(Wasapi.GetDevice(enumerator, _device.Id, out device), "Finding the playback device");
                Check(device->Activate(__uuidof<IAudioClient>(), (uint)CLSCTX_ALL, null, (void**)&audioClient), "Opening the playback device");
                Check(audioClient->GetMixFormat(&mixFormat), "Reading the playback format");
                format = Wasapi.ReadFormat(mixFormat);

                // Shared mode, as a loopback stream of what the device plays.
                Check(audioClient->Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, AUDCLNT.AUDCLNT_STREAMFLAGS_LOOPBACK, DeviceBufferDuration, 0, mixFormat, null), "Starting loopback capture");
                Check(audioClient->GetService(__uuidof<IAudioCaptureClient>(), (void**)&captureClient), "Starting loopback capture");
                resampler = CreateResampler(format);
                Check(audioClient->Start(), "Starting loopback capture");
                Format = PcmFormat.Describe(format.SampleRate, format.Channels, format.BitsPerSample, format.IsFloat ? "float" : "PCM");
            }
            catch (Exception ex)
            {
                _startError = ex;
                return;
            }
            finally
            {
                _started.Set();
            }

            while (!_stopping)
            {
                ReadPackets(captureClient, resampler, format);
                Thread.Sleep(PollIntervalMs);
            }

            audioClient->Stop();
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                Failure = ex;
            }
        }
        finally
        {
            resampler?.Dispose();
            CoTaskMemFree(mixFormat);
            Com.Release(captureClient);
            Com.Release(audioClient);
            Com.Release(device);
            Com.Release(enumerator);
        }
    }

    private void ReadPackets(IAudioCaptureClient* captureClient, AudioResampler resampler, Wasapi.WaveFormat format)
    {
        while (true)
        {
            uint pending = 0;
            Check(captureClient->GetNextPacketSize(&pending), "Reading the playback device");
            if (pending == 0)
            {
                return;
            }

            byte* data = null;
            uint frames = 0;
            uint flags = 0;
            ulong qpcPosition = 0;
            Check(captureClient->GetBuffer(&data, &frames, &flags, null, &qpcPosition), "Reading the playback device");
            try
            {
                // A packet flagged silent carries no usable data; leaving it out reads back as silence anyway.
                if (frames == 0 || (flags & (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                {
                    continue;
                }

                long duration = (long)frames * MediaClock.TicksPerSecond / format.SampleRate;
                long captureTime = (flags & (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpcPosition == 0
                    ? _clock.Now - duration
                    : (long)qpcPosition - _systemTimeOffset;

                resampler.Process(new ReadOnlySpan<byte>(data, (int)frames * format.BlockAlign), Timeline.WriterFrom(captureTime));
            }
            finally
            {
                captureClient->ReleaseBuffer(frames);
            }
        }
    }
}
