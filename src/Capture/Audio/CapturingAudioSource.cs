using static TerraFX.Interop.Windows.Windows;

namespace Capture.Audio;

/// <summary>
/// A device recorded on a thread of its own: <see cref="LoopbackSource"/> and
/// <see cref="RecordingDeviceSource"/>. The device is opened, read and closed on that thread (a
/// multithreaded-apartment one, as Core Audio and Media Foundation want). The constructor returns
/// once it is open, or throws why it could not be; then it is read until it is disposed or fails
/// (<see cref="Failure"/>).
/// <para>
/// The constructor waits for the device however long it takes to open (a monitor's speakers have
/// been seen to need nearly five seconds to wake up): how long to wait is
/// <see cref="AudioDeviceSupervisor"/>'s to decide, and it opens devices on threads of their own.
/// </para>
/// </summary>
internal abstract class CapturingAudioSource : IAudioSource
{
    // How long Dispose waits for a read to return by itself, and then, once it is unblocked, for the thread to end.
    private static readonly TimeSpan ReadEndTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnblockedTimeout = TimeSpan.FromSeconds(2);

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new(false);
    private readonly object _closeLock = new(); // Unblock and Close are not run at once
    private readonly long _systemTimeOffset;
    private Exception? _startError;
    private volatile bool _stopping;
    private bool _closed;
    private bool _disposed;

    /// <param name="latency">See <see cref="Latency"/>.</param>
    /// <param name="threadName">The name of its thread, for debugging: "loopback-capture".</param>
    protected CapturingAudioSource(AudioDeviceInfo device, MediaClock clock, long latency, string threadName)
    {
        Name = device.Name;
        Kind = device.Kind;
        Latency = latency;

        // Device timestamps are on the Media Foundation system clock (the performance counter); this moves them to the session clock.
        _systemTimeOffset = MFGetSystemTime() - clock.Now;
        _thread = new Thread(Run) { IsBackground = true, Name = threadName };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public AudioDeviceKind Kind { get; }

    /// <inheritdoc/>
    public string Format { get; private set; } = string.Empty;

    /// <inheritdoc/>
    public long Latency { get; }

    /// <inheritdoc/>
    public AudioTimeline Timeline { get; } = new();

    /// <inheritdoc/>
    public Exception? Failure { get; private set; }

    /// <inheritdoc/>
    public virtual bool LeavesOutOwnSound => false;

    /// <summary>Whether the source is being disposed: a read should return.</summary>
    protected bool Stopping => _stopping;

    /// <summary>
    /// Stops reading and closes the device. A read that does not return within a second is unblocked
    /// (<see cref="Unblock"/>); a device that hangs even so keeps what it is using rather than have
    /// it released under it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        bool stopped = _thread.Join(ReadEndTimeout);
        if (!stopped)
        {
            lock (_closeLock)
            {
                if (!_closed)
                {
                    Unblock();
                }
            }

            stopped = Threads.Stop(_thread, UnblockedTimeout, $"leaving {Name} to Windows");
        }

        if (stopped)
        {
            _started.Dispose();
        }
    }

    /// <summary>Opens the device on its own thread, and returns once it is open; throws why it could not be. The derived class calls this last in its constructor.</summary>
    protected void Start()
    {
        _thread.Start();
        _started.Wait();
        if (_startError is not null)
        {
            _thread.Join();
            throw new InvalidOperationException(_startError.Message, _startError);
        }
    }

    /// <summary>A device timestamp (Media Foundation system time, 100 ns units) on the session clock.</summary>
    protected long ToSessionTime(long systemTime) => systemTime - _systemTimeOffset;

    /// <summary>Opens the device, on its thread; returns what it delivers, for <see cref="Format"/>.</summary>
    protected abstract string Open();

    /// <summary>Reads what the device has delivered onto the <see cref="Timeline"/>, waiting a little for it if need be; throws if the device stopped.</summary>
    protected abstract void Read();

    /// <summary>Closes the device and lets go of everything <see cref="Open"/> made, as far as it got. On the source's thread, as it ends.</summary>
    protected abstract void Close();

    /// <summary>From another thread: makes a <see cref="Read"/> that is blocked in the device return. Never while <see cref="Close"/> runs.</summary>
    protected virtual void Unblock()
    {
    }

    private void Run()
    {
        try
        {
            try
            {
                Format = Open();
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
                Read();
            }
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
            lock (_closeLock)
            {
                _closed = true;
                Close();
            }
        }
    }
}
