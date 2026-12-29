using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Capture.TalkBack;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Phone;

/// <summary>
/// The phone window (R37): opened from the tray icon's Phone… item, and brought up, without taking
/// the focus, when a call rings, with a card over everything that says so (<see cref="CallCard"/>).
/// On the left, the number and a dial pad, and the buttons
/// (<see cref="PhoneView"/>); on the right, the other side's video, with a small picture of what is
/// sent to them in its corner, and under it a line for each call. While a call rings, a band across
/// the top of the video says who calls, with Answer and Decline. Closing it hides it: the phone
/// goes on ringing and calls go on.
/// <para>
/// It is left out of every screen capture (WDA_EXCLUDEFROMCAPTURE), as callers' windows are
/// (<see cref="CallerWindows"/>), so that the other side's picture is never recorded or sent on.
/// It has a thread of its own; what it is told (the phone changed, a picture came) is queued for
/// that thread, and the buttons' work is done off it, so that the window never waits for the network.
/// </para>
/// </summary>
internal sealed unsafe class PhoneWindow : IDisposable
{
    /// <summary>The number typed: an edit box.</summary>
    internal const int NumberId = 100;

    /// <summary>The buttons, by control id (<see cref="GetDlgItem"/>).</summary>
    internal const int CallId = 130, HangUpId = 131, AnswerId = 132, DeclineId = 133, HoldId = 134, MuteId = 135, CameraId = 136, ScreenId = 137, HelpId = 138, CameraListId = 139, MicrophoneListId = 140;

    private const string Keys = "123456789*0#";
    private const int FirstKeyId = 110;
    private const int FirstMenuItem = 200;

    private const uint Refresh = WM.WM_APP + 1;  // the phone changed
    private const uint Quit = WM.WM_APP + 2;     // close the window and stop
    private const uint Raise = WM.WM_APP + 3;    // show it, and take the focus (asked from the tray)
    private const uint Repaint = WM.WM_APP + 4;  // a picture came
    private const uint Offer = WM.WM_APP + 5;    // the devices to choose from are listed (_offered)
    private const nuint ClockTimer = 1;           // once a second while there are calls: how long they have lasted

    // Logical pixels, at 96 DPI: see Layout.
    private const int Margin = 12, PanelWidth = 232, Gap = 8, KeyHeight = 40, ButtonHeight = 34, HelpHeight = 44, LineHeight = 20, MaxLines = 4;
    private const int BandHeight = 64, BandButtonWidth = 88;
    private const int ClientWidth = 748, ClientHeight = 512;

    private static int s_instances;

    private readonly PhoneLine _line;
    private readonly Func<string?> _callersRecorded;
    private readonly bool _visible;
    private readonly string _className;
    private readonly WindowProcedureHandler _procedure; // kept referenced: the window calls it
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ConcurrentDictionary<long, DecodedPicture> _pictures = new(); // the other side's newest picture, by call
    private readonly PhonePreview _preview;
    private volatile DecodedPicture? _sent; // the newest picture of what is sent
    private volatile PhoneView? _view;
    private int _repaintPosted;
    private Offered? _offered; // the devices listed last, until the window's thread offers them
    private HWND _window;

    // The window's thread's.
    private readonly Dictionary<int, HWND> _controls = [];
    private PhoneState? _state;
    private long _lastRung;
    private long _cardOf; // the call the card was last opened for
    private uint _dpi = 96;
    private HFONT _font;
    private HFONT _boldFont; // Call for help's and a caller's name, larger, so that they stand out
    private CallCard? _card;
    private bool _clockRunning;

    /// <param name="line">The phone it shows and works.</param>
    /// <param name="callersRecorded">That the other side is recorded (<see cref="CallerPlayback.Warning"/>), or null while it is not: said while a call is answered.</param>
    /// <param name="visible">Whether the window is ever shown: false for tests.</param>
    public PhoneWindow(PhoneLine line, Func<string?> callersRecorded, bool visible = true)
    {
        _line = line;
        _callersRecorded = callersRecorded;
        _visible = visible;
        _className = $"Capture.Phone.{Environment.ProcessId}.{Interlocked.Increment(ref s_instances)}";
        _procedure = WindowProcedure;
        _preview = new PhonePreview(picture =>
        {
            _sent = picture;
            PostRepaint();
        });
        _thread = new Thread(Run) { IsBackground = true, Name = "phone-window" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
        _line.Changed += OnChanged;
        _line.VideoSent += _preview.Add;
        OnChanged();
    }

    /// <summary>Devices to choose from, under the button that asked for them, and what choosing one does.</summary>
    private sealed record Offered(int Button, IReadOnlyList<PhoneDevice> Devices, Action<PhoneDevice> Choose);

    private delegate LRESULT WindowProcedureHandler(HWND window, uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>The window: for tests.</summary>
    internal HWND Handle => _window;

    /// <summary>What the window shows now: for tests.</summary>
    internal PhoneView? View => _view;

    /// <summary>How many calls brought the window up as they rang: for tests.</summary>
    internal int RaisedForRinging { get; private set; }

    /// <summary>How many calls brought the window up as they were answered from the card: for tests.</summary>
    internal int RaisedToTalk { get; private set; }

    /// <summary>The card for the call that rings (<see cref="CallCard"/>), or none: for tests.</summary>
    internal HWND Card => _card?.Handle ?? HWND.NULL;

    /// <summary>For tests: picks one of the devices offered, or none (null), in place of the menu.</summary>
    internal Func<IReadOnlyList<PhoneDevice>, PhoneDevice?>? Pick { get; set; }

    /// <summary>A dial pad key's control id.</summary>
    internal static int KeyId(char key) => FirstKeyId + Keys.IndexOf(key, StringComparison.Ordinal);

    /// <summary>Shows the window and gives it the focus, the number ready to be typed. Does not wait.</summary>
    public void Show()
    {
        if (_window != HWND.NULL)
        {
            PostMessageW(_window, Raise, 0, 0);
        }
    }

    /// <summary>Shows the other side's newest picture of a call (<see cref="PhoneCallInfo.Id"/>). Does not wait.</summary>
    public void ShowPicture(long call, DecodedPicture picture)
    {
        _pictures[call] = picture;
        PostRepaint();
    }

    /// <summary>The other side of a call stopped sending video, or the call ended. Does not wait.</summary>
    public void ClosePicture(long call)
    {
        if (_pictures.TryRemove(call, out _))
        {
            PostRepaint();
        }
    }

    /// <summary>Closes the window.</summary>
    public void Dispose()
    {
        _line.Changed -= OnChanged;
        _line.VideoSent -= _preview.Add;
        if (_window != HWND.NULL)
        {
            PostMessageW(_window, Quit, 0, 0);
            Threads.Stop(_thread, TimeSpan.FromSeconds(2), "the phone window may stay open");
        }

        _preview.Dispose();
        _ready.Dispose();
    }

    private static string LastError() => Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());

    private void OnChanged()
    {
        if (_window != HWND.NULL)
        {
            PostMessageW(_window, Refresh, 0, 0);
        }
    }

    private void PostRepaint()
    {
        if (_window != HWND.NULL && Interlocked.Exchange(ref _repaintPosted, 1) == 0)
        {
            PostMessageW(_window, Repaint, 0, 0);
        }
    }

    private void Run()
    {
        HINSTANCE instance = (HINSTANCE)GetModuleHandleW(null);
        HANDLE styles = VisualStyles.Activate(out nuint cookie);
        fixed (char* className = _className)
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
                if (RegisterClassExW(&windowClass) == 0)
                {
                    Log.Warn($"Phone: no window can be shown ({LastError()}).");
                    return;
                }

                if (!Create(instance, className))
                {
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
                // In a call, the keyboard's digits go as tones, as the dial pad's do; and Tab,
                // Enter (Call) and Escape (hide) work as in a dialog box.
                if (message.message == WM.WM_CHAR && message.hwnd == _controls[NumberId] && _view?.KeysSendTones == true && Keys.Contains((char)(nuint)message.wParam, StringComparison.Ordinal))
                {
                    PressKey((char)(nuint)message.wParam);
                    continue;
                }

                if (IsDialogMessageW(_window, &message))
                {
                    continue;
                }

                TranslateMessage(&message);
                DispatchMessageW(&message);
            }

            UnregisterClassW(className, instance);
        }

        VisualStyles.Deactivate(styles, cookie);
    }

    /// <summary>Makes the window, hidden, with its controls; false if it could not be made.</summary>
    private bool Create(HINSTANCE instance, char* className)
    {
        const uint Style = WS.WS_OVERLAPPEDWINDOW | WS.WS_CLIPCHILDREN;
        _dpi = SystemDpi();
        var frame = new RECT { right = Scale(ClientWidth), bottom = Scale(ClientHeight) };
        AdjustForDpi(&frame, Style, _dpi);
        fixed (char* title = "Phone")
        {
            _window = CreateWindowExW(0, className, title, Style, CW_USEDEFAULT, CW_USEDEFAULT, frame.right - frame.left, frame.bottom - frame.top, HWND.NULL, HMENU.NULL, instance, null);
        }

        if (_window == HWND.NULL)
        {
            Log.Warn($"Phone: no window can be shown ({LastError()}).");
            return false;
        }

        // Never in a screen capture: see the class remarks.
        if (!SetWindowDisplayAffinity(_window, WDA_EXCLUDEFROMCAPTURE))
        {
            Log.Warn($"Phone: the window cannot be kept out of the recording on this version of Windows ({LastError()}); it is not shown.");
            DestroyWindow(_window);
            _window = HWND.NULL;
            return false;
        }

        _dpi = DpiOf(_window);
        AddControl(HelpId, "BUTTON", "Call for help", (uint)(BS.BS_PUSHBUTTON | WS.WS_TABSTOP));
        AddControl(NumberId, "EDIT", string.Empty, (uint)(ES.ES_AUTOHSCROLL | WS.WS_TABSTOP), WS.WS_EX_CLIENTEDGE);
        for (int i = 0; i < Keys.Length; i++)
        {
            AddControl(FirstKeyId + i, "BUTTON", Keys[i].ToString(), (uint)BS.BS_PUSHBUTTON);
        }

        foreach ((int id, string label) in new[] { (CallId, "Call"), (HangUpId, "Hang up"), (HoldId, "Hold"), (MuteId, "Mute"), (CameraId, "Camera off"), (ScreenId, "Send a screen…"), (CameraListId, "Choose camera…"), (MicrophoneListId, "Choose mic…") })
        {
            AddControl(id, "BUTTON", label, (uint)(BS.BS_PUSHBUTTON | WS.WS_TABSTOP));
        }

        // Green and red, as on the card.
        AddControl(AnswerId, "BUTTON", "Answer", (uint)(BS.BS_OWNERDRAW | WS.WS_TABSTOP));
        AddControl(DeclineId, "BUTTON", "Decline", (uint)(BS.BS_OWNERDRAW | WS.WS_TABSTOP));

        SetFonts();
        Layout();
        return true;
    }

    private void AddControl(int id, string kind, string text, uint style, uint extendedStyle = 0)
    {
        HWND control;
        fixed (char* className = kind)
        fixed (char* label = text)
        {
            control = CreateWindowExW(extendedStyle, className, label, WS.WS_CHILD | WS.WS_VISIBLE | style, 0, 0, 0, 0, _window, (HMENU)(nint)id, (HINSTANCE)GetModuleHandleW(null), null);
        }

        _controls[id] = control;
    }

    /// <summary>9 points of Segoe UI at the window's DPI, for every control; 11 points, bold, for Call for help.</summary>
    private void SetFonts()
    {
        HFONT old = _font;
        HFONT oldBold = _boldFont;
        fixed (char* face = "Segoe UI")
        {
            _font = CreateFontW(-MulDiv(9, (int)_dpi, 72), 0, 0, 0, FW.FW_NORMAL, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_SWISS, face);
            _boldFont = CreateFontW(-MulDiv(11, (int)_dpi, 72), 0, 0, 0, FW.FW_BOLD, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_SWISS, face);
        }

        foreach ((int id, HWND control) in _controls)
        {
            SendMessageW(control, WM.WM_SETFONT, (WPARAM)(nuint)(nint)(id == HelpId ? _boldFont : _font), 1);
        }

        foreach (HFONT font in new[] { old, oldBold })
        {
            if (font != HFONT.NULL)
            {
                DeleteObject(font);
            }
        }
    }

    private int Scale(int logical) => MulDiv(logical, (int)_dpi, 96);

    // The DPI of each monitor (per-monitor awareness, Win32.EnableDpiAwareness) is Windows 10 1607's: before it, 96.
    private static uint SystemDpi() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? GetDpiForSystem() : 96;

    private static uint DpiOf(HWND window) => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? GetDpiForWindow(window) : 96;

    private static void AdjustForDpi(RECT* frame, uint style, uint dpi)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
        {
            AdjustWindowRectExForDpi(frame, style, FALSE, 0, dpi);
        }
        else
        {
            AdjustWindowRectEx(frame, style, FALSE, 0);
        }
    }

    /// <summary>
    /// Call for help at the top left, across the panel and taller than the rest; the number under
    /// it, then the dial pad in three columns, then the buttons in pairs: Call and Hang up, Hold and
    /// Mute, Camera and Screen, and Choose camera and Choose mic. The rest is the video and the lines
    /// under it (<see cref="VideoArea"/>), with Answer and Decline, shown only while a call rings, in
    /// the band across the top of the video.
    /// </summary>
    private void Layout()
    {
        int left = Scale(Margin);
        int width = Scale(PanelWidth);
        int gap = Scale(Gap);
        Move(HelpId, left, Scale(36), width, Scale(HelpHeight));
        int top = Scale(36 + HelpHeight + Gap);
        Move(NumberId, left, top, width, Scale(28));

        int keyWidth = (width - (2 * gap)) / 3;
        top += Scale(28) + gap;
        for (int i = 0; i < Keys.Length; i++)
        {
            Move(FirstKeyId + i, left + (i % 3 * (keyWidth + gap)), top + (i / 3 * (Scale(KeyHeight) + gap)), keyWidth, Scale(KeyHeight));
        }

        top += (4 * (Scale(KeyHeight) + gap)) + gap;
        int half = (width - gap) / 2;
        foreach ((int first, int second) in new[] { (CallId, HangUpId), (HoldId, MuteId), (CameraId, ScreenId), (CameraListId, MicrophoneListId) })
        {
            Move(first, left, top, half, Scale(ButtonHeight));
            Move(second, left + half + gap, top, half, Scale(ButtonHeight));
            top += Scale(ButtonHeight) + gap;
        }

        RECT client;
        GetClientRect(_window, &client);
        RECT band = Band(client);
        int inBand = Scale(BandHeight - ButtonHeight) / 2;
        int buttonWidth = Scale(BandButtonWidth);
        Move(DeclineId, band.right - inBand - buttonWidth, band.top + inBand, buttonWidth, Scale(ButtonHeight));
        Move(AnswerId, band.right - inBand - (2 * buttonWidth) - gap, band.top + inBand, buttonWidth, Scale(ButtonHeight));

        InvalidateRect(_window, null, FALSE);
    }

    private void Move(int id, int x, int y, int width, int height) => SetWindowPos(_controls[id], HWND.NULL, x, y, width, height, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);

    /// <summary>Where the video is drawn: right of the controls, above the lines.</summary>
    private RECT VideoArea(RECT client, bool warning) => new()
    {
        left = Scale(Margin + PanelWidth + Margin),
        top = Scale(36),
        right = Math.Max(Scale(Margin + PanelWidth + Margin) + 1, client.right - Scale(Margin)),
        bottom = Math.Max(Scale(37), client.bottom - Scale(Margin) - Scale(Gap) - Scale(MaxLines * LineHeight) - (warning ? Scale(28) : 0)),
    };

    /// <summary>Where a call that rings is said: across the top of the video.</summary>
    private RECT Band(RECT client)
    {
        RECT video = VideoArea(client, warning: false);
        return video with { bottom = video.top + Scale(BandHeight) };
    }

    private LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case Refresh:
                Update();
                return 0;

            case Repaint:
                Interlocked.Exchange(ref _repaintPosted, 0);
                InvalidateRect(window, null, FALSE);
                return 0;

            case Offer:
                if (Interlocked.Exchange(ref _offered, null) is { } offered)
                {
                    ChooseDevice(offered);
                }

                return 0;

            case Raise:
                if (_visible)
                {
                    ShowWindow(window, IsIconic(window) ? SW.SW_RESTORE : SW.SW_SHOW);
                    SetForegroundWindow(window);
                }

                SetFocus(_controls[NumberId]);
                return 0;

            case Quit:
                DestroyWindow(window);
                return 0;

            case WM.WM_TIMER when wParam == ClockTimer:
                Update();
                return 0;

            case WM.WM_COMMAND:
                OnCommand(LOWORD((uint)(nuint)wParam), HIWORD((uint)(nuint)wParam));
                return 0;

            case WM.WM_DRAWITEM:
                var item = (DRAWITEMSTRUCT*)(nint)lParam;
                CallCard.DrawButton(item, item->CtlID == AnswerId ? CallCard.AnswerColor : CallCard.DeclineColor, _font);
                return 1;

            case WM.WM_SIZE:
                Layout();
                return 0;

            case WM.WM_DPICHANGED:
                _dpi = HIWORD((uint)(nuint)wParam);
                RECT* suggested = (RECT*)(nint)lParam;
                SetWindowPos(window, HWND.NULL, suggested->left, suggested->top, suggested->right - suggested->left, suggested->bottom - suggested->top, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
                SetFonts();
                Layout();
                return 0;

            case WM.WM_GETMINMAXINFO:
                var smallest = new RECT { right = Scale(ClientWidth), bottom = Scale(ClientHeight) };
                AdjustForDpi(&smallest, (uint)GetWindowLongW(window, GWL.GWL_STYLE), _dpi);
                ((MINMAXINFO*)(nint)lParam)->ptMinTrackSize = new POINT { x = smallest.right - smallest.left, y = smallest.bottom - smallest.top };
                return 0;

            case WM.WM_ERASEBKGND:
                return 1; // painted whole by WM_PAINT

            case WM.WM_PAINT:
                Paint(window);
                return 0;

            case WM.WM_CLOSE:
                ShowWindow(window, SW.SW_HIDE); // the phone goes on: see the class remarks
                return 0;

            case WM.WM_DESTROY:
                ShowCard(null);
                foreach (HFONT font in new[] { _font, _boldFont })
                {
                    if (font != HFONT.NULL)
                    {
                        DeleteObject(font);
                    }
                }

                PostQuitMessage(0);
                return 0;

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    /// <summary>Shows the card for the call that rings, or closes it.</summary>
    private void ShowCard(PhoneRinging? ringing)
    {
        if (_card is not null && ringing?.Id == _cardOf)
        {
            _card.Update(ringing);
            return;
        }

        _card?.Dispose();
        _card = null;
        if (ringing is not null && ringing.Id != _cardOf)
        {
            _cardOf = ringing.Id; // once for each call, even if it cannot be shown
            _card = CallCard.Open(ringing, AnswerFromCard, () => Work(_line.Decline), _visible);
        }
    }

    /// <summary>Answers the call from the card, and brings the window up to talk in.</summary>
    private void AnswerFromCard()
    {
        Work(_line.Answer);
        RaisedToTalk++;
        PostMessageW(_window, Raise, 0, 0);
    }

    /// <summary>Brings the window in line with the phone: its title, its buttons, and, for a call that has just begun to ring, the window itself and the card.</summary>
    private void Update()
    {
        PhoneState state = _line.State;
        PhoneView view = PhoneView.For(state, Environment.TickCount64, _callersRecorded());
        _state = state;

        if (state.Ringing is { } ringing && ringing.Id != _lastRung)
        {
            _lastRung = ringing.Id;
            RaisedForRinging++;
            if (_visible)
            {
                if (!IsWindowVisible(_window) || IsIconic(_window))
                {
                    ShowWindow(_window, IsIconic(_window) ? SW.SW_SHOWNOACTIVATE : SW.SW_SHOWNA);
                }

                var flash = new FLASHWINFO { cbSize = (uint)sizeof(FLASHWINFO), hwnd = _window, dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG, uCount = 0, dwTimeout = 0 };
                FlashWindowEx(&flash);
            }
        }

        if (!state.Calls.Any(call => call.Sending is not null))
        {
            _sent = null;
        }

        ShowCard(view.Ringing);
        SetText(_window, view.Title);
        Set(CallId, view.Call);
        Set(HelpId, view.Help);
        Set(HangUpId, view.HangUp);
        Set(HoldId, view.Hold);
        Set(MuteId, view.Mute);
        Set(CameraId, view.Camera);
        Set(ScreenId, view.Screen);
        Set(CameraListId, view.ChooseCamera);
        Set(MicrophoneListId, view.ChooseMicrophone);
        SetShown(AnswerId, view.Answer);
        SetShown(DeclineId, view.Decline);

        // How long the calls have lasted, every second, while there are any.
        bool clock = state.Calls.Count > 0;
        if (clock != _clockRunning)
        {
            _clockRunning = clock;
            if (clock)
            {
                SetTimer(_window, ClockTimer, 1000, null);
            }
            else
            {
                KillTimer(_window, ClockTimer);
            }
        }

        _view = view;
        InvalidateRect(_window, null, FALSE);
    }

    private void Set(int id, PhoneButton button)
    {
        HWND control = _controls[id];
        SetText(control, button.Label);
        if ((IsWindowEnabled(control) != FALSE) != button.Enabled)
        {
            EnableWindow(control, button.Enabled);
        }
    }

    private void SetShown(int id, PhoneButton? button)
    {
        HWND control = _controls[id];
        if (button is { } shown)
        {
            Set(id, shown);
        }

        bool visible = (GetWindowLongW(control, GWL.GWL_STYLE) & WS.WS_VISIBLE) != 0;
        if (visible != button.HasValue)
        {
            ShowWindow(control, button.HasValue ? SW.SW_SHOWNA : SW.SW_HIDE);
        }
    }

    private static void SetText(HWND window, string text)
    {
        char* current = stackalloc char[256];
        int length = GetWindowTextW(window, current, 256);
        if (!new ReadOnlySpan<char>(current, length).SequenceEqual(text))
        {
            fixed (char* value = text)
            {
                SetWindowTextW(window, value);
            }
        }
    }

    /// <summary>A button was pressed (or Enter, or Escape): its work is done off the window's thread.</summary>
    private void OnCommand(int id, int notification)
    {
        if (notification != BN.BN_CLICKED)
        {
            return;
        }

        if (id == IDCANCEL)
        {
            ShowWindow(_window, SW.SW_HIDE);
            return;
        }

        if (id == IDOK)
        {
            id = CallId; // Enter calls the number
        }

        if (id >= FirstKeyId && id < FirstKeyId + Keys.Length)
        {
            PressKey(Keys[id - FirstKeyId]);
            return;
        }

        if (!_controls.TryGetValue(id, out HWND control) || IsWindowEnabled(control) == FALSE)
        {
            return;
        }

        PhoneView? view = _view;
        PhoneCommand? command = id switch
        {
            CallId => PhoneCommand.Call,
            HelpId => PhoneCommand.CallForHelp,
            HangUpId => PhoneCommand.HangUp,
            AnswerId => PhoneCommand.Answer,
            DeclineId => PhoneCommand.Decline,
            HoldId => view?.Hold.Command,
            MuteId => view?.Mute.Command,
            CameraId => view?.Camera.Command,
            ScreenId => view?.Screen.Command,
            CameraListId => view?.ChooseCamera.Command,
            MicrophoneListId => view?.ChooseMicrophone.Command,
            _ => null,
        };

        switch (command)
        {
            case PhoneCommand.Call:
                string number = TextOf(_controls[NumberId]);
                Work(() =>
                {
                    if (!_line.Dial(number))
                    {
                        MessageBeep(MB.MB_ICONWARNING);
                    }
                });
                break;
            case PhoneCommand.CallForHelp:
                Work(() =>
                {
                    if (!_line.CallForHelp())
                    {
                        MessageBeep(MB.MB_ICONWARNING);
                    }
                });
                break;
            case PhoneCommand.HangUp:
                Work(_line.HangUp);
                break;
            case PhoneCommand.Answer:
                Work(_line.Answer);
                break;
            case PhoneCommand.Decline:
                Work(_line.Decline);
                break;
            case PhoneCommand.Hold:
                Work(_line.Hold);
                break;
            case PhoneCommand.Resume:
                Work(_line.Resume);
                break;
            case PhoneCommand.Mute or PhoneCommand.Unmute:
                bool muted = command == PhoneCommand.Mute;
                Work(() => _line.Muted = muted);
                break;
            case PhoneCommand.CameraOff or PhoneCommand.CameraOn:
                bool off = command == PhoneCommand.CameraOff;
                Work(() => _line.CameraOff = off);
                break;
            case PhoneCommand.SendCamera:
                Work(() => _line.Screen = null);
                break;
            case PhoneCommand.ChooseScreen:
                ChooseScreen(control);
                break;
            case PhoneCommand.ChooseCamera:
                Work(() => OfferDevices(new Offered(id, _line.Cameras(), device => _line.ChooseCamera(device.Id!))));
                break;
            case PhoneCommand.ChooseMicrophone:
                Work(() => OfferDevices(new Offered(id, _line.Microphones(), device => _line.ChooseMicrophone(device.Id))));
                break;
        }
    }

    /// <summary>A key of the dial pad: a tone in the call talked on, or else a character of the number.</summary>
    private void PressKey(char key)
    {
        if (_view?.KeysSendTones == true)
        {
            Work(() => _line.SendDigit(key));
            return;
        }

        HWND number = _controls[NumberId];
        string text = key.ToString();
        fixed (char* value = text)
        {
            SendMessageW(number, EM.EM_REPLACESEL, 1, (LPARAM)(nint)value);
        }
    }

    /// <summary>The screens, in a menu under the button: the one chosen is sent in place of the camera.</summary>
    private void ChooseScreen(HWND button)
    {
        IReadOnlyList<string> screens = _state?.Screens ?? [];
        if (screens.Count == 0)
        {
            return;
        }

        if (Menu(button, [.. screens.Select(screen => (PhoneView.ScreenLabel(screen), false))]) is { } chosen)
        {
            string screen = screens[chosen];
            Work(() => _line.Screen = screen);
        }
    }

    /// <summary>Has the window's thread offer devices, once they are listed, which can take a while and so is done off it.</summary>
    private void OfferDevices(Offered offered)
    {
        Interlocked.Exchange(ref _offered, offered);
        PostMessageW(_window, Offer, 0, 0);
    }

    /// <summary>The cameras or the microphones, in a menu under the button, the one used ticked: another one chosen is used from now on.</summary>
    private void ChooseDevice(Offered offered)
    {
        IReadOnlyList<PhoneDevice> devices = offered.Devices;
        PhoneDevice? picked = Pick is { } pick ? pick(devices)
            : Menu(_controls[offered.Button], [.. devices.Select(device => (PhoneView.MenuText(device.Name), device.Chosen))]) is { } index ? devices[index]
            : null;
        if (picked is not null)
        {
            Work(() => offered.Choose(picked));
        }
    }

    /// <summary>Shows a menu under a button, until something is chosen or it is dismissed: the number of the item chosen, from 0; or null.</summary>
    private int? Menu(HWND button, IReadOnlyList<(string Label, bool Ticked)> items)
    {
        HMENU menu = CreatePopupMenu();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                fixed (char* label = items[i].Label)
                {
                    AppendMenuW(menu, MF.MF_STRING | (items[i].Ticked ? (uint)MF.MF_CHECKED : 0), (nuint)(FirstMenuItem + i), label);
                }
            }

            if (items.Count == 0)
            {
                fixed (char* label = "None is connected")
                {
                    AppendMenuW(menu, MF.MF_STRING | MF.MF_GRAYED, 0, label);
                }
            }

            RECT place;
            GetWindowRect(button, &place);
            int chosen = TrackPopupMenu(menu, TPM.TPM_RETURNCMD | TPM.TPM_NONOTIFY | TPM.TPM_LEFTALIGN | TPM.TPM_TOPALIGN, place.left, place.bottom, 0, _window, null);
            return chosen >= FirstMenuItem && chosen < FirstMenuItem + items.Count ? chosen - FirstMenuItem : null;
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>Does what a button asks off the window's thread: placing, answering and holding a call talk to the network.</summary>
    private static void Work(Action action) => _ = Task.Run(() =>
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Warn($"Phone: {ex.Message}", ex);
        }
    });

    private static string TextOf(HWND control)
    {
        char* text = stackalloc char[128];
        int length = GetWindowTextW(control, text, 128);
        return new string(text, 0, length);
    }

    /// <summary>Paints everything but the controls, into a bitmap first so that the video does not flicker.</summary>
    private void Paint(HWND window)
    {
        PAINTSTRUCT paint;
        HDC screen = BeginPaint(window, &paint);
        try
        {
            RECT client;
            GetClientRect(window, &client);
            if (client.right <= 0 || client.bottom <= 0)
            {
                return;
            }

            HDC dc = CreateCompatibleDC(screen);
            HBITMAP bitmap = CreateCompatibleBitmap(screen, client.right, client.bottom);
            HGDIOBJ previousBitmap = SelectObject(dc, bitmap);
            HGDIOBJ previousFont = SelectObject(dc, _font);
            try
            {
                Draw(dc, client);
                BitBlt(screen, 0, 0, client.right, client.bottom, dc, 0, 0, SRCCOPY);
            }
            finally
            {
                SelectObject(dc, previousFont);
                SelectObject(dc, previousBitmap);
                DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }
        finally
        {
            EndPaint(window, &paint);
        }
    }

    /// <summary>The status line, the other side's video with what is sent in its corner, the warning, and the lines.</summary>
    private void Draw(HDC dc, RECT client)
    {
        PhoneView? view = _view;
        FillRect(dc, &client, GetSysColorBrush(COLOR.COLOR_BTNFACE));
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, GetSysColor(COLOR.COLOR_BTNTEXT));
        if (view is null)
        {
            return;
        }

        var status = new RECT { left = Scale(Margin), top = Scale(10), right = client.right - Scale(Margin), bottom = Scale(30) };
        DrawLine(dc, view.Status, status);

        RECT video = VideoArea(client, view.Warning is not null);
        PhoneCallInfo? current = _state?.Current;
        DecodedPicture? theirs = current is not null && _pictures.TryGetValue(current.Id, out DecodedPicture? picture) ? picture : null;
        DrawPicture(dc, video, theirs);
        if (theirs is null && current is { State: PhoneCallState.Connected })
        {
            SetTextColor(dc, RGB(160, 160, 160));
            DrawLine(dc, "No video from them", video, DT.DT_CENTER | DT.DT_VCENTER);
            SetTextColor(dc, GetSysColor(COLOR.COLOR_BTNTEXT));
        }

        if (view.Ringing is { } ringing)
        {
            RECT band = Band(client);
            CallCard.Fill(dc, band, CallCard.Background);
            var words = new RECT { left = band.left + Scale(Margin), top = band.top + Scale(8), right = band.right - (2 * Scale(BandButtonWidth)) - Scale(4 * Gap), bottom = band.top + Scale(34) };
            HGDIOBJ previous = SelectObject(dc, _boldFont);
            SetTextColor(dc, CallCard.Rgb(CallCard.Words));
            DrawLine(dc, ringing.Name, words, DT.DT_VCENTER);
            SelectObject(dc, previous);
            SetTextColor(dc, CallCard.Rgb(CallCard.QuietWords));
            DrawLine(dc, ringing.Notice is null ? ringing.Line : $"{ringing.Line}. {ringing.Notice}", words with { top = band.top + Scale(34), bottom = band.bottom - Scale(8) }, DT.DT_VCENTER);
            SetTextColor(dc, GetSysColor(COLOR.COLOR_BTNTEXT));
        }

        // What is sent, in the bottom right corner, a quarter as wide.
        if (_sent is { Width: > 0, Height: > 0 } sent)
        {
            int width = Math.Max(Scale(80), (video.right - video.left) / 4);
            int height = width * sent.Height / sent.Width;
            var corner = new RECT { left = video.right - Scale(Gap) - width, top = video.bottom - Scale(Gap) - height, right = video.right - Scale(Gap), bottom = video.bottom - Scale(Gap) };
            var border = new RECT { left = corner.left - 1, top = corner.top - 1, right = corner.right + 1, bottom = corner.bottom + 1 };
            FillRect(dc, &border, (HBRUSH)GetStockObject(WHITE_BRUSH));
            DrawPicture(dc, corner, sent);
        }

        int top = video.bottom + Scale(Gap);
        if (view.Warning is { } warning)
        {
            var band = new RECT { left = video.left, top = top, right = video.right, bottom = top + Scale(24) };
            HBRUSH red = CreateSolidBrush(RGB(unchecked((byte)(CallerWindows.NoticeRgb >> 16)), unchecked((byte)(CallerWindows.NoticeRgb >> 8)), unchecked((byte)CallerWindows.NoticeRgb)));
            FillRect(dc, &band, red);
            DeleteObject(red);
            SetTextColor(dc, RGB(255, 255, 255));
            var words = new RECT { left = band.left + Scale(6), top = band.top, right = band.right - Scale(6), bottom = band.bottom };
            DrawLine(dc, warning, words, DT.DT_VCENTER);
            SetTextColor(dc, GetSysColor(COLOR.COLOR_BTNTEXT));
            top = band.bottom + Scale(4);
        }

        // The calls, then what the camera is doing for them: switched on by the phone (so recorded),
        // or why there is no video; and why a device chosen is not used.
        string[] notices = [.. new[] { view.CameraNotice, view.DeviceNotice }.OfType<string>()];
        foreach (string line in view.Calls.Take(MaxLines - notices.Length).Concat(notices))
        {
            var place = new RECT { left = video.left, top = top, right = video.right, bottom = top + Scale(LineHeight) };
            DrawLine(dc, line, place, DT.DT_VCENTER);
            top += Scale(LineHeight);
        }
    }

    private static void DrawLine(HDC dc, string text, RECT place, uint format = 0)
    {
        fixed (char* value = text)
        {
            DrawTextW(dc, value, text.Length, &place, format | DT.DT_SINGLELINE | DT.DT_NOPREFIX | DT.DT_END_ELLIPSIS);
        }
    }

    /// <summary>A picture as large as <paramref name="area"/> allows, black bars and all (<see cref="CallerWindows.Draw"/>).</summary>
    private static void DrawPicture(HDC dc, RECT area, DecodedPicture? picture)
    {
        POINT previous;
        SetViewportOrgEx(dc, area.left, area.top, &previous);
        try
        {
            CallerWindows.Draw(dc, new RECT { right = area.right - area.left, bottom = area.bottom - area.top }, picture, notice: null);
        }
        finally
        {
            SetViewportOrgEx(dc, previous.x, previous.y, null);
        }
    }

    /// <summary>
    /// Windows' current look for the buttons (common controls 6), which a program asks for in its
    /// manifest: this one has none of its own, so the window's thread borrows the one Windows'
    /// shell32.dll carries, as an activation context. Without it, the buttons look as they did in
    /// Windows 95, and work the same.
    /// </summary>
    private static class VisualStyles
    {
        private const uint ResourceNameValid = 0x8;   // ACTCTX_FLAG_RESOURCE_NAME_VALID
        private const int Shell32Manifest = 124;      // shell32.dll's manifest that asks for common controls 6
        private const uint StandardClasses = 0x4000;  // ICC_STANDARD_CLASSES

        public static HANDLE Activate(out nuint cookie)
        {
            cookie = 0;
            HANDLE handle;
            string shell32 = Path.Combine(Environment.SystemDirectory, "shell32.dll");
            fixed (char* source = shell32)
            {
                var context = new ACTCTXW { cbSize = (uint)sizeof(ACTCTXW), dwFlags = ResourceNameValid, lpSource = source, lpResourceName = (char*)Shell32Manifest };
                handle = CreateActCtxW(&context);
            }

            if (handle == INVALID_HANDLE_VALUE)
            {
                Log.Debug($"Phone: the window's buttons have the old look ({LastError()}).");
                return HANDLE.NULL;
            }

            nuint activated;
            if (!ActivateActCtx(handle, &activated))
            {
                ReleaseActCtx(handle);
                return HANDLE.NULL;
            }

            cookie = activated;
            var controls = new INITCOMMONCONTROLSEX { dwSize = (uint)sizeof(INITCOMMONCONTROLSEX), dwICC = StandardClasses };
            InitCommonControlsEx(&controls);
            return handle;
        }

        public static void Deactivate(HANDLE context, nuint cookie)
        {
            if (cookie != 0)
            {
                DeactivateActCtx(0, cookie);
            }

            if (context != HANDLE.NULL)
            {
                ReleaseActCtx(context);
            }
        }
    }
}
