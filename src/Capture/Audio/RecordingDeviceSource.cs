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
internal sealed unsafe class RecordingDeviceSource : CapturingAudioSource
{
    /// <summary>How far behind real time a recording device is mixed, in 100 ns units: it delivers ~50 ms buffers shortly after they end.</summary>
    public static readonly long MixLatency = TimeSpan.FromMilliseconds(120).Ticks;

    private const uint AudioStream = unchecked((uint)MF_SOURCE_READER_FIRST_AUDIO_STREAM);

    private readonly AudioDeviceInfo _device;
    private IMFMediaSource* _source;
    private IMFSourceReader* _reader;
    private AudioResampler? _resampler;

    /// <summary>Opens the device; blocks until it is open (see <see cref="CapturingAudioSource"/>).</summary>
    public RecordingDeviceSource(AudioDeviceInfo device, MediaClock clock)
        : base(device, clock, MixLatency, "recording-device-capture")
    {
        _device = device;
        Start();
    }

    protected override string Open()
    {
        _source = OpenDevice(_device);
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
            _resampler = new AudioResampler(deviceType, outputType);
            return Describe(deviceType);
        }
        finally
        {
            Com.Release(deviceType);
            Com.Release(outputType);
        }
    }

    /// <summary>Reads one buffer: the device delivers about every 50 ms.</summary>
    protected override void Read()
    {
        uint flags = 0;
        long time = 0;
        IMFSample* sample = null;
        HRESULT hr = _reader->ReadSample(AudioStream, 0, null, &flags, &time, &sample);
        try
        {
            if (Stopping)
            {
                return;
            }

            Mf.Check(hr, "Read audio");
            if ((flags & (uint)(MF_SOURCE_READERF_ERROR | MF_SOURCE_READERF_ENDOFSTREAM)) != 0)
            {
                throw new InvalidOperationException("The recording device stopped delivering data.");
            }

            if ((flags & (uint)(MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED | MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)) != 0)
            {
                throw new InvalidOperationException("The recording device changed its format.");
            }

            if (sample is not null)
            {
                _resampler!.Process(sample, Timeline.WriterFrom(ToSessionTime(time)));
            }
        }
        finally
        {
            Com.Release(sample);
        }
    }

    protected override void Close()
    {
        _resampler?.Dispose();
        Com.Release(_reader);
        if (_source is not null)
        {
            _source->Shutdown(); // lets go of the device
            Com.Release(_source);
        }
    }

    /// <summary>Shuts the device's source down: a read blocked waiting for a device that stopped delivering returns.</summary>
    protected override void Unblock() => _source->Shutdown();

    /// <summary>A Media Foundation source for a recording device.</summary>
    private static IMFMediaSource* OpenDevice(AudioDeviceInfo device)
    {
        IMFAttributes* attributes = Mf.CreateAttributes(2);
        try
        {
            Mf.Check(
                Mf.SetGuid(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_AUDCAP_GUID),
                "Set device source type");
            Mf.Check(
                Mf.SetString(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_AUDCAP_ENDPOINT_ID, device.Id),
                "Select audio device");
            IMFMediaSource* source = null;
            Mf.Check(MFCreateDeviceSource(attributes, &source), $"Open audio device ({device.Name})");
            return source;
        }
        finally
        {
            Com.Release(attributes);
        }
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
}
