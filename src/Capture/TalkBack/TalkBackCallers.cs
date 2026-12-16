using Capture.Output;
using Capture.Video;

namespace Capture.TalkBack;

/// <summary>
/// Where callers' sound and pictures go at this PC (<see cref="TalkBackCallers"/>): the speakers,
/// and a window for each caller who sends video. Its calls come from network and decoding threads
/// and must not wait on the windows' thread.
/// </summary>
internal interface ITalkBackOutput
{
    /// <summary>Plays 48 kHz mono sound from a caller, after what of theirs is waiting.</summary>
    void Play(long caller, ReadOnlySpan<short> samples);

    /// <summary>Drops what of a caller's sound is waiting to be played.</summary>
    void Silence(long caller);

    /// <summary>Shows a caller's newest picture in their window, named for them; opens the window if it is not open.</summary>
    void Show(long caller, string name, DecodedPicture picture);

    /// <summary>Closes a caller's window, if it is open.</summary>
    void Close(long caller);
}

/// <summary>A caller who is talking back (<see cref="TalkBackCallers.StateOf"/>), for the indicators and the tray icon's menu.</summary>
/// <param name="Number">Which time of talking back this is: a new number each time a caller starts again after <see cref="TalkBackCallers.QuietAfter"/>, larger than any before, so that each start is announced once.</param>
/// <param name="Sound">Whether their sound comes.</param>
/// <param name="Video">Whether their video comes.</param>
/// <param name="Muted">Whether the person at this PC muted them.</param>
/// <param name="VideoHidden">Whether the person at this PC closed their window.</param>
internal sealed record TalkBackState(long Number, bool Sound, bool Video, bool Muted, bool VideoHidden);

/// <summary>
/// The callers who talk back to the person at this PC: viewer pages that send their microphone and
/// camera (select's "talkBack"), and phones, whose calls are two-way. Each caller has a
/// <see cref="CallerFeed"/>, which decodes what they send; their sound goes to the speakers and
/// their video to a window of their own (<see cref="ITalkBackOutput"/>), and nowhere else: it is
/// never recorded, and never sent to anyone. The person at this PC can mute a caller and close their
/// window (from the tray icon's menu, or the window's own), and the indicators say who is talking
/// back (<see cref="StateOf"/>).
/// <para>
/// A caller is talking back while their sound or video keeps coming; after <see cref="QuietAfter"/>
/// without either they no longer are, and their window closes (<see cref="Tick"/>). Muting lasts as
/// long as the caller is there; a window the person closed stays closed until they ask for it again,
/// or the caller stops talking back and starts again. Thread-safe.
/// </para>
/// </summary>
internal sealed class TalkBackCallers
{
    /// <summary>How long a caller may send nothing before they no longer count as talking back, and their window closes.</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(3);

    /// <summary>An output that plays and shows nothing: what callers send is decoded and dropped.</summary>
    public static readonly ITalkBackOutput Nowhere = new NowhereOutput();

    private readonly ITalkBackOutput _output;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<long, CallerFeed> _feeds = [];
    private long _numbers;

    /// <param name="output">Where callers' sound and pictures go.</param>
    /// <param name="time">The clock "a while" goes by; the system's unless a test gives its own.</param>
    /// <param name="label">What the log says it is about: "Talk back" for callers who talk back, who are announced as they start and are muted; "Phone" for the phone's calls (<see cref="Phone.PhoneLine"/>), which are not.</param>
    public TalkBackCallers(ITalkBackOutput output, TimeProvider? time = null, string label = TalkBackLabel)
    {
        _output = output;
        _time = time ?? TimeProvider.System;
        Label = label;
    }

    /// <summary>Raised, on the thread that noticed, when someone starts or stops talking back, or is muted, or has their window closed or shown again.</summary>
    public event Action? Changed;

    /// <summary>The output callers' sound and pictures go to.</summary>
    internal ITalkBackOutput Output => _output;

    /// <summary>What the log says it is about (see the constructor).</summary>
    internal string Label { get; }

    /// <summary>Whether the log says when a caller starts talking back, or is muted: for callers who talk back, not for the phone's calls.</summary>
    internal bool AnnouncesTalking => Label == TalkBackLabel;

    private const string TalkBackLabel = "Talk back";

    /// <summary>A caller's feed, for as long as they are connected: a viewer or a phone, by its <see cref="Watcher.Id"/>; named by <paramref name="name"/> when shown.</summary>
    public CallerFeed Join(long id, Func<string> name)
    {
        var feed = new CallerFeed(this, id, name);
        lock (_lock)
        {
            _feeds[id] = feed;
        }

        return feed;
    }

    /// <summary>Mutes a caller, dropping what of theirs is waiting to be played, or unmutes them. Does nothing for a caller who is not there.</summary>
    public void Mute(long id, bool muted)
    {
        CallerFeed? feed = Find(id);
        if (feed is null || !feed.SetMuted(muted))
        {
            return;
        }

        if (AnnouncesTalking)
        {
            Log.Info($"Talk back: {feed.Name} {(muted ? "is muted" : "is heard again")}.");
        }

        if (muted)
        {
            _output.Silence(id);
        }

        Changed?.Invoke();
    }

    /// <summary>Closes a caller's window, as the person at this PC asked: it stays closed until <see cref="ShowVideo"/>, or the caller stops talking back and starts again.</summary>
    public void HideVideo(long id)
    {
        CallerFeed? feed = Find(id);
        if (feed is null || !feed.SetHidden(true))
        {
            return;
        }

        Log.Info($"Talk back: the window of {feed.Name} is closed.");
        Changed?.Invoke();
    }

    /// <summary>Shows a caller's window again, from their next picture.</summary>
    public void ShowVideo(long id)
    {
        if (Find(id) is { } feed && feed.SetHidden(false))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>Whether, and how, a caller is talking back now; null if they are not (or are not there).</summary>
    public TalkBackState? StateOf(long id) => Find(id)?.State(Now);

    /// <summary>Closes the windows of callers whose video stopped coming a while ago. Called every second or so.</summary>
    public void Tick()
    {
        CallerFeed[] feeds;
        lock (_lock)
        {
            feeds = [.. _feeds.Values];
        }

        foreach (CallerFeed feed in feeds)
        {
            feed.CloseIfQuiet(Now);
        }
    }

    /// <summary>The time now, in 100 ns units, on the clock given.</summary>
    internal long Now => (long)(_time.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / _time.TimestampFrequency));

    /// <summary>A number for a caller who starts talking back: larger than any before.</summary>
    internal long NextNumber() => Interlocked.Increment(ref _numbers);

    /// <summary>Someone started or stopped talking back.</summary>
    internal void NotifyChanged() => Changed?.Invoke();

    /// <summary>A caller left: forgotten, muting and all.</summary>
    internal void Leave(CallerFeed feed)
    {
        lock (_lock)
        {
            if (_feeds.TryGetValue(feed.Id, out CallerFeed? known) && ReferenceEquals(known, feed))
            {
                _feeds.Remove(feed.Id);
            }
        }
    }

    private CallerFeed? Find(long id)
    {
        lock (_lock)
        {
            return _feeds.GetValueOrDefault(id);
        }
    }

    private sealed class NowhereOutput : ITalkBackOutput
    {
        public void Play(long caller, ReadOnlySpan<short> samples)
        {
        }

        public void Silence(long caller)
        {
        }

        public void Show(long caller, string name, DecodedPicture picture)
        {
        }

        public void Close(long caller)
        {
        }
    }
}
