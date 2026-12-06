using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capture.Output;

/// <summary>
/// One thing that happened to a recording file: it began, it was paused or resumed, an area was
/// hidden or shown again, the sound was muted, someone put a marker in it.
/// </summary>
/// <param name="Time">Where it happened on the file's own timeline, in seconds from its start.</param>
/// <param name="At">When it happened, by the PC's clock.</param>
/// <param name="Type">What happened: begin, pause, resume, redact, pause-screen, resume-screen, pause-camera, resume-camera, pause-microphones, resume-microphones, pause-speakers, resume-speakers, sound, marker.</param>
/// <param name="Text">The same for people: "paused for PCI", "redaction 3 added: card details, blurred".</param>
internal sealed record RecordingEvent(double Time, DateTimeOffset At, string Type, string Text)
{
    /// <summary>A pause's reason.</summary>
    public PauseReason? Reason { get; init; }

    /// <summary>A marker's label.</summary>
    public string? Label { get; init; }

    /// <summary>The screen paused or resumed on its own.</summary>
    public int? Screen { get; init; }

    /// <summary>The redaction as it is after the change (for a removal, as it was).</summary>
    public Redaction? Redaction { get; init; }

    /// <summary>Who asked: "a viewer at ...", "an HTTP client at ...", "this PC's command line", a key, with the name of the person in the people file first when the request came with their token ("Alice Smith (a viewer at ...)"); null when nobody did.</summary>
    public string? From { get; init; }

    /// <summary>The name of the person in the people file (--people) whose token the request came with, as it is in <see cref="From"/>; null when it came with none.</summary>
    public string? Person { get; init; }
}

/// <summary>
/// The event log of one recording file, kept beside it as <c>name.events.json</c>: what happened
/// in it, when, and who asked (<see cref="RecordingEvent"/>), and once the file is finished, its
/// length, size and SHA-256, so that it can be shown not to have changed since. It is written again
/// whole at each event, through a file put in its place, so that it is always complete JSON, even
/// after a crash. The writes go to the disk in order on a thread pool thread, never under the
/// recorder's lock.
/// <para>
/// Beside an encrypted recording (--encrypt-to, name.mp4.enc) the log is encrypted too, as
/// <c>name.events.json.enc</c>: each write is a whole encrypted file of its own, with a new key
/// (<see cref="EncryptedFile.Seal"/>). The size and SHA-256 it records are then the encrypted
/// file's, as it is on the disk.
/// </para>
/// </summary>
internal sealed class RecordingJournal
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // readable: a name with "+" or an accent stays as it is
        WriteIndented = true,
    };

    private readonly object _lock = new();
    private readonly List<RecordingEvent> _events = [];
    private readonly string _file;
    private readonly string _stream;
    private readonly DateTimeOffset _started;
    private readonly Action<string> _write;
    private readonly Func<(long? Bytes, string? Sha256)> _measure;
    private readonly EncryptionRecipient? _encryptTo;
    private Task _writing = Task.CompletedTask;
    private Ending? _ending;
    private bool _warned;

    /// <param name="file">The recording file the log is about.</param>
    /// <param name="stream">The stream it records: "screen1", "desktop", "camera".</param>
    /// <param name="write">Writes the log's JSON; to <see cref="Path"/> unless a test keeps it.</param>
    /// <param name="measure">The finished file's size and SHA-256; read from it unless a test says.</param>
    /// <param name="encryptTo">The certificate the log is encrypted to when it is written to <see cref="Path"/>; null to write it as it is.</param>
    public RecordingJournal(string file, string stream, DateTimeOffset started, Action<string>? write = null, Func<(long? Bytes, string? Sha256)>? measure = null, EncryptionRecipient? encryptTo = null)
    {
        _file = file;
        _stream = stream;
        _started = started;
        _encryptTo = encryptTo;
        Path = PathFor(file);
        _write = write ?? WriteFile;
        _measure = measure ?? Measure;
    }

    /// <summary>Where the log is: beside the file, <c>name.events.json</c>, or <c>name.events.json.enc</c> beside an encrypted <c>name.mp4.enc</c>.</summary>
    public string Path { get; }

    /// <summary>The log of a recording file: name.events.json for name.mp4, name.events.json.enc for name.mp4.enc.</summary>
    public static string PathFor(string file) =>
        EncryptedFile.IsEncrypted(file)
            ? System.IO.Path.ChangeExtension(EncryptedFile.WithoutExtension(file), ".events.json") + EncryptedFile.Extension
            : System.IO.Path.ChangeExtension(file, ".events.json");

    /// <summary>Adds an event, and writes the log again.</summary>
    public void Add(RecordingEvent @event)
    {
        lock (_lock)
        {
            _events.Add(@event);
            WriteLocked();
        }
    }

    /// <summary>
    /// Adds the end, once the file is finished: its <paramref name="seconds"/>, its size and its
    /// SHA-256 (read here, so not on a thread that must not wait). Returns once the log is written.
    /// </summary>
    public void Finish(double seconds)
    {
        (long? bytes, string? sha256) = _measure();
        Task writing;
        lock (_lock)
        {
            _ending = new Ending(DateTimeOffset.Now, seconds, bytes, sha256);
            WriteLocked();
            writing = _writing;
        }

        writing.Wait();
    }

    private void WriteLocked()
    {
        string json = JsonSerializer.Serialize(
            new Document(System.IO.Path.GetFileName(_file), _stream, _started, _ending?.At, _ending?.Seconds, _ending?.Bytes, _ending?.Sha256, [.. _events]),
            Json);
        _writing = _writing.ContinueWith(_ => _write(json), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private (long? Bytes, string? Sha256) Measure()
    {
        try
        {
            using FileStream file = new(_file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            return (file.Length, Convert.ToHexStringLower(SHA256.HashData(file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"{System.IO.Path.GetFileName(_file)} could not be read to note its SHA-256 in its event log: {ex.Message}");
            return (null, null);
        }
    }

    private void WriteFile(string json)
    {
        string temporary = Path + ".tmp";
        try
        {
            if (_encryptTo is null)
            {
                File.WriteAllText(temporary, json);
            }
            else
            {
                File.WriteAllBytes(temporary, EncryptedFile.Seal(_encryptTo, Encoding.UTF8.GetBytes(json)));
            }

            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_warned)
            {
                _warned = true;
                Log.Warn($"The event log {System.IO.Path.GetFileName(Path)} could not be written: {ex.Message}");
            }
        }
    }

    private sealed record Ending(DateTimeOffset At, double Seconds, long? Bytes, string? Sha256);

    /// <summary>The log as it is written.</summary>
    /// <param name="Finished">When the file was finished; null while it is being written.</param>
    private sealed record Document(
        string File,
        string Stream,
        DateTimeOffset Started,
        DateTimeOffset? Finished,
        double? Seconds,
        long? Bytes,
        string? Sha256,
        IReadOnlyList<RecordingEvent> Events);
}
