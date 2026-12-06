using Capture.Output;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MOD;
using static TerraFX.Interop.Windows.VK;
using static TerraFX.Interop.Windows.Windows;
using static TerraFX.Interop.Windows.WM;

namespace Capture;

/// <summary>
/// A key combination ("Ctrl+Alt+P") that pauses and resumes the recording from any program
/// (--pause-key), and the reason a pause it makes gives ("Ctrl+Alt+P/pci"; manual unless said).
/// </summary>
/// <param name="Modifiers">MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN, as RegisterHotKey takes them.</param>
/// <param name="Key">The virtual-key code.</param>
/// <param name="Text">As it was written, for people.</param>
internal readonly record struct PauseKey(uint Modifiers, uint Key, string Text, PauseReason Reason)
{
    /// <summary>
    /// Ctrl, Alt, Shift and Win (any of them, joined with +) and a key: a letter, a digit, F1 to
    /// F24, Pause or ScrollLock; then optionally /reason. Throws <see cref="FormatException"/>.
    /// A letter or digit needs Ctrl, Alt or Win with it, or it could not be typed any more.
    /// </summary>
    public static PauseKey Parse(string text)
    {
        string[] parts = text.Split('/', 2, StringSplitOptions.TrimEntries);
        PauseReason reason = parts.Length < 2 ? PauseReason.Manual
            : EnumNames.Parse<PauseReason>(parts[1]) ?? throw new FormatException($"the reason has to be {EnumNames.List<PauseReason>()}");

        string[] names = parts[0].Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        foreach (string modifier in names[..^1])
        {
            modifiers |= modifier.ToLowerInvariant() switch
            {
                "ctrl" or "control" => (uint)MOD_CONTROL,
                "alt" => (uint)MOD_ALT,
                "shift" => (uint)MOD_SHIFT,
                "win" or "windows" => (uint)MOD_WIN,
                _ => throw new FormatException($"'{modifier}' is not Ctrl, Alt, Shift or Win"),
            };
        }

        string name = names[^1].ToUpperInvariant();
        (uint Key, bool Typed) found = name switch
        {
            { Length: 1 } when char.IsAsciiLetterUpper(name[0]) || char.IsAsciiDigit(name[0]) => ((uint)name[0], true),
            "PAUSE" => ((uint)VK_PAUSE, false),
            "SCROLLLOCK" => ((uint)VK_SCROLL, false),
            _ when name.StartsWith('F') && int.TryParse(name[1..], out int number) && number is >= 1 and <= 24 => ((uint)(VK_F1 + number - 1), false),
            _ => throw new FormatException($"'{names[^1]}' is not a letter, a digit, F1-F24, Pause or ScrollLock"),
        };

        if (found.Typed && (modifiers & (uint)(MOD_CONTROL | MOD_ALT | MOD_WIN)) == 0)
        {
            throw new FormatException("a letter or digit needs Ctrl, Alt or Win with it");
        }

        return new PauseKey(modifiers, found.Key, parts[0], reason);
    }

    public override string ToString() => Reason == PauseReason.Manual ? Text : $"{Text}/{Reason.ToString().ToLowerInvariant()}";
}

/// <summary>
/// Listens for a <see cref="PauseKey"/> anywhere in the Windows session: pressed while recording,
/// it pauses the recording for its reason; pressed while paused, it resumes it. Windows tells only
/// the thread that registered a hot key, through its message queue, so a thread of its own does.
/// </summary>
internal sealed class PauseHotkey : IDisposable
{
    private const int Id = 1;

    private readonly Thread _thread;
    private uint _threadId;

    private PauseHotkey(Thread thread) => _thread = thread;

    /// <summary>Starts listening for <paramref name="key"/>; null, saying why, when Windows will not have it (another program has it).</summary>
    public static PauseHotkey? Start(PauseKey key, CaptureSession session)
    {
        var registered = new TaskCompletionSource<bool>();
        PauseHotkey? hotkey = null;
        var thread = new Thread(() => hotkey!.Listen(key, session, registered)) { IsBackground = true, Name = "pause-key" };
        hotkey = new PauseHotkey(thread);
        thread.Start();
        if (registered.Task.Result)
        {
            Log.Info($"{key.Text} pauses and resumes the recording{(key.Reason == PauseReason.Manual ? string.Empty : $" (pausing for {key.Reason.Label()})")}, from any program.");
            return hotkey;
        }

        Log.Warn($"--pause-key {key}: Windows would not let this program have {key.Text} (another program may have it); choose another.");
        return null;
    }

    /// <summary>Unregisters the key and ends its thread, waiting for up to 2 s.</summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _threadId) is var id and not 0)
        {
            PostThreadMessageW(id, WM_QUIT, 0, 0);
        }

        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private unsafe void Listen(PauseKey key, CaptureSession session, TaskCompletionSource<bool> registered)
    {
        Volatile.Write(ref _threadId, GetCurrentThreadId());
        if (!RegisterHotKey(HWND.NULL, Id, key.Modifiers | MOD_NOREPEAT, key.Key))
        {
            registered.SetResult(false);
            return;
        }

        registered.SetResult(true);
        try
        {
            MSG message;
            while (GetMessageW(&message, HWND.NULL, 0, 0) > 0)
            {
                if (message.message == WM_HOTKEY && (int)message.wParam == Id)
                {
                    Toggle(key, session);
                }
            }
        }
        finally
        {
            UnregisterHotKey(HWND.NULL, Id);
        }
    }

    private static void Toggle(PauseKey key, CaptureSession session)
    {
        bool paused = session.RecordingState == RecordingState.Paused;
        var command = new CommandRequest(CommandTarget.Recording, paused ? CommandAction.Resume : CommandAction.Pause, paused ? null : key.Reason);
        Log.Info($"{key.Text} pressed: {command}.");
        try
        {
            using RequestContext.Scope asking = RequestContext.Asking($"the {key.Text} key");
            session.Execute(command);
        }
        catch (RefusedException ex)
        {
            Log.Warn(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error($"{key.Text}'s command failed: {ex.Message}", ex);
        }
    }
}
