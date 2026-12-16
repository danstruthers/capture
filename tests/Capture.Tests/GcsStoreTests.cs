using System.Net;
using System.Security.Cryptography;
using Capture.Output.Storage;
using Google;
using Google.Apis.Download;
using Google.Apis.Requests;
using Google.Apis.Upload;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace Capture.Tests;

/// <summary>
/// Google Cloud Storage as the destination (<see cref="GcsStore"/>), against a stand-in for the
/// SDK's client (<see cref="StorageClient"/> is abstract, its methods virtual) that keeps objects in
/// memory and refuses what Google refuses.
/// </summary>
public sealed class GcsStoreTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"capture-gcs-{Guid.NewGuid():N}.mp4");
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(500_000);
    private readonly FakeStorage _storage = new();
    private readonly GcsStore _store;

    public GcsStoreTests()
    {
        File.WriteAllBytes(_file, _content);
        _store = new GcsStore(new GcsAddress("pc-recordings", "pc-17/"), () => _storage);
    }

    public void Dispose()
    {
        _store.Dispose();
        File.Delete(_file);
    }

    [Fact]
    public void A_file_is_uploaded_with_its_sha256_validated_and_only_if_the_name_is_free()
    {
        Assert.Equal(StoreOutcome.Stored, _store.Store("take.mp4", Local(), default));

        (GcsObject target, UploadObjectOptions? options) = Assert.Single(_storage.Uploads);
        Assert.Equal(("pc-recordings", "pc-17/take.mp4", "video/mp4"), (target.Bucket, target.Name, target.ContentType));
        Assert.Equal(Sha256(_content), target.Metadata["sha256"]);
        Assert.Equal(0, options!.IfGenerationMatch);
        Assert.Equal(UploadValidationMode.RejectAndThrow, options.UploadValidationMode);
        Assert.Equal(_content, _storage.Objects["pc-17/take.mp4"].Content);

        Assert.Equal(new StoredObject(_content.Length, Sha256(_content)), _store.Find("take.mp4", default));
        Assert.Null(_store.Find("take (2).mp4", default));
        Assert.Null(_store.Sha256Of("take.mp4", default));

        Assert.Equal(StoreOutcome.NameTaken, _store.Store("take.mp4", Local(), default)); // 412 for ifGenerationMatch=0
    }

    [Fact]
    public void A_local_file_that_is_not_the_one_expected_is_never_uploaded_whole()
    {
        Assert.Throws<LocalFileChangedException>(() => _store.Store("take.mp4", Local() with { Sha256 = Sha256([1]) }, default));
        Assert.Empty(_storage.Objects);
    }

    [Fact]
    public void At_startup_it_writes_an_empty_object_only_if_its_name_is_free_and_deletes_it_again()
    {
        Assert.Null(_store.Check(default));
        (GcsObject target, UploadObjectOptions? options) = Assert.Single(_storage.Uploads);
        Assert.StartsWith("pc-17/" + RecordingStores.WriteProbePrefix, target.Name);
        Assert.Equal(0, options!.IfGenerationMatch);
        Assert.Empty(_storage.Objects);

        // An account that may create but not delete is enough: the object is left, and the log says so.
        _storage.DeleteFailure = new GoogleApiException("storage", "Permission denied.") { HttpStatusCode = HttpStatusCode.Forbidden };
        Assert.Null(_store.Check(default));
        Assert.Single(_storage.Objects);
    }

    [Fact]
    public void A_bucket_that_is_not_there_or_credentials_that_are_not_cannot_be_reached()
    {
        Assert.Null(_store.Reach(default));

        _storage.Failure = new GoogleApiException("storage", "The specified bucket does not exist.")
        {
            HttpStatusCode = HttpStatusCode.NotFound,
            Error = new RequestError { Code = 404, Message = "The specified bucket does not exist." },
        };
        Assert.Equal("404 (no such bucket): The specified bucket does not exist.", _store.Reach(default));

        var noCredentials = new GcsStore(new GcsAddress("pc-recordings", string.Empty), () => throw new InvalidOperationException("Your default credentials were not found.\nTo set up Application Default Credentials, see https://cloud.google.com/docs/authentication/external/set-up-adc"));
        Assert.Equal("Google's Application Default Credentials could not be found or used: Your default credentials were not found.", noCredentials.Reach(default));
    }

    [Fact]
    public void No_failure_shows_a_token()
    {
        _storage.Failure = new GoogleApiException("storage", "Forbidden: https://storage.googleapis.com/upload/storage/v1/b/pc-recordings/o?uploadType=resumable&access_token=hush.token")
        {
            HttpStatusCode = HttpStatusCode.Forbidden,
        };

        StoreException failure = Assert.Throws<StoreException>(() => _store.Store("take.mp4", Local(), default));
        Assert.StartsWith("403 (access denied: the account needs storage.objects.create, get and delete", failure.Message);
        Assert.DoesNotContain("hush", failure.Message);
    }

    [Fact]
    public void Event_logs_replace_one_of_their_name_and_are_read_back()
    {
        _store.StoreLog("take.events.json", [1, 2], default);
        _store.StoreLog("take.events.json", [3, 4], default);

        (GcsObject target, UploadObjectOptions? options) = _storage.Uploads[^1];
        Assert.Equal(("pc-17/take.events.json", "application/json", null), (target.Name, target.ContentType, options?.IfGenerationMatch));
        Assert.Equal([3, 4], _store.ReadLog("take.events.json", default));
        Assert.Null(_store.ReadLog("take (2).events.json", default));
    }

    [Fact]
    public void Stopping_cancels_the_upload()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _storage.Failure = new TaskCanceledException();

        Assert.Throws<OperationCanceledException>(() => _store.Store("take.mp4", Local(), cancel.Token));
    }

    [Fact]
    public void It_says_where_it_goes()
    {
        Assert.Equal(("gs://pc-recordings/pc-17/", "gs://pc-recordings/pc-17/take.mp4", "Google Cloud Storage"), (_store.Description, _store.Where("take.mp4"), _store.Kind));
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private LocalRecording Local() => new(_file, _content.Length, Sha256(_content), "video/mp4");

    /// <summary>The client: objects in memory, and each upload as it was asked for.</summary>
    private sealed class FakeStorage : StorageClient
    {
        /// <summary>The objects, by name.</summary>
        public Dictionary<string, (byte[] Content, IDictionary<string, string>? Metadata)> Objects { get; } = [];

        /// <summary>Each upload: the object and its options.</summary>
        public List<(GcsObject Target, UploadObjectOptions? Options)> Uploads { get; } = [];

        /// <summary>An exception every call throws, or null.</summary>
        public Exception? Failure { get; set; }

        /// <summary>An exception a delete throws, or null.</summary>
        public Exception? DeleteFailure { get; set; }

        public override Task<GcsObject> UploadObjectAsync(GcsObject destination, Stream source, UploadObjectOptions? options = null, CancellationToken cancellationToken = default, IProgress<IUploadProgress>? progress = null)
        {
            Uploads.Add((destination, options));
            Fail();
            using var copy = new MemoryStream();
            source.CopyTo(copy); // as the SDK reads it, in chunks
            if (options?.IfGenerationMatch == 0 && Objects.ContainsKey(destination.Name))
            {
                throw new GoogleApiException("storage", "At least one of the pre-conditions you specified did not hold.") { HttpStatusCode = HttpStatusCode.PreconditionFailed };
            }

            Objects[destination.Name] = (copy.ToArray(), destination.Metadata);
            return Task.FromResult(destination);
        }

        public override Task<GcsObject> GetObjectAsync(string bucket, string objectName, GetObjectOptions? options = null, CancellationToken cancellationToken = default)
        {
            Fail();
            return Objects.TryGetValue(objectName, out var found)
                ? Task.FromResult(new GcsObject { Bucket = bucket, Name = objectName, Size = (ulong)found.Content.Length, Metadata = found.Metadata })
                : throw NotFound();
        }

        public override Task<GcsObject> DownloadObjectAsync(string bucket, string objectName, Stream destination, DownloadObjectOptions? options = null, CancellationToken cancellationToken = default, IProgress<IDownloadProgress>? progress = null)
        {
            Fail();
            if (!Objects.TryGetValue(objectName, out var found))
            {
                throw NotFound();
            }

            destination.Write(found.Content);
            return Task.FromResult(new GcsObject { Bucket = bucket, Name = objectName });
        }

        public override Task DeleteObjectAsync(string bucket, string objectName, DeleteObjectOptions? options = null, CancellationToken cancellationToken = default)
        {
            Fail();
            if (DeleteFailure is { } failure)
            {
                throw failure;
            }

            return Objects.Remove(objectName) ? Task.CompletedTask : throw NotFound();
        }

        public override void Dispose()
        {
        }

        private static GoogleApiException NotFound() =>
            new("storage", "No such object: pc-recordings/x") { HttpStatusCode = HttpStatusCode.NotFound, Error = new RequestError { Code = 404, Message = "No such object: pc-recordings/x" } };

        private void Fail()
        {
            if (Failure is { } failure)
            {
                throw failure;
            }
        }
    }
}
