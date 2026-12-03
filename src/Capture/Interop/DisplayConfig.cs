using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.ERROR;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// Reads the "SDR content brightness" Windows uses for a screen in HDR mode, through the
/// DisplayConfig API: the screen's GDI name leads to its display path, and the path's target
/// (the monitor) has the white level.
/// </summary>
internal static unsafe class DisplayConfig
{
    /// <summary>Brightness of white in scRGB, where 1.0 is 80 nits.</summary>
    public const double ScRgbWhiteNits = 80;

    /// <summary>
    /// The brightness, in nits, at which Windows shows SDR white on the screen called
    /// <paramref name="gdiDeviceName"/> (\\.\DISPLAY1, ...). Null when Windows does not say
    /// (older than Windows 10 1709, or the screen is not active).
    /// </summary>
    public static double? GetSdrWhiteLevel(string gdiDeviceName)
    {
        // The configuration can change between asking for the sizes and reading it; then ask again.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint pathCount = 0;
            uint modeCount = 0;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != ERROR_SUCCESS)
            {
                return null;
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
                return null;
            }

            foreach (DISPLAYCONFIG_PATH_INFO path in paths.AsSpan(0, (int)pathCount))
            {
                var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME),
                        adapterId = path.sourceInfo.adapterId,
                        id = path.sourceInfo.id,
                    },
                };

                if (DisplayConfigGetDeviceInfo(&source.header) != ERROR_SUCCESS
                    || !string.Equals(Com.Text(source.viewGdiDeviceName), gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var white = new DISPLAYCONFIG_SDR_WHITE_LEVEL
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                        size = (uint)sizeof(DISPLAYCONFIG_SDR_WHITE_LEVEL),
                        adapterId = path.targetInfo.adapterId,
                        id = path.targetInfo.id,
                    },
                };

                // The level is in thousandths of scRGB white: 1000 is 80 nits.
                return DisplayConfigGetDeviceInfo(&white.header) == ERROR_SUCCESS && white.SDRWhiteLevel > 0
                    ? white.SDRWhiteLevel / 1000.0 * ScRgbWhiteNits
                    : null;
            }

            return null;
        }

        return null;
    }
}
