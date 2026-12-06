using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Capture.Output;
using Capture.Output.Storage;
using Google.Cloud.Storage.V1;

namespace Capture.Tests;

/// <summary>
/// The cloud stores against the real services, run only when the environment names somewhere to
/// test against (<see cref="Needs.S3"/>, <see cref="Needs.AzureBlobStorage"/>,
/// <see cref="Needs.GoogleCloudStorage"/>; see docs/development.md), and skipped otherwise. Each run
/// works under a prefix of its own (<c>capture-test-&lt;guid&gt;/</c>) below the one given, and
/// deletes what it stored there when it is done.
/// </summary>
public sealed class CloudStorageTests : IDisposable
{
    private readonly string _local = Directory.CreateTempSubdirectory("capture-cloud-").FullName;
    private readonly string _run = $"capture-test-{Guid.NewGuid():N}/";

    public void Dispose() => Directory.Delete(_local, recursive: true);

    [FactNeeding(Needs.S3)]
    public void A_recording_is_moved_to_s3_in_parts_and_checked_there()
    {
        var given = (S3Address)StoreAddress.Parse(Environment.GetEnvironmentVariable("CAPTURE_TEST_S3")!);
        S3Address address = given with { Prefix = given.Prefix + _run };
        Uri? endpoint = Environment.GetEnvironmentVariable("CAPTURE_TEST_S3_ENDPOINT") is { Length: > 0 } url ? StoreOptions.ParseEndpoint(url) : null;
        string? region = Environment.GetEnvironmentVariable("CAPTURE_TEST_S3_REGION") is { Length: > 0 } name ? name : null;
        using AmazonS3Client cleanup = S3Store.CreateClient(endpoint, region);
        try
        {
            Exercise(() => new S3Store(address, endpoint, region) { PartSize = 5 << 20 }); // S3's smallest part
        }
        finally
        {
            ListObjectsV2Response listed = cleanup.ListObjectsV2Async(new ListObjectsV2Request { BucketName = address.Bucket, Prefix = address.Prefix }).GetAwaiter().GetResult();
            foreach (S3Object stored in listed.S3Objects ?? [])
            {
                cleanup.DeleteObjectAsync(address.Bucket, stored.Key).GetAwaiter().GetResult();
            }
        }
    }

    [FactNeeding(Needs.AzureBlobStorage)]
    public void A_recording_is_moved_to_azure_blob_storage_and_checked_there()
    {
        var given = (AzureBlobAddress)StoreAddress.Parse(Environment.GetEnvironmentVariable("CAPTURE_TEST_AZURE")!);
        AzureBlobAddress address = given with { Prefix = given.Prefix + _run };
        string? sas = Environment.GetEnvironmentVariable("CAPTURE_TEST_AZURE_SAS");
        BlobContainerClient cleanup = string.IsNullOrWhiteSpace(sas)
            ? new BlobContainerClient(address.ContainerUri, new DefaultAzureCredential())
            : new BlobContainerClient(address.ContainerUri, new AzureSasCredential(sas.Trim().TrimStart('?')));
        try
        {
            Exercise(() => AzureBlobStore.Create(address, sas, null));
        }
        finally
        {
            foreach (BlobItem blob in cleanup.GetBlobs(BlobTraits.None, BlobStates.None, address.Prefix, CancellationToken.None))
            {
                cleanup.DeleteBlobIfExists(blob.Name);
            }
        }
    }

    [FactNeeding(Needs.GoogleCloudStorage)]
    public void A_recording_is_moved_to_google_cloud_storage_and_checked_there()
    {
        var given = (GcsAddress)StoreAddress.Parse(Environment.GetEnvironmentVariable("CAPTURE_TEST_GCS")!);
        GcsAddress address = given with { Prefix = given.Prefix + _run };
        using StorageClient cleanup = StorageClient.Create();
        try
        {
            Exercise(() => new GcsStore(address) { PartSize = 1 << 20 });
        }
        finally
        {
            foreach (Google.Apis.Storage.v1.Data.Object stored in cleanup.ListObjects(address.Bucket, address.Prefix))
            {
                cleanup.DeleteObject(address.Bucket, stored.Name);
            }
        }
    }

    /// <summary>
    /// What every cloud store has to do: a recording is moved there, with its event log, and found
    /// there by its size and SHA-256; the name is never taken over; another file of that name gets
    /// a number.
    /// </summary>
    private void Exercise(Func<IRecordingStore> newStore)
    {
        var names = new RecordingNames(_local, "take.mp4", segmented: false, overwrite: false);
        string local = Recorded("take.mp4", 12_000_000);
        byte[] content = File.ReadAllBytes(local);
        byte[] log = File.ReadAllBytes(RecordingJournal.PathFor(local));

        using (var offload = new RecordingOffload(newStore(), OffloadMode.Move, _local, names.Makes, () => [], start: false))
        {
            offload.RunOnce();
            Assert.Equal((0, 1, null), (offload.GetStatus().Waiting, offload.GetStatus().Offloaded, offload.GetStatus().LastError));
        }

        Assert.False(File.Exists(local));
        using IRecordingStore store = newStore();
        Assert.Null(store.Reach(default));
        Assert.Equal(new StoredObject(content.Length, Sha256(content)), store.Find("take.mp4", default));
        Assert.Equal(log, store.ReadLog("take.events.json", default));

        File.WriteAllBytes(local, content);
        Assert.Equal(StoreOutcome.NameTaken, store.Store("take.mp4", new LocalRecording(local, content.Length, Sha256(content), "video/mp4"), default));

        File.Delete(local);
        string another = Recorded("take.mp4", 100_000);
        using (var offload = new RecordingOffload(newStore(), OffloadMode.Move, _local, names.Makes, () => [], start: false))
        {
            offload.RunOnce();
            Assert.EndsWith("take (2).mp4", offload.MovedTo(another)?.Path);
        }
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>A finished recording in the local folder: random bytes, with its event log finished as the recorder does it.</summary>
    private string Recorded(string name, int bytes)
    {
        string path = Path.Combine(_local, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(bytes));
        new RecordingJournal(path, "screen1", DateTimeOffset.Now).Finish(10);
        return path;
    }
}
