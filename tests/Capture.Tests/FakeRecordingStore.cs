using System.Collections.Concurrent;
using System.Security.Cryptography;
using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// A destination that exists only in the test (<see cref="IRecordingStore"/>): objects in memory,
/// each with the SHA-256 stored with it unless <see cref="KeepsSha256"/> is off (as a folder keeps
/// none). It reads each file it stores through <see cref="VerifyingFileStream"/>, as the real
/// stores do, and can be made unreachable, fail, find a name taken, or wait until it is cancelled.
/// </summary>
internal sealed class FakeRecordingStore : IRecordingStore
{
    /// <summary>The objects there, by name.</summary>
    public ConcurrentDictionary<string, Stored> Objects { get; } = new(StringComparer.Ordinal);

    /// <summary>What was asked of it, in order: "Find take.mp4", "Store take.mp4", "StoreLog take.events.json", ...</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Why it cannot be reached; null when it can.</summary>
    public string? Unreachable { get; set; }

    /// <summary>Whether it keeps each object's SHA-256 with it, as the cloud stores do; without, it reads objects back (<see cref="Sha256Of"/>), as a folder does.</summary>
    public bool KeepsSha256 { get; init; } = true;

    /// <summary>Called before each store of a recording, with the name; it can throw, or return an outcome to give instead of storing.</summary>
    public Func<string, LocalRecording, StoreOutcome?>? BeforeStore { get; set; }

    /// <summary>Called before each store of an event log, with the name; it can throw.</summary>
    public Action<string>? BeforeStoreLog { get; set; }

    /// <summary>Whether a store of a recording waits until it is cancelled, as an upload of a large file to a slow destination would.</summary>
    public bool Hangs { get; set; }

    /// <summary>Set once a store that <see cref="Hangs"/> has started.</summary>
    public ManualResetEventSlim Hanging { get; } = new(false);

    /// <summary>The files given to <see cref="Store"/>, in order.</summary>
    public ConcurrentQueue<LocalRecording> Given { get; } = new();

    /// <summary>Whether it has been disposed of.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc/>
    public string Description => "fake://recordings/";

    /// <inheritdoc/>
    public string Kind => "a store in the test";

    /// <inheritdoc/>
    public string Where(string name) => Description + name;

    /// <inheritdoc/>
    public string? Check(CancellationToken cancel) => Unreachable;

    /// <inheritdoc/>
    public string? Reach(CancellationToken cancel)
    {
        Calls.Enqueue("Reach");
        return Unreachable;
    }

    /// <inheritdoc/>
    public StoredObject? Find(string name, CancellationToken cancel)
    {
        Calls.Enqueue($"Find {name}");
        return Objects.TryGetValue(name, out Stored? found) ? new StoredObject(found.Content.Length, KeepsSha256 ? found.Sha256 : null) : null;
    }

    /// <inheritdoc/>
    public string? Sha256Of(string name, CancellationToken cancel)
    {
        Calls.Enqueue($"Sha256Of {name}");
        return !KeepsSha256 && Objects.TryGetValue(name, out Stored? found) ? Hex(found.Content) : null;
    }

    /// <inheritdoc/>
    public byte[]? ReadLog(string name, CancellationToken cancel)
    {
        Calls.Enqueue($"ReadLog {name}");
        return Objects.TryGetValue(name, out Stored? found) ? found.Content : null;
    }

    /// <inheritdoc/>
    public StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel)
    {
        Calls.Enqueue($"Store {name}");
        Given.Enqueue(file);
        if (BeforeStore?.Invoke(name, file) is { } outcome)
        {
            return outcome;
        }

        if (Hangs)
        {
            Hanging.Set();
            cancel.WaitHandle.WaitOne();
            throw new OperationCanceledException(cancel);
        }

        using var input = new VerifyingFileStream(file);
        using var content = new MemoryStream();
        input.CopyTo(content);
        return Objects.TryAdd(name, new Stored(content.ToArray(), file.Sha256, file.ContentType)) ? StoreOutcome.Stored : StoreOutcome.NameTaken;
    }

    /// <inheritdoc/>
    public void StoreLog(string name, byte[] content, CancellationToken cancel)
    {
        Calls.Enqueue($"StoreLog {name}");
        BeforeStoreLog?.Invoke(name);
        Objects[name] = new Stored(content, Hex(content), "application/json");
    }

    /// <inheritdoc/>
    public void Dispose() => Disposed = true;

    /// <summary>Puts an object there, as another program (or an earlier run) would.</summary>
    public void Put(string name, byte[] content) => Objects[name] = new Stored(content, Hex(content), "application/octet-stream");

    private static string Hex(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>An object at the destination.</summary>
    /// <param name="Sha256">The SHA-256 stored with it.</param>
    public sealed record Stored(byte[] Content, string Sha256, string ContentType);
}
