using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// Amazon S3 and S3-compatible storage as the destination (<see cref="S3Store"/>), against a
/// stand-in for the SDK's client (<see cref="FakeS3"/>, an <see cref="IAmazonS3"/> made with
/// <see cref="DispatchProxy"/>) that keeps objects in memory and checks what S3 checks.
/// </summary>
public sealed class S3StoreTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"capture-s3-{Guid.NewGuid():N}.mp4");
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(1_000_000);
    private readonly FakeS3 _s3;
    private readonly S3Store _store;

    public S3StoreTests()
    {
        File.WriteAllBytes(_file, _content);
        IAmazonS3 client = DispatchProxy.Create<IAmazonS3, FakeS3>();
        _s3 = (FakeS3)client;
        _store = new S3Store(new S3Address("recordings", "pc-17/"), endpoint: null, region: null, client) { PartSize = 300_000 };
    }

    public void Dispose()
    {
        _store.Dispose();
        File.Delete(_file);
    }

    [Fact]
    public void A_small_file_is_put_whole_with_its_sha256_and_only_if_the_name_is_free()
    {
        var store = new S3Store(new S3Address("recordings", "pc-17/"), null, null, _s3 as IAmazonS3);

        Assert.Equal(StoreOutcome.Stored, store.Store("take.mp4", Local(), default));

        PutObjectRequest put = Assert.IsType<PutObjectRequest>(Assert.Single(_s3.Requests));
        Assert.Equal(("recordings", "pc-17/take.mp4", "video/mp4", "*"), (put.BucketName, put.Key, put.ContentType, put.IfNoneMatch));
        Assert.Equal(ChecksumAlgorithm.SHA256, put.ChecksumAlgorithm);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(_content)), put.ChecksumSHA256); // S3 checks it
        Assert.Equal(Sha256(_content), put.Metadata["sha256"]);
        Assert.Equal(_content, _s3.Objects["pc-17/take.mp4"].Content);
        Assert.Equal(new StoredObject(_content.Length, Sha256(_content)), store.Find("take.mp4", default));
        Assert.Null(store.Find("take (2).mp4", default));
        Assert.Null(store.Sha256Of("take.mp4", default)); // never downloaded

        Assert.Equal(StoreOutcome.NameTaken, store.Store("take.mp4", Local(), default)); // 412 Precondition Failed
    }

    [Fact]
    public void A_larger_file_goes_in_parts_each_with_its_sha256_and_is_made_only_by_completing_the_upload()
    {
        Assert.Equal(StoreOutcome.Stored, _store.Store("take.mp4", Local(), default));

        InitiateMultipartUploadRequest start = Assert.IsType<InitiateMultipartUploadRequest>(_s3.Requests[0]);
        Assert.Equal(("pc-17/take.mp4", "video/mp4", ChecksumAlgorithm.SHA256), (start.Key, start.ContentType, start.ChecksumAlgorithm));
        Assert.Equal(Sha256(_content), start.Metadata["sha256"]);

        UploadPartRequest[] parts = [.. _s3.Requests.OfType<UploadPartRequest>()];
        Assert.Equal([1, 2, 3, 4], parts.Select(part => part.PartNumber ?? 0));
        Assert.Equal([300_000L, 300_000, 300_000, 100_000], parts.Select(part => part.PartSize ?? 0));
        Assert.All(parts, part => Assert.Equal(ChecksumAlgorithm.SHA256, part.ChecksumAlgorithm));

        CompleteMultipartUploadRequest complete = Assert.IsType<CompleteMultipartUploadRequest>(_s3.Requests[^1]);
        Assert.Equal("*", complete.IfNoneMatch);
        Assert.Equal(parts.Select(part => part.ChecksumSHA256), complete.PartETags.Select(part => part.ChecksumSHA256));
        Assert.Equal(_content, _s3.Objects["pc-17/take.mp4"].Content);
        Assert.Empty(_s3.Aborted);
    }

    [Fact]
    public void A_name_taken_by_the_time_the_upload_completes_is_left_alone_and_the_upload_abandoned()
    {
        _s3.Objects["pc-17/take.mp4"] = new FakeS3.Stored([1, 2, 3], null);
        Assert.Equal(new StoredObject(3, null), _store.Find("take.mp4", default)); // put there by something else: no sha256

        Assert.Equal(StoreOutcome.NameTaken, _store.Store("take.mp4", Local(), default));

        Assert.Equal([1, 2, 3], _s3.Objects["pc-17/take.mp4"].Content);
        Assert.Single(_s3.Aborted);
    }

    [Fact]
    public void A_local_file_that_is_not_the_one_expected_never_gets_its_last_part_sent()
    {
        Assert.Throws<LocalFileChangedException>(() => _store.Store("take.mp4", Local() with { Sha256 = Sha256([1]) }, default));

        Assert.Equal(3, _s3.Requests.OfType<UploadPartRequest>().Count());
        Assert.Empty(_s3.Requests.OfType<CompleteMultipartUploadRequest>());
        Assert.Single(_s3.Aborted);
        Assert.Empty(_s3.Objects);
    }

    [Fact]
    public void A_failure_is_said_without_the_signature_and_the_upload_is_abandoned()
    {
        _s3.Failure = request => request is UploadPartRequest { PartNumber: 2 }
            ? new AmazonS3Exception("Access Denied for https://recordings.s3.amazonaws.com/pc-17/take.mp4?partNumber=2&X-Amz-Credential=AKIA%2Fhush&X-Amz-Signature=hush1234", ErrorType.Sender, "AccessDenied", "req-1", HttpStatusCode.Forbidden)
            : null;

        StoreException failure = Assert.Throws<StoreException>(() => _store.Store("take.mp4", Local(), default));

        Assert.StartsWith("403 AccessDenied (access denied: the credentials need s3:ListBucket", failure.Message);
        Assert.Contains("https://recordings.s3.amazonaws.com/pc-17/take.mp4", failure.Message);
        Assert.DoesNotContain("hush", failure.Message);
        Assert.Single(_s3.Aborted);
    }

    [Fact]
    public void The_bucket_can_be_reached_when_asking_for_an_object_that_is_not_there_is_answered_not_found()
    {
        Assert.Null(_store.Reach(default));
        Assert.Equal("pc-17/.capture-reach-test", Assert.IsType<GetObjectMetadataRequest>(Assert.Single(_s3.Requests)).Key);

        _s3.Failure = _ => new AmazonClientException("Failed to resolve AWS credentials. The credential providers used to search for credentials returned the following errors:\n...");
        Assert.Equal("Failed to resolve AWS credentials. The credential providers used to search for credentials returned the following errors:", _store.Reach(default));
    }

    [Fact]
    public void At_startup_it_writes_an_empty_object_only_if_its_name_is_free_and_deletes_it_again()
    {
        Assert.Null(_store.Check(default));
        var put = Assert.IsType<PutObjectRequest>(_s3.Requests[1]); // after the question that sees the bucket can be reached
        Assert.StartsWith("pc-17/" + RecordingStores.WriteProbePrefix, put.Key);
        Assert.Equal("*", put.IfNoneMatch);
        Assert.Equal(put.Key, Assert.IsType<DeleteObjectRequest>(_s3.Requests[2]).Key);
        Assert.Empty(_s3.Objects);

        // A new name each time: one left behind does not stand in the way.
        Assert.Null(_store.Check(default));
        Assert.NotEqual(put.Key, _s3.Requests.OfType<PutObjectRequest>().Last().Key);
    }

    [Fact]
    public void At_startup_a_missing_bucket_or_credentials_that_may_only_read_are_told()
    {
        // Asking for an object says 404 whether the bucket is there or not; writing one does not.
        _s3.Failure = request => request is PutObjectRequest ? new AmazonS3Exception("The specified bucket does not exist", ErrorType.Sender, "NoSuchBucket", "req", HttpStatusCode.NotFound) : null;
        Assert.Equal("404 NoSuchBucket (no such bucket): The specified bucket does not exist", _store.Check(default));

        _s3.Failure = request => request is PutObjectRequest ? new AmazonS3Exception("Access Denied", ErrorType.Sender, "AccessDenied", "req", HttpStatusCode.Forbidden) : null;
        Assert.StartsWith("403 AccessDenied (access denied", _store.Check(default));
        Assert.DoesNotContain(_s3.Requests, request => request is DeleteObjectRequest);
    }

    [Fact]
    public void At_startup_credentials_that_may_write_but_not_delete_are_enough()
    {
        _s3.Failure = request => request is DeleteObjectRequest ? new AmazonS3Exception("Access Denied", ErrorType.Sender, "AccessDenied", "req", HttpStatusCode.Forbidden) : null;
        Assert.Null(_store.Check(default));
        Assert.StartsWith("pc-17/" + RecordingStores.WriteProbePrefix, Assert.Single(_s3.Objects).Key); // left, and the log says so
    }

    [Fact]
    public void Event_logs_are_put_and_read_back_and_replace_one_of_their_name()
    {
        _store.StoreLog("take.events.json", [1, 2], default);
        _store.StoreLog("take.events.json", [3, 4], default);

        PutObjectRequest put = Assert.IsType<PutObjectRequest>(_s3.Requests[^1]);
        Assert.Equal(("pc-17/take.events.json", "application/json", null), (put.Key, put.ContentType, put.IfNoneMatch));
        Assert.Equal(Convert.ToBase64String(SHA256.HashData([3, 4])), put.ChecksumSHA256);
        Assert.Equal([3, 4], _store.ReadLog("take.events.json", default));
        Assert.Null(_store.ReadLog("take (2).events.json", default));
    }

    [Fact]
    public void Stopping_cancels_the_upload()
    {
        using var cancel = new CancellationTokenSource();
        _s3.Failure = request =>
        {
            if (request is UploadPartRequest { PartNumber: 2 })
            {
                cancel.Cancel();
                return new TaskCanceledException();
            }

            return null;
        };

        Assert.Throws<OperationCanceledException>(() => _store.Store("take.mp4", Local(), cancel.Token));
        Assert.Single(_s3.Aborted); // given a second to abandon it
    }

    [Fact]
    public void It_says_where_it_goes_without_anything_secret()
    {
        Assert.Equal(("s3://recordings/pc-17/", "s3://recordings/pc-17/take.mp4", "Amazon S3"), (_store.Description, _store.Where("take.mp4"), _store.Kind));
        using var compatible = new S3Store(new S3Address("recordings", string.Empty), new Uri("https://s3.eu-central-003.backblazeb2.com/some/path"), "eu-central-003", _s3 as IAmazonS3);
        Assert.Equal(("s3://recordings/", "S3-compatible storage at https://s3.eu-central-003.backblazeb2.com"), (compatible.Description, compatible.Kind));
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private LocalRecording Local() => new(_file, _content.Length, Sha256(_content), "video/mp4");

    /// <summary>
    /// Stands in for S3's client: the calls the store makes, on objects in memory. A PUT or a part
    /// whose x-amz-checksum-sha256 does not match what it carries is refused, as S3 refuses it; so is
    /// a PUT or a completion with If-None-Match: * to a name that is taken (412). Any other call
    /// fails the test. Public, as <see cref="DispatchProxy"/> needs.
    /// </summary>
    public class FakeS3 : DispatchProxy
    {
        private readonly Dictionary<string, List<(int Number, byte[] Content)>> _uploads = [];

        /// <summary>The objects, by key.</summary>
        public Dictionary<string, Stored> Objects { get; } = [];

        /// <summary>Every request, in order.</summary>
        public List<AmazonWebServiceRequest> Requests { get; } = [];

        /// <summary>The uploads abandoned.</summary>
        public List<string> Aborted { get; } = [];

        /// <summary>An exception to throw for a request, or null to carry it out.</summary>
        public Func<AmazonWebServiceRequest, Exception?>? Failure { get; set; }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "Dispose")
            {
                return null;
            }

            var request = (AmazonWebServiceRequest)args![0]!;
            Requests.Add(request);
            if (Failure?.Invoke(request) is { } failure)
            {
                return targetMethod.Name switch
                {
                    "PutObjectAsync" => Task.FromException<PutObjectResponse>(failure),
                    "UploadPartAsync" => Task.FromException<UploadPartResponse>(failure),
                    "GetObjectMetadataAsync" => Task.FromException<GetObjectMetadataResponse>(failure),
                    "InitiateMultipartUploadAsync" => Task.FromException<InitiateMultipartUploadResponse>(failure),
                    "CompleteMultipartUploadAsync" => Task.FromException<CompleteMultipartUploadResponse>(failure),
                    "DeleteObjectAsync" => Task.FromException<DeleteObjectResponse>(failure),
                    _ => throw failure,
                };
            }

            return request switch
            {
                PutObjectRequest put => Task.FromResult(Put(put)),
                GetObjectMetadataRequest head => Task.FromResult(Head(head)),
                GetObjectRequest get => Task.FromResult(Get(get)),
                InitiateMultipartUploadRequest start => Task.FromResult(Start(start)),
                UploadPartRequest part => Task.FromResult(Part(part)),
                CompleteMultipartUploadRequest complete => Task.FromResult(Complete(complete)),
                AbortMultipartUploadRequest abort => Task.FromResult(Abort(abort)),
                DeleteObjectRequest delete => Task.FromResult(Delete(delete)),
                _ => throw new NotSupportedException($"The store is not expected to call {targetMethod.Name}."),
            };
        }

        private static byte[] Read(Stream stream)
        {
            using var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }

        private static AmazonS3Exception Error(HttpStatusCode status, string code) => new($"{code}", ErrorType.Sender, code, "req", status);

        private static void CheckSum(string? checksum, byte[] content)
        {
            if (checksum != Convert.ToBase64String(SHA256.HashData(content)))
            {
                throw Error(HttpStatusCode.BadRequest, "BadDigest");
            }
        }

        private PutObjectResponse Put(PutObjectRequest put)
        {
            byte[] content = Read(put.InputStream);
            CheckSum(put.ChecksumSHA256, content);
            if (put.IfNoneMatch == "*" && Objects.ContainsKey(put.Key))
            {
                throw Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            }

            Objects[put.Key] = new Stored(content, put.Metadata["sha256"]);
            return new PutObjectResponse();
        }

        private GetObjectMetadataResponse Head(GetObjectMetadataRequest head)
        {
            if (!Objects.TryGetValue(head.Key, out Stored? found))
            {
                throw Error(HttpStatusCode.NotFound, "NotFound");
            }

            var response = new GetObjectMetadataResponse { ContentLength = found.Content.Length };
            if (found.Sha256 is not null)
            {
                response.Metadata.Add("sha256", found.Sha256);
            }

            return response;
        }

        private GetObjectResponse Get(GetObjectRequest get) =>
            Objects.TryGetValue(get.Key, out Stored? found)
                ? new GetObjectResponse { ResponseStream = new MemoryStream(found.Content) }
                : throw Error(HttpStatusCode.NotFound, "NoSuchKey");

        private InitiateMultipartUploadResponse Start(InitiateMultipartUploadRequest start)
        {
            string id = $"upload-{_uploads.Count + 1}";
            _uploads[id] = [];
            return new InitiateMultipartUploadResponse { UploadId = id, Key = start.Key };
        }

        private UploadPartResponse Part(UploadPartRequest part)
        {
            byte[] content = Read(part.InputStream);
            CheckSum(part.ChecksumSHA256, content);
            _uploads[part.UploadId].Add((part.PartNumber ?? 0, content));
            return new UploadPartResponse { ETag = $"\"etag-{part.PartNumber}\"", ChecksumSHA256 = part.ChecksumSHA256 };
        }

        private CompleteMultipartUploadResponse Complete(CompleteMultipartUploadRequest complete)
        {
            if (complete.IfNoneMatch == "*" && Objects.ContainsKey(complete.Key))
            {
                throw Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            }

            byte[] content = [.. _uploads[complete.UploadId].OrderBy(part => part.Number).SelectMany(part => part.Content)];
            var start = (InitiateMultipartUploadRequest)Requests.First(request => request is InitiateMultipartUploadRequest started && started.Key == complete.Key);
            Objects[complete.Key] = new Stored(content, start.Metadata["sha256"]);
            _uploads.Remove(complete.UploadId);
            return new CompleteMultipartUploadResponse();
        }

        private DeleteObjectResponse Delete(DeleteObjectRequest delete)
        {
            Objects.Remove(delete.Key);
            return new DeleteObjectResponse();
        }

        private AbortMultipartUploadResponse Abort(AbortMultipartUploadRequest abort)
        {
            Aborted.Add(abort.UploadId);
            _uploads.Remove(abort.UploadId);
            return new AbortMultipartUploadResponse();
        }

        /// <summary>An object, and the sha256 metadata stored with it.</summary>
        public sealed record Stored(byte[] Content, string? Sha256);
    }
}
