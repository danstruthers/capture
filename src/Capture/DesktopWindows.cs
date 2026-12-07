using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture;

/// <summary>The windows on the desktop, as the privacy rules see them: <see cref="DesktopWindows"/>, unless a test puts stand-ins in their place.</summary>
internal interface IWindowSource
{
    /// <summary>The top-level windows that can be seen now: not minimized, hidden or cloaked.</summary>
    IReadOnlyList<WindowInfo> List();

    /// <summary>
    /// The window <paramref name="handle"/> (from <see cref="List"/>) as it is now; null when it
    /// has gone or cannot be seen. Far quicker than listing every window, for following one.
    /// </summary>
    WindowInfo? Find(nint handle);

    /// <summary>
    /// Whether the window <paramref name="handle"/> is still there and shown, but cannot be seen for
    /// now: minimized, on another virtual desktop (cloaked), or of no size. False once it has
    /// closed, or its program has hidden it, as some do instead of closing.
    /// </summary>
    bool HiddenForNow(nint handle);

    /// <summary>
    /// Calls <paramref name="changed"/> (on a thread of the source's) whenever a window may have
    /// appeared, gone, moved, been renamed or come to the foreground, until the result is disposed.
    /// It may be called often, and for changes that matter to nobody.
    /// </summary>
    IDisposable Watch(Action changed);
}

/// <summary>
/// This desktop's windows, through Win32: listed with EnumWindows, and watched with
/// SetWinEventHook on a thread of its own, which Windows calls through its message queue.
/// Positions are in desktop pixels, as the capture's are (the process is DPI aware), and are the
/// window's visible frame, without the invisible borders Windows 10 and later draw around it.
/// </summary>
internal sealed unsafe class DesktopWindows : IWindowSource
{
    /// <summary>The one instance: the desktop has only one set of windows, and only one may watch them (<see cref="Watch"/>).</summary>
    public static DesktopWindows Instance { get; } = new();

    // The event hook calls a static function; it passes the call on to whoever is watching.
    private static Action? s_changed;

    private DesktopWindows()
    {
    }

    /// <inheritdoc/>
    public IReadOnlyList<WindowInfo> List()
    {
        var handles = new List<HWND>();
        GCHandle list = GCHandle.Alloc(handles);
        try
        {
            EnumWindows(&Add, (LPARAM)GCHandle.ToIntPtr(list));
        }
        finally
        {
            list.Free();
        }

        HWND foreground = GetForegroundWindow();
        var names = new Dictionary<uint, string>(); // process id -> file name, within this listing
        var windows = new List<WindowInfo>();
        foreach (HWND window in handles)
        {
            if (!IsWindowVisible(window) || IsIconic(window) || IsCloaked(window) || Bounds(window) is not { IsEmpty: false } rect)
            {
                continue;
            }

            uint processId = 0;
            GetWindowThreadProcessId(window, &processId);
            if (!names.TryGetValue(processId, out string? process))
            {
                names[processId] = process = ProcessName(processId);
            }

            windows.Add(new WindowInfo(window, Title(window), process, rect, window == foreground));
        }

        return windows;
    }

    /// <inheritdoc/>
    public WindowInfo? Find(nint handle)
    {
        var window = (HWND)handle;
        if (!IsWindow(window) || !IsWindowVisible(window) || IsIconic(window) || IsCloaked(window) || Bounds(window) is not { IsEmpty: false } rect)
        {
            return null;
        }

        uint processId = 0;
        GetWindowThreadProcessId(window, &processId);
        return new WindowInfo(handle, Title(window), ProcessName(processId), rect, window == GetForegroundWindow());
    }

    /// <inheritdoc/>
    public bool HiddenForNow(nint handle)
    {
        var window = (HWND)handle;
        return IsWindow(window) && IsWindowVisible(window) && (IsIconic(window) || IsCloaked(window) || Bounds(window) is not { IsEmpty: false });
    }

    /// <inheritdoc/>
    /// <remarks>Only one watcher at a time: a second throws <see cref="InvalidOperationException"/> until the first is disposed.</remarks>
    public IDisposable Watch(Action changed) => new Watcher(changed);

    [UnmanagedCallersOnly]
    private static BOOL Add(HWND window, LPARAM list)
    {
        ((List<HWND>)GCHandle.FromIntPtr(list).Target!).Add(window);
        return BOOL.TRUE;
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(HWINEVENTHOOK hook, uint type, HWND window, int objectId, int childId, uint thread, uint time)
    {
        // Only top-level windows themselves; the pointer and the controls inside windows move all the time.
        if (window != HWND.NULL && objectId == OBJID.OBJID_WINDOW && childId == CHILDID_SELF && GetAncestor(window, GA.GA_ROOT) == window)
        {
            s_changed?.Invoke();
        }
    }

    private static bool IsCloaked(HWND window)
    {
        uint cloaked = 0;
        return DwmGetWindowAttribute(window, (uint)DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint)).SUCCEEDED && cloaked != 0;
    }

    /// <summary>The window's visible frame; its whole rectangle where the frame cannot be read.</summary>
    private static DesktopRect? Bounds(HWND window)
    {
        RECT rect;
        if (DwmGetWindowAttribute(window, (uint)DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &rect, (uint)sizeof(RECT)).FAILED && !GetWindowRect(window, &rect))
        {
            return null;
        }

        return new DesktopRect(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
    }

    private static string Title(HWND window)
    {
        int length = GetWindowTextLengthW(window);
        if (length <= 0)
        {
            return string.Empty;
        }

        char[] text = new char[length + 1];
        fixed (char* buffer = text)
        {
            return new string(buffer, 0, GetWindowTextW(window, buffer, text.Length));
        }
    }

    /// <summary>The file name of the process's program ("chrome.exe"); empty when Windows will not say (an elevated program, for one).</summary>
    private static string ProcessName(uint processId)
    {
        HANDLE process = OpenProcess(PROCESS.PROCESS_QUERY_LIMITED_INFORMATION, BOOL.FALSE, processId);
        if (process == HANDLE.NULL)
        {
            return string.Empty;
        }

        try
        {
            char* path = stackalloc char[1024];
            uint length = 1024;
            return QueryFullProcessImageNameW(process, 0, path, &length) ? Path.GetFileName(new string(path, 0, (int)length)) : string.Empty;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>The event hooks, on a thread with a message loop, while someone watches.</summary>
    private sealed class Watcher : IDisposable
    {
        // The window events that can change what the rules see.
        private static readonly (uint First, uint Last)[] Events =
        [
            (EVENT.EVENT_SYSTEM_FOREGROUND, EVENT.EVENT_SYSTEM_FOREGROUND),
            (EVENT.EVENT_SYSTEM_MINIMIZESTART, EVENT.EVENT_SYSTEM_MINIMIZEEND),
            (EVENT.EVENT_OBJECT_DESTROY, EVENT.EVENT_OBJECT_HIDE),
            (EVENT.EVENT_OBJECT_LOCATIONCHANGE, EVENT.EVENT_OBJECT_NAMECHANGE),
            (EVENT.EVENT_OBJECT_CLOAKED, EVENT.EVENT_OBJECT_UNCLOAKED),
        ];

        private readonly Thread _thread;
        private uint _threadId;

        /// <summary>Starts the thread that hooks the window events, and returns once it is running. Throws <see cref="InvalidOperationException"/> if another watcher is still on.</summary>
        public Watcher(Action changed)
        {
            if (Interlocked.CompareExchange(ref s_changed, changed, null) is not null)
            {
                throw new InvalidOperationException("The desktop's windows are already being watched.");
            }

            using var started = new ManualResetEventSlim(false);
            _thread = new Thread(() => Run(started)) { IsBackground = true, Name = "window-events" };
            _thread.Start();
            started.Wait();
        }

        /// <summary>Unhooks the window events and ends the thread, waiting for up to 2 s; then another watcher may start.</summary>
        public void Dispose()
        {
            if (Volatile.Read(ref _threadId) is var id and not 0)
            {
                PostThreadMessageW(id, WM.WM_QUIT, 0, 0);
            }

            _thread.Join(TimeSpan.FromSeconds(2));
            s_changed = null;
        }

        private void Run(ManualResetEventSlim started)
        {
            Volatile.Write(ref _threadId, GetCurrentThreadId());
            var hooks = new List<HWINEVENTHOOK>();
            foreach ((uint first, uint last) in Events)
            {
                HWINEVENTHOOK hook = SetWinEventHook(first, last, HMODULE.NULL, &OnEvent, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                if (hook != HWINEVENTHOOK.NULL)
                {
                    hooks.Add(hook);
                }
            }

            started.Set();
            try
            {
                MSG message;
                while (GetMessageW(&message, HWND.NULL, 0, 0) > 0)
                {
                    DispatchMessageW(&message);
                }
            }
            finally
            {
                foreach (HWINEVENTHOOK hook in hooks)
                {
                    UnhookWinEvent(hook);
                }
            }
        }
    }
}
