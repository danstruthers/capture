using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Capture.Appearance;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.TalkBack;

/// <summary>
/// A window at this PC for each caller who sends their camera (<see cref="TalkBackCallers"/>),
/// named for them, showing their newest picture as large as the window allows, with black bars
/// where the shapes differ. The windows are left out of every screen capture
/// (WDA_EXCLUDEFROMCAPTURE), so that a caller's picture is never recorded or sent to viewers,
/// though the screen it is on is. They open without taking the focus from whatever the person at
/// this PC is doing.
/// <para>
/// Closing a caller's window tells <c>closed</c>, which keeps it closed until the person asks for
/// it again; its window menu (the icon at its top left, or Alt+Space) mutes or unmutes the caller.
/// The windows have a thread of their own, with its own message queue, as the tray icon's does;
/// <see cref="Show"/> and <see cref="Close"/> only queue what is to be done, and never wait for it.
/// </para>
/// </summary>
internal sealed unsafe class CallerWindows : IDisposable
{
    /// <summary>The window menu's item that mutes or unmutes the caller: below the system's own commands (0xF000 on), with the low four bits clear as they must be.</summary>
    public const uint MuteCommand = 0x0010;

    private const uint Work = WM.WM_APP + 1; // to the control window: something is queued
    private const uint Quit = WM.WM_APP + 2; // to the control window: close every window and stop
    private const uint Repaint = WM.WM_APP + 3; // to the control window: the notice changed
    private const int NoticePadding = 6;        // pixels between the notice's words and the edges of its band
    private const int LargestSide = 480;     // the largest a window is opened, in pixels of its picture

    // Each instance has window classes of its own, as the tray icon does.
    private static int s_instances;

    private readonly Action<long> _closed;
    private readonly Action<long, bool> _mute;
    private readonly Func<long, bool> _isMuted;
    private readonly bool _visible;
    private readonly Func<Look> _look;
    private readonly string _className;
    private readonly string _controlClassName;
    private readonly WindowProcedureHandler _procedure;        // kept referenced: the windows call it
    private readonly WindowProcedureHandler _controlProcedure; // likewise
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _lock = new();
    private readonly List<Step> _steps = []; // under _lock: what is to be done, in order
    private readonly ConcurrentDictionary<long, HWND> _windowOf = new(); // written by the windows' thread
    private bool _workPosted; // under _lock
    private volatile string? _notice;

    // The windows' thread's.
    private readonly Dictionary<HWND, Caller> _callers = [];
    private HWND _control;
    private Look _shown; // the look the windows have now

    /// <param name="closed">Told, on the windows' thread, that the person at this PC closed a caller's window.</param>
    /// <param name="mute">Mutes (true) or unmutes a caller, as the window menu asks; on the windows' thread.</param>
    /// <param name="isMuted">Whether a caller is muted, for the window menu's item.</param>
    /// <param name="visible">Whether the windows are shown: false for tests.</param>
    /// <param name="look">How the windows look now (<see cref="Look.Current"/>), asked again when Windows' settings change; as Windows is set if left out.</param>
    public CallerWindows(Action<long> closed, Action<long, bool> mute, Func<long, bool> isMuted, bool visible = true, Func<Look>? look = null)
    {
        _look = look ?? (static () => Look.Current(ThemeChoice.Windows));
        _shown = _look();
        _closed = closed;
        _mute = mute;
        _isMuted = isMuted;
        _visible = visible;
        int instance = Interlocked.Increment(ref s_instances);
        _className = $"Capture.Caller.{Environment.ProcessId}.{instance}";
        _controlClassName = $"Capture.CallerControl.{Environment.ProcessId}.{instance}";
        _procedure = WindowProcedure;
        _controlProcedure = ControlProcedure;
        _thread = new Thread(Run) { IsBackground = true, Name = "caller-windows" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
    }

    private delegate LRESULT WindowProcedureHandler(HWND window, uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>Shows a caller's newest picture in their window, named <paramref name="name"/>, opening it if it is not open. Does not wait.</summary>
    public void Show(long caller, string name, DecodedPicture picture)
    {
        lock (_lock)
        {
            // Only the newest picture is worth drawing: one of theirs still queued goes, unless a
            // close comes after it (then the window closes, and opens again for this one).
            for (int i = _steps.Count - 1; i >= 0; i--)
            {
                if (_steps[i].Caller != caller)
                {
                    continue;
                }

                if (_steps[i].Picture is not null)
                {
                    _steps.RemoveAt(i);
                }

                break;
            }

            Queue(new Step(caller, name, picture));
        }
    }

    /// <summary>Closes a caller's window, if it is open. Does not wait.</summary>
    public void Close(long caller)
    {
        lock (_lock)
        {
            Queue(new Step(caller, null, null));
        }
    }

    /// <summary>
    /// What every caller's window says across the bottom of the picture, in white on red: that
    /// callers' sound is being recorded (<see cref="CallerPlayback.Warning"/>); null for nothing.
    /// Setting it to something else redraws the windows open, and does not wait.
    /// </summary>
    public string? Notice
    {
        get => _notice;
        set
        {
            if (_notice == value)
            {
                return;
            }

            _notice = value;
            if (_control != HWND.NULL)
            {
                PostMessageW(_control, Repaint, 0, 0);
            }
        }
    }

    /// <summary>A caller's window, if one is open: for tests.</summary>
    internal HWND? WindowOf(long caller) => _windowOf.TryGetValue(caller, out HWND window) ? window : null;

    /// <summary>Closes every window.</summary>
    public void Dispose()
    {
        if (_control != HWND.NULL)
        {
            PostMessageW(_control, Quit, 0, 0);
            Threads.Stop(_thread, TimeSpan.FromSeconds(2), "callers' windows may stay open");
        }

        _ready.Dispose();
    }

    /// <summary>Why the last Win32 call failed.</summary>
    private static string LastError() => Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());

    /// <summary>Queues a step, and wakes the windows' thread if it is not woken already. Called holding _lock.</summary>
    private void Queue(Step step)
    {
        _steps.Add(step);
        if (!_workPosted && _control != HWND.NULL)
        {
            _workPosted = PostMessageW(_control, Work, 0, 0);
        }
    }

    private void Run()
    {
        HINSTANCE instance = (HINSTANCE)GetModuleHandleW(null);
        fixed (char* className = _className)
        fixed (char* controlClassName = _controlClassName)
        {
            try
            {
                var windowClass = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    style = CS.CS_HREDRAW | CS.CS_VREDRAW,
                    lpfnWndProc = (delegate* unmanaged<HWND, uint, WPARAM, LPARAM, LRESULT>)Marshal.GetFunctionPointerForDelegate(_procedure),
                    hInstance = instance,
                    hCursor = LoadCursorW(HINSTANCE.NULL, IDC.IDC_ARROW),
                    lpszClassName = className,
                };
                var controlClass = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (delegate* unmanaged<HWND, uint, WPARAM, LPARAM, LRESULT>)Marshal.GetFunctionPointerForDelegate(_controlProcedure),
                    hInstance = instance,
                    lpszClassName = controlClassName,
                };

                if (RegisterClassExW(&windowClass) == 0 || RegisterClassExW(&controlClass) == 0)
                {
                    Log.Warn($"Talk back: callers' video cannot be shown: no window class ({LastError()}).");
                    return;
                }

                // A message-only window takes the work: unlike the thread's own messages, its
                // messages are not lost while a caller's window is being moved or sized.
                _control = CreateWindowExW(0, controlClassName, null, 0, 0, 0, 0, 0, HWND.HWND_MESSAGE, HMENU.NULL, instance, null);
                if (_control == HWND.NULL)
                {
                    Log.Warn($"Talk back: callers' video cannot be shown: no window ({LastError()}).");
                    return;
                }
            }
            finally
            {
                _ready.Set();
            }

            MSG message = default;
            while (GetMessageW(&message, HWND.NULL, 0, 0) > 0)
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }

            UnregisterClassW(className, instance);
            UnregisterClassW(controlClassName, instance);
        }
    }

    private LRESULT ControlProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case Work:
                DoWork();
                return 0;

            case Repaint:
                foreach (HWND callerWindow in _callers.Keys)
                {
                    InvalidateRect(callerWindow, null, FALSE);
                }

                return 0;

            case Quit:
                foreach (HWND callerWindow in _callers.Keys.ToArray())
                {
                    Destroy(callerWindow);
                }

                DestroyWindow(window);
                return 0;

            case WM.WM_DESTROY:
                PostQuitMessage(0);
                return 0;

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    /// <summary>Does what is queued, in order.</summary>
    private void DoWork()
    {
        Step[] steps;
        lock (_lock)
        {
            steps = [.. _steps];
            _steps.Clear();
            _workPosted = false;
        }

        foreach (Step step in steps)
        {
            HWND window = WindowOf(step.Caller) ?? HWND.NULL;
            if (step.Picture is null)
            {
                if (window != HWND.NULL)
                {
                    Destroy(window);
                }

                continue;
            }

            if (window == HWND.NULL)
            {
                window = Open(step.Caller, step.Name!, step.Picture);
                if (window == HWND.NULL)
                {
                    continue;
                }
            }

            Caller caller = _callers[window];
            if (caller.Name != step.Name)
            {
                caller.Name = step.Name!;
                fixed (char* title = caller.Name)
                {
                    SetWindowTextW(window, title);
                }
            }

            caller.Picture = step.Picture;
            InvalidateRect(window, null, FALSE);
        }
    }

    /// <summary>Opens a caller's window, sized to their picture (no larger than <see cref="LargestSide"/>), with Mute in its window menu.</summary>
    private HWND Open(long id, string name, DecodedPicture picture)
    {
        double scale = Math.Min(1, (double)LargestSide / Math.Max(picture.Width, picture.Height));
        var frame = new RECT { right = Math.Max(1, (int)Math.Round(picture.Width * scale)), bottom = Math.Max(1, (int)Math.Round(picture.Height * scale)) };
        const uint Style = WS.WS_OVERLAPPEDWINDOW;
        AdjustWindowRectEx(&frame, Style, FALSE, 0);

        HWND window;
        fixed (char* className = _className)
        fixed (char* title = name)
        {
            window = CreateWindowExW(0, className, title, Style, CW_USEDEFAULT, CW_USEDEFAULT, frame.right - frame.left, frame.bottom - frame.top, HWND.NULL, HMENU.NULL, (HINSTANCE)GetModuleHandleW(null), null);
        }

        if (window == HWND.NULL)
        {
            Log.Warn($"Talk back: the video of {name} cannot be shown: no window ({LastError()}).");
            return HWND.NULL;
        }

        // Never in a screen capture, the capture client's own included: see the class remarks.
        if (!SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE))
        {
            Log.Warn($"Talk back: the video of {name} cannot be kept out of the recording on this version of Windows ({LastError()}); it is not shown.");
            DestroyWindow(window);
            return HWND.NULL;
        }

        HMENU menu = GetSystemMenu(window, FALSE);
        if (menu != HMENU.NULL)
        {
            AppendMenuW(menu, MF.MF_SEPARATOR, 0, null);
            fixed (char* text = "Mute")
            {
                AppendMenuW(menu, MF.MF_STRING, MuteCommand, text);
            }
        }

        _callers[window] = new Caller(id) { Name = name, Picture = picture };
        _windowOf[id] = window;
        if (_visible)
        {
            ShowWindow(window, SW.SW_SHOWNOACTIVATE);
        }

        Paint.Frame(window, _shown, ref _callers[window].Mark);
        Log.Debug($"Talk back: a window shows the video of {name}.");
        return window;
    }

    /// <summary>Closes a window, without telling anyone: it was asked for, or everything is closing.</summary>
    private void Destroy(HWND window)
    {
        if (_callers.Remove(window, out Caller? caller))
        {
            _windowOf.TryRemove(new KeyValuePair<long, HWND>(caller.Id, window));
        }

        DestroyWindow(window);
        if (caller is not null && caller.Mark != HICON.NULL)
        {
            DestroyIcon(caller.Mark);
        }
    }

    private LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        if (!_callers.TryGetValue(window, out Caller? caller))
        {
            return DefWindowProcW(window, message, wParam, lParam);
        }

        switch (message)
        {
            case WM.WM_PAINT:
                PaintWindow(window, caller.Picture, _notice, _shown);
                return 0;

            case WM.WM_SETTINGCHANGE:
                _shown = _look();
                Paint.Frame(window, _shown, ref caller.Mark);
                InvalidateRect(window, null, FALSE);
                return 0;

            case WM.WM_ERASEBKGND:
                return 1; // painted whole, bars and all, by WM_PAINT

            case WM.WM_INITMENUPOPUP when HIWORD((uint)(nint)lParam) != 0: // the window menu
                fixed (char* text = _isMuted(caller.Id) ? "Unmute" : "Mute")
                {
                    ModifyMenuW((HMENU)(nint)(nuint)wParam, MuteCommand, MF.MF_BYCOMMAND | MF.MF_STRING, MuteCommand, text);
                }

                return DefWindowProcW(window, message, wParam, lParam);

            case WM.WM_SYSCOMMAND when ((uint)(nuint)wParam & 0xFFF0) == MuteCommand:
                _mute(caller.Id, !_isMuted(caller.Id));
                return 0;

            case WM.WM_CLOSE:
                Destroy(window);
                _closed(caller.Id);
                return 0;

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    /// <summary>Paints a caller's window: their picture, and the notice if there is one (<see cref="Draw"/>).</summary>
    private static void PaintWindow(HWND window, DecodedPicture? picture, string? notice, Look look)
    {
        PAINTSTRUCT paint;
        HDC dc = BeginPaint(window, &paint);
        try
        {
            RECT client;
            GetClientRect(window, &client);
            Draw(dc, client, picture, notice, look);
        }
        finally
        {
            EndPaint(window, &paint);
        }
    }

    /// <summary>
    /// Draws the picture as large as <paramref name="client"/> allows, keeping its shape, with dark
    /// bars (<see cref="Look.Video"/>) on the sides it does not fill; then, if there is a notice, a
    /// band across the bottom in a warning's colour (<see cref="Look.End"/>) with its words, on as many
    /// lines as they need, over the picture, so that it cannot be missed however the window is sized.
    /// </summary>
    internal static void Draw(HDC dc, RECT client, DecodedPicture? picture, string? notice, Look look)
    {
        DrawPicture(dc, client, picture, look);
        if (!string.IsNullOrEmpty(notice) && client.right > 0 && client.bottom > 0)
        {
            DrawNotice(dc, client, notice, look);
        }
    }

    private static void DrawPicture(HDC dc, RECT client, DecodedPicture? picture, Look look)
    {
        if (picture is null || picture.Width <= 0 || picture.Height <= 0 || client.right <= 0 || client.bottom <= 0)
        {
            Paint.Fill(dc, client, look.Video);
            return;
        }

        double scale = Math.Min((double)client.right / picture.Width, (double)client.bottom / picture.Height);
        int width = Math.Max(1, (int)Math.Round(picture.Width * scale));
        int height = Math.Max(1, (int)Math.Round(picture.Height * scale));
        int left = (client.right - width) / 2;
        int top = (client.bottom - height) / 2;

        // The bars: above and below, or left and right.
        RECT[] bars =
        [
            new() { left = 0, top = 0, right = client.right, bottom = top },
            new() { left = 0, top = top + height, right = client.right, bottom = client.bottom },
            new() { left = 0, top = top, right = left, bottom = top + height },
            new() { left = left + width, top = top, right = client.right, bottom = top + height },
        ];
        foreach (RECT bar in bars)
        {
            if (bar.right > bar.left && bar.bottom > bar.top)
            {
                Paint.Fill(dc, bar, look.Video);
            }
        }

        var info = new BITMAPINFO();
        info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = picture.Width;
        info.bmiHeader.biHeight = -picture.Height; // top down
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI.BI_RGB;
        SetStretchBltMode(dc, HALFTONE);
        SetBrushOrgEx(dc, 0, 0, null);
        fixed (byte* bits = picture.Bgra)
        {
            StretchDIBits(dc, left, top, width, height, 0, 0, picture.Width, picture.Height, bits, &info, DIB_RGB_COLORS, SRCCOPY);
        }
    }

    private static void DrawNotice(HDC dc, RECT client, string notice, Look look)
    {
        // 11 points, semibold.
        int pixels = -MulDiv(11, GetDeviceCaps(dc, LOGPIXELSY), 72);
        HFONT font;
        fixed (char* face = look.BodyFont)
        {
            font = CreateFontW(pixels, 0, 0, 0, FW.FW_SEMIBOLD, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_SWISS, face);
        }

        HGDIOBJ previousFont = SelectObject(dc, font);
        try
        {
            const uint format = DT.DT_CENTER | DT.DT_WORDBREAK | DT.DT_NOPREFIX;
            fixed (char* text = notice)
            {
                // How tall the words are at this width, then the band that holds them, then the words.
                var words = new RECT { left = NoticePadding, top = 0, right = Math.Max(NoticePadding + 1, client.right - NoticePadding), bottom = 0 };
                DrawTextW(dc, text, notice.Length, &words, format | DT.DT_CALCRECT);
                int height = Math.Min(client.bottom, words.bottom - words.top + (2 * NoticePadding));
                var area = new RECT { left = 0, top = client.bottom - height, right = client.right, bottom = client.bottom };
                Paint.Fill(dc, area, look.End);

                SetBkMode(dc, TRANSPARENT);
                SetTextColor(dc, Paint.Rgb(look.OnEnd));
                words = new RECT { left = NoticePadding, top = area.top + NoticePadding, right = Math.Max(NoticePadding + 1, client.right - NoticePadding), bottom = area.bottom - NoticePadding };
                DrawTextW(dc, text, notice.Length, &words, format);
            }
        }
        finally
        {
            SelectObject(dc, previousFont);
            DeleteObject(font);
        }
    }

    /// <summary>A caller's newest picture (or, without one, that their window is to close), queued for the windows' thread.</summary>
    private sealed record Step(long Caller, string? Name, DecodedPicture? Picture);

    /// <summary>A caller whose window is open: the windows' thread's.</summary>
    private sealed class Caller(long id)
    {
        public long Id { get; } = id;

        public string Name { get; set; } = string.Empty;

        public DecodedPicture? Picture { get; set; }

        /// <summary>The window's icon, destroyed with it.</summary>
        public HICON Mark;
    }
}
