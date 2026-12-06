using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture;

/// <summary>
/// Hears about the user signing out and Windows shutting down or restarting, and stops the capture
/// cleanly before the process is ended, so that the recording is finalized.
/// <para>
/// A console program is normally told through its console control handler, but Windows does not
/// send these two events to one that has loaded user32.dll, as this one has (screen capture and
/// DPI awareness need it). It sends top-level windows WM_QUERYENDSESSION and WM_ENDSESSION instead,
/// so this keeps a hidden window, with a thread of its own to receive them.
/// </para>
/// </summary>
internal sealed unsafe class SessionEndWatcher : IDisposable
{
    private const string BlockReason = "Finishing the recording";

    // Each instance has a window class of its own, so that tests can make several.
    private static int s_instances;

    private readonly Func<TimeSpan, bool> _stopAndWait;
    private readonly TimeSpan _patience;
    private readonly string _className = $"Capture.SessionEnd.{Environment.ProcessId}.{Interlocked.Increment(ref s_instances)}";
    private readonly WindowProcedureHandler _windowProcedure; // kept referenced: the window calls it
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);

    /// <param name="stopAndWait">
    /// Asks the capture to stop and waits, at most the given time, until it has; returns whether it
    /// did. Called on the window's thread while Windows holds the session open.
    /// </param>
    /// <param name="patience">How long the session is held open for that.</param>
    public SessionEndWatcher(Func<TimeSpan, bool> stopAndWait, TimeSpan patience)
    {
        _stopAndWait = stopAndWait;
        _patience = patience;
        _windowProcedure = WindowProcedure;
        _thread = new Thread(Run) { IsBackground = true, Name = "session-end" };
        _thread.Start();
        _ready.Wait();
    }

    private delegate LRESULT WindowProcedureHandler(HWND window, uint message, WPARAM wParam, LPARAM lParam);

    /// <summary>The hidden window, or null if it could not be created (then nothing is heard).</summary>
    internal HWND Window { get; private set; }

    /// <summary>Closes the hidden window and ends its thread, waiting for up to 2 s.</summary>
    public void Dispose()
    {
        if (Window != HWND.NULL)
        {
            PostMessageW(Window, WM.WM_CLOSE, 0, 0);
            Threads.Stop(_thread, TimeSpan.FromSeconds(2), "carrying on without it");
        }

        _ready.Dispose();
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
                    Log.Warn($"Signing out or shutting down will not finalize the recording: no window class ({LastError()}).");
                    return;
                }

                // Top level, never shown. (A message-only window would not hear about the session ending.)
                fixed (char* title = "capture")
                {
                    Window = CreateWindowExW(0, className, title, 0, 0, 0, 0, 0, HWND.NULL, HMENU.NULL, instance, null);
                }

                if (Window == HWND.NULL)
                {
                    Log.Warn($"Signing out or shutting down will not finalize the recording: no window ({LastError()}).");
                    UnregisterClassW(className, instance);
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
                DispatchMessageW(&message);
            }

            UnregisterClassW(className, instance);
        }
    }

    /// <summary>Why the last Win32 call failed; TerraFX's declarations leave the error code where Windows put it.</summary>
    private static string LastError() => Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());

    private LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case WM.WM_QUERYENDSESSION:
                // Let the session end, but say why it will take a moment, should Windows show the
                // list of programs it is waiting for.
                fixed (char* reason = BlockReason)
                {
                    ShutdownBlockReasonCreate(window, reason);
                }

                return 1;

            case WM.WM_ENDSESSION:
                if (wParam != 0)
                {
                    // The session is ending: once this returns, the process can be ended at any moment.
                    string what = ((nuint)(nint)lParam & ENDSESSION_LOGOFF) != 0 ? "The user is signing out" : "Windows is shutting down";
                    Log.Info($"{what}; stopping.");
                    if (!StopAndWait())
                    {
                        Log.Warn("The capture did not stop in time; the recording may not be playable.");
                    }

                    Log.Flush(TimeSpan.FromSeconds(1));
                }

                ShutdownBlockReasonDestroy(window);
                return 0;

            case WM.WM_CLOSE:
                DestroyWindow(window);
                return 0;

            case WM.WM_DESTROY:
                PostQuitMessage(0);
                return 0;

            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    private bool StopAndWait()
    {
        try
        {
            return _stopAndWait(_patience);
        }
        catch (ObjectDisposedException)
        {
            return true; // the capture had already finished and cleaned up
        }
    }
}
