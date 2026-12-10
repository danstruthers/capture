using Capture.Interop;

namespace Capture.Video;

/// <summary>
/// Whether VP8 can be encoded on this PC: whether libvpx (vpx.dll, beside the program) loads. It
/// needs nothing but Windows (its C runtime is inside it), so it fails only when the file is not
/// there or not whole. Then the capture client offers viewers H.264 and JPEG only: the state says
/// which (<see cref="Output.VideoInfo.Modes"/>), --video-mode vp8 stops it at startup, and a viewer
/// that asks for VP8 is told why not. Looked at once, when first asked.
/// </summary>
internal static class Vp8Support
{
    private static readonly Lazy<(string? Version, string? Problem)> s_probe = new(Probe);

    /// <summary>Why VP8 cannot be encoded here, for people; null when it can.</summary>
    public static string? Problem => s_probe.Value.Problem;

    /// <summary>libvpx's version ("v1.17.0"); null when it cannot be loaded.</summary>
    public static string? Version => s_probe.Value.Version;

    private static (string? Version, string? Problem) Probe()
    {
        try
        {
            return (Vpx.Version(), null);
        }
        catch (Exception ex)
        {
            // DllNotFoundException above all (vpx.dll is not beside the program); whatever it is,
            // the capture client goes on without VP8.
            return (null, $"libvpx (vpx.dll, beside capture.exe) could not be loaded ({ex.Message.TrimEnd('.')})");
        }
    }
}
