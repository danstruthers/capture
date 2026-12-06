namespace Capture.Output;

/// <summary>
/// Deletes old recordings, so that a PC that records unattended does not fill its disk and stop:
/// those older than a number of days (--keep-days), and the oldest while the recordings take more
/// than a size (--max-folder-gb). Only files the recorder names, in its folder
/// (<see cref="RecordingNames.Makes"/>), with their event logs, and never one still being written. It looks at startup
/// and then every hour, and logs each file it deletes.
/// </summary>
internal sealed class RecordingRetention : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly string _folder;
    private readonly Func<string, bool> _isRecording;
    private readonly Func<IEnumerable<string>> _inUse;
    private readonly TimeSpan? _keep;
    private readonly long? _maxBytes;
    private readonly Timer? _timer;
    private readonly object _lock = new();

    /// <param name="isRecording">Whether a file is one of the recorder's (<see cref="Mp4Recorder.IsRecordingFile"/>).</param>
    /// <param name="inUse">The files being written now, which are left alone.</param>
    /// <param name="keepDays">How long a recording is kept, in days; null for as long as there is room.</param>
    /// <param name="maxGigabytes">How much the recordings may take together, in GB; null for no limit.</param>
    /// <param name="start">Whether to look now and then every hour; tests call <see cref="Sweep"/> themselves.</param>
    public RecordingRetention(string folder, Func<string, bool> isRecording, Func<IEnumerable<string>> inUse, double? keepDays, double? maxGigabytes, bool start = true)
    {
        _folder = folder;
        _isRecording = isRecording;
        _inUse = inUse;
        _keep = keepDays is { } days ? TimeSpan.FromDays(days) : null;
        _maxBytes = maxGigabytes is { } gigabytes ? (long)(gigabytes * 1024 * 1024 * 1024) : null;
        if (start)
        {
            Log.Info($"Recordings in {folder} are deleted {Describe()}.");
            _timer = new Timer(_ => Sweep(DateTime.UtcNow), null, TimeSpan.Zero, Interval);
        }
    }

    /// <summary>
    /// Deletes what is due at <paramref name="now"/> (UTC): first what is too old, then the oldest
    /// until the rest fit. Returns the files deleted. A file that cannot be deleted (open in a
    /// player, say) is passed over until the next look.
    /// </summary>
    public IReadOnlyList<string> Sweep(DateTime now)
    {
        lock (_lock)
        {
            try
            {
                var inUse = new HashSet<string>(_inUse(), StringComparer.OrdinalIgnoreCase);
                List<FileInfo> files = [.. new DirectoryInfo(_folder).EnumerateFiles()
                    .Where(file => _isRecording(file.FullName) && !inUse.Contains(file.FullName))
                    .OrderBy(file => file.LastWriteTimeUtc)];
                long total = files.Sum(file => file.Length);
                var deleted = new List<string>();
                foreach (FileInfo file in files)
                {
                    bool tooOld = _keep is { } keep && now - file.LastWriteTimeUtc > keep;
                    bool tooMuch = _maxBytes is { } max && total > max;
                    if (!tooOld && !tooMuch)
                    {
                        break; // the rest are newer, and fit
                    }

                    long size = file.Length;
                    if (TryDelete(file, tooOld ? $"older than {Days(_keep!.Value)}" : $"the recordings take more than {Gigabytes(_maxBytes!.Value)}"))
                    {
                        total -= size;
                        deleted.Add(file.FullName);
                    }
                }

                return deleted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Old recordings in {_folder} could not be looked at: {ex.Message}");
                return [];
            }
        }
    }

    /// <summary>Stops the sweeps; one already running finishes on its own.</summary>
    public void Dispose() => _timer?.Dispose();

    private static bool TryDelete(FileInfo file, string why)
    {
        // Read first: deleting forgets what the FileInfo knew of the file.
        string described = $"{file.Name} ({file.Length / 1_048_576.0:0.0} MB, {file.LastWriteTime:yyyy-MM-dd HH:mm})";
        try
        {
            file.Delete();
            File.Delete(RecordingJournal.PathFor(file.FullName)); // its event log goes with it (nothing if it has none)
            Log.Info($"Deleted {described}: {why}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"{file.Name} could not be deleted ({ex.Message}); trying again later.");
            return false;
        }
    }

    private static string Days(TimeSpan span) => span.TotalDays == 1 ? "1 day" : $"{span.TotalDays:0.#} days";

    private static string Gigabytes(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";

    private string Describe() => (_keep, _maxBytes) switch
    {
        ({ } keep, { } max) => $"after {Days(keep)}, and the oldest when they take more than {Gigabytes(max)}",
        ({ } keep, null) => $"after {Days(keep)}",
        (null, { } max) => $"the oldest first when they take more than {Gigabytes(max)}",
        _ => "never",
    };
}
