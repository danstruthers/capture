using System.Collections.Concurrent;
using Capture.Output;
using Capture.Video;
using SIPSorceryMedia.Abstractions;

namespace Capture.TalkBack;

/// <summary>
/// What one caller sends back (<see cref="TalkBackCallers"/>): their sound, decoded as it comes
/// (<see cref="CallerAudioDecoder"/>) and played unless they are muted; and their video, decoded on
/// a thread of its own (<see cref="Vp8Decoder"/>, <see cref="H264Decoder"/>) and shown in their
/// window unless the person at this PC closed it. A frame that cannot be decoded asks the caller
/// for a key frame (<see cref="KeyFrameWanted"/>), at most twice a second.
/// <para>
/// The sound and the video come on the network's threads, a packet or a frame at a time; a caller
/// whose video comes faster than it can be decoded loses frames, and waits for a key frame.
/// </para>
/// </summary>
internal sealed class CallerFeed : IDisposable
{
    /// <summary>The most frames that wait to be decoded: about a second's worth.</summary>
    private const int MaxWaitingFrames = 30;

    /// <summary>The shortest time between two requests for a key frame.</summary>
    private static readonly long KeyFrameRequestInterval = TimeSpan.FromMilliseconds(500).Ticks;

    private static readonly long Quiet = TalkBackCallers.QuietAfter.Ticks;

    private readonly TalkBackCallers _callers;
    private readonly Func<string> _name;
    private readonly object _lock = new();
    private readonly object _audioLock = new();
    private readonly CallerAudioDecoder _audio = new();
    private BlockingCollection<VideoFrame>? _frames; // made with the decoding thread, at the first frame
    private Thread? _videoThread;
    private long _lastAudio = long.MinValue;
    private long _lastVideo = long.MinValue;
    private long _number;
    private long _keyFrameAskedAt = long.MinValue;
    private bool _muted;
    private bool _hidden;
    private bool _windowOpen;
    private bool _stopped; // talking back ended: the next frame to decode starts again from a key frame
    private bool _disposed;
    private bool _toldVideoFailed;

    internal CallerFeed(TalkBackCallers callers, long id, Func<string> name)
    {
        _callers = callers;
        Id = id;
        _name = name;
    }

    /// <summary>Raised, on the decoding thread, when a frame could not be decoded: the caller should send a key frame.</summary>
    public event Action? KeyFrameWanted;

    /// <summary>The caller's <see cref="Watcher.Id"/>.</summary>
    public long Id { get; }

    /// <summary>The caller's name now, as they are shown.</summary>
    public string Name => _name();

    /// <summary>A packet of the caller's sound, in a codec of <see cref="WebRtcAudioCodec"/>. Called on a network thread.</summary>
    public void Audio(WebRtcAudioCodec codec, ReadOnlySpan<byte> payload)
    {
        short[]? samples;
        lock (_audioLock)
        {
            samples = _audio.Decode(codec, payload);
        }

        if (samples is null || !Arrived(ref _lastAudio, out bool muted))
        {
            return;
        }

        if (!muted)
        {
            _callers.Output.Play(Id, samples);
        }
    }

    /// <summary>A frame of the caller's video, put together from its packets: VP8, or H.264 in Annex B. Called on a network thread.</summary>
    public void Video(VideoCodecsEnum codec, byte[] frame)
    {
        if (codec is not (VideoCodecsEnum.VP8 or VideoCodecsEnum.H264) || frame.Length == 0 || !Arrived(ref _lastVideo, out _))
        {
            return;
        }

        BlockingCollection<VideoFrame> frames;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_frames is null)
            {
                _frames = new BlockingCollection<VideoFrame>(MaxWaitingFrames);
                _videoThread = new Thread(() => DecodeVideo(_frames)) { IsBackground = true, Name = $"talk-back-video-{Id}" };
                _videoThread.Start();
            }

            frames = _frames;
        }

        if (!frames.TryAdd(new VideoFrame(codec, frame)))
        {
            // Too far behind: what is waiting is of no use without the frame dropped, so start again from a key frame.
            while (frames.TryTake(out _))
            {
            }

            frames.TryAdd(VideoFrame.Restart);
            AskForKeyFrame();
        }
    }

    /// <summary>
    /// The caller stopped talking back (a viewer page that turned it off): their window closes, what
    /// of their sound is waiting is dropped, and they no longer count as talking back.
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            _lastAudio = _lastVideo = long.MinValue;
            _windowOpen = false;
            _hidden = false;
            _stopped = true;
            _callers.Output.Close(Id); // under the lock, so that no picture decoded before can open it again after
        }

        _callers.Output.Silence(Id);
        _callers.NotifyChanged();
    }

    /// <summary>The caller left: as <see cref="Stop"/>, and they are forgotten.</summary>
    public void Dispose()
    {
        Thread? thread;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _frames?.CompleteAdding();
            thread = _videoThread;
        }

        _callers.Leave(this);
        Stop();
        if (thread is not null && thread != Thread.CurrentThread)
        {
            Threads.Stop(thread, TimeSpan.FromSeconds(2), "a caller's video may still be decoding");
        }

        _frames?.Dispose();
        lock (_audioLock)
        {
            _audio.Dispose();
        }
    }

    /// <summary>Whether they are talking back now, and how.</summary>
    internal TalkBackState? State(long now)
    {
        lock (_lock)
        {
            bool sound = _lastAudio != long.MinValue && now - _lastAudio < Quiet;
            bool video = _lastVideo != long.MinValue && now - _lastVideo < Quiet;
            return sound || video ? new TalkBackState(_number, sound, video, _muted, _hidden) : null;
        }
    }

    /// <summary>Mutes or unmutes; false if it was so already.</summary>
    internal bool SetMuted(bool muted)
    {
        lock (_lock)
        {
            bool changed = _muted != muted;
            _muted = muted;
            return changed;
        }
    }

    /// <summary>Closes the window, as the person asked, or lets it open again; false if it was so already.</summary>
    internal bool SetHidden(bool hidden)
    {
        lock (_lock)
        {
            bool changed = _hidden != hidden;
            _hidden = hidden;
            _windowOpen &= !hidden;
            if (changed && hidden)
            {
                _callers.Output.Close(Id); // under the lock: see Stop
            }

            return changed;
        }
    }

    /// <summary>Closes the window if no video came for a while; true if it was open.</summary>
    internal bool CloseIfQuiet(long now)
    {
        lock (_lock)
        {
            if (!_windowOpen || (_lastVideo != long.MinValue && now - _lastVideo < Quiet))
            {
                return false;
            }

            _windowOpen = false;
            _callers.Output.Close(Id); // under the lock: see Stop
            return true;
        }
    }

    /// <summary>Notes that sound or video came; false once the caller has left. A caller who was quiet starts talking back with a new number.</summary>
    private bool Arrived(ref long last, out bool muted)
    {
        bool started;
        lock (_lock)
        {
            muted = _muted;
            if (_disposed)
            {
                return false;
            }

            long now = _callers.Now;
            long latest = Math.Max(_lastAudio, _lastVideo);
            started = latest == long.MinValue || now - latest >= Quiet;
            if (started)
            {
                _number = _callers.NextNumber();
            }

            last = now;
        }

        if (started)
        {
            if (_callers.AnnouncesTalking)
            {
                Log.Info($"Talk back: {Name} is talking back.");
            }

            _callers.NotifyChanged();
        }

        return true;
    }

    private void AskForKeyFrame()
    {
        lock (_lock)
        {
            long now = _callers.Now;
            if (_keyFrameAskedAt != long.MinValue && now - _keyFrameAskedAt < KeyFrameRequestInterval)
            {
                return;
            }

            _keyFrameAskedAt = now;
        }

        KeyFrameWanted?.Invoke();
    }

    /// <summary>The decoding thread: decodes each frame in turn, and shows the picture unless the window is closed.</summary>
    private void DecodeVideo(BlockingCollection<VideoFrame> frames)
    {
        VideoCodecsEnum codec = VideoCodecsEnum.Unknown;
        Vp8Decoder? vp8 = null;
        H264Decoder? h264 = null;
        try
        {
            foreach (VideoFrame frame in frames.GetConsumingEnumerable())
            {
                bool restart;
                lock (_lock)
                {
                    restart = _stopped || ReferenceEquals(frame, VideoFrame.Restart);
                    _stopped = false;
                }

                if (restart || frame.Codec != codec)
                {
                    vp8?.Dispose();
                    h264?.Dispose();
                    (vp8, h264) = (null, null);
                    codec = frame.Codec;
                }

                if (ReferenceEquals(frame, VideoFrame.Restart))
                {
                    continue;
                }

                DecodedPicture? picture;
                try
                {
                    picture = codec == VideoCodecsEnum.VP8
                        ? (vp8 ??= new Vp8Decoder()).Decode(frame.Data)
                        : (h264 ??= new H264Decoder()).Decode(frame.Data);
                }
                catch (InvalidDataException ex)
                {
                    Log.Debug($"{_callers.Label}: a frame of {Name}'s video could not be decoded ({ex.Message}); asking for a key frame.");
                    AskForKeyFrame();
                    continue;
                }
                catch (InvalidOperationException ex)
                {
                    // No decoder for it on this PC: their video cannot be shown at all.
                    if (!_toldVideoFailed)
                    {
                        _toldVideoFailed = true;
                        Log.Warn($"{_callers.Label}: the video of {Name} cannot be shown ({codec} cannot be decoded here: {ex.Message}).");
                    }

                    continue;
                }

                if (picture is not null)
                {
                    ShowIfShowing(picture);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"{_callers.Label}: decoding the video of {Name} stopped: {ex.Message}", ex);
        }
        finally
        {
            vp8?.Dispose();
            h264?.Dispose();
        }
    }

    /// <summary>
    /// Shows a picture, unless the window is closed or the caller has stopped or gone; notes that
    /// the window is open. Under the lock that closing it takes, so that the output is told to show
    /// and to close in the order they happened (it only queues them: see <see cref="ITalkBackOutput"/>).
    /// </summary>
    private void ShowIfShowing(DecodedPicture picture)
    {
        string name = Name;
        lock (_lock)
        {
            if (_hidden || _disposed || _lastVideo == long.MinValue)
            {
                return;
            }

            _windowOpen = true;
            _callers.Output.Show(Id, name, picture);
        }
    }

    private sealed record VideoFrame(VideoCodecsEnum Codec, byte[] Data)
    {
        /// <summary>Not a frame: start again with a new decoder.</summary>
        public static readonly VideoFrame Restart = new(VideoCodecsEnum.Unknown, []);
    }
}
