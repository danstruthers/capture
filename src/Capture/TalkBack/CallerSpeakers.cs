using Capture.Audio;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.TalkBack;

/// <summary>A stream to a playback device that takes 48 kHz mono 16-bit sound (<see cref="CallerSpeakers"/>).</summary>
internal interface ICallerRenderStream : IDisposable
{
    /// <summary>Waits until the device can take more sound: how many samples, or 0 if it could not within <paramref name="timeout"/>.</summary>
    int WaitForRoom(TimeSpan timeout);

    /// <summary>Gives the device sound to play: at most as many samples as it last had room for.</summary>
    void Write(ReadOnlySpan<short> samples);
}

/// <summary>
/// Plays callers' sound on this PC's speakers: the callers' sound added together
/// (<see cref="CallerMix"/>), on a thread of its own. The stream to the playback device opens when
/// a caller's sound comes and closes after <see cref="DefaultCloseAfter"/> without any, so that
/// the device is held only while someone talks back. A device that cannot be opened (there is none,
/// or it was unplugged) drops what was waiting, and is tried again for sound that comes after a while.
/// </summary>
internal sealed class CallerSpeakers : IDisposable
{
    /// <summary>How long the stream stays open without any caller's sound.</summary>
    public static readonly TimeSpan DefaultCloseAfter = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RoomTimeout = TimeSpan.FromMilliseconds(200);

    private readonly Func<ICallerRenderStream> _open;
    private readonly TimeSpan _closeAfter;
    private readonly TimeSpan _retryAfter;
    private readonly CallerMix _mix = new();
    private readonly AutoResetEvent _sound = new(false);
    private readonly Thread _thread;
    private volatile bool _disposed;
    private volatile bool _reopen; // the stream open is to close, for the next sound to open another

    /// <param name="open">Opens a stream to the playback device; called on the speakers' thread, which also disposes of it.</param>
    /// <param name="closeAfter">How long the stream stays open without sound: <see cref="DefaultCloseAfter"/> unless given.</param>
    /// <param name="retryAfter">How long after the device could not be opened it is tried again: 10 s unless given.</param>
    public CallerSpeakers(Func<ICallerRenderStream> open, TimeSpan? closeAfter = null, TimeSpan? retryAfter = null)
    {
        _open = open;
        _closeAfter = closeAfter ?? DefaultCloseAfter;
        _retryAfter = retryAfter ?? DefaultRetryAfter;
        _thread = new Thread(Run) { IsBackground = true, Name = "caller-speakers" };
        _thread.Start();
    }

    /// <summary>Plays a caller's sound, after what of theirs is waiting. Does not wait.</summary>
    public void Play(long caller, ReadOnlySpan<short> samples)
    {
        _mix.Add(caller, samples);
        _sound.Set();
    }

    /// <summary>Closes the stream, if one is open, for the next sound to open one again: on another device, say.</summary>
    public void Reopen()
    {
        _reopen = true;
        _sound.Set();
    }

    /// <summary>Drops what of a caller's sound is waiting.</summary>
    public void Silence(long caller) => _mix.Remove(caller);

    /// <summary>Stops playing, and closes the stream.</summary>
    public void Dispose()
    {
        _disposed = true;
        _sound.Set();
        Threads.Stop(_thread, TimeSpan.FromSeconds(2), "callers' sound may still be playing");
    }

    private void Run()
    {
        short[] buffer = new short[PcmFormat.SampleRate]; // a second: more than a device asks for at once
        long failedAt = long.MinValue;
        bool toldFailed = false;
        while (!_disposed)
        {
            _sound.WaitOne();
            if (_disposed)
            {
                return;
            }

            if (_mix.IsEmpty)
            {
                continue;
            }

            if (failedAt != long.MinValue && Environment.TickCount64 - failedAt < _retryAfter.TotalMilliseconds)
            {
                _mix.Clear(); // the device failed a moment ago: not tried again for every packet
                continue;
            }

            _reopen = false; // a move asked for before this opens is made by opening now
            ICallerRenderStream stream;
            try
            {
                stream = _open();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failedAt = Environment.TickCount64;
                _mix.Clear();
                if (!toldFailed)
                {
                    toldFailed = true;
                    Log.Warn($"Talk back: callers' sound cannot be played ({ex.Message}); trying again when more comes.");
                }

                continue;
            }

            failedAt = long.MinValue;
            toldFailed = false;
            Log.Debug("Talk back: playing callers' sound.");
            try
            {
                PlayUntilQuiet(stream, buffer);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The device went away (unplugged, or another became the default): opened again for the next sound.
                Log.Debug($"Talk back: playing callers' sound stopped: {ex.Message}");
                _mix.Clear();
            }
            finally
            {
                stream.Dispose();
                Log.Debug("Talk back: stopped playing callers' sound.");
            }
        }
    }

    /// <summary>Gives the stream the callers' sound, or silence, as it has room, until no caller has been heard for <see cref="_closeAfter"/>.</summary>
    private void PlayUntilQuiet(ICallerRenderStream stream, short[] buffer)
    {
        long heardAt = Environment.TickCount64;
        while (!_disposed && !_reopen && Environment.TickCount64 - heardAt < _closeAfter.TotalMilliseconds)
        {
            int room = Math.Min(stream.WaitForRoom(RoomTimeout), buffer.Length);
            if (room <= 0)
            {
                continue;
            }

            Span<short> samples = buffer.AsSpan(0, room);
            if (_mix.Read(samples) > 0 || !_mix.IsEmpty)
            {
                heardAt = Environment.TickCount64;
            }

            stream.Write(samples);
        }
    }
}

/// <summary>
/// A stream to one of this PC's playback devices (Windows' default unless another is named), through WASAPI in shared mode, which converts
/// the 48 kHz mono 16-bit sound it is given to the device's own format
/// (AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM). The device says when it has room (event driven), about
/// every 10 ms, and holds 100 ms.
/// </summary>
internal sealed unsafe class SpeakerStream : ICallerRenderStream
{
    private const long BufferDuration = 1_000_000; // 100 ms, in 100 ns units

    private readonly bool _comStarted;
    private IMMDeviceEnumerator* _enumerator;
    private IMMDevice* _device;
    private IAudioClient* _client;
    private IAudioRenderClient* _render;
    private HANDLE _event;
    private uint _bufferFrames;

    private SpeakerStream(string? deviceId)
    {
        _comStarted = CoInitializeEx(null, (uint)COINIT.COINIT_MULTITHREADED).SUCCEEDED;
        try
        {
            HResults.Check(Wasapi.CreateDeviceEnumerator(out _enumerator), "open the audio device list");
            IMMDevice* device = null;
            if (deviceId is null)
            {
                HResults.Check(_enumerator->GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, &device), "find the default playback device");
            }
            else
            {
                HResults.Check(Wasapi.GetDevice(_enumerator, deviceId, out device), "find the playback device");
            }

            _device = device;
            IAudioClient* client = null;
            HResults.Check(_device->Activate(__uuidof<IAudioClient>(), (uint)CLSCTX_ALL, null, (void**)&client), "open the playback device");
            _client = client;

            var format = new WAVEFORMATEX
            {
                wFormatTag = WAVE.WAVE_FORMAT_PCM,
                nChannels = PcmFormat.Channels,
                nSamplesPerSec = PcmFormat.SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = PcmFormat.Channels * 2,
                nAvgBytesPerSec = PcmFormat.SampleRate * PcmFormat.Channels * 2,
            };
            uint flags = AUDCLNT.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            HResults.Check(_client->Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, BufferDuration, 0, &format, null), "start playing on the playback device");
            _event = CreateEventW(null, FALSE, FALSE, null);
            HResults.Check(_client->SetEventHandle(_event), "start playing on the playback device");
            uint frames = 0;
            HResults.Check(_client->GetBufferSize(&frames), "start playing on the playback device");
            _bufferFrames = frames;
            IAudioRenderClient* render = null;
            HResults.Check(_client->GetService(__uuidof<IAudioRenderClient>(), (void**)&render), "start playing on the playback device");
            _render = render;
            HResults.Check(_client->Start(), "start playing on the playback device");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Opens a stream to the playback device with this ID, or to Windows' default one if null; throws if it cannot.</summary>
    public static ICallerRenderStream Open(string? deviceId) => new SpeakerStream(deviceId);

    public int WaitForRoom(TimeSpan timeout)
    {
        if (WaitForSingleObject(_event, (uint)timeout.TotalMilliseconds) != WAIT.WAIT_OBJECT_0)
        {
            return 0;
        }

        uint padding = 0;
        HResults.Check(_client->GetCurrentPadding(&padding), "play on the playback device");
        return (int)(_bufferFrames - padding);
    }

    public void Write(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        byte* data = null;
        HResults.Check(_render->GetBuffer((uint)samples.Length, &data), "play on the playback device");
        samples.CopyTo(new Span<short>(data, samples.Length));
        HResults.Check(_render->ReleaseBuffer((uint)samples.Length, 0), "play on the playback device");
    }

    public void Dispose()
    {
        if (_client is not null)
        {
            _client->Stop();
        }

        Com.Release(_render);
        Com.Release(_client);
        Com.Release(_device);
        Com.Release(_enumerator);
        _render = null;
        _client = null;
        _device = null;
        _enumerator = null;
        if (_event != HANDLE.NULL)
        {
            CloseHandle(_event);
            _event = HANDLE.NULL;
        }

        if (_comStarted)
        {
            CoUninitialize();
        }
    }
}
