namespace Capture.Video;

/// <summary>How the screens are turned into video streams.</summary>
internal enum ScreenLayout
{
    /// <summary>Each screen is its own stream.</summary>
    Separate,

    /// <summary>One stream showing all screens as they are arranged on the desktop.</summary>
    Desktop,
}

/// <summary>
/// What one video stream of the screens shows: a single screen; several screens composed into one
/// picture the way they are arranged on the desktop; a rectangle of the desktop (--region); or a
/// window, followed as it moves (--window). Parts of the area that no screen covers (screens of
/// different heights, for example, or a region reaching past the screens) are black.
/// </summary>
internal sealed class CaptureArea
{
    /// <summary>The stream id of the whole desktop.</summary>
    public const string DesktopId = "desktop";

    /// <summary>The stream id of a region.</summary>
    public const string RegionId = "region";

    /// <summary>The stream id of a window.</summary>
    public const string WindowId = "window";

    /// <summary>A region's number in binary messages: after the screens' (1-64) and the first camera's (100); the other cameras' come after a window's (<see cref="CameraSlot.StreamNumber"/>).</summary>
    public const int RegionNumber = 101;

    /// <summary>A window's number in binary messages.</summary>
    public const int WindowNumber = 102;

    /// <summary>The size of a window's stream when no window to follow can be seen as it begins.</summary>
    public static readonly (int Width, int Height) UnseenWindowSize = (1280, 720);

    private CaptureArea(string id, int number, string name, SourceKind kind, IReadOnlyList<DisplayInfo> displays, DesktopRect rect, WindowMatch? window = null, WindowSource windowSource = WindowSource.Screen)
    {
        if (displays.Count == 0)
        {
            throw new ArgumentException("A capture area needs at least one screen.", nameof(displays));
        }

        Id = id;
        Number = number;
        Name = name;
        Kind = kind;
        Displays = displays;
        Window = window;
        WindowSource = windowSource;
        (Left, Top, Width, Height) = rect;
    }

    /// <summary>"screen1", "screen2", ..., "desktop", "region" or "window".</summary>
    public string Id { get; }

    /// <summary>The screen number, 0 for the desktop, <see cref="RegionNumber"/> or <see cref="WindowNumber"/>. Identifies the stream in binary messages.</summary>
    public int Number { get; }

    /// <summary>For people: "Screen 1", "Desktop", "Region", or "Window" and its patterns.</summary>
    public string Name { get; }

    /// <summary>What the area is: a screen, the desktop, a region or a window.</summary>
    public SourceKind Kind { get; }

    /// <summary>The screens the area is cut from: those it overlaps; every screen for a window, which can go anywhere.</summary>
    public IReadOnlyList<DisplayInfo> Displays { get; }

    /// <summary>For a window: which window to follow; null otherwise.</summary>
    public WindowMatch? Window { get; }

    /// <summary>For a window: whether its stream shows the desktop where it is, or its own picture (--window-source).</summary>
    public WindowSource WindowSource { get; }

    /// <summary>Position of the area on the virtual desktop; for a window, where it was when its stream began.</summary>
    public int Left { get; }

    /// <summary>Likewise its top edge, in desktop pixels.</summary>
    public int Top { get; }

    /// <summary>The width of the area, which is the width of its stream's pictures.</summary>
    public int Width { get; }

    /// <summary>The height of the area, which is the height of its stream's pictures.</summary>
    public int Height { get; }

    /// <summary>The area on the desktop.</summary>
    public DesktopRect Rect => new(Left, Top, Width, Height);

    /// <summary>Whether the area is the primary screen: that screen's stream, or the desktop of a PC with only that screen.</summary>
    public bool IsPrimary => Kind is SourceKind.Screen or SourceKind.Desktop && Displays.Count == 1 && Displays[0].IsPrimary;

    /// <summary>The name of the monitor showing a single screen, when Windows has one; null for anything else.</summary>
    public string? Monitor => Kind == SourceKind.Screen ? Displays[0].Monitor : null;

    /// <summary>One screen, as its own stream ("screen1").</summary>
    public static CaptureArea ForScreen(DisplayInfo display) =>
        new($"screen{display.Number}", display.Number, $"Screen {display.Number}", SourceKind.Screen, [display], display.Rect);

    /// <summary>Every screen composed into one stream ("desktop"): the smallest rectangle around them all.</summary>
    public static CaptureArea ForDesktop(IReadOnlyList<DisplayInfo> displays) =>
        new(DesktopId, 0, "Desktop", SourceKind.Desktop, displays, Bounds(displays));

    /// <summary>The streams a layout makes of the screens: one per screen, or one for the desktop.</summary>
    public static IReadOnlyList<CaptureArea> ForLayout(ScreenLayout layout, IReadOnlyList<DisplayInfo> displays) =>
        layout == ScreenLayout.Desktop ? [ForDesktop(displays)] : displays.Select(ForScreen).ToList();

    /// <summary>
    /// A rectangle of the desktop (--region), cut from the screens it overlaps: given in desktop
    /// pixels, on a screen (it moves with the screen), as a whole screen, or as the whole desktop
    /// (<see cref="RedactionPlace"/>). An odd width or height is made one pixel smaller, as video
    /// needs even sides. Throws <see cref="ArgumentException"/> when it names a screen that is not
    /// there, is on none of the screens, or is smaller than <see cref="VideoSize.MinSide"/> either way.
    /// </summary>
    public static CaptureArea ForRegion(RedactionPlace place, IReadOnlyList<DisplayInfo> displays)
    {
        DesktopRect wanted;
        if (place.Screen is { } number and not RedactionPlace.AllScreens)
        {
            DisplayInfo display = displays.FirstOrDefault(d => d.Number == number)
                ?? throw new ArgumentException($"The region ({place}) is on screen {number}, which is not there (screens: {string.Join(", ", displays.Select(d => d.Number))}).");
            wanted = place.Area?.Offset(display.Left, display.Top) ?? display.Rect;
        }
        else
        {
            wanted = place.Area ?? Bounds(displays);
        }

        wanted = wanted with { Width = wanted.Width & ~1, Height = wanted.Height & ~1 };
        if (wanted.Width < VideoSize.MinSide || wanted.Height < VideoSize.MinSide)
        {
            throw new ArgumentException($"The region ({place}) has to be at least {VideoSize.MinSide}x{VideoSize.MinSide} pixels.");
        }

        DisplayInfo[] under = [.. displays.Where(display => !display.Rect.Intersect(wanted).IsEmpty)];
        return under.Length == 0
            ? throw new ArgumentException($"The region ({wanted}) is on none of the screens ({Bounds(displays)}).")
            : new CaptureArea(RegionId, RegionNumber, "Region", SourceKind.Region, under, wanted);
    }

    /// <summary>
    /// A window (--window), followed as it moves over any of <paramref name="displays"/>. Its
    /// stream keeps the size the window has as it begins (<paramref name="start"/>, an odd side
    /// made a pixel longer, as video needs even sides: a pixel shorter, the window would no longer
    /// fit and would be scaled down, a little blurred, instead of shown pixel for pixel), or
    /// <see cref="UnseenWindowSize"/> when no such window can be seen then. <paramref name="source"/>
    /// says whether the stream shows the desktop where the window is, or its own picture.
    /// </summary>
    public static CaptureArea ForWindow(WindowMatch window, DesktopRect? start, IReadOnlyList<DisplayInfo> displays, WindowSource source = WindowSource.Screen)
    {
        DesktopRect rect = start is { } seen
            ? seen with { Width = VideoSize.Even(seen.Width + 1), Height = VideoSize.Even(seen.Height + 1) }
            : new DesktopRect(0, 0, UnseenWindowSize.Width, UnseenWindowSize.Height);
        return new CaptureArea(WindowId, WindowNumber, $"Window {Describe(window)}", SourceKind.Window, displays, rect, window, source);
    }

    /// <summary>A window's patterns for people: "*Notepad*" for a title alone, or "window=...; process=...".</summary>
    public static string Describe(WindowMatch window) => window.Process is null ? $"\"{window.Window}\"" : window.ToString();

    public override string ToString() => $"{Name}{(Monitor is { } monitor ? $", {monitor}" : string.Empty)} ({Width}x{Height} at {Left},{Top})";

    private static DesktopRect Bounds(IReadOnlyList<DisplayInfo> displays) =>
        displays.Count == 0 ? default : DesktopRect.Bounds(displays.Select(display => display.Rect));
}
