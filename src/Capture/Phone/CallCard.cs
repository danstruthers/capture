using System.Runtime.InteropServices;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Phone;

/// <summary>
/// The card that says a call rings (R37), at the bottom right of the screen the person is working
/// on, over every other window: who calls, large, with Answer and Decline. It never takes the focus,
/// so what they are typing goes on where it was; its border pulses, unless Windows' animations are
/// off; and screen readers are told of it as an alert.
/// <para>
/// It is left out of every screen capture, as the phone window is (<see cref="PhoneWindow"/>). It
/// belongs to that window's thread, which makes it, calls it and closes it.
/// </para>
/// </summary>
internal sealed unsafe class CallCard : IDisposable
{
    // Logical pixels, at 96 DPI.
    private const int Width = 380, Height = 180, FromEdge = 16, Padding = 18, Border = 3, ButtonHeight = 46, Gap = 10;
    private const nuint PulseTimer = 1;
    private const uint PulseMilliseconds = 500;

    // 0xRRGGBB. White on the buttons' colours is at least 4.5 to 1.
    private const uint Edge = 0x2FBF83, EdgeDim = 0x1C5C43;
    internal const uint Background = 0x15181F, Words = 0xFFFFFF, QuietWords = 0xC3CBD8, AnswerColor = 0x147A4F, DeclineColor = 0xC0262D;

    private static int s_instances;

    private readonly Action _answer;
    private readonly Action _decline;
    private readonly string _className;
    private readonly WindowProcedureHandler _procedure; // kept referenced: the window calls it
    private HWND _window;
    private HFONT _nameFont;
    private HFONT _font;
    private uint _dpi = 96;
    private PhoneRinging _ringing;
    private bool _dim;

    private CallCard(PhoneRinging ringing, Action answer, Action decline)
    {
        _ringing = ringing;
        _answer = answer;
        _decline = decline;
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
    /// <param name="visible">Whether it is really shown: false for tests.</param>
    public static CallCard? Open(PhoneRinging ringing, Action answer, Action decline, bool visible)
    {
        var card = new CallCard(ringing, answer, decline);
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

        DeleteFonts();
    }

    /// <summary>The card's top left corner: at the bottom right of a screen's work area, or its top left if the card is larger than that.</summary>
    internal static (int X, int Y) Place(RECT work, int width, int height, int margin) =>
        (Math.Max(work.left, work.right - margin - width), Math.Max(work.top, work.bottom - margin - height));

    /// <summary>Draws a button that owns its look (BS_OWNERDRAW): its words in white on a colour, darker while it is pressed, with the dotted line the keyboard's focus has.</summary>
    internal static void DrawButton(DRAWITEMSTRUCT* item, uint color, HFONT font)
    {
        bool pressed = (item->itemState & ODS.ODS_SELECTED) != 0;
        Fill(item->hDC, item->rcItem, pressed ? Darker(color) : color);
        char* label = stackalloc char[64];
        int length = GetWindowTextW(item->hwndItem, label, 64);
        HGDIOBJ previous = SelectObject(item->hDC, font);
        SetBkMode(item->hDC, TRANSPARENT);
        SetTextColor(item->hDC, Rgb(Words));
        RECT place = item->rcItem;
        DrawTextW(item->hDC, label, length, &place, DT.DT_SINGLELINE | DT.DT_CENTER | DT.DT_VCENTER);
        SelectObject(item->hDC, previous);
        if ((item->itemState & ODS.ODS_FOCUS) != 0 && (item->itemState & ODS.ODS_NOFOCUSRECT) == 0)
        {
            InflateRect(&place, -4, -4);
            DrawFocusRect(item->hDC, &place);
        }
    }

    /// <summary>Fills a rectangle with a colour (0xRRGGBB).</summary>
    internal static void Fill(HDC dc, RECT place, uint color)
    {
        HBRUSH brush = CreateSolidBrush(Rgb(color));
        FillRect(dc, &place, brush);
        DeleteObject(brush);
    }

    internal static COLORREF Rgb(uint color) => RGB(unchecked((byte)(color >> 16)), unchecked((byte)(color >> 8)), unchecked((byte)color));

    private static uint Darker(uint color) => ((color >> 16 & 0xFF) * 3 / 4 << 16) | ((color >> 8 & 0xFF) * 3 / 4 << 8) | ((color & 0xFF) * 3 / 4);

    private static uint DpiOf(HWND window) => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? GetDpiForWindow(window) : 96;

    private int Scale(int logical) => MulDiv(logical, (int)_dpi, 96);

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

        _dpi = DpiOf(_window);
        MakeFonts();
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

    private void MakeFonts()
    {
        DeleteFonts();
        fixed (char* face = "Segoe UI")
        {
            _nameFont = CreateFontW(-MulDiv(18, (int)_dpi, 72), 0, 0, 0, FW.FW_BOLD, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_SWISS, face);
            _font = CreateFontW(-MulDiv(11, (int)_dpi, 72), 0, 0, 0, FW.FW_SEMIBOLD, 0, 0, 0, DEFAULT.DEFAULT_CHARSET, OUT.OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT.DEFAULT_PITCH | FF_SWISS, face);
        }
    }

    private void DeleteFonts()
    {
        foreach (HFONT font in new[] { _nameFont, _font })
        {
            if (font != HFONT.NULL)
            {
                DeleteObject(font);
            }
        }

        _nameFont = _font = HFONT.NULL;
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
                DrawButton(item, item->CtlID == PhoneWindow.AnswerId ? AnswerColor : DeclineColor, _font);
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

            case WM.WM_CLOSE:
                return 0; // it goes when the call stops ringing

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    private void Draw(HDC dc, RECT client)
    {
        int border = Scale(Border), left = Scale(Padding);
        Fill(dc, client, _dim ? EdgeDim : Edge);
        Fill(dc, new RECT { left = border, top = border, right = client.right - border, bottom = client.bottom - border }, Background);
        HGDIOBJ previous = SelectObject(dc, _nameFont);
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, Rgb(Words));
        DrawLine(dc, _ringing.Name, new RECT { left = left, top = Scale(14), right = client.right - left, bottom = Scale(50) });
        SelectObject(dc, _font);
        SetTextColor(dc, Rgb(QuietWords));
        DrawLine(dc, _ringing.Line, new RECT { left = left, top = Scale(52), right = client.right - left, bottom = Scale(76) });
        if (_ringing.Notice is { } notice)
        {
            DrawLine(dc, notice, new RECT { left = left, top = Scale(78), right = client.right - left, bottom = Scale(102) });
        }

        SelectObject(dc, previous);
    }

    private static void DrawLine(HDC dc, string text, RECT place)
    {
        fixed (char* value = text)
        {
            DrawTextW(dc, value, text.Length, &place, DT.DT_SINGLELINE | DT.DT_NOPREFIX | DT.DT_END_ELLIPSIS | DT.DT_VCENTER);
        }
    }
}
