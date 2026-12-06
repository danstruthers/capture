using System.Runtime.InteropServices;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>A screen and its position on the virtual desktop, in physical pixels.</summary>
/// <param name="Index">Where the screen comes in Windows' list of them, from 0.</param>
/// <param name="DeviceName">Windows' name for the screen: "\\.\DISPLAY1".</param>
/// <param name="Left">The screen's left edge on the desktop, in desktop pixels; below 0 for a screen left of the primary one.</param>
/// <param name="Top">The screen's top edge on the desktop, in desktop pixels.</param>
/// <param name="Width">The screen's width in pixels.</param>
/// <param name="Height">The screen's height in pixels.</param>
/// <param name="IsPrimary">Whether it is the primary screen, whose top-left corner is the desktop's (0, 0).</param>
internal sealed unsafe record DisplayInfo(int Index, string DeviceName, int Left, int Top, int Width, int Height, bool IsPrimary)
{
    /// <summary>The number people use for the screen: 1 for the first.</summary>
    public int Number => Index + 1;

    /// <summary>The desktop x just past the screen's right edge.</summary>
    public int Right => Left + Width;

    /// <summary>The desktop y just below the screen's bottom edge.</summary>
    public int Bottom => Top + Height;

    /// <summary>Where the screen is on the desktop.</summary>
    public DesktopRect Rect => new(Left, Top, Width, Height);

    /// <summary>The name of the monitor showing it ("DELL U2720Q"), when Windows has one.</summary>
    public string? Monitor { get; init; }

    /// <summary>The screens attached now, in Windows' order, each with its monitor's name where Windows has one.</summary>
    public static IReadOnlyList<DisplayInfo> Enumerate()
    {
        var displays = new List<DisplayInfo>();
        GCHandle list = GCHandle.Alloc(displays);
        try
        {
            EnumDisplayMonitors(HDC.NULL, null, &AddMonitor, GCHandle.ToIntPtr(list));
        }
        finally
        {
            list.Free();
        }

        // Named afterwards: EnumDisplayMonitors does not say which monitor shows a screen.
        IReadOnlyDictionary<string, string> monitors = DisplayConfig.GetMonitorNames();
        return [.. displays.Select(display => monitors.TryGetValue(display.DeviceName, out string? monitor) ? display with { Monitor = monitor } : display)];
    }

    /// <summary>EnumDisplayMonitors calls this for each screen, with the list to add it to.</summary>
    [UnmanagedCallersOnly]
    private static BOOL AddMonitor(HMONITOR monitor, HDC context, RECT* bounds, LPARAM listHandle)
    {
        var displays = (List<DisplayInfo>)GCHandle.FromIntPtr(listHandle).Target!;
        MONITORINFOEXW info = default;
        info.Base.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (GetMonitorInfoW(monitor, (MONITORINFO*)&info))
        {
            RECT area = info.Base.rcMonitor;
            displays.Add(new DisplayInfo(
                displays.Count,
                Win32.Text(info.szDevice),
                area.left,
                area.top,
                area.right - area.left,
                area.bottom - area.top,
                (info.Base.dwFlags & MONITORINFOF_PRIMARY) != 0));
        }

        return BOOL.TRUE;
    }

    /// <summary>
    /// The screens with the given numbers, or all of them when no numbers are given. Throws
    /// <see cref="ArgumentException"/> if a number names no screen, and
    /// <see cref="InvalidOperationException"/> if Windows lists none at all (for a moment, while the screens change).
    /// </summary>
    public static IReadOnlyList<DisplayInfo> Select(IReadOnlyCollection<int>? numbers) => Select(Enumerate(), numbers);

    /// <summary><see cref="Select(IReadOnlyCollection{int}?)"/> among these screens.</summary>
    internal static IReadOnlyList<DisplayInfo> Select(IReadOnlyList<DisplayInfo> displays, IReadOnlyCollection<int>? numbers)
    {
        if (displays.Count == 0)
        {
            throw new InvalidOperationException("No screen is attached to this session.");
        }

        if (numbers is null || numbers.Count == 0)
        {
            return displays;
        }

        foreach (int number in numbers)
        {
            if (number < 1 || number > displays.Count)
            {
                string range = displays.Count == 1 ? "only screen 1" : $"screens 1 to {displays.Count}";
                throw new ArgumentException($"Screen {number} does not exist: this computer has {range}.");
            }
        }

        return displays.Where(display => numbers.Contains(display.Number)).ToList();
    }
}
