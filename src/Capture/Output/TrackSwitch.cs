namespace Capture.Output;

/// <summary>What a viewer's track does with a frame offered to it (<see cref="TrackSwitch.Offer"/>).</summary>
internal enum TrackFrame
{
    /// <summary>Sent: a frame of the encoding the track carries.</summary>
    Send,

    /// <summary>Sent, and from here on the track carries the other encoding: the frame is a key frame of it.</summary>
    Switch,

    /// <summary>Not sent.</summary>
    Skip,

    /// <summary>Not sent; the track waits for a key frame of the encoding it carries, which should be asked for.</summary>
    SkipAskCurrent,

    /// <summary>Not sent; the track waits for a key frame of the other encoding to switch to it, which should be asked for.</summary>
    SkipAskOther,
}

/// <summary>
/// Which of a stream's two encodings one viewer's track carries: the full one (the recording's
/// encoder) or the reduced one (a live encoder for slow networks), and when it goes from one to the
/// other. The track keeps its payload type and SSRC throughout; it switches only at a key frame of
/// the encoding it goes to (which carries that encoding's SPS and PPS), so the browser's decoder
/// starts afresh there, at whatever size, and never gets a frame of one encoding that refers to a
/// picture of the other.
/// <list type="bullet">
/// <item>Congestion control says which encoding the track should carry (<see cref="WantsReduced"/>);
/// it switches at the next key frame of that one.</item>
/// <item>When it carries the reduced encoding and the live encoder no longer runs (it stopped, or
/// failed), it goes back to the full one at its next key frame, whatever is wanted; so it does too
/// when the encoding it carries has not come for <see cref="StaleAfter"/> while the other comes
/// (an encoder that hangs). A live encoder that only pauses (a new one being set up for another bit
/// rate) does not make it switch.</item>
/// <item>A track that has to start decoding afresh (at the start, after a pause, after a frame was
/// dropped) waits for a key frame (<see cref="WaitingForKeyFrame"/>): of the encoding it carries, or
/// of the one wanted, whichever comes first.</item>
/// </list>
/// <para>Pure: the time is passed in (100-ns ticks). Not thread-safe: the caller locks.</para>
/// </summary>
internal sealed class TrackSwitch
{
    /// <summary>How long the encoding a track carries may stay away, while the other comes, before the track goes over to the other.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    private long? _lastCarriedAt; // when a frame of the encoding it carries last came; null before one has

    /// <summary>Whether the track carries the reduced encoding now.</summary>
    public bool Reduced { get; private set; }

    /// <summary>Whether congestion control wants the track to carry the reduced encoding.</summary>
    public bool WantsReduced { get; set; }

    /// <summary>Whether nothing goes out until a key frame: at the start, after a pause and after a dropped frame.</summary>
    public bool WaitingForKeyFrame { get; set; } = true;

    /// <summary>Decides what becomes of a frame of the full (<paramref name="reduced"/> false) or reduced encoding.</summary>
    /// <param name="liveRunning">Whether the stream's live encoder, which makes the reduced encoding, runs now.</param>
    public TrackFrame Offer(long now, bool reduced, bool keyFrame, bool liveRunning = true)
    {
        if (reduced == Reduced)
        {
            _lastCarriedAt = now;
            if (WaitingForKeyFrame)
            {
                if (!keyFrame)
                {
                    return TrackFrame.SkipAskCurrent;
                }

                WaitingForKeyFrame = false;
            }

            // Also when the other is wanted: this is all there is until its key frame comes.
            return TrackFrame.Send;
        }

        // A frame of the other encoding: the track goes over to it at a key frame, when it is wanted
        // or the one carried has stopped coming.
        bool stale = (Reduced && !liveRunning) || (_lastCarriedAt is { } carried && now - carried > StaleAfter.Ticks);
        if (reduced != WantsReduced && !stale)
        {
            return TrackFrame.Skip;
        }

        if (!keyFrame)
        {
            return TrackFrame.SkipAskOther;
        }

        Reduced = reduced;
        WaitingForKeyFrame = false;
        _lastCarriedAt = now;
        return TrackFrame.Switch;
    }
}
