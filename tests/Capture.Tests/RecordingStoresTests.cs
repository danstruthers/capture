using Capture.Output.Storage;

namespace Capture.Tests;

/// <summary>
/// Which store --copy-to makes (<see cref="RecordingStores.Create"/>), with the credentials the
/// environment gives, read through a stand-in for the environment. Nothing here connects anywhere.
/// </summary>
public sealed class RecordingStoresTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("capture-stores-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_folder_or_a_share_is_written_to_as_a_folder()
    {
        using IRecordingStore? none = RecordingStores.Create(Load());
        Assert.Null(none);

        using IRecordingStore folder = RecordingStores.Create(Load("--copy-to", @"D:\Archive"))!;
        Assert.Equal((typeof(FileSystemStore), @"D:\Archive", "a folder"), (folder.GetType(), folder.Description, folder.Kind));

        using IRecordingStore share = RecordingStores.Create(Load("--copy-to", @"\\fileserver\recordings\pcs"))!;
        Assert.Equal((typeof(FileSystemStore), "a share"), (share.GetType(), share.Kind));
    }

    [Fact]
    public void Another_account_for_a_share_needs_its_password_from_the_environment()
    {
        Options options = Load("--copy-to", @"\\fileserver\recordings\pcs", "--copy-user", @"FILESERVER\recorder");

        ArgumentException refused = Assert.Throws<ArgumentException>(() => RecordingStores.Create(options, _ => null));
        Assert.Contains("--copy-user needs the account's password in the CAPTURE_COPY_PASSWORD environment variable", refused.Message);

        using IRecordingStore store = RecordingStores.Create(options, name => name == "CAPTURE_COPY_PASSWORD" ? "hush" : null)!;
        Assert.Equal((typeof(FileSystemStore), @"\\fileserver\recordings\pcs"), (store.GetType(), store.Description));
    }

    [Fact]
    public void Cloud_storage_is_written_to_by_the_store_of_its_kind()
    {
        using IRecordingStore s3 = RecordingStores.Create(Load("--copy-to", "s3://recordings/pcs", "--s3-region", "eu-west-1"), _ => null)!;
        Assert.Equal((typeof(S3Store), "s3://recordings/pcs/", "Amazon S3"), (s3.GetType(), s3.Description, s3.Kind));

        using IRecordingStore minio = RecordingStores.Create(Load("--copy-to", "s3://recordings", "--s3-endpoint", "http://minio.local:9000"), _ => null)!;
        Assert.Equal("S3-compatible storage at http://minio.local:9000", minio.Kind);

        using IRecordingStore azure = RecordingStores.Create(
            Load("--copy-to", "azure://pcrecordings/screens/pcs"),
            name => name == RecordingStores.AzureSasVariable ? "?sv=2025-01-05&sp=rcw&sig=hush" : null)!;
        Assert.Equal((typeof(AzureBlobStore), "https://pcrecordings.blob.core.windows.net/screens/pcs/"), (azure.GetType(), azure.Description));

        using IRecordingStore azureIdentity = RecordingStores.Create(Load("--copy-to", "azure://pcrecordings/screens"), _ => null)!; // DefaultAzureCredential
        Assert.Equal("Azure Blob Storage", azureIdentity.Kind);

        using IRecordingStore gcs = RecordingStores.Create(Load("--copy-to", "gs://pc-recordings/pcs"), _ => null)!; // its credentials are looked for when it is first used
        Assert.Equal((typeof(GcsStore), "gs://pc-recordings/pcs/"), (gcs.GetType(), gcs.Description));
    }

    [Fact]
    public void Each_file_is_stored_with_its_media_type()
    {
        Assert.Equal("video/mp4", RecordingStores.ContentTypeOf("take.mp4"));
        Assert.Equal("application/json", RecordingStores.ContentTypeOf("take.events.json"));
        Assert.Equal("application/octet-stream", RecordingStores.ContentTypeOf("take.mp4.enc"));
        Assert.Equal("application/octet-stream", RecordingStores.ContentTypeOf("take.events.json.enc"));
    }

    [Fact]
    public void Secrets_are_taken_out_of_what_is_said()
    {
        Assert.Equal(
            "403 at https://host/c/b and https://other/x key AccountKey=(hidden); (hidden) and sig=(hidden)", // a query string runs to the next space
            StoreErrors.Redact("403 at https://host/c/b?sv=1&sig=abc and https://other/x#frag, key AccountKey=a1b2==; exact-secret and sig=zzz", "exact-secret", null));
        Assert.Equal("first line", StoreErrors.FirstLine("first line\nRequestId: 123\nHeaders: ..."));
        Assert.Equal("no details", StoreErrors.FirstLine("\n"));
    }

    private Options Load(params string[] args)
    {
        string config = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(config, "{}");
        return Options.Load(["--config", config, .. args]);
    }
}
