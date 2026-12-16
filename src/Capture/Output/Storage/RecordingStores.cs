using System.Runtime.CompilerServices;

namespace Capture.Output.Storage;

/// <summary>
/// Makes the store --copy-to names (<see cref="IRecordingStore"/>), with the credentials the
/// environment gives. Each kind of store is made in a method of its own, so that only the SDK of
/// the store chosen is ever loaded: a folder or a share loads none.
/// </summary>
internal static class RecordingStores
{
    /// <summary>The environment variable that holds the password of --copy-user.</summary>
    public const string SharePasswordVariable = "CAPTURE_COPY_PASSWORD";

    /// <summary>The environment variable that holds a SAS for Azure Blob Storage.</summary>
    public const string AzureSasVariable = "CAPTURE_AZURE_SAS";

    /// <summary>The environment variable that holds a connection string of an Azure storage account.</summary>
    public const string AzureConnectionStringVariable = "CAPTURE_AZURE_CONNECTION_STRING";

    /// <summary>What the empty object a cloud store writes at startup, to see that it can, is called before its own part.</summary>
    internal const string WriteProbePrefix = ".capture-write-test-";

    /// <summary>
    /// A cloud store's <see cref="IRecordingStore.Check"/>: that it can be reached
    /// (<see cref="IRecordingStore.Reach"/>), then that it can write, by writing an empty object of a
    /// new name, only if the name is free, as recordings are written. That also tells a missing
    /// bucket from a missing object, which a question about an object cannot. The object is deleted
    /// again; a destination that lets objects be written but not deleted keeps it, and the log says so.
    /// </summary>
    /// <param name="write">Writes the empty object of this name, create-only; throws <see cref="StoreException"/> saying why it cannot.</param>
    /// <param name="delete">Deletes it; throws <see cref="StoreException"/> saying why it cannot.</param>
    internal static string? CheckByWriting(IRecordingStore store, Action<string> write, Action<string> delete, CancellationToken cancel)
    {
        if (store.Reach(cancel) is { } unreachable)
        {
            return unreachable;
        }

        string probe = WriteProbePrefix + Guid.NewGuid().ToString("N"); // new each time: a store may refuse to replace an object
        try
        {
            write(probe);
        }
        catch (StoreException ex)
        {
            return ex.Message;
        }

        try
        {
            delete(probe);
        }
        catch (StoreException ex)
        {
            Log.Info($"{store.Where(probe)}, written to see that recordings can be, cannot be deleted again ({ex.Message}); it can be deleted by hand.");
        }

        return null;
    }

    /// <summary>
    /// The store for --copy-to, or null without one. Throws <see cref="ArgumentException"/>, saying
    /// what is wrong and without any secret, when the credentials the environment gives cannot be
    /// used: --copy-user without its password, or an Azure connection string of another account.
    /// </summary>
    /// <param name="environment">Reads an environment variable: <see cref="Environment.GetEnvironmentVariable(string)"/>, unless a test says otherwise.</param>
    public static IRecordingStore? Create(Options options, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        return options.CopyTo switch
        {
            null => null,
            FolderAddress folder => CreateFolder(folder, options.CopyUser, environment),
            S3Address s3 => CreateS3(s3, options.S3Endpoint, options.S3Region),
            AzureBlobAddress azure => CreateAzure(azure, environment(AzureSasVariable), environment(AzureConnectionStringVariable)),
            GcsAddress gcs => CreateGcs(gcs),
            _ => throw new ArgumentException("--copy-to names a destination this program cannot write to."),
        };
    }

    /// <summary>The media type a store keeps with a file of this name.</summary>
    public static string ContentTypeOf(string name) =>
        EncryptedFile.IsEncrypted(name) ? "application/octet-stream"
        : name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json"
        : name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4"
        : "application/octet-stream";

    private static FileSystemStore CreateFolder(FolderAddress folder, string? user, Func<string, string?> environment)
    {
        if (user is null)
        {
            return new FileSystemStore(folder.Path);
        }

        string? password = environment(SharePasswordVariable);
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException($"--copy-user needs the account's password in the {SharePasswordVariable} environment variable.");
        }

        return new FileSystemStore(folder.Path, new ShareLogin(folder.Share!, user, password, WindowsShareConnector.Instance));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IRecordingStore CreateS3(S3Address address, Uri? endpoint, string? region) => new S3Store(address, endpoint, region);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IRecordingStore CreateAzure(AzureBlobAddress address, string? sas, string? connectionString) => AzureBlobStore.Create(address, sas, connectionString);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IRecordingStore CreateGcs(GcsAddress address) => new GcsStore(address);
}
