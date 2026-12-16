using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// Records what a playback device is playing ("desktop audio", for the default one), taken with a
/// WASAPI loopback stream and resampled to 48 kHz mono 16-bit PCM.
/// <para>
/// A device marked <see cref="AudioDeviceInfo.WithoutOwnSound"/> (the default playback device's
/// entry, when no playback device is named) is recorded instead through Windows' process loopback
/// (<see cref="ProcessLoopback"/>): what Windows plays, but this program's own sound, which is the
/// sound of callers who talk back. That stream belongs to no device: Windows gives it in the format
/// asked for (48 kHz stereo 16-bit), and says when it has sound (an event) rather than being polled.
/// It needs Windows 10 21H1 or later; before that, opening it throws, and the device is recorded
/// whole instead (see <see cref="AudioDevices"/>).
/// </para>
/// <para>
/// A loopback stream delivers nothing while nothing is playing. That is fine here: every packet is
/// placed on the timeline by its own timestamp, and the stretches in between read as silence.
/// </para>
/// </summary>
internal sealed unsafe class LoopbackSource : CapturingAudioSource
{
    /// <summary>How far behind real time a playback device is mixed, in 100 ns units: its stream is polled every 10 ms.</summary>
    public static readonly long MixLatency = TimeSpan.FromMilliseconds(60).Ticks;

    private const long DeviceBufferDuration = 2_000_000; // 200 ms, in 100 ns units
    private const int PollIntervalMs = 10;
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(10);

    private readonly string _deviceId;
    private readonly bool _withoutOwnSound;
    private readonly MediaClock _clock;
    private IMMDeviceEnumerator* _enumerator;
    private IMMDevice* _device;
    private IAudioClient* _audioClient;
    private IAudioCaptureClient* _captureClient;
    private WAVEFORMATEX* _mixFormat;
    private HANDLE _soundReady; // process loopback only: set when there is sound to read
    private Wasapi.WaveFormat _format;
    private AudioResampler? _resampler;

    /// <summary>Opens the device; blocks until it is open (see <see cref="CapturingAudioSource"/>).</summary>
    public LoopbackSource(AudioDeviceInfo device, MediaClock clock)
        : base(device, clock, MixLatency, "loopback-capture")
    {
        _deviceId = device.Id;
        _withoutOwnSound = device.WithoutOwnSound;
        _clock = clock;
        Start();
    }

    /// <inheritdoc/>
    public override bool LeavesOutOwnSound => _withoutOwnSound;

    protected override string Open()
    {
        if (_withoutOwnSound)
        {
            return OpenWithoutOwnSound();
        }

        HResults.Check(Wasapi.CreateDeviceEnumerator(out _enumerator), "open the audio device list");
        HResults.Check(Wasapi.GetDevice(_enumerator, _deviceId, out _device), "find the playback device");
        IAudioClient* audioClient = null;
        HResults.Check(_device->Activate(__uuidof<IAudioClient>(), (uint)CLSCTX_ALL, null, (void**)&audioClient), "open the playback device");
        _audioClient = audioClient;
        WAVEFORMATEX* mixFormat = null;
        HResults.Check(_audioClient->GetMixFormat(&mixFormat), "read the playback format");
        _mixFormat = mixFormat;
        _format = Wasapi.ReadFormat(_mixFormat);

        // Shared mode, as a loopback stream of what the device plays.
        HResults.Check(_audioClient->Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, AUDCLNT.AUDCLNT_STREAMFLAGS_LOOPBACK, DeviceBufferDuration, 0, _mixFormat, null), "start loopback capture");
        StartCapture();
        return PcmFormat.Describe(_format.SampleRate, _format.Channels, _format.BitsPerSample, _format.IsFloat ? "float" : "PCM");
    }

    /// <summary>Opens Windows' process loopback of all but this process's sound, in a format of its choosing.</summary>
    private string OpenWithoutOwnSound()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19043))
        {
            throw new NotSupportedException("Windows 10 21H1 or later is needed to record what Windows plays without this program's own sound");
        }

        _audioClient = ProcessLoopback.Activate(ProcessLoopback.Excluding((uint)Environment.ProcessId), ActivationTimeout);
        _mixFormat = (WAVEFORMATEX*)CoTaskMemAlloc((nuint)sizeof(WAVEFORMATEX));
        *_mixFormat = new WAVEFORMATEX
        {
            wFormatTag = WAVE.WAVE_FORMAT_PCM,
            nChannels = 2,
            nSamplesPerSec = PcmFormat.SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2 * sizeof(short),
            nAvgBytesPerSec = PcmFormat.SampleRate * 2 * sizeof(short),
        };
        _format = Wasapi.ReadFormat(_mixFormat);

        _soundReady = CreateEventW(null, FALSE, FALSE, null);
        HResults.Check(_audioClient->Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, AUDCLNT.AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, DeviceBufferDuration, 0, _mixFormat, null), "start recording what Windows plays");
        HResults.Check(_audioClient->SetEventHandle(_soundReady), "start recording what Windows plays");
        StartCapture();
        return $"{PcmFormat.Describe(_format.SampleRate, _format.Channels, _format.BitsPerSample, "PCM")}, without this program's own sound";
    }

    /// <summary>The capture client, the resampler from the stream's format, and the stream started.</summary>
    private void StartCapture()
    {
        IAudioCaptureClient* captureClient = null;
        HResults.Check(_audioClient->GetService(__uuidof<IAudioCaptureClient>(), (void**)&captureClient), "start loopback capture");
        _captureClient = captureClient;
        _resampler = CreateResampler(_mixFormat);
        HResults.Check(_audioClient->Start(), "start loopback capture");
    }

    protected override void Read()
    {
        ReadPackets();
        if (_soundReady != HANDLE.NULL)
        {
            WaitForSingleObject(_soundReady, PollIntervalMs);
        }
        else
        {
            Thread.Sleep(PollIntervalMs);
        }
    }

    protected override void Close()
    {
        if (_audioClient is not null)
        {
            _audioClient->Stop();
        }

        _resampler?.Dispose();
        CoTaskMemFree(_mixFormat);
        Com.Release(_captureClient);
        Com.Release(_audioClient);
        Com.Release(_device);
        Com.Release(_enumerator);
        if (_soundReady != HANDLE.NULL)
        {
            CloseHandle(_soundReady);
        }
    }

    /// <summary>A resampler from the device's mix format, as Windows describes it (speaker layout included, so that surround folds down to mono sensibly), to <see cref="PcmFormat"/>.</summary>
    private static AudioResampler CreateResampler(WAVEFORMATEX* mixFormat)
    {
        IMFMediaType* inputType = Mf.CreateMediaType();
        IMFMediaType* outputType = null;
        try
        {
            Mf.Check(MFInitMediaTypeFromWaveFormatEx(inputType, mixFormat, (uint)sizeof(WAVEFORMATEX) + mixFormat->cbSize), "Describe the playback format");
            outputType = Mf.CreatePcmType(PcmFormat.SampleRate, PcmFormat.Channels);
            return new AudioResampler(inputType, outputType);
        }
        finally
        {
            Com.Release(inputType);
            Com.Release(outputType);
        }
    }

    private void ReadPackets()
    {
        while (true)
        {
            uint pending = 0;
            HResults.Check(_captureClient->GetNextPacketSize(&pending), "read the playback device");
            if (pending == 0)
            {
                return;
            }

            byte* data = null;
            uint frames = 0;
            uint flags = 0;
            ulong qpcPosition = 0;
            HResults.Check(_captureClient->GetBuffer(&data, &frames, &flags, null, &qpcPosition), "read the playback device");
            try
            {
                // A packet flagged silent carries no usable data; leaving it out reads back as silence anyway.
                if (frames == 0 || (flags & (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                {
                    continue;
                }

                long duration = (long)frames * MediaClock.TicksPerSecond / _format.SampleRate;
                long captureTime = (flags & (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpcPosition == 0
                    ? _clock.Now - duration
                    : ToSessionTime((long)qpcPosition);

                _resampler!.Process(new ReadOnlySpan<byte>(data, (int)frames * _format.BlockAlign), Timeline.WriterFrom(captureTime));
            }
            finally
            {
                _captureClient->ReleaseBuffer(frames);
            }
        }
    }
}
