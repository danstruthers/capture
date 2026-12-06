using System.Runtime.InteropServices;

namespace Capture.Video;

/// <summary>
/// Finds the window --window names, and keeps finding it as it moves: the first window that can
/// be seen and matches (the topmost), then that same window for as long as it can be seen and
/// still matches. While there is none, it looks again at most every <c>searchInterval</c>, since
/// listing every window takes far longer than looking at one. Says in the log when it finds a
/// window and when it loses it.
/// <para>Threads: the window stream's capture thread only.</para>
/// </summary>
internal sealed class WindowFollower
{
    private static readonly TimeSpan DefaultSearchInterval = TimeSpan.FromMilliseconds(500);

    private readonly IWindowSource _windows;
    private readonly WindowMatch _match;
    private readonly long _searchInterval;
    private readonly Func<long> _now;
    private WindowInfo? _following;
    private long _nextSearch = long.MinValue;
    private bool _toldNone;

    /// <param name="searchInterval">How often to look for a window while there is none: half a second unless a test says otherwise.</param>
    /// <param name="now">The time in milliseconds: <see cref="Environment.TickCount64"/> unless a test says otherwise.</param>
    public WindowFollower(IWindowSource windows, WindowMatch match, TimeSpan? searchInterval = null, Func<long>? now = null)
    {
        _windows = windows;
        _match = match;
        _searchInterval = (long)(searchInterval ?? DefaultSearchInterval).TotalMilliseconds;
        _now = now ?? (() => Environment.TickCount64);
    }

    /// <summary>The window followed now, as it is now; null while no matching window can be seen.</summary>
    public WindowInfo? Find()
    {
        if (_following is { } following)
        {
            WindowInfo? now = _windows.Find(following.Handle);
            if (now is not null && _match.Matches(now))
            {
                return _following = now;
            }

            Log.Info(now is null
                ? $"The window \"{following.Title}\" can no longer be seen; looking for another that matches {CaptureArea.Describe(_match)}."
                : $"The window \"{following.Title}\" is now called \"{now.Title}\", which does not match {CaptureArea.Describe(_match)}; looking for another that does.");
            _following = null;
            _nextSearch = long.MinValue;
        }

        long time = _now();
        if (time < _nextSearch)
        {
            return null;
        }

        _nextSearch = time + _searchInterval;
        _following = _windows.List().FirstOrDefault(_match.Matches);
        if (_following is { } found)
        {
            _toldNone = false;
            Log.Info($"Following the window \"{found.Title}\"{(found.Process.Length > 0 ? $" ({found.Process})" : string.Empty)}: {found.Rect}.");
        }
        else if (!_toldNone)
        {
            _toldNone = true;
            Log.Info($"No window matching {CaptureArea.Describe(_match)} can be seen; its stream says so until one can.");
        }

        return _following;
    }
}

/// <summary>
/// A window as a stream of its own (--window): the part of the desktop under the window, cut from
/// a capture of the screens it is on and scaled to fit the stream's fixed size, keeping its shape
/// (black bars fill the rest), wherever the window moves. It is the desktop at the window's place:
/// another window over it shows too. While no matching window can be seen the stream shows black
/// with "WINDOW NOT FOUND", never another part of the desktop.
/// <para>
/// The desktop is captured by an <see cref="IScreenSource"/> of every screen, told each time to
/// read only the part under the window (<see cref="IScreenSource.Limit"/>); the window is found
/// with a <see cref="WindowFollower"/>.
/// </para>
/// <para>Threads: the pipeline's capture thread, but for <see cref="Problem"/>.</para>
/// </summary>
internal sealed unsafe class WindowCapturer : IScreenSource
{
    /// <summary>What the stream says while there is no window to show.</summary>
    public const string NotFoundTitle = "WINDOW NOT FOUND";

    private readonly CaptureArea _area;
    private readonly IScreenSource _desktop;
    private readonly WindowFollower _follower;
    private byte* _pixels;
    private DesktopView? _view;
    private bool _showingNotFound;
    private volatile string? _problem;

    /// <param name="area">The window's area (<see cref="CaptureArea.ForWindow"/>): the stream's size, and which window.</param>
    /// <param name="desktop">A capture of every screen the window can be on; this owns it from here on, and disposes it, even if this throws.</param>
    /// <param name="follower">Finds the window: one for <paramref name="windows"/> unless a test gives its own.</param>
    public WindowCapturer(CaptureArea area, IScreenSource desktop, IWindowSource windows, WindowFollower? follower = null)
    {
        try
        {
            _area = area;
            _desktop = desktop;
            _follower = follower ?? new WindowFollower(windows, area.Window ?? throw new ArgumentException("The area is not a window's.", nameof(area)));
            _pixels = (byte*)NativeMemory.AllocZeroed((nuint)SizeInBytes);
        }
        catch
        {
            desktop.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public CaptureArea Area => _area;

    /// <summary>Where the window is in the picture and on the desktop; null while it says no window is found.</summary>
    public DesktopView? View => _view;

    /// <summary>Not used: a window's stream always needs all of its picture.</summary>
    public DesktopRect? Limit { get; set; }

    /// <inheritdoc/>
    public string Id => _area.Id;

    /// <inheritdoc/>
    public int Number => _area.Number;

    /// <inheritdoc/>
    public SourceKind Kind => SourceKind.Window;

    /// <inheritdoc/>
    public string Name => _area.Name;

    /// <inheritdoc/>
    public int Width => _area.Width;

    /// <inheritdoc/>
    public int Height => _area.Height;

    /// <inheritdoc/>
    public int SizeInBytes => Width * Height * 4;

    /// <inheritdoc/>
    public IntPtr Pixels => (IntPtr)_pixels;

    /// <summary>How the desktop under the window is read.</summary>
    public string Method => _desktop.Method;

    /// <summary>The window, or that it cannot be found, is always a picture to send.</summary>
    public bool HasPicture => true;

    /// <summary>That no matching window can be seen, or the desktop's own problem.</summary>
    public string? Problem => _problem ?? _desktop.Problem;

    /// <inheritdoc/>
    public bool Changed { get; private set; } = true;

    /// <summary>
    /// Finds the window, captures the screens under it, and scales it into <see cref="Pixels"/>,
    /// with black bars where it does not fill the picture. With no window to be seen, the picture
    /// says so instead, and this still returns true. Returns false only when the desktop capture
    /// failed (<paramref name="problem"/> says why).
    /// </summary>
    public bool Capture(out string? problem)
    {
        problem = null;
        if (_follower.Find() is not { } window)
        {
            _problem = $"no window matching {CaptureArea.Describe(_area.Window!)} can be seen";
            Changed = !_showingNotFound;
            if (!_showingNotFound)
            {
                ShowNotFound();
            }

            return true;
        }

        _problem = null;
        DesktopRect desktopArea = _desktop.Area.Rect;
        DesktopView view = DesktopView.Fit(window.Rect, Width, Height);
        DesktopRect onScreens = window.Rect.Intersect(desktopArea);
        bool captured = true;
        bool desktopChanged = false;
        if (!onScreens.IsEmpty)
        {
            _desktop.Limit = onScreens;
            captured = _desktop.Capture(out problem);
            desktopChanged = _desktop.Changed;
        }

        if (!_showingNotFound && view == _view && !desktopChanged)
        {
            Changed = false;
            return captured;
        }

        int stride = Width * 4;
        if (_showingNotFound || _view?.Picture != view.Picture)
        {
            // The window takes another part of the picture: what it no longer covers becomes black bars.
            NativeMemory.Clear(_pixels, (nuint)SizeInBytes);
        }

        PictureScaler.Scale(
            (byte*)_desktop.Pixels, _desktop.Width * 4, _desktop.Width, _desktop.Height, window.Rect.Offset(-desktopArea.Left, -desktopArea.Top),
            _pixels, stride, view.Picture);
        _view = view;
        _showingNotFound = false;
        Changed = true;
        return captured;
    }

    /// <inheritdoc/>
    public void SetActive(bool active) => _desktop.SetActive(active);

    /// <summary>Disposes the desktop capture too, and frees <see cref="Pixels"/>.</summary>
    public void Dispose()
    {
        _desktop.Dispose();
        NativeMemory.Free(_pixels);
        _pixels = null;
    }

    /// <summary>Black, with "WINDOW NOT FOUND" and which window across it.</summary>
    private void ShowNotFound()
    {
        NativeMemory.Clear(_pixels, (nuint)SizeInBytes);

        // Sized to fit across the picture: a letter of Segoe UI is about half as wide as it is tall, a bold one a little more.
        string detail = $"No window matching {CaptureArea.Describe(_area.Window!)} can be seen";
        int titleHeight = Math.Max(8, Math.Min(Height / 7, Width * 10 / (NotFoundTitle.Length * 7)));
        int detailHeight = Math.Max(6, Math.Min(titleHeight / 2, Width * 10 / (detail.Length * 6)));
        TextOverlay.Write(_pixels, Width, Height, new TextLine(NotFoundTitle, titleHeight, Bold: true), new TextLine(detail, detailHeight, Bold: false));
        _view = null;
        _showingNotFound = true;
    }
}
