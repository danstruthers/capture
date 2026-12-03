using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>Small helpers over Win32, as TerraFX.Interop.Windows declares it, and the one declaration of our own.</summary>
internal static unsafe class Win32
{
    /// <summary>
    /// Opts the process out of DPI virtualisation. Without this, on a scaled display the monitor
    /// bounds are reported in logical pixels and the capture would be a cropped, stretched image.
    /// </summary>
    public static void EnableDpiAwareness()
    {
        // Per-monitor awareness came with Windows 10 1703; older versions get the system-aware API.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) && SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
        {
            return;
        }

        SetProcessDPIAware();
    }

    /// <summary>
    /// The space this user may still fill on the volume that holds <paramref name="folder"/>, which
    /// need not exist yet (the nearest folder above it that does is asked), or null if that cannot
    /// be found out. Works for network shares too, unlike <see cref="DriveInfo"/>.
    /// </summary>
    public static long? FreeSpace(string folder)
    {
        for (string? path = Path.GetFullPath(folder); path is not null; path = Path.GetDirectoryName(path))
        {
            if (Directory.Exists(path))
            {
                ULARGE_INTEGER available = default;
                fixed (char* name = path)
                {
                    return GetDiskFreeSpaceExW(name, &available, null, null) ? (long)Math.Min(available.QuadPart, long.MaxValue) : null;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// GDI's BitBlt, declared here rather than taken from TerraFX because the reason a copy failed
    /// matters (access denied means the lock screen or a secure prompt), and TerraFX's declarations
    /// do not keep the error code: read it with <see cref="Marshal.GetLastPInvokeError"/>.
    /// </summary>
    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern BOOL BitBlt(HDC destination, int x, int y, int width, int height, HDC source, int sourceX, int sourceY, uint rop);
}
