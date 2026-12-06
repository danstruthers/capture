namespace Capture.Output.Storage;

/// <summary>
/// Where --copy-to puts the finished recordings: a folder or a share (<see cref="FileSystemStore"/>),
/// Amazon S3 or S3-compatible storage (<see cref="S3Store"/>), Azure Blob Storage
/// (<see cref="AzureBlobStore"/>) or Google Cloud Storage (<see cref="GcsStore"/>).
/// <para>
/// A store knows only names (<c>take.mp4</c>, <c>take (2).events.json</c>), each of which it places
/// under its own folder or prefix. <see cref="RecordingOffload"/> decides everything else: which
/// files go, which name each gets, when to try again, and when the local files may be deleted. A
/// store never replaces an object of a recording (<see cref="Store"/> is create-only), and only
/// says a file was stored once the copy at the destination has been checked: against its SHA-256
/// as it was read, and, where the store can, by the destination itself.
/// </para>
/// <para>
/// Threads: called only from the offloading thread, one call at a time. Each call that goes to the
/// destination takes a cancellation token, which stopping cancels; a store then throws
/// <see cref="OperationCanceledException"/>. Every other failure at the destination is a
/// <see cref="StoreException"/> (an <see cref="IOException"/>) whose message holds no secret.
/// </para>
/// </summary>
internal interface IRecordingStore : IDisposable
{
    /// <summary>
    /// Where the files go, for the log and GET /health: a folder, or an address such as
    /// <c>s3://bucket/prefix/</c>. Never holds a password, key or SAS.
    /// </summary>
    string Description { get; }

    /// <summary>What kind of destination it is, for the log: "a folder", "a share", "Amazon S3", ...</summary>
    string Kind { get; }

    /// <summary>Where an object of this name is, in full, for the log and GET /recordings: a path, or an address such as <c>s3://bucket/prefix/take.mp4</c>.</summary>
    string Where(string name);

    /// <summary>
    /// At startup: whether the destination can be written to now, so that a problem is said at once
    /// rather than at the first file. Null if it can; otherwise why not, for people.
    /// </summary>
    string? Check(CancellationToken cancel);

    /// <summary>Before each round of files: null if the destination can be reached; otherwise why not, for people.</summary>
    string? Reach(CancellationToken cancel);

    /// <summary>The object of this name: its size, and the SHA-256 stored with it if there is one; null if there is no such object.</summary>
    StoredObject? Find(string name, CancellationToken cancel);

    /// <summary>
    /// Works out the SHA-256 of the object of this name by reading it back, where that is how this
    /// store tells (a folder); null where the store does not read objects back (the cloud stores,
    /// which keep the SHA-256 with each object they store), or if there is no such object.
    /// </summary>
    string? Sha256Of(string name, CancellationToken cancel);

    /// <summary>The bytes of a small object (an event log) of this name; null if there is none.</summary>
    byte[]? ReadLog(string name, CancellationToken cancel);

    /// <summary>
    /// Stores the local file as a new object of this name, with its SHA-256 beside it where the
    /// store keeps one. The file is read once, its SHA-256 worked out as it is read; if what was read
    /// is not <see cref="LocalRecording.Sha256"/> (and <see cref="LocalRecording.Bytes"/> long),
    /// <see cref="LocalFileChangedException"/> is thrown, and no object is made. An object that
    /// already has the name is never replaced: <see cref="StoreOutcome.NameTaken"/>.
    /// </summary>
    StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel);

    /// <summary>Puts an event log (a small object) beside its recording, replacing one of that name, and checks it as the store can.</summary>
    void StoreLog(string name, byte[] content, CancellationToken cancel);
}

/// <summary>An object at the destination, as <see cref="IRecordingStore.Find"/> finds it.</summary>
/// <param name="Bytes">Its size.</param>
/// <param name="Sha256">Its SHA-256 in lower-case hex, as stored with it when it was stored; null if the store keeps none (a folder) or it has none (an object put there by something else).</param>
internal sealed record StoredObject(long Bytes, string? Sha256);

/// <summary>A local recording file to store, and what it has to be.</summary>
/// <param name="Path">The file, as a full path.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Sha256">Its SHA-256, in lower-case hex: as its event log recorded it, or as worked out before it is stored.</param>
/// <param name="ContentType">Its media type, for the stores that keep one: <c>video/mp4</c>, or <c>application/octet-stream</c> for an encrypted file.</param>
internal sealed record LocalRecording(string Path, long Bytes, string Sha256, string ContentType);

/// <summary>What <see cref="IRecordingStore.Store"/> did.</summary>
internal enum StoreOutcome
{
    /// <summary>The object was made, and its copy checked.</summary>
    Stored,

    /// <summary>An object of that name was there already (or was made meanwhile), and was left as it was.</summary>
    NameTaken,
}
