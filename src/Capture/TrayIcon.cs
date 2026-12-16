using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Capture.Output;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture;

/// <summary>
/// The notification-area ("tray") icon (--tray, on unless --no-tray): while the capture client
/// runs, it shows the person at this PC whether they are being recorded and who is watching
/// (<see cref="TrayView"/> says how), with a notification when someone starts watching; and its
/// menu, on a right or left click, lists who is watching, pauses, resumes, starts and stops the
/// recording, opens the viewer page, and quits as Ctrl+C would.
/// <para>
/// Windows tells a tray icon's clicks to a window, through the message queue of the thread that
/// made it, so the icon has a hidden window and a thread of its own, as <see cref="PauseHotkey"/>
/// and <see cref="SessionEndWatcher"/> do. The window is a top-level one, never shown: a
/// message-only window would not hear that Explorer has started again (TaskbarCreated), after
/// which the icon has to be added again. Until the taskbar is there to show it (a capture started
/// at sign-in may be early), the icon is tried again every few seconds.
/// </para>
/// </summary>
internal sealed unsafe class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private const uint IconEvent = WM.WM_APP + 1;  // what is done to the icon: clicks and keys
    private const uint StateChanged = WM.WM_APP + 2; // a new state to show
    private const nuint RetryTimer = 1;
    private const uint RetryMilliseconds = 3000;

    // Each instance has a window class of its own, as in SessionEndWatcher.
    private static int s_instances;

    private readonly CaptureSession _session;
    private readonly Action _quit;
    private readonly string? _viewerAddress;
    private readonly string _className = $"Capture.Tray.{Environment.ProcessId}.{Interlocked.Increment(ref s_instances)}";
    private readonly WindowProcedureHandler _windowProcedure; // kept referenced: the window calls it
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Dictionary<(TrayLook Look, bool Watched), HICON> _icons = []; // the tray thread's
    private readonly object _stateLock = new();
    private PresenceState _state; // under _stateLock: the latest state the session reported

    // The tray thread's.
    private TrayView _shown;
    private uint _taskbarCreated;
    private bool _added;
    private bool _toldAdded;
    private bool _toldWaiting;
    private bool _inMenu;
    private long _noticedUpTo; // the highest Watcher.Id a notification has been shown for (TrayView.NoticeFor)
    private long _talkNoticedUpTo; // the highest TalkBackState.Number a notification has been shown for
    private IReadOnlyList<Watcher> _watchingBefore = []; // who was watching when last looked (TrayView.NoticeFor)

    private TrayIcon(CaptureSession session, Action quit)
    {
        _session = session;
        _quit = quit;
        _viewerAddress = session.ViewerAddress;
        _state = session.GetPresence();
        _shown = TrayView.For(_state, _viewerAddress is not null);
        _windowProcedure = WindowProcedure;
        _thread = new Thread(Run) { IsBackground = true, Name = "tray-icon" };
        _thread.SetApartmentState(ApartmentState.STA); // for opening the viewer page through the shell
        _thread.Start();
        _ready.Wait();
    }

    private delegate LRESULT WindowProcedureHandler(HWND window, uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>The hidden window, or null if it could not be created (then there is no icon).</summary>
    private HWND Window { get; set; }

    /// <summary>
    /// Shows the icon for <paramref name="session"/>, kept up to date as its state changes;
    /// <paramref name="quit"/> stops the capture client cleanly, as Ctrl+C does. Null, saying why,
    /// when Windows will not give it a window.
    /// </summary>
    public static TrayIcon? Start(CaptureSession session, Action quit)
    {
        var tray = new TrayIcon(session, quit);
        if (tray.Window == HWND.NULL)
        {
            tray.Dispose();
            return null;
        }

        session.PresenceUpdated += tray.Show;
        return tray;
    }

    /// <summary>Removes the icon.</summary>
    public void Dispose()
    {
        _session.PresenceUpdated -= Show;
        if (Window != HWND.NULL)
        {
            PostMessageW(Window, WM.WM_CLOSE, 0, 0);
            Threads.Stop(_thread, TimeSpan.FromSeconds(2), "its icon may stay until the mouse passes over it");
        }

        _ready.Dispose();
    }

    /// <summary>Why the last Win32 call failed.</summary>
    private static string LastError() => Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());

    /// <summary>A new state from the session (on its update thread): the icon shows it soon after.</summary>
    private void Show(PresenceState state)
    {
        lock (_stateLock)
        {
            if (state == _state)
            {
                return;
            }

            _state = state;
        }

        PostMessageW(Window, StateChanged, 0, 0);
    }

    private void Run()
    {
        HINSTANCE instance = (HINSTANCE)GetModuleHandleW(null);
        fixed (char* className = _className)
        {
            try
            {
                var windowClass = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (delegate* unmanaged<HWND, uint, WPARAM, LPARAM, LRESULT>)Marshal.GetFunctionPointerForDelegate(_windowProcedure),
                    hInstance = instance,
                    lpszClassName = className,
                };

                if (RegisterClassExW(&windowClass) == 0)
                {
                    Log.Warn($"There is no tray icon: no window class ({LastError()}).");
                    return;
                }

                // Top level, never shown: see the class remarks.
                fixed (char* title = "capture tray icon")
                {
                    Window = CreateWindowExW(0, className, title, 0, 0, 0, 0, 0, HWND.NULL, HMENU.NULL, instance, null);
                }

                if (Window == HWND.NULL)
                {
                    Log.Warn($"There is no tray icon: no window ({LastError()}).");
                    UnregisterClassW(className, instance);
                    return;
                }

                fixed (char* name = "TaskbarCreated")
                {
                    _taskbarCreated = RegisterWindowMessageW(name);
                }

                // Run elevated, Windows would keep Explorer's message out: let it in.
                ChangeWindowMessageFilterEx(Window, _taskbarCreated, MSGFLT_ALLOW, null);
            }
            finally
            {
                _ready.Set();
            }

            Add();
            MSG message = default;
            while (GetMessageW(&message, HWND.NULL, 0, 0) > 0)
            {
                DispatchMessageW(&message);
            }

            foreach (HICON icon in _icons.Values)
            {
                DestroyIcon(icon);
            }

            UnregisterClassW(className, instance);
        }
    }

    private LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case IconEvent:
                // NOTIFYICON_VERSION_4: the event in the low word, the point to show a menu at in wParam.
                uint happened = (uint)((nint)lParam & 0xFFFF);
                if (happened is WM.WM_CONTEXTMENU or NIN_SELECT or NIN_KEYSELECT)
                {
                    ShowMenu((short)((nuint)wParam & 0xFFFF), (short)(((nuint)wParam >> 16) & 0xFFFF));
                }

                return 0;

            case StateChanged:
                Update();
                return 0;

            case WM.WM_TIMER when (nuint)wParam == RetryTimer:
                Add();
                return 0;

            case WM.WM_CLOSE:
                if (_inMenu)
                {
                    // Not while the menu is open: close it, then this again.
                    EndMenu();
                    PostMessageW(window, WM.WM_CLOSE, 0, 0);
                    return 0;
                }

                Remove();
                DestroyWindow(window);
                return 0;

            case WM.WM_DESTROY:
                PostQuitMessage(0);
                return 0;

            default:
                if (message == _taskbarCreated && _taskbarCreated != 0)
                {
                    // Explorer started again, with an empty notification area.
                    Log.Debug("The taskbar was created again; adding the tray icon again.");
                    _added = false;
                    Add();
                    return 0;
                }

                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    /// <summary>The icon's data, with the picture and tooltip for what is shown now.</summary>
    private NOTIFYICONDATAW Data()
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = Window,
            uID = IconId,
            uFlags = (uint)(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP),
            uCallbackMessage = IconEvent,
            hIcon = IconFor(_shown.Look, _shown.Watched),
        };

        Span<char> tip = data.szTip;
        _shown.Tooltip.AsSpan(0, Math.Min(_shown.Tooltip.Length, tip.Length - 1)).CopyTo(tip);
        return data;
    }

    /// <summary>Adds the icon; if the taskbar is not there to take it yet, tries again a little later.</summary>
    private void Add()
    {
        Update(show: false);
        NOTIFYICONDATAW data = Data();

        // An add that timed out may still have added it: then it can be changed.
        bool added = Shell_NotifyIconW((uint)NIM_ADD, &data) || Shell_NotifyIconW((uint)NIM_MODIFY, &data);
        if (!added)
        {
            if (!_toldWaiting)
            {
                _toldWaiting = true;
                Log.Warn($"The tray icon cannot be shown yet (is the taskbar there?); trying again every {RetryMilliseconds / 1000} s.");
            }

            SetTimer(Window, RetryTimer, RetryMilliseconds, null);
            return;
        }

        KillTimer(Window, RetryTimer);
        data.Anonymous.uVersion = (uint)NOTIFYICON_VERSION_4;
        Shell_NotifyIconW((uint)NIM_SETVERSION, &data);
        _added = true;
        if (!_toldAdded)
        {
            _toldAdded = true;
            Log.Info("The tray icon shows whether this PC is being recorded and who is watching; its menu pauses, resumes and quits (--no-tray turns it off).");
        }
    }

    /// <summary>Takes the icon away (as the program ends: otherwise it would stay until the mouse passes over it).</summary>
    private void Remove()
    {
        KillTimer(Window, RetryTimer);
        if (!_added)
        {
            return;
        }

        NOTIFYICONDATAW data = Data();
        _added = false;
        if (Shell_NotifyIconW((uint)NIM_DELETE, &data))
        {
            Log.Debug("The tray icon is removed.");
        }
        else
        {
            Log.Debug($"The tray icon could not be removed ({LastError()}).");
        }
    }

    /// <summary>Works out what to show for the latest state, and shows it when it differs.</summary>
    private void Update(bool show = true)
    {
        PresenceState state;
        lock (_stateLock)
        {
            state = _state;
        }

        TrayView view = TrayView.For(state, _viewerAddress is not null);
        bool differs = view.Look != _shown.Look || view.Watched != _shown.Watched || view.Tooltip != _shown.Tooltip;
        _shown = view;
        if (show && differs && _added)
        {
            NOTIFYICONDATAW data = Data();
            Shell_NotifyIconW((uint)NIM_MODIFY, &data);
        }

        // Someone started watching: a notification, once for each (not again after a pause, say); or
        // someone started talking back, each time they start.
        // Another window of someone watching already (a pop-out of the viewer page) is not told of,
        // now or when the first window closes: whoever is watching is seen, told of or not.
        TrayNotice? notice = TrayView.NoticeFor(state.Watchers, _noticedUpTo, _talkNoticedUpTo, state.CallersRecorded, _watchingBefore);
        if (state.Watchers is { Count: > 0 } watchers)
        {
            _noticedUpTo = Math.Max(_noticedUpTo, watchers.Max(watcher => watcher.Id));
            _talkNoticedUpTo = TrayView.TalkSeenUpTo(watchers, _talkNoticedUpTo);
        }

        _watchingBefore = state.Watchers ?? [];
        if (notice is { } shown && _added)
        {
            Notify(shown);
        }
    }

    /// <summary>Shows a notification from the icon (Windows 10 shows it as a toast, and keeps it in the Action Center).</summary>
    private void Notify(TrayNotice notice)
    {
        NOTIFYICONDATAW data = Data();
        data.uFlags |= (uint)NIF_INFO;
        data.dwInfoFlags = (uint)NIIF.NIIF_INFO;
        Span<char> title = data.szInfoTitle;
        notice.Title.AsSpan(0, Math.Min(notice.Title.Length, title.Length - 1)).CopyTo(title);
        Span<char> text = data.szInfo;
        notice.Text.AsSpan(0, Math.Min(notice.Text.Length, text.Length - 1)).CopyTo(text);
        if (!Shell_NotifyIconW((uint)NIM_MODIFY, &data))
        {
            Log.Debug($"The tray icon's notification that someone started watching could not be shown ({LastError()}).");
        }
    }

    /// <summary>The picture for a look, drawn the first time it is needed at the size of the notification area's icons.</summary>
    private HICON IconFor(TrayLook look, bool watched)
    {
        if (!_icons.TryGetValue((look, watched), out HICON icon))
        {
            int size = GetSystemMetrics(SM.SM_CXSMICON) is > 0 and var small ? small : 16;
            using Bitmap picture = TrayView.Draw(look, watched, size);
            icon = (HICON)picture.GetHicon();
            _icons[(look, watched)] = icon;
        }

        return icon;
    }

    private void ShowMenu(int x, int y)
    {
        Update();
        HMENU menu = CreatePopupMenu();
        if (menu == HMENU.NULL)
        {
            return;
        }

        // Each item's id is its place in the menu, plus one (0 is no choice): several items can
        // have the same command, for different callers. The menu is kept as shown, since the state
        // can change while it is open.
        IReadOnlyList<TrayMenuItem> items = _shown.Menu;
        int chosen;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                TrayMenuItem item = items[i];
                if (item.SeparatorBefore)
                {
                    AppendMenuW(menu, (uint)MF.MF_SEPARATOR, 0, null);
                }

                fixed (char* text = item.Text.Replace("&", "&&", StringComparison.Ordinal))
                {
                    AppendMenuW(menu, (uint)(MF.MF_STRING | (item.Enabled ? 0 : MF.MF_GRAYED) | (item.Checked ? MF.MF_CHECKED : 0)), (nuint)(i + 1), text);
                }
            }

            // So that the menu closes when the mouse is clicked elsewhere (see TrackPopupMenu's remarks).
            SetForegroundWindow(Window);
            _inMenu = true;
            chosen = TrackPopupMenuEx(menu, (uint)(TPM.TPM_RIGHTBUTTON | TPM.TPM_RETURNCMD | TPM.TPM_NONOTIFY), x, y, Window, null);
            _inMenu = false;
            PostMessageW(Window, WM.WM_NULL, 0, 0);
        }
        finally
        {
            DestroyMenu(menu);
        }

        if (chosen > 0 && chosen <= items.Count)
        {
            CarryOut(items[chosen - 1]);
        }
    }

    private void CarryOut(TrayMenuItem item)
    {
        switch (item.Command)
        {
            case TrayCommand.Mute or TrayCommand.Unmute or TrayCommand.ShowVideo when _session.TalkBack is { } callers:
                Log.Info($"Tray icon: {item.Text}.");
                if (item.Command == TrayCommand.ShowVideo)
                {
                    callers.ShowVideo(item.Caller);
                }
                else
                {
                    callers.Mute(item.Caller, item.Command == TrayCommand.Mute);
                }

                break;

            case TrayCommand.OpenViewer when _viewerAddress is not null:
                Log.Info("Tray icon: opening the viewer page in the browser.");
                try
                {
                    // The address has the token in it: it goes to the browser, not to the log.
                    using Process? browser = Process.Start(new ProcessStartInfo(_viewerAddress) { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Log.Warn($"The viewer page could not be opened: {ex.Message}");
                }

                break;

            case TrayCommand.OpenPhone:
                _session.ShowPhone();
                break;

            case TrayCommand.CallForHelp:
                Log.Info("Tray icon: call for help.");
                _session.CallForHelp();
                break;

            case TrayCommand.DoNotDisturb:
                Log.Info($"Tray icon: do not disturb {(item.Checked ? "off" : "on")}.");
                _session.SetDoNotDisturb(!item.Checked);
                break;

            case TrayCommand.Quit:
                Log.Info("Tray icon: quit.");
                _quit();
                break;

            default:
                if (TrayView.CommandFor(item.Command) is not { } request)
                {
                    break;
                }

                Log.Info($"Tray icon: {request}.");
                try
                {
                    using RequestContext.Scope asking = RequestContext.Asking("the tray icon");
                    _session.Execute(request);
                }
                catch (RefusedException ex)
                {
                    Log.Warn(ex.Message);
                }
                catch (Exception ex)
                {
                    Log.Error($"The tray icon's command failed: {ex.Message}", ex);
                }

                Update();
                break;
        }
    }
}
