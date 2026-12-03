using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>The hidden window is sent the messages Windows sends when the user signs out.</summary>
public sealed class SessionEndWatcherTests
{
    private static readonly LPARAM Logoff = unchecked((nint)ENDSESSION_LOGOFF);

    [Fact]
    public void Signing_out_stops_the_capture_and_waits_for_it()
    {
        int stops = 0;
        TimeSpan? waited = null;
        using var watcher = new SessionEndWatcher(
            patience =>
            {
                stops++;
                waited = patience;
                return true;
            },
            TimeSpan.FromSeconds(30));
        Assert.NotEqual(HWND.NULL, watcher.Window);

        // Asked first: the answer is yes, and nothing stops yet, since the sign-out may still be cancelled.
        Assert.Equal(1, (nint)SendMessageW(watcher.Window, WM.WM_QUERYENDSESSION, 0, Logoff));
        Assert.Equal(0, stops);

        SendMessageW(watcher.Window, WM.WM_ENDSESSION, 1, Logoff);
        Assert.Equal(1, stops);
        Assert.Equal(TimeSpan.FromSeconds(30), waited);
    }

    [Fact]
    public void A_cancelled_sign_out_leaves_the_capture_running()
    {
        int stops = 0;
        using var watcher = new SessionEndWatcher(_ => ++stops > 0, TimeSpan.FromSeconds(30));

        SendMessageW(watcher.Window, WM.WM_QUERYENDSESSION, 0, Logoff);
        SendMessageW(watcher.Window, WM.WM_ENDSESSION, 0, Logoff);

        Assert.Equal(0, stops);
    }
}
