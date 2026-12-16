using System.Net;
using Google;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace Capture.Output.Storage;

/// <summary>
/// A bucket of Google Cloud Storage as --copy-to's destination: <c>gs://bucket/prefix</c>.
/// <para>
/// The credentials are Application Default Credentials (GOOGLE_APPLICATION_CREDENTIALS, gcloud's
/// sign-in, or the service account of the machine), never an option. They are looked for when the
/// bucket is first used, on the offloading thread, so that the capture starts and records without
/// them, and says why the files wait.
/// </para>
/// <para>
/// The upload is resumable, in chunks of <see cref="PartSize"/>; the client sends the CRC-32C of
/// the whole object with its last chunk, and Google refuses an object that does not match
/// (<see cref="UploadValidationMode.RejectAndThrow"/>). The file's SHA-256 is checked as it is read
/// (<see cref="VerifyingFileStream"/>), before the last chunk goes, and kept as the object's
/// metadata <c>sha256</c>, from which <see cref="Find"/> tells a recording that is there already.
/// The object is only made with <c>ifGenerationMatch=0</c>, so it never replaces another: Google
/// answers 412, and the name is taken.
/// </para>
/// </summary>
internal sealed class GcsStore : IRecordingStore
{
    /// <summary>The metadata the file's SHA-256 is kept in, as lower-case hex.</summary>
    internal const string Sha256Metadata = "sha256";

    private readonly GcsAddress _address;
    private readonly Func<StorageClient> _create;
    private StorageClient? _client;

    /// <param name="client">Makes the client: with Application Default Credentials, unless a test gives its own.</param>
    public GcsStore(GcsAddress address, Func<StorageClient>? client = null)
    {
        _address = address;
        _create = client ?? (() => StorageClient.Create());
    }

    /// <summary>The size of each chunk of the upload: a multiple of 256 KiB.</summary>
    internal int PartSize { get; init; } = 16 << 20;

    /// <inheritdoc/>
    public string Description => _address.Description;

    /// <inheritdoc/>
    public string Kind => "Google Cloud Storage";

    /// <inheritdoc/>
    public string Where(string name) => Description + name;

    /// <inheritdoc/>
    public string? Check(CancellationToken cancel) =>
        RecordingStores.CheckByWriting(
            this,
            probe => Call(cancel, () => Wait(Client().UploadObjectAsync(
                new GcsObject { Bucket = _address.Bucket, Name = ObjectName(probe) },
                new MemoryStream([], writable: false),
                new UploadObjectOptions { IfGenerationMatch = 0 },
                cancel))),
            probe => Call(cancel, () =>
            {
                Client().DeleteObjectAsync(_address.Bucket, ObjectName(probe), cancellationToken: cancel).GetAwaiter().GetResult();
                return 0;
            }),
            cancel);

    /// <inheritdoc/>
    public string? Reach(CancellationToken cancel)
    {
        try
        {
            _ = Find(S3Store.ProbeName, cancel);
            return null;
        }
        catch (StoreException ex)
        {
            return ex.Message;
        }
    }

    /// <inheritdoc/>
    public StoredObject? Find(string name, CancellationToken cancel) =>
        Call(cancel, () =>
        {
            try
            {
                GcsObject found = Wait(Client().GetObjectAsync(_address.Bucket, ObjectName(name), cancellationToken: cancel));
                string? sha256 = found.Metadata?.FirstOrDefault(pair => pair.Key.Equals(Sha256Metadata, StringComparison.OrdinalIgnoreCase)).Value;
                return new StoredObject((long)(found.Size ?? 0), sha256);
            }
            catch (GoogleApiException ex) when (IsNoObject(ex))
            {
                return null;
            }
        });

    /// <inheritdoc/>
    public string? Sha256Of(string name, CancellationToken cancel) => null; // the metadata says; objects are not downloaded

    /// <inheritdoc/>
    public byte[]? ReadLog(string name, CancellationToken cancel) =>
        Call(cancel, () =>
        {
            try
            {
                using var content = new MemoryStream();
                Wait(Client().DownloadObjectAsync(_address.Bucket, ObjectName(name), content, cancellationToken: cancel));
                return content.ToArray();
            }
            catch (GoogleApiException ex) when (IsNoObject(ex))
            {
                return null;
            }
        });

    /// <inheritdoc/>
    public StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel)
    {
        using var input = new VerifyingFileStream(file);
        var target = new GcsObject
        {
            Bucket = _address.Bucket,
            Name = ObjectName(name),
            ContentType = file.ContentType,
            Metadata = new Dictionary<string, string> { [Sha256Metadata] = file.Sha256.ToLowerInvariant() },
        };
        var options = new UploadObjectOptions { IfGenerationMatch = 0, UploadValidationMode = UploadValidationMode.RejectAndThrow, ChunkSize = PartSize };

        try
        {
            return Call(cancel, () =>
            {
                try
                {
                    Wait(Client().UploadObjectAsync(target, input, options, cancel));
                }
                catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.PreconditionFailed)
                {
                    return StoreOutcome.NameTaken;
                }

                return input.Verified ? StoreOutcome.Stored : throw input.Mismatch();
            });
        }
        catch (Exception) when (input.Mismatched)
        {
            throw input.Mismatch();
        }
    }

    /// <inheritdoc/>
    public void StoreLog(string name, byte[] content, CancellationToken cancel) =>
        Call(cancel, () =>
        {
            var target = new GcsObject { Bucket = _address.Bucket, Name = ObjectName(name), ContentType = RecordingStores.ContentTypeOf(name) };
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.RejectAndThrow };
            return Wait(Client().UploadObjectAsync(target, new MemoryStream(content, writable: false), options, cancel));
        });

    /// <inheritdoc/>
    public void Dispose() => _client?.Dispose();

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    /// <summary>404 for the object, not for the bucket ("The specified bucket does not exist.").</summary>
    private static bool IsNoObject(GoogleApiException ex) =>
        ex.HttpStatusCode == HttpStatusCode.NotFound && !(ex.Error?.Message ?? ex.Message).Contains("bucket does not exist", StringComparison.OrdinalIgnoreCase);

    private string ObjectName(string name) => _address.Prefix + name;

    /// <summary>The client, made the first time it is needed; a <see cref="StoreException"/> if there are no credentials.</summary>
    private StorageClient Client()
    {
        if (_client is null)
        {
            try
            {
                _client = _create();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new StoreException($"Google's Application Default Credentials could not be found or used: {StoreErrors.FirstLine(ex.Message)}", ex);
            }
        }

        return _client;
    }

    /// <summary>
    /// Runs a call to Google: cancelled when stopping, and with what Google or the SDK said made into
    /// a <see cref="StoreException"/> without anything secret in it.
    /// </summary>
    private T Call<T>(CancellationToken cancel, Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
        catch (GoogleApiException ex)
        {
            string what = ex.HttpStatusCode switch
            {
                HttpStatusCode.Forbidden => " (access denied: the account needs storage.objects.create, get and delete on the bucket, as Storage Object User has)",
                HttpStatusCode.NotFound => " (no such bucket)",
                _ => string.Empty,
            };
            throw new StoreException(StoreErrors.FirstLine($"{(int)ex.HttpStatusCode}{what}: {ex.Error?.Message ?? ex.Message}"), ex);
        }
        catch (Exception ex) when (ex is TokenResponseException or HttpRequestException or TaskCanceledException
            or IOException and not LocalFileChangedException and not StoreException)
        {
            throw new StoreException(StoreErrors.FirstLine(ex.Message), ex);
        }
    }
}
