using System.Runtime.InteropServices;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// A window of a test's own on the desktop: no frame, never activated (it takes no focus from
/// whoever is working), not topmost, filled with one colour and a second one in its top-left
/// quarter, so that a picture of it shows which way up it is. It has a thread of its own with a
/// message loop, and closes when disposed. Never any other window is touched.
/// </summary>
internal sealed unsafe class TestWindow : IDisposable
{
    private const string ClassName = "Capture.Tests.TestWindow";

    private static readonly Lazy<ushort> s_class = new(Register);

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _created = new(false);
    private nint _handle;
    private uint _threadId;
    private Exception? _failure;

    /// <param name="title">Its title, by which a --window pattern can find it.</param>
    /// <param name="rect">Where it is, in desktop pixels.</param>
    /// <param name="fill">Its colour, as 0xRRGGBB.</param>
    /// <param name="corner">The colour of its top-left quarter, as 0xRRGGBB.</param>
    /// <param name="capturable">
    /// Whether Windows.Graphics.Capture may take it: then it is an ordinary window (with a taskbar
    /// button while it is there), shown without being activated, which a click does not activate
    /// either; otherwise a tool window that is never activated, which Windows does not capture on its own.
    /// </param>
    public TestWindow(string title, DesktopRect rect, int fill, int corner, bool capturable = false)
    {
        Title = title;
        Rect = rect;
        Fill = fill;
        Corner = corner;
        uint style = capturable ? 0u : (uint)(WS.WS_EX_TOOLWINDOW | WS.WS_EX_NOACTIVATE);
        _thread = new Thread(() => Run(title, rect, ColorRef(fill), ColorRef(corner), style)) { IsBackground = true, Name = "test-window" };
        _thread.Start();
        _created.Wait(TimeSpan.FromSeconds(10));
        if (_failure is not null || _handle == 0)
        {
            throw new InvalidOperationException($"The test window \"{title}\" could not be made.", _failure);
        }
    }

    /// <summary>Its handle.</summary>
    public nint Handle => _handle;

    /// <summary>Its title.</summary>
    public string Title { get; }

    /// <summary>Where it is, in desktop pixels.</summary>
    public DesktopRect Rect { get; }

    /// <summary>Its colour, as 0xRRGGBB.</summary>
    public int Fill { get; }

    /// <summary>The colour of its top-left quarter, as 0xRRGGBB.</summary>
    public int Corner { get; }

    /// <summary>The colour it has at (<paramref name="x"/>, <paramref name="y"/>) of its own picture, as 0xRRGGBB.</summary>
    public int ColorAt(int x, int y) => x < Rect.Width / 2 && y < Rect.Height / 2 ? Corner : Fill;

    /// <summary>Puts this window right behind <paramref name="other"/>, without activating either.</summary>
    public void PutBehind(TestWindow other) =>
        SetWindowPos((HWND)_handle, (HWND)other.Handle, 0, 0, 0, 0, SWP.SWP_NOMOVE | SWP.SWP_NOSIZE | SWP.SWP_NOACTIVATE);

    /// <summary>Whether this window is behind <paramref name="other"/>: further down the order of windows on the desktop.</summary>
    public bool IsBehind(TestWindow other)
    {
        for (HWND window = GetWindow((HWND)other.Handle, GW_HWNDNEXT); window != HWND.NULL; window = GetWindow(window, GW_HWNDNEXT))
        {
            if (window == (HWND)_handle)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Closes the window and ends its thread.</summary>
    public void Dispose()
    {
        if (_threadId != 0)
        {
            PostThreadMessageW(_threadId, WM.WM_QUIT, 0, 0);
        }

        _thread.Join(TimeSpan.FromSeconds(5));
        _created.Dispose();
    }

    /// <summary>0xRRGGBB as GDI's COLORREF, 0x00BBGGRR.</summary>
    private static uint ColorRef(int rgb) => (uint)(((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF));

    private static ushort Register()
    {
        fixed (char* name = ClassName)
        {
            var windowClass = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WindowProcedure,
                hInstance = GetModuleHandleW(null),
                hCursor = LoadCursorW(HINSTANCE.NULL, IDC.IDC_ARROW),
                lpszClassName = name,
            };
            ushort atom = RegisterClassExW(&windowClass);
            return atom != 0 ? atom : throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastPInvokeError()}).");
        }
    }

    [UnmanagedCallersOnly]
    private static LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case WM.WM_ERASEBKGND:
                return 1;

            case WM.WM_PAINT:
                PAINTSTRUCT paint;
                HDC dc = BeginPaint(window, &paint);
                RECT client;
                GetClientRect(window, &client);
                long colors = GetWindowLongPtrW(window, GWLP.GWLP_USERDATA);
                Fill(dc, client, (uint)(colors & 0xFFFFFFFF));
                Fill(dc, new RECT { left = 0, top = 0, right = client.right / 2, bottom = client.bottom / 2 }, (uint)(colors >> 32));
                EndPaint(window, &paint);
                return 0;

            case WM.WM_MOUSEACTIVATE:
                return MA.MA_NOACTIVATE;
        }

        return DefWindowProcW(window, message, wParam, lParam);

        static void Fill(HDC dc, RECT rect, uint color)
        {
            HBRUSH brush = CreateSolidBrush(color);
            FillRect(dc, &rect, brush);
            DeleteObject(brush);
        }
    }

    private void Run(string title, DesktopRect rect, uint fill, uint corner, uint style)
    {
        HWND window = HWND.NULL;
        try
        {
            _threadId = GetCurrentThreadId();
            ushort atom = s_class.Value;
            fixed (char* text = title)
            {
                window = CreateWindowExW(style, (char*)atom, text, WS.WS_POPUP, rect.Left, rect.Top, rect.Width, rect.Height, HWND.NULL, HMENU.NULL, GetModuleHandleW(null), null);
            }

            if (window == HWND.NULL)
            {
                throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastPInvokeError()}).");
            }

            SetWindowLongPtrW(window, GWLP.GWLP_USERDATA, (nint)(((long)corner << 32) | fill));
            ShowWindow(window, SW.SW_SHOWNOACTIVATE);
            UpdateWindow(window);
            _handle = window;
        }
        catch (Exception ex)
        {
            _failure = ex;
        }
        finally
        {
            _created.Set();
        }

        if (window == HWND.NULL)
        {
            return;
        }

        MSG message;
        while (GetMessageW(&message, HWND.NULL, 0, 0) > 0)
        {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }

        DestroyWindow(window);
    }
}
