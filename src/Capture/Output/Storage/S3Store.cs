using System.Net;
using System.Security.Cryptography;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Capture.Output.Storage;

/// <summary>
/// A bucket of Amazon S3, or of S3-compatible storage (--s3-endpoint: MinIO, Wasabi, Cloudflare R2,
/// Backblaze B2), as --copy-to's destination: <c>s3://bucket/prefix</c>.
/// <para>
/// The credentials are the AWS SDK's own (its default chain: AWS_ACCESS_KEY_ID and
/// AWS_SECRET_ACCESS_KEY, a profile, or the role of the instance), never an option. With an
/// endpoint the bucket is addressed by path (<c>https://endpoint/bucket/key</c>), as such storage
/// expects.
/// </para>
/// <para>
/// A file up to <see cref="PartSize"/> is stored with one PUT; a larger one as a multipart upload
/// of parts that size (bigger for a file of more than 10,000 parts). Each request carries the
/// SHA-256 of what it sends (<c>x-amz-checksum-sha256</c>), which S3 checks before it takes it.
/// The file's own SHA-256 is checked as it is read (<see cref="VerifyingFileStream"/>), before the
/// last part goes, and kept with the object as its metadata <c>sha256</c>, from which
/// <see cref="Find"/> tells a recording that is there already. The object is only made by the last
/// request (the PUT, or completing the upload), with <c>If-None-Match: *</c>, so it never replaces
/// another: S3 answers 412, and the name is taken. An upload that does not complete is abandoned
/// (AbortMultipartUpload); one cut off by stopping may be left for the bucket's lifecycle rule to
/// clear.
/// </para>
/// </summary>
internal sealed class S3Store : IRecordingStore
{
    /// <summary>The metadata the file's SHA-256 is kept in, as lower-case hex: x-amz-meta-sha256.</summary>
    internal const string Sha256Metadata = "sha256";

    /// <summary>The name looked for to see whether the bucket can be reached: never there, so S3 answers 404.</summary>
    internal const string ProbeName = ".capture-reach-test";

    /// <summary>S3's most parts in one upload.</summary>
    private const int MaxParts = 10_000;

    private readonly S3Address _address;
    private readonly Uri? _endpoint;
    private readonly IAmazonS3 _client;

    /// <param name="endpoint">--s3-endpoint, for S3-compatible storage; null for Amazon S3.</param>
    /// <param name="region">--s3-region; null for the SDK's own (AWS_REGION, the profile's).</param>
    /// <param name="client">The S3 client: one made from the endpoint and region, unless a test gives its own.</param>
    public S3Store(S3Address address, Uri? endpoint, string? region, IAmazonS3? client = null)
    {
        _address = address;
        _endpoint = endpoint;
        _client = client ?? CreateClient(endpoint, region);
    }

    /// <summary>The size of each part of a multipart upload, and the largest file sent in one PUT. Each part is held in memory as it is sent.</summary>
    internal int PartSize { get; init; } = 16 << 20;

    /// <inheritdoc/>
    public string Description => _address.Description;

    /// <inheritdoc/>
    public string Kind => _endpoint is null ? "Amazon S3" : $"S3-compatible storage at {StoreOptions.Describe(_endpoint)}";

    /// <inheritdoc/>
    public string Where(string name) => Description + name;

    /// <inheritdoc/>
    public string? Check(CancellationToken cancel) =>
        RecordingStores.CheckByWriting(
            this,
            probe => Call(cancel, () => Wait(_client.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = _address.Bucket,
                    Key = Key(probe),
                    InputStream = new MemoryStream([], writable: false),
                    ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
                    ChecksumSHA256 = Convert.ToBase64String(SHA256.HashData([])),
                    IfNoneMatch = "*", // as recordings are: a service that refuses the header says so now
                },
                cancel))),
            probe => Call(cancel, () => Wait(_client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _address.Bucket, Key = Key(probe) }, cancel))),
            cancel);

    /// <inheritdoc/>
    public string? Reach(CancellationToken cancel)
    {
        try
        {
            _ = Find(ProbeName, cancel);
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
                GetObjectMetadataResponse found = Wait(_client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _address.Bucket, Key = Key(name) }, cancel));
                return new StoredObject(found.ContentLength, found.Metadata?[Sha256Metadata]);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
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
                using GetObjectResponse found = Wait(_client.GetObjectAsync(new GetObjectRequest { BucketName = _address.Bucket, Key = Key(name) }, cancel));
                using var content = new MemoryStream();
                found.ResponseStream.CopyToAsync(content, cancel).GetAwaiter().GetResult();
                return content.ToArray();
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    /// <inheritdoc/>
    public StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel)
    {
        using var input = new VerifyingFileStream(file);
        try
        {
            return Call(cancel, () => file.Bytes <= PartSize ? PutWhole(name, file, input, cancel) : PutInParts(name, file, input, cancel));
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
            var request = new PutObjectRequest
            {
                BucketName = _address.Bucket,
                Key = Key(name),
                InputStream = new MemoryStream(content, writable: false),
                ContentType = RecordingStores.ContentTypeOf(name),
                ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
                ChecksumSHA256 = Convert.ToBase64String(SHA256.HashData(content)),
            };
            return Wait(_client.PutObjectAsync(request, cancel));
        });

    /// <inheritdoc/>
    public void Dispose() => _client.Dispose();

    /// <summary>The client for the endpoint and region given, with the SDK's own credentials.</summary>
    internal static AmazonS3Client CreateClient(Uri? endpoint, string? region)
    {
        var config = new AmazonS3Config();
        if (endpoint is not null)
        {
            config.ServiceURL = endpoint.ToString();
            config.ForcePathStyle = true;
            if (region is not null)
            {
                config.AuthenticationRegion = region;
            }
        }
        else if (region is not null)
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        try
        {
            return new AmazonS3Client(config);
        }
        catch (AmazonClientException ex)
        {
            throw new ArgumentException($"Amazon S3 cannot be used: {StoreErrors.FirstLine(ex.Message)} Give --s3-region, or set AWS_REGION or a region in the AWS profile.", ex);
        }
    }

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static string Base64(string hex) => Convert.ToBase64String(Convert.FromHexString(hex));

    private static MetadataCollection WithSha256(MetadataCollection metadata, string sha256)
    {
        metadata[Sha256Metadata] = sha256.ToLowerInvariant();
        return metadata;
    }

    private string Key(string name) => _address.Prefix + name;

    /// <summary>A small file, read whole and sent in one PUT that only makes the object if the name is free.</summary>
    private StoreOutcome PutWhole(string name, LocalRecording file, VerifyingFileStream input, CancellationToken cancel)
    {
        byte[] content = new byte[file.Bytes];
        input.ReadExactly(content); // checked against its SHA-256 as it is read
        var request = new PutObjectRequest
        {
            BucketName = _address.Bucket,
            Key = Key(name),
            InputStream = new MemoryStream(content, writable: false),
            ContentType = file.ContentType,
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
            ChecksumSHA256 = Base64(file.Sha256),
            IfNoneMatch = "*",
        };
        WithSha256(request.Metadata, file.Sha256);
        try
        {
            Wait(_client.PutObjectAsync(request, cancel));
            return StoreOutcome.Stored;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return StoreOutcome.NameTaken;
        }
    }

    /// <summary>A larger file, sent in parts, each held in memory with its own SHA-256; completing the upload makes the object, only if the name is free.</summary>
    private StoreOutcome PutInParts(string name, LocalRecording file, VerifyingFileStream input, CancellationToken cancel)
    {
        string key = Key(name);
        var start = new InitiateMultipartUploadRequest
        {
            BucketName = _address.Bucket,
            Key = key,
            ContentType = file.ContentType,
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
        };
        WithSha256(start.Metadata, file.Sha256);
        string uploadId = Wait(_client.InitiateMultipartUploadAsync(start, cancel)).UploadId;
        bool completed = false;
        try
        {
            long partSize = Math.Max(PartSize, (file.Bytes + MaxParts - 1) / MaxParts);
            byte[] buffer = new byte[partSize];
            var parts = new List<PartETag>();
            for (long offset = 0; offset < file.Bytes; offset += partSize)
            {
                int size = (int)Math.Min(partSize, file.Bytes - offset);
                input.ReadExactly(buffer, 0, size); // the last part is checked against the file's SHA-256 before it goes
                string checksum = Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, size)));
                int number = parts.Count + 1;
                UploadPartResponse sent = Wait(_client.UploadPartAsync(
                    new UploadPartRequest
                    {
                        BucketName = _address.Bucket,
                        Key = key,
                        UploadId = uploadId,
                        PartNumber = number,
                        PartSize = size,
                        InputStream = new MemoryStream(buffer, 0, size, writable: false),
                        ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
                        ChecksumSHA256 = checksum,
                    },
                    cancel));
                parts.Add(new PartETag { PartNumber = number, ETag = sent.ETag, ChecksumSHA256 = checksum });
            }

            if (!input.Verified)
            {
                throw input.Mismatch();
            }

            try
            {
                Wait(_client.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest { BucketName = _address.Bucket, Key = key, UploadId = uploadId, PartETags = parts, IfNoneMatch = "*" },
                    cancel));
                completed = true;
                return StoreOutcome.Stored;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return StoreOutcome.NameTaken;
            }
        }
        finally
        {
            if (!completed)
            {
                Abandon(key, uploadId, cancel);
            }
        }
    }

    /// <summary>Abandons an upload that was not completed, so that its parts are not kept; given a second when stopping.</summary>
    private void Abandon(string key, string uploadId, CancellationToken cancel)
    {
        using CancellationTokenSource limit = cancel.IsCancellationRequested ? new CancellationTokenSource(TimeSpan.FromSeconds(1)) : CancellationTokenSource.CreateLinkedTokenSource(cancel);
        try
        {
            Wait(_client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _address.Bucket, Key = key, UploadId = uploadId }, limit.Token));
        }
        catch (Exception ex)
        {
            Log.Debug($"The unfinished upload of {Where(key[_address.Prefix.Length..])} could not be abandoned: {StoreErrors.FirstLine(ex.Message)}");
        }
    }

    /// <summary>
    /// Runs a call to S3: cancelled when stopping, and with what S3 or the SDK said made into a
    /// <see cref="StoreException"/> without anything secret in it.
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
        catch (AmazonS3Exception ex)
        {
            string what = ex.StatusCode switch
            {
                HttpStatusCode.Forbidden => " (access denied: the credentials need s3:ListBucket on the bucket, and s3:GetObject, s3:PutObject and s3:AbortMultipartUpload on the prefix)",
                HttpStatusCode.NotFound => " (no such bucket)",
                _ => string.Empty,
            };
            throw new StoreException(StoreErrors.FirstLine($"{(int)ex.StatusCode} {ex.ErrorCode}{what}: {ex.Message}"), ex);
        }
        catch (Exception ex) when (ex is AmazonClientException or HttpRequestException or TaskCanceledException or IOException and not LocalFileChangedException and not StoreException)
        {
            string inner = ex.InnerException is { } cause && cause.Message != ex.Message ? $" ({StoreErrors.FirstLine(cause.Message)})" : string.Empty;
            throw new StoreException($"{StoreErrors.FirstLine(ex.Message)}{inner}", ex);
        }
    }
}
