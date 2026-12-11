using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Azure;
using Azure.Core;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// Azure Blob Storage as the destination (<see cref="AzureBlobStore"/>), against stand-ins for the
/// SDK's container and blob clients (whose methods are virtual for this) that keep blobs in memory
/// and refuse what Azure refuses.
/// </summary>
public sealed class AzureBlobStoreTests : IDisposable
{
    private const string Sas = "sv=2025-01-05&sp=rcw&se=2027-01-01T00:00:00Z&sig=hush%2Bsecret%3D";

    private static readonly AzureBlobAddress Address = new("pcrecordings", new Uri("https://pcrecordings.blob.core.windows.net"), "screens", "pc-17/");

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"capture-azure-{Guid.NewGuid():N}.mp4");
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(500_000);
    private readonly FakeContainer _container = new();
    private readonly AzureBlobStore _store;

    public AzureBlobStoreTests()
    {
        File.WriteAllBytes(_file, _content);
        _store = new AzureBlobStore(Address, _container, "?" + Sas, Sas);
    }

    public void Dispose() => File.Delete(_file);

    [Fact]
    public void A_file_is_uploaded_with_its_sha256_validated_and_only_if_the_name_is_free()
    {
        Assert.Equal(StoreOutcome.Stored, _store.Store("take.mp4", Local(), default));

        (string name, BlobUploadOptions options) = Assert.Single(_container.Uploads);
        Assert.Equal("pc-17/take.mp4", name);
        Assert.Equal(ETag.All, options.Conditions.IfNoneMatch);
        Assert.Equal(StorageChecksumAlgorithm.StorageCrc64, options.TransferValidation.ChecksumAlgorithm);
        Assert.Equal("video/mp4", options.HttpHeaders.ContentType);
        Assert.Equal(Sha256(_content), options.Metadata["sha256"]);
        Assert.Equal(_content, _container.Blobs["pc-17/take.mp4"].Content);

        Assert.Equal(new StoredObject(_content.Length, Sha256(_content)), _store.Find("take.mp4", default));
        Assert.Null(_store.Find("take (2).mp4", default));
        Assert.Null(_store.Sha256Of("take.mp4", default));

        Assert.Equal(StoreOutcome.NameTaken, _store.Store("take.mp4", Local(), default)); // 409 BlobAlreadyExists
        _container.TakenAnswer = (412, "ConditionNotMet");
        Assert.Equal(StoreOutcome.NameTaken, _store.Store("take.mp4", Local(), default));
    }

    [Fact]
    public void A_local_file_that_is_not_the_one_expected_is_never_uploaded_whole()
    {
        Assert.Throws<LocalFileChangedException>(() => _store.Store("take.mp4", Local() with { Sha256 = Sha256([1]) }, default));
        Assert.Empty(_container.Blobs);
    }

    [Fact]
    public void No_failure_shows_the_sas()
    {
        _container.Failure = new RequestFailedException(403, $"Server failed to authenticate the request. URL: https://pcrecordings.blob.core.windows.net/screens/pc-17/take.mp4?{Sas}\nRequestId:1", "AuthenticationFailed", null);

        StoreException failure = Assert.Throws<StoreException>(() => _store.Store("take.mp4", Local(), default));
        Assert.StartsWith("403 AuthenticationFailed (access denied: a SAS needs read, create and write permission", failure.Message);
        Assert.Contains("https://pcrecordings.blob.core.windows.net/screens/pc-17/take.mp4", failure.Message);
        Assert.DoesNotContain("hush", failure.Message);
        Assert.DoesNotContain("RequestId", failure.Message);

        // Even where the SDK repeats it whole, without an address around it.
        _container.Failure = new AggregateException($"Retry failed: the token {Sas} was refused");
        Assert.DoesNotContain("hush", Assert.Throws<StoreException>(() => _store.Store("take.mp4", Local(), default)).Message);
        Assert.DoesNotContain("hush", _store.Reach(default));
    }

    [Fact]
    public void At_startup_it_writes_an_empty_blob_only_if_its_name_is_free_and_deletes_it_again_or_says_why_it_cannot()
    {
        Assert.Null(_store.Check(default));
        (string name, BlobUploadOptions options) = Assert.Single(_container.Uploads);
        Assert.StartsWith("pc-17/" + RecordingStores.WriteProbePrefix, name);
        Assert.Equal(ETag.All, options.Conditions.IfNoneMatch);
        Assert.Empty(_container.Blobs);

        // A SAS that may create but not delete is enough: the blob is left, and the log says so.
        _container.DeleteFailure = new RequestFailedException(403, "This request is not authorized to perform this operation using this permission.", "AuthorizationPermissionMismatch", null);
        Assert.Null(_store.Check(default));
        Assert.Single(_container.Blobs);

        // One that may only read is not.
        _container.UploadFailure = new RequestFailedException(403, "This request is not authorized to perform this operation using this permission.", "AuthorizationPermissionMismatch", null);
        Assert.StartsWith("403 AuthorizationPermissionMismatch (access denied", _store.Check(default));
    }

    [Fact]
    public void A_container_that_is_not_there_cannot_be_reached()
    {
        Assert.Null(_store.Reach(default));
        Assert.Equal("pc-17/.capture-reach-test", _container.Asked[^1]);

        _container.Failure = new RequestFailedException(404, "The specified container does not exist.", "ContainerNotFound", null);
        Assert.Equal("404 ContainerNotFound (there is no container screens): The specified container does not exist.", _store.Reach(default));
    }

    [Fact]
    public void Event_logs_replace_one_of_their_name_and_are_read_back()
    {
        _store.StoreLog("take.events.json", [1, 2], default);
        _store.StoreLog("take.events.json", [3, 4], default);

        (string name, BlobUploadOptions options) = _container.Uploads[^1];
        Assert.Equal(("pc-17/take.events.json", "application/json", null), (name, options.HttpHeaders.ContentType, options.Conditions));
        Assert.Equal([3, 4], _store.ReadLog("take.events.json", default));
        Assert.Null(_store.ReadLog("take (2).events.json", default));
    }

    [Fact]
    public void Stopping_cancels_the_upload()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _container.Failure = new TaskCanceledException();

        Assert.Throws<OperationCanceledException>(() => _store.Store("take.mp4", Local(), cancel.Token));
    }

    [Fact]
    public void It_says_where_it_goes_without_the_sas()
    {
        Assert.Equal(("https://pcrecordings.blob.core.windows.net/screens/pc-17/", "https://pcrecordings.blob.core.windows.net/screens/pc-17/take.mp4", "Azure Blob Storage"),
            (_store.Description, _store.Where("take.mp4"), _store.Kind));

        using AzureBlobStore withSas = AzureBlobStore.Create(Address, "?" + Sas, null);
        Assert.DoesNotContain("hush", withSas.Description);
        Assert.DoesNotContain("?", withSas.Where("take.mp4"));
    }

    [Fact]
    public void A_connection_string_has_to_be_of_the_account_named_and_is_never_repeated_back()
    {
        const string other = "DefaultEndpointsProtocol=https;AccountName=someoneelse;AccountKey=aHVzaGh1c2hodXNo;EndpointSuffix=core.windows.net";
        string refused = Assert.Throws<ArgumentException>(() => AzureBlobStore.Create(Address, null, other)).Message;
        Assert.Contains("is for another storage account than pcrecordings", refused);
        Assert.DoesNotContain("aHVza", refused);

        string garbled = Assert.Throws<ArgumentException>(() => AzureBlobStore.Create(Address, null, "AccountKey=aHVzaGh1c2hodXNo;garbled")).Message;
        Assert.Contains("is not a connection string", garbled);
        Assert.DoesNotContain("aHVza", garbled);

        Assert.Contains("are both set", Assert.Throws<ArgumentException>(() => AzureBlobStore.Create(Address, Sas, other)).Message);

        using AzureBlobStore ours = AzureBlobStore.Create(Address, null, other.Replace("someoneelse", "pcrecordings", StringComparison.Ordinal));
        Assert.Equal("https://pcrecordings.blob.core.windows.net/screens/pc-17/", ours.Description);
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private LocalRecording Local() => new(_file, _content.Length, Sha256(_content), "video/mp4");

    /// <summary>The container: its blobs in memory, and what was asked of it.</summary>
    private sealed class FakeContainer : BlobContainerClient
    {
        /// <summary>The blobs, by name.</summary>
        public Dictionary<string, (byte[] Content, IDictionary<string, string>? Metadata)> Blobs { get; } = [];

        /// <summary>Each upload: the blob's name and its options.</summary>
        public List<(string Name, BlobUploadOptions Options)> Uploads { get; } = [];

        /// <summary>Each blob whose properties were asked for.</summary>
        public List<string> Asked { get; } = [];

        /// <summary>What a create-only upload to a taken name is answered with.</summary>
        public (int Status, string Code) TakenAnswer { get; set; } = (409, "BlobAlreadyExists");

        /// <summary>An exception an upload throws, or null.</summary>
        public Exception? UploadFailure { get; set; }

        /// <summary>An exception a delete throws, or null.</summary>
        public Exception? DeleteFailure { get; set; }

        /// <summary>An exception every call throws, or null.</summary>
        public Exception? Failure { get; set; }

        public override BlobClient GetBlobClient(string blobName) => new FakeBlob(this, blobName);
    }

    /// <summary>A blob of the container.</summary>
    private sealed class FakeBlob(FakeContainer container, string name) : BlobClient
    {
        public override Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options, CancellationToken cancellationToken = default)
        {
            container.Uploads.Add((name, options));
            Fail();
            if (container.UploadFailure is { } refused)
            {
                throw refused;
            }

            using var copy = new MemoryStream();
            content.CopyTo(copy); // as the SDK reads it, in blocks
            if (options.Conditions?.IfNoneMatch == ETag.All && container.Blobs.ContainsKey(name))
            {
                throw new RequestFailedException(container.TakenAnswer.Status, "The specified blob already exists.", container.TakenAnswer.Code, null);
            }

            container.Blobs[name] = (copy.ToArray(), options.Metadata);
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContentInfo(new ETag("0x1"), DateTimeOffset.Now, null, null, null, null, 1), new FakeResponse(201)));
        }

        public override Task<Response<BlobProperties>> GetPropertiesAsync(BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            container.Asked.Add(name);
            Fail();
            return container.Blobs.TryGetValue(name, out var blob)
                ? Task.FromResult(Response.FromValue(BlobsModelFactory.BlobProperties(contentLength: blob.Content.Length, metadata: blob.Metadata), new FakeResponse(200)))
                : throw new RequestFailedException(404, "The specified blob does not exist.", "BlobNotFound", null);
        }

        public override Task<Response> DeleteAsync(DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None, BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            Fail();
            if (container.DeleteFailure is { } failure)
            {
                throw failure;
            }

            return container.Blobs.Remove(name) ? Task.FromResult<Response>(new FakeResponse(202)) : throw new RequestFailedException(404, "The specified blob does not exist.", "BlobNotFound", null);
        }

        public override Task<Response<BlobDownloadResult>> DownloadContentAsync(CancellationToken cancellationToken)
        {
            Fail();
            return container.Blobs.TryGetValue(name, out var blob)
                ? Task.FromResult(Response.FromValue(BlobsModelFactory.BlobDownloadResult(BinaryData.FromBytes(blob.Content)), new FakeResponse(200)))
                : throw new RequestFailedException(404, "The specified blob does not exist.", "BlobNotFound", null);
        }

        private void Fail()
        {
            if (container.Failure is { } failure)
            {
                throw failure;
            }
        }
    }

    /// <summary>The raw response under a value: only its status is ever read.</summary>
    private sealed class FakeResponse(int status) : Response
    {
        public override int Status => status;

        public override string ReasonPhrase => string.Empty;

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }
}
