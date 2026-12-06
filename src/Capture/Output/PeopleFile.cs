namespace Capture.Output;

/// <summary>
/// The people file (--people) and the list it holds now (<see cref="Current"/>), read again when
/// it changes: editing the file is how someone is added, has their role changed or is revoked.
/// A FileSystemWatcher says when it may have changed, and its time and size are looked at besides
/// every <see cref="CheckInterval"/>, since a watcher misses changes to a file on a network share;
/// a burst of changes is read once, after <see cref="SettleTime"/>. A change that reads as a valid
/// list takes the place of the old one and raises <see cref="Changed"/> (the server then lets go
/// of whoever lost their place, <see cref="StreamServer"/>); one that does not is warned about,
/// once, and the old list stays in force.
/// <para>Threads: the checks run on timer threads, one at a time; <see cref="Current"/> may be read on any.</para>
/// </summary>
internal sealed class PeopleFile : IDisposable
{
    /// <summary>How often the file's time and size are looked at, whatever the watcher says.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long the file has to be left alone after the watcher sees a change before it is read: an editor may write it in several steps.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(500);

    private readonly object _checkLock = new();
    private volatile PeopleList _current;
    private Stamp _read;    // the file as it was when last read (under _checkLock)
    private Stamp? _warned; // the file as it was when a warning about it was last given (under _checkLock)
    private FileSystemWatcher? _watcher;
    private Timer? _settle;
    private Timer? _poll;
    private volatile bool _disposed;

    /// <param name="initial">The list the file holds, as read from it.</param>
    /// <param name="read">The file as it was just before it was read.</param>
    private PeopleFile(string path, PeopleList initial, Stamp read)
    {
        Path = path;
        _current = initial;
        _read = read;
    }

    /// <summary>Raised, on a timer thread, when a change to the file was read: with the list before and the list now in force.</summary>
    public event Action<PeopleList, PeopleList>? Changed;

    /// <summary>The file, as a full path.</summary>
    public string Path { get; }

    /// <summary>The people who may watch or control now.</summary>
    public PeopleList Current => _current;

    /// <summary>Reads the file. Throws <see cref="ArgumentException"/>, saying what is wrong and with which person, if it cannot be read or used.</summary>
    /// <param name="path">The file, as a full path.</param>
    public static PeopleFile Load(string path)
    {
        // Looked at before it is read: a change made meanwhile is then read at the first check.
        Stamp read = StampOf(path);
        return new PeopleFile(path, PeopleList.Read(path), read);
    }

    /// <summary>Starts watching the file for changes. Call it once.</summary>
    public void Watch() => Watch(CheckInterval, SettleTime);

    /// <summary><see cref="Watch()"/>, with the times a test chooses.</summary>
    internal void Watch(TimeSpan checkInterval, TimeSpan settleTime)
    {
        _settle = new Timer(_ => Check());
        _poll = new Timer(_ => Check(), null, checkInterval, checkInterval);
        try
        {
            var watcher = new FileSystemWatcher(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            void Soon(object sender, EventArgs e)
            {
                try
                {
                    _settle?.Change(settleTime, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // Stopped watching meanwhile.
                }
            }

            watcher.Changed += Soon;
            watcher.Created += Soon;
            watcher.Deleted += Soon;
            watcher.Renamed += Soon;
            watcher.Error += Soon;
            _watcher = watcher;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // The file is still looked at every so often.
            Log.Debug($"The people file's folder cannot be watched ({ex.Message}); it is looked at every {checkInterval.TotalSeconds:0} s.");
        }
    }

    /// <summary>
    /// Reads the file again if its time or size changed since it was last read. Returns whether
    /// that gave a new list. An invalid file is warned about once for each change, and the list
    /// in force stays; a file that cannot be read just now (held by whoever is writing it) is tried
    /// again at the next check.
    /// </summary>
    internal bool Check()
    {
        PeopleList before;
        PeopleList after;
        lock (_checkLock)
        {
            if (_disposed)
            {
                return false;
            }

            Stamp stamp = StampOf(Path);
            if (stamp == _read)
            {
                return false;
            }

            try
            {
                after = PeopleList.Read(Path);
            }
            catch (ArgumentException ex)
            {
                // A file being written may not be readable yet: it is read again at the next check
                // whatever its stamp. A complete file that is wrong is read again only once it changes.
                if (stamp.Exists && IsHeld(Path))
                {
                    return false;
                }

                _read = stamp;
                if (_warned != stamp)
                {
                    _warned = stamp;
                    Log.Warn($"{ex.Message} The list of people from before stays in force until the file is put right.");
                }

                return false;
            }

            _read = stamp;
            before = _current;
            if (after.SameAs(before))
            {
                return false;
            }

            _current = after;
        }

        Log.Info($"The people file changed: {Describe(after)} may watch or control this capture client now (from {Path}).");
        try
        {
            Changed?.Invoke(before, after);
        }
        catch (Exception ex)
        {
            Log.Error($"Acting on the change to the people file failed: {ex.Message}", ex);
        }

        return true;
    }

    /// <summary>"1 person", "12 people".</summary>
    public static string Describe(PeopleList people) => people.People.Count == 1 ? "1 person" : $"{people.People.Count} people";

    /// <summary>Stops watching the file.</summary>
    public void Dispose()
    {
        lock (_checkLock)
        {
            _disposed = true;
        }

        _watcher?.Dispose();
        _settle?.Dispose();
        _poll?.Dispose();
    }

    private static Stamp StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new Stamp(true, info.LastWriteTimeUtc, info.Length) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
    }

    /// <summary>Whether another program has the file open for writing just now.</summary>
    private static bool IsHeld(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What a look at the file found: whether it is there, when it was last written and how long it is.</summary>
    private readonly record struct Stamp(bool Exists, DateTime Written, long Length);
}
