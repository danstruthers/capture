using System.Net;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Capture.Output.Storage;

/// <summary>
/// A container of Azure Blob Storage as --copy-to's destination:
/// <c>https://account.blob.core.windows.net/container/prefix</c>, or <c>azure://account/container/prefix</c>.
/// <para>
/// The credentials come from the environment, never from an option: a SAS
/// (<see cref="RecordingStores.AzureSasVariable"/>) or a connection string
/// (<see cref="RecordingStores.AzureConnectionStringVariable"/>), or else DefaultAzureCredential
/// (environment variables, a managed identity, Azure CLI or PowerShell sign-in, ...). A SAS or a
/// connection string never reaches the log, GET /health or an error: the addresses shown have no
/// query string, and every message is redacted (<see cref="StoreErrors.Redact"/>).
/// </para>
/// <para>
/// Each request carries a CRC-64 of what it sends, which Azure checks (transfer validation); the
/// file's SHA-256 is checked as it is read (<see cref="VerifyingFileStream"/>), before its last
/// bytes go, and kept as the blob's metadata <c>sha256</c>, from which <see cref="Find"/> tells a
/// recording that is there already. The blob is only made with <c>If-None-Match: *</c>, so it never
/// replaces another: Azure answers 409 or 412, and the name is taken.
/// </para>
/// </summary>
internal sealed class AzureBlobStore : IRecordingStore
{
    /// <summary>The metadata the file's SHA-256 is kept in, as lower-case hex.</summary>
    internal const string Sha256Metadata = "sha256";

    /// <summary>The error code of a request to a container that is not there.</summary>
    private const string ContainerNotFound = "ContainerNotFound";

    private readonly AzureBlobAddress _address;
    private readonly BlobContainerClient _container;
    private readonly string?[] _secrets;

    /// <param name="container">The container's client, with its credentials.</param>
    /// <param name="secrets">The SAS or connection string it was made with, never to be shown.</param>
    internal AzureBlobStore(AzureBlobAddress address, BlobContainerClient container, params string?[] secrets)
    {
        _address = address;
        _container = container;
        _secrets = secrets;
    }

    /// <summary>The size of each block of a larger file, and the largest file sent in one request.</summary>
    internal int PartSize { get; init; } = 16 << 20;

    /// <inheritdoc/>
    public string Description => _address.Description;

    /// <inheritdoc/>
    public string Kind => "Azure Blob Storage";

    /// <inheritdoc/>
    public string Where(string name) => Description + name;

    /// <summary>
    /// The store for the address, with the credentials the environment gives: a SAS, a connection
    /// string (of the same account), or else DefaultAzureCredential. Throws
    /// <see cref="ArgumentException"/>, without the secret, for a connection string that cannot be
    /// used or both being set.
    /// </summary>
    public static AzureBlobStore Create(AzureBlobAddress address, string? sas, string? connectionString)
    {
        var options = new BlobClientOptions();
        if (!string.IsNullOrWhiteSpace(sas) && !string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException($"{RecordingStores.AzureSasVariable} and {RecordingStores.AzureConnectionStringVariable} are both set; set one of them.");
        }

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            BlobContainerClient container;
            try
            {
                container = new BlobContainerClient(connectionString.Trim(), address.Container, options);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                throw new ArgumentException($"{RecordingStores.AzureConnectionStringVariable} is not a connection string of an Azure storage account."); // not its message: it may quote the string
            }

            if (!string.Equals(container.AccountName, address.Account, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"{RecordingStores.AzureConnectionStringVariable} is for another storage account than {address.Account}, which --copy-to names.");
            }

            return new AzureBlobStore(address, container, connectionString, connectionString.Trim());
        }

        if (!string.IsNullOrWhiteSpace(sas))
        {
            string token = sas.Trim().TrimStart('?');
            return new AzureBlobStore(address, new BlobContainerClient(address.ContainerUri, new AzureSasCredential(token), options), sas, token);
        }

        return new AzureBlobStore(address, new BlobContainerClient(address.ContainerUri, DefaultCredential(), options));
    }

    /// <inheritdoc/>
    public string? Check(CancellationToken cancel) =>
        RecordingStores.CheckByWriting(
            this,
            probe => Call(cancel, () => Wait(_container.GetBlobClient(BlobName(probe)).UploadAsync(
                new MemoryStream([], writable: false),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                cancel))),
            probe => Call(cancel, () => Wait(_container.GetBlobClient(BlobName(probe)).DeleteAsync(cancellationToken: cancel))),
            cancel);

    /// <inheritdoc/>
    public string? Reach(CancellationToken cancel)
    {
        try
        {
            Call(cancel, () =>
            {
                try
                {
                    return Wait(_container.GetBlobClient(_address.Prefix + S3Store.ProbeName).GetPropertiesAsync(cancellationToken: cancel));
                }
                catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound && ex.ErrorCode != ContainerNotFound)
                {
                    return null; // the container is there
                }
            });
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
                BlobProperties found = Wait(_container.GetBlobClient(BlobName(name)).GetPropertiesAsync(cancellationToken: cancel)).Value;
                string? sha256 = found.Metadata?.FirstOrDefault(pair => pair.Key.Equals(Sha256Metadata, StringComparison.OrdinalIgnoreCase)).Value;
                return new StoredObject(found.ContentLength, sha256);
            }
            catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound && ex.ErrorCode != ContainerNotFound)
            {
                return null;
            }
        });

    /// <inheritdoc/>
    public string? Sha256Of(string name, CancellationToken cancel) => null; // the metadata says; blobs are not downloaded

    /// <inheritdoc/>
    public byte[]? ReadLog(string name, CancellationToken cancel) =>
        Call(cancel, () =>
        {
            try
            {
                return Wait(_container.GetBlobClient(BlobName(name)).DownloadContentAsync(cancel)).Value.Content.ToArray();
            }
            catch (RequestFailedException ex) when (ex.Status == (int)HttpStatusCode.NotFound && ex.ErrorCode != ContainerNotFound)
            {
                return null;
            }
        });

    /// <inheritdoc/>
    public StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel)
    {
        using var input = new VerifyingFileStream(file);
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = file.ContentType },
            Metadata = new Dictionary<string, string> { [Sha256Metadata] = file.Sha256.ToLowerInvariant() },
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            TransferValidation = Validation(),
            TransferOptions = new StorageTransferOptions { InitialTransferSize = PartSize, MaximumTransferSize = PartSize, MaximumConcurrency = 1 },
        };

        try
        {
            return Call(cancel, () =>
            {
                try
                {
                    Wait(_container.GetBlobClient(BlobName(name)).UploadAsync(input, options, cancel));
                }
                catch (RequestFailedException ex) when (ex.Status is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.PreconditionFailed
                    && ex.ErrorCode is "BlobAlreadyExists" or "ConditionNotMet")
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
            var options = new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = RecordingStores.ContentTypeOf(name) },
                TransferValidation = Validation(),
            };
            return Wait(_container.GetBlobClient(BlobName(name)).UploadAsync(new MemoryStream(content, writable: false), options, cancel));
        });

    /// <inheritdoc/>
    public void Dispose()
    {
        // The clients hold nothing that needs letting go.
    }

    /// <summary>DefaultAzureCredential, made only when no SAS or connection string is given.</summary>
    private static TokenCredential DefaultCredential() => new DefaultAzureCredential();

    private static UploadTransferValidationOptions Validation() => new() { ChecksumAlgorithm = StorageChecksumAlgorithm.StorageCrc64 };

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private string BlobName(string name) => _address.Prefix + name;

    /// <summary>
    /// Runs a call to Azure: cancelled when stopping, and with what Azure or the SDK said made into a
    /// <see cref="StoreException"/> without the SAS, the connection string or a query string in it.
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
        catch (RequestFailedException ex)
        {
            string what = ex.ErrorCode == ContainerNotFound ? $" (there is no container {_address.Container})"
                : ex.Status == (int)HttpStatusCode.Forbidden ? " (access denied: a SAS needs read, create and write permission; a role, Storage Blob Data Contributor)"
                : string.Empty;
            throw new StoreException(StoreErrors.FirstLine($"{ex.Status} {ex.ErrorCode}{what}: {ex.Message}", _secrets), ex);
        }
        catch (Exception ex) when (ex is AuthenticationFailedException or AggregateException or HttpRequestException or TaskCanceledException
            or IOException and not LocalFileChangedException and not StoreException)
        {
            throw new StoreException(StoreErrors.FirstLine(ex.Message, _secrets), ex);
        }
    }
}
