using System.Security.Cryptography.X509Certificates;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Video;

namespace Capture;

/// <summary>
/// What the capture client tells the person who started it, once, as it starts: where to open the
/// viewer page, what the token is for, and the settings that let others see more than a capture
/// client on its own PC normally shows, and the options that do nothing as the others are.
/// </summary>
internal static class StartupNotices
{
    /// <summary>Logs where viewers open the page, with which token, how many people have tokens of their own, and the warnings (<see cref="ExposureWarnings"/>).</summary>
    /// <param name="token">The token viewers need to watch and control, or null if they need none.</param>
    /// <param name="certificate">The certificate the server serves HTTPS with, or null for HTTP.</param>
    /// <param name="people">The people file (--people), whose people have tokens of their own; null for none.</param>
    public static void Log(Options options, string? token, X509Certificate2? certificate = null, PeopleFile? people = null)
    {
        if (options.Server)
        {
            string control = options.RemoteControl ? "watch and control" : "watch";
            string streaming = $"Streaming is {(options.Stream ? $"on ({Describe(options.VideoMode)})" : "off until a viewer starts it")}.";
            IReadOnlyList<(string Url, string? Adapter)> addresses = ServerAddresses.ViewerAddresses(options.Bind, options.Port, options.UsesTls);
            // With a people file and no shared token, each person puts their own token in the address.
            string query = token is not null ? $"?token={token}" : people is not null ? "?token=<your token>" : string.Empty;
            if (addresses.Count == 1)
            {
                Capture.Log.Info($"Open {addresses[0].Url}{query} in a browser to {control}. {streaming}");
            }
            else
            {
                Capture.Log.Info($"Listening on port {options.Port} of every address. Open one of these in a browser to {control}. {streaming}");
                foreach ((string url, string? adapter) in addresses)
                {
                    Capture.Log.Info($"  {url}{query} ({adapter})");
                }
            }

            if (options.ViewToken is { } viewToken)
            {
                const string WatchOnly = "to watch only (the view-only token: no control, no recordings)";
                Capture.Log.Info(addresses.Count == 1
                    ? $"Open {addresses[0].Url}?token={viewToken} {WatchOnly}."
                    : $"Open one of these with ?token={viewToken} in place of the token above {WatchOnly}, e.g. {addresses[0].Url}?token={viewToken}");
            }

            // Never the hashes: they are of no use to anyone reading the log.
            if (people is not null)
            {
                Capture.Log.Info($"{PeopleFile.Describe(people.Current)} may {(options.RemoteControl ? "watch or control" : "watch")} this capture client, each with a token of their own (from {people.Path}).");
                if (options.RemoteControl && !people.Current.AnyoneControls)
                {
                    Capture.Log.Warn(token is null
                        ? "Nobody in the people file has the role control, so nobody can control this capture client from a viewer; they can only watch."
                        : "Nobody in the people file has the role control: only the shared token (--token) can control this capture client from a viewer.");
                }
            }

            if (token is not null && options.Token is null)
            {
                Capture.Log.Info(options.ViewToken is null
                    ? "The token in the address is what lets a viewer in. It is a new one at each start; to keep one, set \"token\" in capture.json (or --token)."
                    : $"A view-only token needs a full token beside it, so the one that lets a viewer {control} was made up. It is a new one at each start; to keep one, set \"token\" in capture.json (or --token).");
            }

            if (certificate is not null)
            {
                Capture.Log.Info($"Serving HTTPS and WSS only, with the certificate {certificate.Subject} (valid until {certificate.NotAfter:yyyy-MM-dd}).");
                if (ServerCertificate.DateWarning(certificate, DateTime.Now) is { } dates)
                {
                    Capture.Log.Warn(dates);
                }
            }

            if (options.ListensBeyondThisPc)
            {
                Capture.Log.Info($"Viewers on other PCs need Windows Firewall to let capture.exe in (TCP port {options.Port}, and UDP for WebRTC); " +
                                 "see \"Watching from another PC\" in the README.");
            }
        }

        foreach (string warning in ExposureWarnings(options, token).Concat(IgnoredOptionWarnings(options)))
        {
            Capture.Log.Warn(warning);
        }
    }

    /// <summary>
    /// Options given that do nothing with the others as they are, each said once at startup: they are
    /// not refused, as a capture.json may set them for the times the option they go with is given.
    /// </summary>
    internal static IEnumerable<string> IgnoredOptionWarnings(Options options)
    {
        if (options.WindowSource != WindowSource.Screen && options.Window is null)
        {
            yield return "--window-source window does nothing without --window: the screens are captured as the layout has them.";
        }
    }

    /// <summary>
    /// The viewer page's address on this PC, with <paramref name="token"/> if there is one: the first
    /// address <see cref="Log"/> gives (this PC's own when the server listens on every address).
    /// </summary>
    public static string ViewerAddress(Options options, string? token)
    {
        string url = ServerAddresses.ViewerAddresses(options.Bind, options.Port, options.UsesTls)[0].Url;
        return token is null ? url : $"{url}?token={token}";
    }

    /// <summary>
    /// Settings that let others see more than a capture client on its own PC normally shows, each
    /// said once at startup, whether it came from the command line or a capture.json: listening
    /// beyond this PC, and doing so without TLS; letting any web page connect; and saving or moving
    /// the recordings to another computer or cloud storage (--output-dir, --copy-to), unless they are encrypted (--encrypt-to).
    /// </summary>
    /// <param name="token">The token viewers need, or null if they need none.</param>
    internal static IEnumerable<string> ExposureWarnings(Options options, string? token)
    {
        string watch = options.RemoteControl ? "watch and control the capture" : "watch the capture";
        if (options.Server && options.ListensBeyondThisPc)
        {
            yield return options.People is not null
                ? $"Listening beyond this PC ({options.Bind}): anyone on the network who has one of its tokens can watch the capture{(options.RemoteControl ? ", and control it if that token may" : string.Empty)}."
                : options.ViewToken is null
                ? $"Listening beyond this PC ({options.Bind}): anyone on the network who has the token can {watch}."
                : $"Listening beyond this PC ({options.Bind}): anyone on the network who has the token can {watch}, and anyone who has the view-only token can watch it.";

            if (!options.UsesTls)
            {
                yield return "Listening beyond this PC without TLS: the tokens, the state, JPEG pictures and their sound, and downloaded recordings cross the network in the clear, " +
                             "for anyone on the way to read (WebRTC media is encrypted regardless). Give the server a certificate with --cert or --cert-thumbprint.";
            }
        }

        if (options.Server && options.AllowedOrigins.Contains("*"))
        {
            yield return token is null && options.People is null
                ? $"--allow-origin * lets any web site open in a browser on this PC {watch}. Name the viewer page's origin instead, or set a --token."
                : "--allow-origin * lets a page from any web site connect; only the tokens keep them out.";
        }

        // Encrypted recordings (--encrypt-to) can only be watched by whoever holds the private key, wherever they are.
        if (!options.Encrypts && IsNetworkFolder(options.OutputDirectory))
        {
            yield return $"Recordings are saved on another computer ({options.OutputDirectory}): whoever can read that folder can watch them.";
        }

        if (!options.Encrypts && options.CopyTo is { LeavesThisPc: true } copyTo)
        {
            string done = options.CopyMode == OffloadMode.Move ? "moved" : "copied";
            yield return copyTo is FolderAddress
                ? $"Finished recordings are {done} to another computer ({copyTo.Description}): whoever can read that folder can watch them."
                : $"Finished recordings are {done} to cloud storage ({copyTo.Description}): whoever can read them there can watch them.";
        }
    }

    /// <summary>A shared folder (\\server\share) or a drive letter mapped to one.</summary>
    internal static bool IsNetworkFolder(string folder)
    {
        if (folder.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (folder.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return !folder.StartsWith(@"\\?\", StringComparison.Ordinal) && !folder.StartsWith(@"\\.\", StringComparison.Ordinal);
        }

        try
        {
            return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Describe(VideoMode mode) => mode switch
    {
        VideoMode.Jpeg => "JPEG over WebSocket",
        VideoMode.Vp8 => "VP8 over WebRTC; recording is H.264 all the same",
        _ => "H.264 over WebRTC",
    };
}
