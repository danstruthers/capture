using Capture.Output;

namespace Capture;

/// <summary>
/// What the capture client tells the person who started it, once, as it starts: where to open the
/// viewer page, what the token is for, and the settings that let others see more than a capture
/// client on its own PC normally shows.
/// </summary>
internal static class StartupNotices
{
    /// <summary>Logs where viewers open the page, and the warnings (<see cref="ExposureWarnings"/>).</summary>
    /// <param name="token">The token viewers need, or null if they need none.</param>
    public static void Log(Options options, string? token)
    {
        if (options.Server)
        {
            string control = options.RemoteControl ? "watch and control" : "watch";
            string streaming = $"Streaming is {(options.Stream ? $"on ({Describe(options.VideoMode)})" : "off until a viewer starts it")}.";
            IReadOnlyList<(string Url, string? Adapter)> addresses = ServerAddresses.ViewerAddresses(options.Bind, options.Port);
            string query = token is null ? string.Empty : $"?token={token}";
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

            if (token is not null && options.Token is null)
            {
                Capture.Log.Info("The token in the address is what lets a viewer in. It is a new one at each start; to keep one, set \"token\" in capture.json (or --token).");
            }

            if (options.ListensBeyondThisPc)
            {
                Capture.Log.Info($"Viewers on other PCs need Windows Firewall to let capture.exe in (TCP port {options.Port}, and UDP for WebRTC); " +
                                 "see \"Watching from another PC\" in the README.");
            }
        }

        foreach (string warning in ExposureWarnings(options, token))
        {
            Capture.Log.Warn(warning);
        }
    }

    /// <summary>
    /// Settings that let others see more than a capture client on its own PC normally shows, each
    /// said once at startup, whether it came from the command line or a capture.json: listening
    /// beyond this PC, letting any web page connect, and saving to another computer.
    /// </summary>
    /// <param name="token">The token viewers need, or null if they need none.</param>
    internal static IEnumerable<string> ExposureWarnings(Options options, string? token)
    {
        string watch = options.RemoteControl ? "watch and control the capture" : "watch the capture";
        if (options.Server && options.ListensBeyondThisPc)
        {
            yield return $"Listening beyond this PC ({options.Bind}): anyone on the network who has the token can {watch}.";
        }

        if (options.Server && options.AllowedOrigins.Contains("*"))
        {
            yield return token is null
                ? $"--allow-origin * lets any web site open in a browser on this PC {watch}. Name the viewer page's origin instead, or set a --token."
                : "--allow-origin * lets a page from any web site connect; only the token keeps them out.";
        }

        if (IsNetworkFolder(options.OutputDirectory))
        {
            yield return $"Recordings are saved on another computer ({options.OutputDirectory}): whoever can read that folder can watch them.";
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

    private static string Describe(VideoMode mode) => mode == VideoMode.Jpeg ? "JPEG over WebSocket" : "H.264 over WebRTC";
}
