using Capture.Video;

namespace Capture.Tests;

/// <summary>Stand-in desktop windows for the privacy rules: a test says which windows there are, and the watcher is told at once.</summary>
internal sealed class FakeWindows : IWindowSource
{
    private readonly object _lock = new();
    private IReadOnlyList<WindowInfo> _windows = [];
    private HashSet<nint> _hiddenForNow = [];
    private Action? _changed;

    /// <summary>A window for <see cref="Show"/>.</summary>
    public static WindowInfo Window(nint handle, string title, string process, DesktopRect rect, bool foreground = false) =>
        new(handle, title, process, rect, foreground);

    /// <summary>Makes these the windows that can be seen, and tells whoever watches. Any other is closed (no longer <see cref="HideForNow"/>).</summary>
    public void Show(params WindowInfo[] windows)
    {
        Action? changed;
        lock (_lock)
        {
            _windows = windows;
            _hiddenForNow = [];
            changed = _changed;
        }

        changed?.Invoke();
    }

    /// <summary>Makes these windows (not among those shown) minimized, or on another desktop: there, but out of sight, until the next <see cref="Show"/>.</summary>
    public void HideForNow(params nint[] handles)
    {
        lock (_lock)
        {
            _hiddenForNow = [.. handles];
        }
    }

    public IReadOnlyList<WindowInfo> List()
    {
        lock (_lock)
        {
            return _windows;
        }
    }

    public WindowInfo? Find(nint handle)
    {
        lock (_lock)
        {
            return _windows.FirstOrDefault(window => window.Handle == handle);
        }
    }

    public bool HiddenForNow(nint handle)
    {
        lock (_lock)
        {
            return _hiddenForNow.Contains(handle) && !_windows.Any(window => window.Handle == handle);
        }
    }

    public IDisposable Watch(Action changed)
    {
        lock (_lock)
        {
            _changed = changed;
        }

        return new Unwatch(this);
    }

    private sealed class Unwatch(FakeWindows windows) : IDisposable
    {
        public void Dispose()
        {
            lock (windows._lock)
            {
                windows._changed = null;
            }
        }
    }
}
