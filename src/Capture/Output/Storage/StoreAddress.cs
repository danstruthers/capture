using System.Text;
using System.Text.RegularExpressions;

namespace Capture.Output.Storage;

/// <summary>
/// Where --copy-to sends the recordings, as given and checked when the options are read: a folder,
/// a share, or a bucket or container with a prefix. Nothing is asked of the destination here;
/// <see cref="RecordingStores.Create"/> makes the store that goes there.
/// </summary>
internal abstract partial record StoreAddress
{
    /// <summary>The longest prefix, in UTF-8 bytes: object names can be 1024, and the file's name goes after it.</summary>
    internal const int MaxPrefixBytes = 900;

    /// <summary>Where the files go, for people and the log: the folder, or an address without anything secret.</summary>
    public abstract string Description { get; }

    /// <summary>Whether the files go to another computer: a share, a mapped network drive, or the cloud.</summary>
    public abstract bool LeavesThisPc { get; }

    /// <summary>
    /// Reads a --copy-to value, its environment variables already expanded: a folder (relative to the
    /// current one), <c>\\server\share\path</c>, <c>s3://bucket/prefix</c>,
    /// <c>https://account.blob.core.windows.net/container/prefix</c> or
    /// <c>azure://account/container/prefix</c>, or <c>gs://bucket/prefix</c>. Throws
    /// <see cref="FormatException"/>, saying what is wrong, for anything else.
    /// </summary>
    public static StoreAddress Parse(string text)
    {
        text = text.Trim();
        Match scheme = Scheme().Match(text);
        if (!scheme.Success)
        {
            return FolderAddress.Parse(text);
        }

        string rest = text[scheme.Length..];
        if (rest.Contains('?', StringComparison.Ordinal) || rest.Contains('#', StringComparison.Ordinal))
        {
            // Not repeated back: a query string may be a SAS or a signature.
            throw new FormatException("the address has a query string: credentials come from the environment (see --help), never from the address");
        }

        return scheme.Groups[1].Value.ToLowerInvariant() switch
        {
            "s3" => S3Address.Parse(rest),
            "gs" => GcsAddress.Parse(rest),
            "azure" => AzureBlobAddress.ParseShort(rest),
            "https" => AzureBlobAddress.ParseUrl(text),
            "http" => throw new FormatException("http:// is not encrypted: an Azure Blob Storage address starts with https://"),
            string other => throw new FormatException($"{other}:// is not a destination it knows: give a folder, \\\\server\\share\\path, s3://, gs://, azure:// or https://<account>.blob.core.windows.net/"),
        };
    }

    /// <summary>
    /// The prefix after a bucket or container, as given: folders separated by /, each of them
    /// written out (not empty, . or ..), and no \ or control characters. Returned with a / at the
    /// end, or empty for none.
    /// </summary>
    internal static string ParsePrefix(string text)
    {
        string trimmed = text.Trim('/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed.Any(c => c == '\\' || char.IsControl(c)))
        {
            throw new FormatException("the folders after the bucket or container are separated by /, and have no \\ or control characters in them");
        }

        if (trimmed.Split('/').Any(part => part.Length == 0 || part is "." or ".."))
        {
            throw new FormatException("the folders after the bucket or container cannot be empty, . or ..");
        }

        if (Encoding.UTF8.GetByteCount(trimmed) + 1 > MaxPrefixBytes)
        {
            throw new FormatException($"the folders after the bucket or container are longer than {MaxPrefixBytes} bytes");
        }

        return trimmed + "/";
    }

    /// <summary>Splits "bucket/prefix" at the first /.</summary>
    internal static (string Bucket, string Prefix) SplitBucket(string text)
    {
        int slash = text.IndexOf('/');
        return slash < 0 ? (text, string.Empty) : (text[..slash], ParsePrefix(text[(slash + 1)..]));
    }

    /// <summary>Whether the text is an IPv4 address, such as 192.168.5.4, which no bucket name may look like.</summary>
    internal static bool LooksLikeIpAddress(string name) => Ipv4().IsMatch(name);

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9+.-]*)://")]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial Regex Ipv4();
}

/// <summary>A folder on this PC, or on a share (<c>\\server\share\path</c>).</summary>
/// <param name="Path">The folder, as a full path without a separator at the end.</param>
internal sealed record FolderAddress(string Path) : StoreAddress
{
    /// <inheritdoc/>
    public override string Description => Path;

    /// <inheritdoc/>
    public override bool LeavesThisPc => StartupNotices.IsNetworkFolder(Path);

    /// <summary>
    /// The share the folder is on (<c>\\server\share</c>), which --copy-user connects to; null for a
    /// folder that is not given as a share (a drive letter, even one mapped to a share).
    /// </summary>
    public string? Share
    {
        get
        {
            if (!Path.StartsWith(@"\\", StringComparison.Ordinal) || Path.StartsWith(@"\\?\", StringComparison.Ordinal) || Path.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return null;
            }

            string[] parts = Path[2..].Split('\\', 3);
            return parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0 ? $@"\\{parts[0]}\{parts[1]}" : null;
        }
    }

    /// <summary>A folder as a full path; a relative one is relative to the current folder. It does not have to exist yet.</summary>
    public static new FolderAddress Parse(string text)
    {
        if (text.Length == 0)
        {
            throw new FormatException("it needs a folder, or none");
        }

        try
        {
            return new FolderAddress(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(text)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FormatException($"it is not a usable folder: {ex.Message}", ex);
        }
    }
}

/// <summary>A bucket of Amazon S3, or of S3-compatible storage (--s3-endpoint), and the prefix of the objects' names in it.</summary>
/// <param name="Bucket">The bucket's name.</param>
/// <param name="Prefix">What goes before each file's name: folders separated by /, with a / at the end; empty for none.</param>
internal sealed record S3Address(string Bucket, string Prefix) : StoreAddress
{
    /// <inheritdoc/>
    public override string Description => $"s3://{Bucket}/{Prefix}";

    /// <inheritdoc/>
    public override bool LeavesThisPc => true;

    /// <summary>"bucket/prefix", after s3://.</summary>
    public static new S3Address Parse(string text)
    {
        (string bucket, string prefix) = SplitBucket(text);
        string? problem = bucket switch
        {
            { Length: < 3 or > 63 } => "3 to 63 characters long",
            _ when !bucket.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-') => "lower-case letters, digits, dots and hyphens",
            _ when !char.IsAsciiLetterOrDigit(bucket[0]) || !char.IsAsciiLetterOrDigit(bucket[^1]) => "begins and ends with a letter or digit",
            _ when bucket.Contains("..", StringComparison.Ordinal) => "has no two dots together",
            _ when LooksLikeIpAddress(bucket) => "does not look like an IP address",
            _ when bucket.StartsWith("xn--", StringComparison.Ordinal) || bucket.EndsWith("-s3alias", StringComparison.Ordinal) || bucket.EndsWith("--ol-s3", StringComparison.Ordinal) => "does not begin with xn-- or end with -s3alias or --ol-s3",
            _ => null,
        };

        return problem is null
            ? new S3Address(bucket, prefix)
            : throw new FormatException($"'{bucket}' is not a valid S3 bucket name: a bucket's name is {problem}");
    }
}

/// <summary>A container of Azure Blob Storage, and the prefix of the blobs' names in it.</summary>
/// <param name="Account">The storage account's name.</param>
/// <param name="Endpoint">The account's blob endpoint, such as https://account.blob.core.windows.net (another cloud's for Azure Government or Azure China).</param>
/// <param name="Container">The container's name.</param>
/// <param name="Prefix">What goes before each file's name: folders separated by /, with a / at the end; empty for none.</param>
internal sealed partial record AzureBlobAddress(string Account, Uri Endpoint, string Container, string Prefix) : StoreAddress
{
    /// <summary>The address of the container, without a SAS.</summary>
    public Uri ContainerUri => new($"{Endpoint.GetLeftPart(UriPartial.Authority)}/{Container}");

    /// <inheritdoc/>
    public override string Description => $"{ContainerUri}/{Prefix}";

    /// <inheritdoc/>
    public override bool LeavesThisPc => true;

    /// <summary>"account/container/prefix", after azure://: the account in Azure's public cloud.</summary>
    public static AzureBlobAddress ParseShort(string text)
    {
        int slash = text.IndexOf('/');
        string account = slash < 0 ? text : text[..slash];
        CheckAccount(account);
        return WithContainer(account, new Uri($"https://{account}.blob.core.windows.net"), slash < 0 ? string.Empty : text[(slash + 1)..]);
    }

    /// <summary>https://account.blob.core.windows.net/container/prefix (or the same in Azure Government or Azure China), without a SAS.</summary>
    public static AzureBlobAddress ParseUrl(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            throw new FormatException("it is not a valid address");
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            // Parse refuses a query string before it gets here; this keeps a SAS out of an address parsed on its own too.
            throw new FormatException($"the address has a query string: a SAS goes in the {RecordingStores.AzureSasVariable} environment variable, not on the command line or in capture.json");
        }

        if (uri.UserInfo.Length > 0)
        {
            throw new FormatException("the address has a user name in it: Azure's credentials come from the environment");
        }

        Match host = BlobHost().Match(uri.Host);
        if (!host.Success || !uri.IsDefaultPort)
        {
            throw new FormatException("an https:// destination is an Azure Blob Storage container: https://<account>.blob.core.windows.net/<container>/<folders>");
        }

        string account = host.Groups[1].Value;
        CheckAccount(account);
        string path = uri.AbsolutePath.TrimStart('/');
        return WithContainer(account, new Uri($"https://{uri.Host}"), Uri.UnescapeDataString(path));
    }

    private static AzureBlobAddress WithContainer(string account, Uri endpoint, string text)
    {
        (string container, string prefix) = SplitBucket(text);
        string? problem = container switch
        {
            { Length: 0 } => "missing: the address goes on to /<container>",
            { Length: < 3 or > 63 } => "3 to 63 characters long",
            _ when !container.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') => "lower-case letters, digits and hyphens",
            _ when !char.IsAsciiLetterOrDigit(container[0]) || !char.IsAsciiLetterOrDigit(container[^1]) => "begins and ends with a letter or digit",
            _ when container.Contains("--", StringComparison.Ordinal) => "has no two hyphens together",
            _ => null,
        };

        return problem is null
            ? new AzureBlobAddress(account, endpoint, container, prefix)
            : throw new FormatException(container.Length == 0 ? $"the container's name is {problem}" : $"'{container}' is not a valid Azure container name: a container's name is {problem}");
    }

    private static void CheckAccount(string account)
    {
        if (account.Length is < 3 or > 24 || !account.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)))
        {
            throw new FormatException($"'{account}' is not a valid Azure storage account name: 3 to 24 lower-case letters and digits");
        }
    }

    [GeneratedRegex(@"^([^.]+)\.blob\.core\.(windows\.net|usgovcloudapi\.net|chinacloudapi\.cn)$", RegexOptions.IgnoreCase)]
    private static partial Regex BlobHost();
}

/// <summary>A bucket of Google Cloud Storage, and the prefix of the objects' names in it.</summary>
/// <param name="Bucket">The bucket's name.</param>
/// <param name="Prefix">What goes before each file's name: folders separated by /, with a / at the end; empty for none.</param>
internal sealed record GcsAddress(string Bucket, string Prefix) : StoreAddress
{
    /// <inheritdoc/>
    public override string Description => $"gs://{Bucket}/{Prefix}";

    /// <inheritdoc/>
    public override bool LeavesThisPc => true;

    /// <summary>"bucket/prefix", after gs://.</summary>
    public static new GcsAddress Parse(string text)
    {
        (string bucket, string prefix) = SplitBucket(text);
        string? problem = bucket switch
        {
            { Length: < 3 or > 222 } => "3 to 63 characters long (up to 222 with dots, 63 between them)",
            _ when bucket.Split('.').Any(part => part.Length is 0 or > 63) || (!bucket.Contains('.', StringComparison.Ordinal) && bucket.Length > 63) => "3 to 63 characters long (up to 222 with dots, 63 between them)",
            _ when !bucket.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_') => "lower-case letters, digits, dots, hyphens and underscores",
            _ when !char.IsAsciiLetterOrDigit(bucket[0]) || !char.IsAsciiLetterOrDigit(bucket[^1]) => "begins and ends with a letter or digit",
            _ when LooksLikeIpAddress(bucket) => "does not look like an IP address",
            _ when bucket.StartsWith("goog", StringComparison.Ordinal) || bucket.Contains("google", StringComparison.Ordinal) => "does not begin with goog or have google in it",
            _ => null,
        };

        return problem is null
            ? new GcsAddress(bucket, prefix)
            : throw new FormatException($"'{bucket}' is not a valid Google Cloud Storage bucket name: a bucket's name is {problem}");
    }
}

/// <summary>Checks the other options of --copy-to's destinations.</summary>
internal static class StoreOptions
{
    /// <summary>
    /// --s3-endpoint: an http:// or https:// address of S3-compatible storage, without a query or
    /// credentials in it. Throws <see cref="FormatException"/> otherwise.
    /// </summary>
    public static Uri ParseEndpoint(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new FormatException("it has to be an http:// or https:// address, such as https://s3.eu-central-003.backblazeb2.com");
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new FormatException("it has a user name or a query string in it: the credentials come from the environment (AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY, or a profile)");
        }

        return uri;
    }

    /// <summary>--s3-region: lower-case letters, digits and hyphens, such as eu-west-1 or auto. Throws <see cref="FormatException"/> otherwise.</summary>
    public static string ParseRegion(string text)
    {
        string region = text.Trim();
        return region.Length is > 0 and <= 40 && region.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? region
            : throw new FormatException("it has to be a region's name, such as eu-west-1: lower-case letters, digits and hyphens");
    }

    /// <summary>--copy-user: a Windows account, domain\user or user@domain (or a local account of the server, server\user).</summary>
    public static string ParseUser(string text)
    {
        string user = text.Trim();
        return user.Length is > 0 and <= 256 && !user.Any(char.IsControl) && !user.Contains(':', StringComparison.Ordinal)
            ? user
            : throw new FormatException("it has to be a Windows account, such as FILESERVER\\recorder or recorder@example.com");
    }

    /// <summary>The address of an endpoint for people: without any path, query or user name.</summary>
    public static string Describe(Uri endpoint) => endpoint.GetLeftPart(UriPartial.Authority);
}
