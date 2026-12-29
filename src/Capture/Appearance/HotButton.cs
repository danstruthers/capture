using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Appearance;

/// <summary>
/// Which button the mouse points at, among the windows of a thread: a button that owns its look is not
/// told by Windows, so the thread's message loop asks this of each message (<see cref="See"/>), and
/// the button is drawn again as the mouse comes to it and leaves it.
/// </summary>
internal sealed unsafe class HotButton
{
    private HWND _button;

    /// <summary>Whether this is the button pointed at.</summary>
    public bool Is(HWND button) => button != HWND.NULL && button == _button;

    /// <summary>Follows the mouse, by a message about to be dispatched.</summary>
    public void See(in MSG message)
    {
        switch (message.message)
        {
            case WM.WM_MOUSEMOVE when message.hwnd != _button:
                Change(OwnsItsLook(message.hwnd) ? message.hwnd : HWND.NULL);
                if (_button != HWND.NULL)
                {
                    var track = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME.TME_LEAVE, hwndTrack = _button };
                    TrackMouseEvent(&track);
                }

                break;

            case WM.WM_MOUSELEAVE when message.hwnd == _button:
                Change(HWND.NULL);
                break;
        }
    }

    private static bool OwnsItsLook(HWND window) =>
        (GetWindowLongW(window, GWL.GWL_STYLE) & WS.WS_CHILD) != 0
        && (GetWindowLongW(window, GWL.GWL_STYLE) & BS.BS_TYPEMASK) == BS.BS_OWNERDRAW
        && ((uint)(nint)SendMessageW(window, WM.WM_GETDLGCODE, 0, 0) & DLGC.DLGC_BUTTON) != 0;

    private void Change(HWND button)
    {
        HWND before = _button;
        _button = button;
        foreach (HWND changed in new[] { before, button })
        {
            if (changed != HWND.NULL)
            {
                InvalidateRect(changed, null, FALSE);
            }
        }
    }
}
