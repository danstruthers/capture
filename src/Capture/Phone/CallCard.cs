using System.Drawing;
using System.Runtime.InteropServices;
using Capture.Appearance;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Phone;

/// <summary>
/// The card that says a call rings (R37), at the bottom right of the screen the person is working
/// on, over every other window: who calls, large, with Answer and Decline. It never takes the focus,
/// so what they are typing goes on where it was; its border pulses, unless Windows' animations are
/// off; and screen readers are told of it as an alert. It looks as the browser phone's card does
/// (<see cref="Look"/>).
/// <para>
/// It is left out of every screen capture, as the phone window is (<see cref="PhoneWindow"/>). It
/// belongs to that window's thread, which makes it, calls it and closes it.
/// </para>
/// </summary>
internal sealed unsafe class CallCard : IDisposable
{
    // Logical pixels, at 96 DPI.
    private const int Width = 380, Height = 176, FromEdge = 16, Padding = 16, Border = 2, FaceSize = 56, ButtonHeight = 44, Gap = 8;
    private const nuint PulseTimer = 1;
    private const uint PulseMilliseconds = 500;

    private static int s_instances;

    private readonly Action _answer;
    private readonly Action _decline;
    private readonly Look _look;
    private readonly HotButton _hot;
    private readonly string _className;
    private readonly WindowProcedureHandler _procedure; // kept referenced: the window calls it
    private HWND _window;
    private Fonts _fonts;
    private PhoneRinging _ringing;
    private bool _dim;

    private CallCard(PhoneRinging ringing, Action answer, Action decline, Look look, HotButton hot)
    {
        _ringing = ringing;
        _answer = answer;
        _decline = decline;
        _look = look;
        _hot = hot;
        _fonts = new Fonts(look, 96);
        _className = $"Capture.CallCard.{Environment.ProcessId}.{Interlocked.Increment(ref s_instances)}";
        _procedure = WindowProcedure;
    }

    private delegate LRESULT WindowProcedureHandler(HWND window, uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>The card's window.</summary>
    public HWND Handle => _window;

    /// <summary>Shows a card for the call that rings; null, with a line in the log, if none can be shown.</summary>
    /// <param name="ringing">Who calls.</param>
    /// <param name="answer">Answers them: told on this thread, and must not wait.</param>
    /// <param name="decline">Turns them away: likewise.</param>
    /// <param name="look">How it looks.</param>
    /// <param name="hot">Which button is pointed at, as this thread's message loop finds out.</param>
    /// <param name="visible">Whether it is really shown: false for tests.</param>
    public static CallCard? Open(PhoneRinging ringing, Action answer, Action decline, Look look, HotButton hot, bool visible)
    {
        var card = new CallCard(ringing, answer, decline, look, hot);
        if (card.Create(visible))
        {
            return card;
        }

        card.Dispose();
        return null;
    }

    /// <summary>Says what is so now: another call over which this one rings may have been held.</summary>
    public void Update(PhoneRinging ringing)
    {
        if (ringing != _ringing)
        {
            _ringing = ringing;
            SetTitle();
            InvalidateRect(_window, null, FALSE);
        }
    }

    /// <summary>Closes it.</summary>
    public void Dispose()
    {
        if (_window != HWND.NULL)
        {
            DestroyWindow(_window);
            _window = HWND.NULL;
        }

        fixed (char* className = _className)
        {
            UnregisterClassW(className, (HINSTANCE)GetModuleHandleW(null));
        }

        _fonts.Dispose();
    }

    /// <summary>The card's top left corner: at the bottom right of a screen's work area, or its top left if the card is larger than that.</summary>
    internal static (int X, int Y) Place(RECT work, int width, int height, int margin) =>
        (Math.Max(work.left, work.right - margin - width), Math.Max(work.top, work.bottom - margin - height));

    private static uint DpiOf(HWND window) => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? GetDpiForWindow(window) : 96;

    private int Scale(int logical) => _fonts.Scale(logical);

    private bool Create(bool visible)
    {
        const uint ExtendedStyle = WS.WS_EX_TOPMOST | WS.WS_EX_NOACTIVATE | WS.WS_EX_TOOLWINDOW;
        HINSTANCE instance = (HINSTANCE)GetModuleHandleW(null);

        // The screen the person is working on: the one with the window they are using.
        MONITORINFO monitor = new() { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfoW(MonitorFromWindow(GetForegroundWindow(), MONITOR.MONITOR_DEFAULTTOPRIMARY), &monitor);
        fixed (char* className = _className)
        {
            var windowClass = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = (delegate* unmanaged<HWND, uint, WPARAM, LPARAM, LRESULT>)Marshal.GetFunctionPointerForDelegate(_procedure),
                hInstance = instance,
                hCursor = LoadCursorW(HINSTANCE.NULL, IDC.IDC_ARROW),
                lpszClassName = className,
            };
            if (RegisterClassExW(&windowClass) != 0)
            {
                // Made on that screen, so that its DPI is that screen's.
                _window = CreateWindowExW(ExtendedStyle, className, null, WS.WS_POPUP | WS.WS_CLIPCHILDREN, monitor.rcWork.left, monitor.rcWork.top, Width, Height, HWND.NULL, HMENU.NULL, instance, null);
            }
        }

        // Never in a screen capture: who calls is for the person here alone.
        if (_window == HWND.NULL || !SetWindowDisplayAffinity(_window, WDA_EXCLUDEFROMCAPTURE))
        {
            Log.Warn($"Phone: no card can be shown for a call ({Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError())}); the phone window comes up instead.");
            return false;
        }

        _fonts.Dispose();
        _fonts = new Fonts(_look, DpiOf(_window));
        AddButton(PhoneWindow.AnswerId, "Answer");
        AddButton(PhoneWindow.DeclineId, "Decline");
        SetTitle();
        int width = Scale(Width), height = Scale(Height);
        (int x, int y) = Place(monitor.rcWork, width, height, Scale(FromEdge));
        SetWindowPos(_window, HWND.HWND_TOPMOST, x, y, width, height, SWP.SWP_NOACTIVATE);
        Layout();
        if (visible)
        {
            ShowWindow(_window, SW.SW_SHOWNOACTIVATE);
            NotifyWinEvent(EVENT.EVENT_SYSTEM_ALERT, _window, OBJID.OBJID_ALERT, CHILDID_SELF);
            BOOL animated = TRUE;
            SystemParametersInfoW(SPI.SPI_GETCLIENTAREAANIMATION, 0, &animated, 0);
            if (animated)
            {
                SetTimer(_window, PulseTimer, PulseMilliseconds, null);
            }
        }

        return true;
    }

    private void AddButton(int id, string label)
    {
        fixed (char* className = "BUTTON")
        fixed (char* text = label)
        {
            CreateWindowExW(0, className, text, (uint)(WS.WS_CHILD | WS.WS_VISIBLE | BS.BS_OWNERDRAW), 0, 0, 0, 0, _window, (HMENU)(nint)id, (HINSTANCE)GetModuleHandleW(null), null);
        }
    }

    private void SetTitle()
    {
        fixed (char* title = _ringing.Title)
        {
            SetWindowTextW(_window, title);
        }
    }

    /// <summary>Answer and Decline, side by side along the bottom.</summary>
    private void Layout()
    {
        RECT client;
        GetClientRect(_window, &client);
        int left = Scale(Padding), gap = Scale(Gap), height = Scale(ButtonHeight);
        int half = (client.right - (2 * left) - gap) / 2;
        int top = client.bottom - left - height;
        SetWindowPos(GetDlgItem(_window, PhoneWindow.AnswerId), HWND.NULL, left, top, half, height, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
        SetWindowPos(GetDlgItem(_window, PhoneWindow.DeclineId), HWND.NULL, left + half + gap, top, half, height, SWP.SWP_NOZORDER | SWP.SWP_NOACTIVATE);
    }

    private LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case WM.WM_MOUSEACTIVATE:
                return MA.MA_NOACTIVATE; // a click presses a button, and the keyboard stays where it was

            case WM.WM_COMMAND when HIWORD((uint)(nuint)wParam) == BN.BN_CLICKED:
                switch (LOWORD((uint)(nuint)wParam))
                {
                    case PhoneWindow.AnswerId:
                        _answer();
                        break;
                    case PhoneWindow.DeclineId:
                        _decline();
                        break;
                }

                return 0;

            case WM.WM_DRAWITEM:
                var item = (DRAWITEMSTRUCT*)(nint)lParam;
                bool answers = item->CtlID == PhoneWindow.AnswerId;
                Paint.Button(item, _look, _fonts, answers ? ButtonKind.Answer : ButtonKind.End, _look.Dialog, answers ? "Answer" : "Decline", answers ? Glyph.Handset : Glyph.HangUp, _hot.Is(item->hwndItem));
                return 1;

            case WM.WM_TIMER when wParam == PulseTimer:
                _dim = !_dim;
                InvalidateRect(window, null, FALSE);
                return 0;

            case WM.WM_ERASEBKGND:
                return 1; // painted whole by WM_PAINT

            case WM.WM_PAINT:
                PAINTSTRUCT paint;
                HDC dc = BeginPaint(window, &paint);
                RECT client;
                GetClientRect(window, &client);
                Draw(dc, client);
                EndPaint(window, &paint);
                return 0;

            case WM.WM_PRINTCLIENT:
                RECT printed;
                GetClientRect(window, &printed);
                Draw((HDC)(nint)(nuint)wParam, printed);
                return 0;

            case WM.WM_CLOSE:
                return 0; // it goes when the call stops ringing

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    private void Draw(HDC dc, RECT client)
    {
        // Its edge comes and goes with the ringing: the accent, then most of the way to the card's own colour.
        Color edge = _dim ? Look.Over(Color.FromArgb(90, _look.Accent), _look.Dialog) : _look.Accent;
        Paint.Box(dc, client, _look.Dialog, edge, Scale(Border));
        int left = Scale(Padding), size = Scale(FaceSize);
        Paint.Face(dc, new RECT { left = left, top = left, right = left + size, bottom = left + size }, PhoneOther.InitialsOf(_ringing.Name), _look, _fonts.Caller);

        // Beside it, as tall as it is: the name, that they call, and what answering does.
        var words = new RECT { left = left + size + Scale(12), right = client.right - left };
        int top = left + (_ringing.Notice is null ? Scale(4) : -Scale(2));
        Paint.Words(dc, _ringing.Name, words with { top = top, bottom = top + Scale(28) }, _fonts.Caller, _look.Text);
        Paint.Words(dc, _ringing.Line, words with { top = top + Scale(28), bottom = top + Scale(48) }, _fonts.Body, _look.Quiet);
        if (_ringing.Notice is { } notice)
        {
            Paint.Words(dc, notice, words with { top = top + Scale(48), bottom = top + Scale(68) }, _fonts.Body, _look.Quiet);
        }
    }
}
