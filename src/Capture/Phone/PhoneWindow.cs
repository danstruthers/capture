using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using Capture.Appearance;
using Capture.TalkBack;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Phone;

/// <summary>
/// The phone window (R37): opened from the tray icon's Phone… item, and brought up, without taking
/// the focus, when a call rings, with a card over everything that says so (<see cref="CallCard"/>).
/// On the left, a panel with Call for help, the number, a dial pad and the devices; on the right, the
/// other side's video, or their initials, with a small picture of what is sent to them in its corner,
/// a row of round buttons for the call under it (<see cref="PhoneView"/>), and a line for each call.
/// While a call rings, a band across the top of the video says who calls, with Answer and Decline.
/// Closing it hides it: the phone goes on ringing and calls go on.
/// <para>
/// It looks as the admin UI and its browser phone do (<see cref="Look"/>), and draws all of itself:
/// its buttons are Windows' own (BS_OWNERDRAW), so that the keyboard and screen readers work them.
/// </para>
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
    private const uint ButtonClick = 0xF5;       // BM_CLICK
    private const nuint ClockTimer = 1;           // once a second while there are calls: how long they have lasted

    // Logical pixels, at 96 DPI: see Layout.
    private const int Margin = 12, PanelWidth = 256, Padding = 14, Gap = 6, KeyHeight = 36, ButtonHeight = 30, LineHeight = 20, MaxLines = 4;
    private const int HelpTop = 80, HelpHeight = 38, NumberTop = 128, FieldHeight = 32, CallWidth = 40;
    private const int CallsHeight = 82, RoundWidth = 84, RoundHeight = 70;                // the row of round buttons
    private const int BandHeight = 72, BandButtonWidth = 108, BandButtonHeight = 36;      // while a call rings
    private const int WarningHeight = 28;
    private const int ClientWidth = 780, ClientHeight = 512, FirstWidth = 900, FirstHeight = 580; // the least it can be made, and as it opens first

    private static int s_instances;

    private readonly PhoneLine _line;
    private readonly Func<string?> _callersRecorded;
    private readonly bool _visible;
    private readonly Func<Look> _lookNow;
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
    private readonly HotButton _hot = new();
    private Look _look;
    private Fonts _fonts;
    private HBRUSH _fieldBrush; // behind the number typed
    private HICON _mark;
    private PhoneState? _state;
    private PhoneView? _shown; // what is drawn
    private long _lastRung;
    private long _cardOf; // the call the card was last opened for
    private uint _dpi = 96;
    private CallCard? _card;
    private bool _clockRunning;

    /// <param name="line">The phone it shows and works.</param>
    /// <param name="callersRecorded">That the other side is recorded (<see cref="CallerPlayback.Warning"/>), or null while it is not: said while a call is answered.</param>
    /// <param name="visible">Whether the window is ever shown: false for tests.</param>
    /// <param name="look">How it looks now (<see cref="Look.Current"/>), asked again when Windows' settings change; as Windows is set if left out.</param>
    public PhoneWindow(PhoneLine line, Func<string?> callersRecorded, bool visible = true, Func<Look>? look = null)
    {
        _lookNow = look ?? (static () => Look.Current(ThemeChoice.Windows));
        _look = _lookNow();
        _fonts = new Fonts(_look, _dpi);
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

        // Sent, not posted: a press of a button overtakes what is posted, and would find the window with
        // no state yet, and be lost.
        if (_window != HWND.NULL)
        {
            SendMessageW(_window, Refresh, 0, 0);
        }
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
                _hot.See(message);

                // In a call, the keyboard's digits go as tones, as the dial pad's do; and Tab, Enter
                // (the button that has the keyboard, or else Call) and Escape (hide) work as in a
                // dialog box, which presses only buttons that Windows draws with Enter.
                if (message.message == WM.WM_CHAR && message.hwnd == _controls[NumberId] && _view?.KeysSendTones == true && Keys.Contains((char)(nuint)message.wParam, StringComparison.Ordinal))
                {
                    PressKey((char)(nuint)message.wParam);
                    continue;
                }

                if (message.message == WM.WM_KEYDOWN && message.wParam == VK.VK_RETURN && message.hwnd != _controls[NumberId] && _controls.ContainsValue(message.hwnd))
                {
                    SendMessageW(message.hwnd, ButtonClick, 0, 0);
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
    }

    /// <summary>Makes the window, hidden, with its controls; false if it could not be made.</summary>
    private bool Create(HINSTANCE instance, char* className)
    {
        const uint Style = WS.WS_OVERLAPPEDWINDOW | WS.WS_CLIPCHILDREN;
        _dpi = SystemDpi();
        var frame = new RECT { right = MulDiv(FirstWidth, (int)_dpi, 96), bottom = MulDiv(FirstHeight, (int)_dpi, 96) };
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

        // In the order Tab goes through them.
        AddControl(HelpId, "BUTTON", "Call for help", (uint)(BS.BS_OWNERDRAW | WS.WS_TABSTOP));
        AddControl(NumberId, "EDIT", string.Empty, (uint)(ES.ES_AUTOHSCROLL | WS.WS_TABSTOP));
        AddControl(CallId, "BUTTON", "Call", (uint)(BS.BS_OWNERDRAW | WS.WS_TABSTOP));
        for (int i = 0; i < Keys.Length; i++)
        {
            AddControl(FirstKeyId + i, "BUTTON", Keys[i].ToString(), (uint)BS.BS_OWNERDRAW);
        }

        foreach ((int id, string label) in new[] { (CameraListId, "Choose camera…"), (MicrophoneListId, "Choose mic…"), (AnswerId, "Answer"), (DeclineId, "Decline"), (MuteId, "Mute"), (CameraId, "Camera off"), (ScreenId, "Send a screen…"), (HoldId, "Hold"), (HangUpId, "Hang up") })
        {
            AddControl(id, "BUTTON", label, (uint)(BS.BS_OWNERDRAW | WS.WS_TABSTOP));
        }

        Dress(_look);
        return true;
    }

    private void AddControl(int id, string kind, string text, uint style)
    {
        HWND control;
        fixed (char* className = kind)
        fixed (char* label = text)
        {
            control = CreateWindowExW(0, className, label, WS.WS_CHILD | WS.WS_VISIBLE | style, 0, 0, 0, 0, _window, (HMENU)(nint)id, (HINSTANCE)GetModuleHandleW(null), null);
        }

        _controls[id] = control;
    }

    /// <summary>Puts the window in a look, at its DPI: fonts, the number's colours, the frame and the icon; and lays it out.</summary>
    private void Dress(Look look)
    {
        _look = look;
        _fonts.Dispose();
        _fonts = new Fonts(look, _dpi);
        SendMessageW(_controls[NumberId], WM.WM_SETFONT, (WPARAM)(nuint)(nint)_fonts.Body, 1);
        if (_fieldBrush != HBRUSH.NULL)
        {
            DeleteObject(_fieldBrush);
        }

        _fieldBrush = CreateSolidBrush(Paint.Rgb(look.Field));
        Paint.Frame(_window, look, ref _mark);
        Layout();
        RedrawWindow(_window, null, HRGN.NULL, RDW.RDW_INVALIDATE | RDW.RDW_ALLCHILDREN);
    }

    private int Scale(float logical) => _fonts.Scale(logical);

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
    /// In the panel on the left, under the phone's own number and whether it can be called: Call for
    /// help, across it and taller than the rest; the number, with Call beside it; the dial pad in three
    /// columns; and Choose camera and Choose mic. On the right, the round buttons in a row along the
    /// foot of the picture's place (<see cref="StageArea"/>), and Answer and Decline, shown only while a
    /// call rings, in the band across its top.
    /// </summary>
    private void Layout()
    {
        int left = Scale(Margin + Padding);
        int width = Scale(PanelWidth - (2 * Padding));
        int gap = Scale(Gap);
        Move(HelpId, left, Scale(HelpTop), width, Scale(HelpHeight));

        RECT field = FieldBox();
        TEXTMETRICW words;
        HDC dc = GetDC(_window);
        HGDIOBJ previous = SelectObject(dc, _fonts.Body);
        GetTextMetricsW(dc, &words);
        SelectObject(dc, previous);
        ReleaseDC(_window, dc);
        Move(NumberId, field.left + Scale(8), field.top + ((field.bottom - field.top - words.tmHeight) / 2), field.right - field.left - Scale(16), words.tmHeight);
        Move(CallId, field.right + gap, field.top, Scale(CallWidth), Scale(FieldHeight));

        int keyWidth = (width - (2 * gap)) / 3;
        int top = field.bottom + Scale(10);
        for (int i = 0; i < Keys.Length; i++)
        {
            Move(FirstKeyId + i, left + (i % 3 * (keyWidth + gap)), top + (i / 3 * (Scale(KeyHeight) + gap)), keyWidth, Scale(KeyHeight));
        }

        top += (4 * (Scale(KeyHeight) + gap)) + Scale(4);
        Move(CameraListId, left, top, width, Scale(ButtonHeight));
        Move(MicrophoneListId, left, top + Scale(ButtonHeight) + gap, width, Scale(ButtonHeight));

        RECT client;
        GetClientRect(_window, &client);
        RECT stage = StageArea(client);
        int[] calls = [MuteId, CameraId, ScreenId, HoldId, HangUpId];
        int roundWidth = Math.Min(Scale(RoundWidth), (stage.right - stage.left) / calls.Length);
        int first = (stage.left + stage.right - (calls.Length * roundWidth)) / 2;
        for (int i = 0; i < calls.Length; i++)
        {
            Move(calls[i], first + (i * roundWidth), stage.bottom - Scale(CallsHeight) + (Scale(CallsHeight - RoundHeight) / 2), roundWidth, Scale(RoundHeight));
        }

        RECT band = Band(client);
        int inBand = Scale(BandHeight - BandButtonHeight) / 2;
        int buttonWidth = Scale(BandButtonWidth);
        Move(DeclineId, band.right - inBand - buttonWidth, band.top + inBand, buttonWidth, Scale(BandButtonHeight));
        Move(AnswerId, band.right - inBand - (2 * buttonWidth) - gap, band.top + inBand, buttonWidth, Scale(BandButtonHeight));

        InvalidateRect(_window, null, FALSE);
    }

    private void Move(int id, int x, int y, int width, int height) => SetWindowPos(_controls[id], HWND.NULL, x, y, width, height, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);

    /// <summary>The panel on the left, as tall as the window.</summary>
    private RECT PanelArea(RECT client) => new() { left = Scale(Margin), top = Scale(Margin), right = Scale(Margin + PanelWidth), bottom = Math.Max(Scale(Margin) + 1, client.bottom - Scale(Margin)) };

    /// <summary>The number's place: the edit box is within it, as an edit box cannot put its words in the middle of its own height.</summary>
    private RECT FieldBox() => new()
    {
        left = Scale(Margin + Padding),
        top = Scale(NumberTop + 16),
        right = Scale(Margin + PanelWidth - Padding - CallWidth - Gap),
        bottom = Scale(NumberTop + 16 + FieldHeight),
    };

    /// <summary>The picture's place and the row of buttons at its foot: right of the panel, above the lines and the warning.</summary>
    private RECT StageArea(RECT client)
    {
        int left = Scale(Margin + PanelWidth + Margin);
        return new RECT
        {
            left = left,
            top = Scale(Margin),
            right = Math.Max(left + 1, client.right - Scale(Margin)),
            bottom = Math.Max(Scale(Margin + CallsHeight) + 1, client.bottom - Scale(Margin + Gap + (MaxLines * LineHeight)) - (_shown?.Warning is null ? 0 : Scale(WarningHeight))),
        };
    }

    /// <summary>Where the video is drawn: all of the stage above the buttons, within its edge.</summary>
    private RECT VideoArea(RECT client)
    {
        RECT stage = StageArea(client);
        InflateRect(&stage, -Scale(1), -Scale(1));
        stage.bottom = Math.Max(stage.top + 1, stage.bottom - Scale(CallsHeight));
        return stage;
    }

    /// <summary>Where a call that rings is said: across the top of the video.</summary>
    private RECT Band(RECT client)
    {
        RECT stage = StageArea(client);
        return stage with { bottom = stage.top + Scale(BandHeight) };
    }

    /// <summary>Draws one of the buttons, as its place in the window has them.</summary>
    private void DrawButton(DRAWITEMSTRUCT* item)
    {
        int id = (int)item->CtlID;
        PhoneButton? round = id switch
        {
            MuteId => _shown?.Mute,
            CameraId => _shown?.Camera,
            ScreenId => _shown?.Screen,
            HoldId => _shown?.Hold,
            HangUpId => _shown?.HangUp,
            _ => null,
        };
        (ButtonKind kind, Color behind, Glyph? icon) = id switch
        {
            HelpId => (ButtonKind.Main, _look.Card, (Glyph?)null),
            CallId => (ButtonKind.Main, _look.Card, Glyph.Handset),
            CameraListId => (ButtonKind.Plain, _look.Card, Glyph.Camera),
            MicrophoneListId => (ButtonKind.Plain, _look.Card, Glyph.Mic),
            AnswerId => (ButtonKind.Answer, _look.Dialog, Glyph.Handset),
            DeclineId => (ButtonKind.End, _look.Dialog, Glyph.HangUp),
            HangUpId => (ButtonKind.RoundEnd, _look.Video, Glyph.HangUp),
            MuteId or CameraId or ScreenId or HoldId => (round is { Lit: true } ? ButtonKind.RoundLit : ButtonKind.Round, _look.Video, round is { } button ? IconOf(button) : null),
            _ => (ButtonKind.Key, _look.Card, null),
        };
        string label = id == CallId ? string.Empty : round?.Short ?? TextOf(item->hwndItem);
        Paint.Button(item, _look, _fonts, kind, behind, label, icon, _hot.Is(item->hwndItem));
    }

    private static Glyph? IconOf(PhoneButton button) => button.Command switch
    {
        PhoneCommand.Mute => Glyph.Mic,
        PhoneCommand.Unmute => Glyph.MicOff,
        PhoneCommand.CameraOff => button.Enabled ? Glyph.Camera : Glyph.CameraOff,
        PhoneCommand.CameraOn => Glyph.CameraOff,
        PhoneCommand.ChooseScreen or PhoneCommand.SendCamera => Glyph.Screen,
        PhoneCommand.Hold => Glyph.Pause,
        PhoneCommand.Resume => Glyph.Play,
        _ => null,
    };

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
                DrawButton((DRAWITEMSTRUCT*)(nint)lParam);
                return 1;

            case WM.WM_CTLCOLOREDIT:
                SetTextColor((HDC)(nint)(nuint)wParam, Paint.Rgb(_look.Text));
                SetBkColor((HDC)(nint)(nuint)wParam, Paint.Rgb(_look.Field));
                return (LRESULT)(nint)_fieldBrush;

            case WM.WM_SETTINGCHANGE or WM.WM_SYSCOLORCHANGE:
                if (_lookNow() is var look && look != _look)
                {
                    Dress(look);
                }

                return 0;

            case WM.WM_SIZE:
                Layout();
                return 0;

            case WM.WM_DPICHANGED:
                _dpi = HIWORD((uint)(nuint)wParam);
                RECT* suggested = (RECT*)(nint)lParam;
                SetWindowPos(window, HWND.NULL, suggested->left, suggested->top, suggested->right - suggested->left, suggested->bottom - suggested->top, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
                Dress(_look);
                return 0;

            case WM.WM_GETMINMAXINFO:
                var smallest = new RECT { right = Scale(ClientWidth), bottom = Scale(ClientHeight) };
                AdjustForDpi(&smallest, (uint)GetWindowLongW(window, GWL.GWL_STYLE), _dpi);
                ((MINMAXINFO*)(nint)lParam)->ptMinTrackSize = new POINT { x = smallest.right - smallest.left, y = smallest.bottom - smallest.top };
                return 0;

            case WM.WM_ERASEBKGND:
                return 1; // painted whole by WM_PAINT

            case WM.WM_PAINT:
                PaintWindow(window);
                return 0;

            case WM.WM_PRINTCLIENT:
                RECT printed;
                GetClientRect(window, &printed);
                Draw((HDC)(nint)(nuint)wParam, printed);
                return 0;

            case WM.WM_CLOSE:
                ShowWindow(window, SW.SW_HIDE); // the phone goes on: see the class remarks
                return 0;

            case WM.WM_DESTROY:
                ShowCard(null);
                _fonts.Dispose();
                DeleteObject(_fieldBrush);
                DestroyIcon(_mark);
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
            _card = CallCard.Open(ringing, AnswerFromCard, () => Work(_line.Decline), _look, _hot, _visible);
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
        bool warned = _shown?.Warning is not null;
        _shown = view;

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

        if (warned != view.Warning is not null)
        {
            Layout(); // the warning takes its room from the picture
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
        if (id == NumberId && notification is EN.EN_SETFOCUS or EN.EN_KILLFOCUS)
        {
            InvalidateRect(_window, null, FALSE); // its edge shows where the keyboard is
            return;
        }

        // The second of two quick presses comes as a double click from a button that owns its look.
        if (notification is not (BN.BN_CLICKED or BN.BN_DOUBLECLICKED))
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
    private void PaintWindow(HWND window)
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
            try
            {
                Draw(dc, client);
                BitBlt(screen, 0, 0, client.right, client.bottom, dc, 0, 0, SRCCOPY);
            }
            finally
            {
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

    /// <summary>The panel, with the phone's number and whether it can be called; the other side's video, with what is written over it and what is sent in its corner; the warning, and the lines.</summary>
    private void Draw(HDC dc, RECT client)
    {
        PhoneView? view = _shown;
        Paint.Page(dc, client, _look, _fonts);
        DrawPanel(dc, client, view);

        RECT stage = StageArea(client);
        Paint.Box(dc, stage, _look.Video, _look.CardLine, Scale(1));
        if (view is null)
        {
            return;
        }

        RECT video = VideoArea(client);
        PhoneCallInfo? current = _state?.Current;
        DecodedPicture? theirs = current is not null && _pictures.TryGetValue(current.Id, out DecodedPicture? picture) ? picture : null;
        if (theirs is not null)
        {
            DrawPicture(dc, video, theirs);
        }
        else
        {
            DrawNoPicture(dc, video, view.Other, answered: current is { State: PhoneCallState.Connected });
        }

        DrawSent(dc, video);
        if (view.Ringing is { } ringing)
        {
            DrawRinging(dc, Band(client), ringing);
        }
        else if (view.Other is { } other)
        {
            DrawOther(dc, video, other);
        }

        int top = stage.bottom + Scale(Gap);
        if (view.Warning is { } warning)
        {
            var band = new RECT { left = stage.left, top = top, right = stage.right, bottom = top + Scale(WarningHeight - 4) };
            Paint.Fill(dc, band, _look.End);
            Paint.Words(dc, warning, new RECT { left = band.left + Scale(8), top = band.top, right = band.right - Scale(8), bottom = band.bottom }, _fonts.Bold, _look.OnEnd);
            top += Scale(WarningHeight);
        }

        // The calls, then what the camera is doing for them: switched on by the phone (so recorded),
        // or why there is no video; and why a device chosen is not used.
        string[] notices = [.. new[] { view.CameraNotice, view.DeviceNotice }.OfType<string>()];
        foreach (string line in view.Calls.Take(MaxLines - notices.Length).Concat(notices))
        {
            Paint.Words(dc, line, new RECT { left = stage.left, top = top, right = stage.right, bottom = top + Scale(LineHeight) }, _fonts.Body, _look.Text);
            top += Scale(LineHeight);
        }
    }

    private void DrawPanel(HDC dc, RECT client, PhoneView? view)
    {
        RECT panel = PanelArea(client);
        Paint.Card(dc, panel, _look, _fonts);
        var inside = new RECT { left = panel.left + Scale(Padding), right = panel.right - Scale(Padding) };
        if (view is not null)
        {
            // "400001 · registered": the number, and how it stands under it, on two lines if it needs them.
            string[] status = view.Status.Split(" · ", 2);
            Paint.Words(dc, status[0], inside with { top = Scale(Margin + 8), bottom = Scale(Margin + 28) }, _fonts.Bold, _look.Text);
            Color standing = view.Ready ? _look.Ready : _state is { Registered: false } ? _look.Danger : _look.Quiet;
            Paint.Paragraph(dc, status[^1], inside with { top = Scale(Margin + 30), bottom = Scale(Margin + 62) }, _fonts.Label, standing);
        }

        Paint.Label(dc, "Number", inside with { top = Scale(NumberTop - 2), bottom = Scale(NumberTop + 14) }, _fonts, _look.Quiet);
        bool typing = GetFocus() == _controls[NumberId];
        Paint.Box(dc, FieldBox(), _look.Field, typing ? _look.Focus : _look.FieldLine, Scale(typing ? 2 : 1));
    }

    /// <summary>In place of a picture there is not: who the call is with, by their initials; or that there is none.</summary>
    private void DrawNoPicture(HDC dc, RECT video, PhoneOther? other, bool answered)
    {
        Color quiet = Look.Over(Color.FromArgb(170, _look.OnVideo), _look.Video);
        if (other is null)
        {
            Paint.Words(dc, "No call", video, _fonts.Body, quiet, DT.DT_CENTER);
            return;
        }

        int size = Scale(_look.FaceSize), left = (video.left + video.right - size) / 2, top = (video.top + video.bottom - size) / 2;
        Paint.Face(dc, new RECT { left = left, top = top, right = left + size, bottom = top + size }, PhoneOther.InitialsOf(other.Name), _look, _fonts.Face, Scale(2));
        if (answered)
        {
            Paint.Words(dc, "No video from them", video with { top = top + size + Scale(8), bottom = top + size + Scale(28) }, _fonts.Body, quiet, DT.DT_CENTER);
        }
    }

    /// <summary>What is sent, in the bottom right corner, a quarter as wide.</summary>
    private void DrawSent(HDC dc, RECT video)
    {
        if (_sent is not { Width: > 0, Height: > 0 } sent)
        {
            return;
        }

        int width = Math.Max(Scale(80), (video.right - video.left) / 4);
        int height = width * sent.Height / sent.Width;
        var corner = new RECT { left = video.right - Scale(8) - width, top = video.bottom - Scale(8) - height, right = video.right - Scale(8), bottom = video.bottom - Scale(8) };
        RECT edge = corner;
        InflateRect(&edge, Scale(1), Scale(1));
        Paint.Fill(dc, edge, _look.SelfLine);
        DrawPicture(dc, corner, sent);
    }

    /// <summary>Who the call is with, at the top left of the picture, on a veil that lets it through.</summary>
    private void DrawOther(HDC dc, RECT video, PhoneOther other)
    {
        int side = Scale(8), widest = Math.Max(1, video.right - video.left - (4 * side));
        int width = Math.Min(widest, Math.Max(Paint.WidthOf(dc, other.Name, _fonts.Bold), Paint.WidthOf(dc, other.Detail, _fonts.Time)) + 2);
        var veil = new RECT { left = video.left + side, top = video.top + side, right = video.left + (3 * side) + width, bottom = video.top + side + Scale(46) };
        Paint.Veil(dc, veil, _look.OverVideo);
        var words = new RECT { left = veil.left + side, right = veil.right - side };
        Paint.Words(dc, other.Name, words with { top = veil.top + Scale(4), bottom = veil.top + Scale(24) }, _fonts.Bold, _look.OnVideo);
        Paint.Words(dc, other.Detail, words with { top = veil.top + Scale(24), bottom = veil.top + Scale(42) }, _fonts.Time, _look.OnVideo);
    }

    private void DrawRinging(HDC dc, RECT band, PhoneRinging ringing)
    {
        Paint.Box(dc, band, _look.Dialog, _look.Accent, Scale(2));
        int side = Scale(12), size = band.bottom - band.top - (2 * side);
        Paint.Face(dc, new RECT { left = band.left + side, top = band.top + side, right = band.left + side + size, bottom = band.bottom - side }, PhoneOther.InitialsOf(ringing.Name), _look, _fonts.Bold);
        var words = new RECT { left = band.left + size + (2 * side), right = band.right - (2 * Scale(BandButtonWidth)) - Scale(BandHeight - BandButtonHeight) };
        Paint.Words(dc, ringing.Name, words with { top = band.top + Scale(10), bottom = band.top + Scale(38) }, _fonts.Caller, _look.Text);
        Paint.Words(dc, ringing.OneLine, words with { top = band.top + Scale(38), bottom = band.bottom - Scale(10) }, _fonts.Body, _look.Quiet);
    }

    /// <summary>A picture as large as <paramref name="area"/> allows, bars and all (<see cref="CallerWindows.Draw"/>).</summary>
    private void DrawPicture(HDC dc, RECT area, DecodedPicture? picture)
    {
        POINT previous;
        SetViewportOrgEx(dc, area.left, area.top, &previous);
        try
        {
            CallerWindows.Draw(dc, new RECT { right = area.right - area.left, bottom = area.bottom - area.top }, picture, notice: null, _look);
        }
        finally
        {
            SetViewportOrgEx(dc, previous.x, previous.y, null);
        }
    }
}
