using System.Text.RegularExpressions;

namespace Capture.Output.Storage;

/// <summary>
/// A store could not do what it was asked at the destination: it could not be reached, refused, or
/// the copy did not check out. The message is for people, and never holds a secret
/// (<see cref="StoreErrors.Redact"/>). The file it was about waits, and is tried again later.
/// </summary>
internal sealed class StoreException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// The local file read for storing was not the file expected: a different size, or a different
/// SHA-256, from the one its event log recorded or worked out before. No object is made with it.
/// </summary>
internal sealed class LocalFileChangedException(string message) : IOException(message);

/// <summary>What the stores share about their errors.</summary>
internal static partial class StoreErrors
{
    /// <summary>
    /// The text with whatever could be a secret taken out: the query string of every address in it
    /// (where a SAS, a signature or a token would be), values named like secrets
    /// (<c>sig=</c>, <c>X-Amz-Signature=</c>, <c>AccountKey=</c>, <c>password=</c>, ...), and each of
    /// <paramref name="secrets"/> wherever it is.
    /// </summary>
    public static string Redact(string text, params IEnumerable<string?> secrets)
    {
        foreach (string? secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                text = text.Replace(secret, "(hidden)", StringComparison.Ordinal);
            }
        }

        text = AddressQuery().Replace(text, "$1");
        return SecretValue().Replace(text, "$1=(hidden)");
    }

    /// <summary>The first line of a message, without the details some SDKs add below it (headers, request ids), redacted.</summary>
    public static string FirstLine(string text, params IEnumerable<string?> secrets)
    {
        string line = text.Split('\n', 2)[0].Trim();
        return Redact(line.Length == 0 ? "no details" : line, secrets);
    }

    [GeneratedRegex(@"(\b[a-zA-Z][a-zA-Z0-9+.-]*://[^\s?#'""<>]*)[?#][^\s'""<>]*")]
    private static partial Regex AddressQuery();

    [GeneratedRegex(@"(?i)\b(sig|signature|x-amz-signature|x-amz-credential|x-amz-security-token|access_token|refresh_token|client_secret|accountkey|sharedaccesssignature|sharedaccesskey|password|pwd)=[^&;\s'""<>]+")]
    private static partial Regex SecretValue();
}
