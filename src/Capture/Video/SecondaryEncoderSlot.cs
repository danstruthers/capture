namespace Capture.Video;

/// <summary>
/// One kind of secondary encoder of a stream (<see cref="SecondaryEncoder"/>): the one running, if
/// any, started and retuned as targets come, and whether one has failed, after which the stream gets
/// no other. <see cref="Running"/> is read from any thread (the pipeline's H.264 thread feeds it);
/// the rest is called under the pipeline's lock.
/// </summary>
/// <param name="create">Makes one, at the bit rate given; not started.</param>
internal sealed class SecondaryEncoderSlot<T>(Func<int, T> create)
    where T : SecondaryEncoder
{
    private volatile T? _running;
    private bool _failed;

    /// <summary>The one running now, or one that has just finished; null if none.</summary>
    public T? Running => _running;

    /// <summary>Whether one has failed: the stream gets no other.</summary>
    public bool Failed => _failed || _running is { Failed: true };

    /// <summary>
    /// Passes on the target: a bit rate, which starts one if none runs (and <paramref name="mayStart"/>,
    /// and none has failed), or null when none is wanted, after which the one running stops by itself
    /// (<see cref="SecondaryEncoder.StopDelay"/>). One that has finished is let go first. True if it
    /// started one.
    /// </summary>
    public bool SetTarget(int? bitrateBps, bool mayStart)
    {
        T? running = _running;
        if (running is { Finished: true })
        {
            _failed |= running.Failed;
            _running = null;
            running.Dispose();
            running = null;
        }

        if (bitrateBps is not { } bitrate)
        {
            running?.SetTarget(null);
            return false;
        }

        bool started = false;
        if (running is null)
        {
            if (_failed || !mayStart)
            {
                return false;
            }

            running = create(bitrate);
            running.Start();
            _running = running;
            started = true;
        }

        running.SetTarget(bitrate);
        return started;
    }

    /// <summary>Takes the one running out of the slot, for the caller to dispose; null if none.</summary>
    public T? Take()
    {
        T? running = _running;
        _running = null;
        return running;
    }
}
