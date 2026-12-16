namespace Capture.Video;

/// <summary>
/// Tells when a VP8 encoder's threads are starved of the processor, so that it would do better on
/// one. libvpx splits a picture into rows among its threads, and each waits for the row above, by
/// yielding (Sleep(0)) until it is done: on a PC kept busy by other programs, one of them that is
/// not running holds up the rest, and a 1080p picture that takes 10 ms takes 150 to 450 (measured,
/// with 24 busy processes on 8 processors: 2 to 7 frames a second on two threads, 25 to 30 on one,
/// at the bit rate asked for rather than up to twice it). It is seen in the encoder taking much
/// longer than the thread that calls it spends on the processor, and longer than a frame lasts.
/// <para>
/// It looks at <see cref="Window"/> of encoding at a time (or 60 frames, whichever comes first),
/// and says so after <see cref="WindowsInARow"/> windows in a row in which encoding took longer
/// than the frames last and more than <see cref="Ratio"/> times the caller's processor time. A
/// quiet PC never comes near that: the caller's time is most of the encoding's.
/// </para>
/// <para>Not thread-safe: the encoding thread's.</para>
/// </summary>
internal sealed class Vp8ThreadWatch
{
    /// <summary>How much encoding it looks at at a time.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    /// <summary>How many starved windows in a row it takes: one could be a moment's hold-up.</summary>
    public const int WindowsInARow = 2;

    /// <summary>How many times the caller's processor time the encoding has to take.</summary>
    public const int Ratio = 3;

    private const int MaxFrames = 60;

    private TimeSpan _wall;
    private TimeSpan _cpu;
    private int _frames;
    private int _starved;

    /// <summary>
    /// Counts a frame: how long encoding it took, how much processor time the calling thread spent
    /// on it, and how long a frame lasts. True when the threads are starved, from then on until
    /// <see cref="Reset"/>.
    /// </summary>
    public bool Add(TimeSpan wall, TimeSpan cpu, TimeSpan frameDuration)
    {
        if (_starved >= WindowsInARow)
        {
            return true;
        }

        _wall += wall;
        _cpu += cpu;
        _frames++;
        if (_wall < Window && _frames < MaxFrames)
        {
            return false;
        }

        bool starved = _wall / _frames > frameDuration && _wall > _cpu * Ratio;
        _starved = starved ? _starved + 1 : 0;
        (_wall, _cpu, _frames) = (TimeSpan.Zero, TimeSpan.Zero, 0);
        return _starved >= WindowsInARow;
    }

    /// <summary>Starts again, for a new encoder.</summary>
    public void Reset() => (_wall, _cpu, _frames, _starved) = (TimeSpan.Zero, TimeSpan.Zero, 0, 0);
}
