using System.Runtime.InteropServices;

namespace Capture.Video;

/// <summary>
/// Finds the window --window names, and keeps finding it as it moves: the first window that can
/// be seen and matches (the topmost), then that same window for as long as it is there and still
/// matches. While it is only out of sight (minimized, or on another virtual desktop) it is still
/// the one followed (<see cref="Hidden"/>), so that the stream never jumps to another window that
/// happens to match, which may show what it was not meant to; only once it has closed (or its
/// program hid it, or its title no longer matches) is another taken. While there is none, it looks
/// again at most every <c>searchInterval</c>, since listing every window takes far longer than
/// looking at one. Says in the log when it finds a window, loses sight of it, and loses it.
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

    /// <summary>
    /// The window followed while it is out of sight for now (<see cref="IWindowSource.HiddenForNow"/>),
    /// as it last was; null while it can be seen, or none is followed.
    /// </summary>
    public WindowInfo? Hidden { get; private set; }

    /// <summary>The window followed now, as it is now; null while no matching window can be seen, including while the one followed is out of sight (<see cref="Hidden"/>).</summary>
    public WindowInfo? Find()
    {
        if (_following is { } following)
        {
            WindowInfo? now = _windows.Find(following.Handle);
            if (now is not null && _match.Matches(now))
            {
                if (Hidden is not null)
                {
                    Log.Info($"The window \"{now.Title}\" can be seen again.");
                    Hidden = null;
                }

                return _following = now;
            }

            if (now is null && _windows.HiddenForNow(following.Handle))
            {
                if (Hidden is null)
                {
                    Log.Info($"The window \"{following.Title}\" is minimized or on another desktop; its stream says so until it can be seen again, and takes no other window until it has closed.");
                    Hidden = following;
                }

                return null;
            }

            Hidden = null;
            Log.Info(now is null
                ? $"The window \"{following.Title}\" has closed (or its program hid it); looking for another that matches {CaptureArea.Describe(_match)}."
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
/// A window as a stream of its own (--window), followed wherever it moves, and put in the middle of
/// the stream's fixed size: pixel for pixel while it fits, scaled down to fit, keeping its shape,
/// while it is larger; never made larger. Black fills the rest. What it shows of the window
/// depends on its source (--window-source):
/// <list type="bullet">
/// <item><see cref="WindowSource.Screen"/>: the part of the desktop under the window, cut from a
/// capture of the screens it is on (an <see cref="IScreenSource"/> of every screen, told each time
/// to read only the part under the window, <see cref="IScreenSource.Limit"/>). It is the desktop at
/// the window's place: another window over it shows too.</item>
/// <item><see cref="WindowSource.Window"/>: the window's own picture (<see cref="IWindowContent"/>),
/// even where other windows cover it, placed where the window is on the desktop (so that
/// redactions and paused screens cover the part of it over them). A window that cannot be
/// captured this way shows black with "WINDOW CANNOT BE CAPTURED" and why: never the screen where
/// it is instead, which would show what covers it.</item>
/// </list>
/// While no matching window can be seen the stream shows black with "WINDOW NOT FOUND", and while
/// the one it follows is minimized or on another desktop, "WINDOW NOT VISIBLE"; never another part
/// of the desktop. The window is found with a <see cref="WindowFollower"/>.
/// <para>Threads: the pipeline's capture thread, but for <see cref="Problem"/>.</para>
/// </summary>
internal sealed unsafe class WindowCapturer : IScreenSource
{
    /// <summary>What the stream says while there is no window to show.</summary>
    public const string NotFoundTitle = "WINDOW NOT FOUND";

    /// <summary>What the stream says while the window it follows is minimized or on another desktop.</summary>
    public const string NotVisibleTitle = "WINDOW NOT VISIBLE";

    /// <summary>What the stream says while the window's own picture cannot be had (--window-source window).</summary>
    public const string CannotCaptureTitle = "WINDOW CANNOT BE CAPTURED";

    /// <summary>How long the first picture of a window's own may take to come before the stream says it cannot be captured.</summary>
    internal static readonly TimeSpan FirstPictureTimeout = TimeSpan.FromSeconds(5);

    // The card key of a picture that is plain black, with no text: a window whose first picture has not come yet.
    private const string Waiting = "\n";

    private readonly CaptureArea _area;
    private readonly IScreenSource? _desktop;   // --window-source screen
    private readonly IWindowContent? _content;  // --window-source window
    private readonly WindowFollower _follower;
    private readonly Func<long> _now;
    private byte* _pixels;
    private DesktopView? _view;
    private string? _card; // the card the picture shows instead of a window (its title and detail), while it does
    private volatile string? _problem;

    // With the window's own picture: each new one is drawn here, then compared with the last.
    private byte* _drawn;
    private DesktopRect? _pixelsPlace; // where the window is in _pixels; null while it holds a card
    private DesktopRect? _drawnPlace;  // likewise in _drawn
    private nint _waitingFor;          // the window whose first picture is awaited, and since when
    private long _waitingSince;
    private (nint Window, string Why)? _refusalSaid; // the refusal last logged

    /// <summary>A window's stream that shows the desktop where the window is (--window-source screen).</summary>
    /// <param name="area">The window's area (<see cref="CaptureArea.ForWindow"/>): the stream's size, and which window.</param>
    /// <param name="desktop">A capture of every screen the window can be on; this owns it from here on, and disposes it, even if this throws.</param>
    /// <param name="follower">Finds the window: one for <paramref name="windows"/> unless a test gives its own.</param>
    public WindowCapturer(CaptureArea area, IScreenSource desktop, IWindowSource windows, WindowFollower? follower = null)
        : this(area, desktop, null, windows, follower, null)
    {
    }

    /// <summary>A window's stream that shows the window's own picture (--window-source window).</summary>
    /// <param name="area">The window's area (<see cref="CaptureArea.ForWindow"/>): the stream's size, and which window.</param>
    /// <param name="content">Captures the window's own picture; this owns it from here on, and disposes it, even if this throws.</param>
    /// <param name="follower">Finds the window: one for <paramref name="windows"/> unless a test gives its own.</param>
    /// <param name="now">The time in milliseconds: <see cref="Environment.TickCount64"/> unless a test says otherwise.</param>
    public WindowCapturer(CaptureArea area, IWindowContent content, IWindowSource windows, WindowFollower? follower = null, Func<long>? now = null)
        : this(area, null, content, windows, follower, now)
    {
    }

    private WindowCapturer(CaptureArea area, IScreenSource? desktop, IWindowContent? content, IWindowSource windows, WindowFollower? follower, Func<long>? now)
    {
        try
        {
            _area = area;
            _desktop = desktop;
            _content = content;
            _now = now ?? (() => Environment.TickCount64);
            _follower = follower ?? new WindowFollower(windows, area.Window ?? throw new ArgumentException("The area is not a window's.", nameof(area)));
            _pixels = (byte*)NativeMemory.AllocZeroed((nuint)SizeInBytes);
            if (content is not null)
            {
                _drawn = (byte*)NativeMemory.AllocZeroed((nuint)SizeInBytes);
            }
        }
        catch
        {
            desktop?.Dispose();
            content?.Dispose();
            NativeMemory.Free(_pixels);
            throw;
        }
    }

    /// <inheritdoc/>
    public CaptureArea Area => _area;

    /// <summary>Where the window is in the picture and on the desktop (and, with its own picture, which window it is); null while the picture shows no window.</summary>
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

    /// <summary>How the window is read: as the desktop under it is, or as its own picture is.</summary>
    public string Method => _content?.Method ?? _desktop!.Method;

    /// <summary>The window, or that it cannot be found or captured, is always a picture to send.</summary>
    public bool HasPicture => true;

    /// <summary>That no matching window can be seen, or that it cannot be captured, or the desktop's own problem.</summary>
    public string? Problem => _problem ?? _desktop?.Problem;

    /// <inheritdoc/>
    public bool Changed { get; private set; } = true;

    /// <summary>
    /// Finds the window, captures it, and copies it into <see cref="Pixels"/> (scaled down when it
    /// is larger than the picture), with black where it does not fill the picture. With no window
    /// to be seen, or none that can be captured, the picture says so instead, and this still returns
    /// true. Returns false only when the window's picture could not be read for now
    /// (<paramref name="problem"/> says why); the last picture then stays.
    /// </summary>
    public bool Capture(out string? problem)
    {
        problem = null;
        if (_follower.Find() is not { } window)
        {
            if (_follower.Hidden is null)
            {
                _content?.Stop(); // it has gone; while it is only out of sight, its capture is kept for when it is back
            }

            (string title, string detail) = _follower.Hidden is { } hidden
                ? (NotVisibleTitle, $"\"{Shortened(hidden.Title)}\" is minimized or on another desktop")
                : (NotFoundTitle, $"No window matching {CaptureArea.Describe(_area.Window!)} can be seen");
            _problem = _follower.Hidden is { } outOfSight
                ? $"the window \"{outOfSight.Title}\" is minimized or on another desktop"
                : $"no window matching {CaptureArea.Describe(_area.Window!)} can be seen";
            SayOnCard(title, detail);
            return true;
        }

        return _content is null ? CaptureDesktop(window, out problem) : CaptureOwnPicture(window, out problem);
    }

    /// <inheritdoc/>
    public void SetActive(bool active)
    {
        _desktop?.SetActive(active);
        if (!active)
        {
            _content?.Stop(); // nobody wants pictures: Windows stops capturing, and its border goes
            _waitingFor = 0;  // nor is a first picture awaited meanwhile
        }
    }

    /// <summary>Disposes the desktop capture or the window's, and frees the pictures.</summary>
    public void Dispose()
    {
        _desktop?.Dispose();
        _content?.Dispose();
        NativeMemory.Free(_pixels);
        NativeMemory.Free(_drawn);
        _pixels = null;
        _drawn = null;
    }

    /// <summary>The desktop where the window is (--window-source screen): captures the screens under it, and cuts it from them.</summary>
    private bool CaptureDesktop(WindowInfo window, out string? problem)
    {
        problem = null;
        _problem = null;
        DesktopRect desktopArea = _desktop!.Area.Rect;
        DesktopView view = DesktopView.FitWithin(window.Rect, Width, Height);
        DesktopRect onScreens = window.Rect.Intersect(desktopArea);
        bool captured = true;
        bool desktopChanged = false;
        if (!onScreens.IsEmpty)
        {
            _desktop.Limit = onScreens;
            captured = _desktop.Capture(out problem);
            desktopChanged = _desktop.Changed;
        }

        if (_card is null && view == _view && !desktopChanged)
        {
            Changed = false;
            return captured;
        }

        int stride = Width * 4;
        if (_card is not null || _view?.Picture != view.Picture)
        {
            // The window takes another part of the picture: what it no longer covers becomes black.
            NativeMemory.Clear(_pixels, (nuint)SizeInBytes);
        }

        PictureScaler.Scale(
            (byte*)_desktop.Pixels, _desktop.Width * 4, _desktop.Width, _desktop.Height, window.Rect.Offset(-desktopArea.Left, -desktopArea.Top),
            _pixels, stride, view.Picture);
        _view = view;
        _card = null;
        Changed = true;
        return captured;
    }

    /// <summary>
    /// The window's own picture (--window-source window): takes the newest, if one has come, and
    /// draws it where the window goes in the picture. Windows may send a new picture of a window
    /// that has not changed (Windows 10 sends one whenever it composes the screen), so a new one
    /// that comes out the same leaves the picture unchanged (<see cref="Changed"/> false).
    /// </summary>
    private bool CaptureOwnPicture(WindowInfo window, out string? problem)
    {
        problem = null;
        if (_content!.Follow(window.Handle) is { } refusal)
        {
            Refuse(window, refusal);
            return true;
        }

        bool fresh = _content.Update();
        if (_content.Size is not { } size)
        {
            // Its first picture has not come yet: black for a moment, and if it never comes, why.
            if (_waitingFor != window.Handle)
            {
                (_waitingFor, _waitingSince) = (window.Handle, _now());
            }

            if (_now() - _waitingSince < (long)FirstPictureTimeout.TotalMilliseconds)
            {
                _problem = null;
                SayOnCard(Waiting, string.Empty);
            }
            else
            {
                Refuse(window, $"Windows has sent no picture of it in {FirstPictureTimeout.TotalSeconds:0} seconds");
            }

            return true;
        }

        _waitingFor = 0;
        _problem = null;
        if (_refusalSaid is { } said && said.Window == window.Handle)
        {
            Log.Info($"The window \"{window.Title}\" is being captured again.");
            _refusalSaid = null;
        }

        // Where the window is on the desktop, at the size of its picture: Windows captures its visible frame, which is what the window's place is.
        var shown = new DesktopRect(window.Rect.Left, window.Rect.Top, size.Width, size.Height);
        DesktopView view = DesktopView.FitWithin(shown, Width, Height) with { Window = window.Handle };
        bool samePlace = _card is null && _view is { } last && last.Picture == view.Picture && last.Window == view.Window;
        // A window that moved without changing gives the same picture, with the boxes over it in
        // other places: that is a new picture to send, and to record. (The boxes follow the view,
        // wherever the picture is copied; whether they moved cannot be left to the copies to tell,
        // one of which may have placed them already.)
        bool moved = _view != view;
        if (!fresh && samePlace)
        {
            _view = view;
            Changed = moved;
            return true;
        }

        if (_drawnPlace != view.Picture)
        {
            NativeMemory.Clear(_drawn, (nuint)SizeInBytes);
        }

        if (!_content.Draw(_drawn, Width * 4, view.Picture))
        {
            _drawnPlace = null; // partly drawn, maybe
            problem = "the window's picture could not be read";
            Changed = false;
            return false;
        }

        _drawnPlace = view.Picture;
        if (samePlace && new ReadOnlySpan<byte>(_drawn, SizeInBytes).SequenceEqual(new ReadOnlySpan<byte>(_pixels, SizeInBytes)))
        {
            _view = view;
            Changed = moved;
            return true;
        }

        byte* newest = _drawn;
        _drawn = _pixels;
        _pixels = newest;
        (_pixelsPlace, _drawnPlace) = (_drawnPlace, _pixelsPlace);
        _view = view;
        _card = null;
        Changed = true;
        return true;
    }

    /// <summary>
    /// The window's own picture cannot be had: the picture says so, and why, and the log says so
    /// once. Never the screen where the window is in its place: the window's own picture was asked
    /// for to keep out whatever covers it.
    /// </summary>
    private void Refuse(WindowInfo window, string why)
    {
        if (_refusalSaid != (window.Handle, why))
        {
            _refusalSaid = (window.Handle, why);
            Log.Warn($"The window \"{window.Title}\" cannot be captured on its own (--window-source window): {why}. Its stream says so until it can; it does not show the screen there instead.");
        }

        _problem = $"the window \"{window.Title}\" cannot be captured on its own: {why}";
        int bracket = why.IndexOf(" (", StringComparison.Ordinal);
        string detail = bracket > 0 ? why[..bracket] : why;
        SayOnCard(CannotCaptureTitle, Shortened(char.ToUpperInvariant(detail[0]) + detail[1..]));
    }

    /// <summary>Shows a card in place of the window, unless it shows that card already (then <see cref="Changed"/> is false).</summary>
    private void SayOnCard(string title, string detail)
    {
        string card = $"{title}\n{detail}";
        Changed = _card != card;
        if (Changed)
        {
            ShowCard(title, detail);
            _card = card;
        }
    }

    /// <summary>Black, with the title ("WINDOW NOT FOUND", "WINDOW NOT VISIBLE") and the detail across it; plain black for <see cref="Waiting"/>.</summary>
    private void ShowCard(string title, string detail)
    {
        NativeMemory.Clear(_pixels, (nuint)SizeInBytes);
        _pixelsPlace = null;
        _view = null;
        if (title == Waiting)
        {
            return;
        }

        // Sized to fit across the picture: a letter of Segoe UI is about half as wide as it is tall, a bold one a little more.
        int titleHeight = Math.Max(8, Math.Min(Height / 7, Width * 10 / (title.Length * 7)));
        int detailHeight = Math.Max(6, Math.Min(titleHeight / 2, Width * 10 / (Math.Max(detail.Length, 1) * 6)));
        TextOverlay.Write(_pixels, Width, Height, new TextLine(title, titleHeight, Bold: true), new TextLine(detail, detailHeight, Bold: false));
    }

    /// <summary>A window's title as the card shows it: at most 60 characters, with no control characters.</summary>
    private static string Shortened(string title)
    {
        string clean = new([.. title.Select(c => char.IsControl(c) ? ' ' : c)]);
        return clean.Length <= 60 ? clean : $"{clean[..59]}…";
    }
}
