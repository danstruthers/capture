using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.ERROR;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// What the DisplayConfig API knows about a screen's monitor: the screen's GDI name
/// (\\.\DISPLAY1, ...) leads to its display path, and the path's target (the monitor) has the
/// "SDR content brightness" Windows uses for it in HDR mode, and its name ("DELL U2720Q").
/// </summary>
internal static unsafe class DisplayConfig
{
    /// <summary>Brightness of white in scRGB, where 1.0 is 80 nits.</summary>
    public const double ScRgbWhiteNits = 80;

    /// <summary>
    /// The brightness, in nits, at which Windows shows SDR white on the screen called
    /// <paramref name="gdiDeviceName"/>. Null when Windows does not say (older than Windows 10
    /// 1709, or the screen is not active).
    /// </summary>
    public static double? GetSdrWhiteLevel(string gdiDeviceName)
    {
        foreach ((string gdiName, DISPLAYCONFIG_PATH_TARGET_INFO target) in ActiveScreens())
        {
            if (!string.Equals(gdiName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var white = new DISPLAYCONFIG_SDR_WHITE_LEVEL
            {
                header = Header(DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL, (uint)sizeof(DISPLAYCONFIG_SDR_WHITE_LEVEL), target.adapterId, target.id),
            };

            // The level is in thousandths of scRGB white: 1000 is 80 nits.
            return DisplayConfigGetDeviceInfo(&white.header) == ERROR_SUCCESS && white.SDRWhiteLevel > 0
                ? white.SDRWhiteLevel / 1000.0 * ScRgbWhiteNits
                : null;
        }

        return null;
    }

    /// <summary>
    /// The name of the monitor showing each screen, by the screen's GDI name: what Windows'
    /// display settings call it ("DELL U2720Q"). Screens whose monitor gives no name (some
    /// built-in panels, remote sessions) are left out. With several monitors showing one screen
    /// (duplicated), the first one's.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetMonitorNames()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string gdiName, DISPLAYCONFIG_PATH_TARGET_INFO target) in ActiveScreens())
        {
            var monitor = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = Header(DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, (uint)sizeof(DISPLAYCONFIG_TARGET_DEVICE_NAME), target.adapterId, target.id),
            };

            if (DisplayConfigGetDeviceInfo(&monitor.header) == ERROR_SUCCESS
                && Win32.Text(monitor.monitorFriendlyDeviceName).Trim() is { Length: > 0 } name)
            {
                names.TryAdd(gdiName, name);
            }
        }

        return names;
    }

    /// <summary>Each active display path: the GDI name of the screen it shows, and its target (the monitor). Empty when Windows does not say.</summary>
    private static List<(string GdiName, DISPLAYCONFIG_PATH_TARGET_INFO Target)> ActiveScreens()
    {
        // The configuration can change between asking for the sizes and reading it; then ask again.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint pathCount = 0;
            uint modeCount = 0;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != ERROR_SUCCESS)
            {
                return [];
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount]; // required by the call; not read
            int result;
            fixed (DISPLAYCONFIG_PATH_INFO* pathInfo = paths)
            fixed (DISPLAYCONFIG_MODE_INFO* modeInfo = modes)
            {
                result = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, pathInfo, &modeCount, modeInfo, null);
            }

            if (result == ERROR_INSUFFICIENT_BUFFER)
            {
                continue;
            }

            if (result != ERROR_SUCCESS)
            {
                return [];
            }

            var screens = new List<(string, DISPLAYCONFIG_PATH_TARGET_INFO)>();
            foreach (DISPLAYCONFIG_PATH_INFO path in paths.AsSpan(0, (int)pathCount))
            {
                var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = Header(DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME), path.sourceInfo.adapterId, path.sourceInfo.id),
                };

                if (DisplayConfigGetDeviceInfo(&source.header) == ERROR_SUCCESS)
                {
                    screens.Add((Win32.Text(source.viewGdiDeviceName), path.targetInfo));
                }
            }

            return screens;
        }

        return [];
    }

    private static DISPLAYCONFIG_DEVICE_INFO_HEADER Header(DISPLAYCONFIG_DEVICE_INFO_TYPE type, uint size, LUID adapterId, uint id) =>
        new() { type = type, size = size, adapterId = adapterId, id = id };
}
