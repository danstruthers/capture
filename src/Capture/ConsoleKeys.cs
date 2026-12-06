using Capture.Output;

namespace Capture;

/// <summary>
/// Keys typed in the capture client's console window control it, so that a run without viewers
/// (--no-server) can still be paused or split: R starts or stops recording, P pauses or resumes
/// it, N starts a new recording (new files), Q quits as Ctrl+C does.
/// </summary>
internal static class ConsoleKeys
{
    /// <summary>The keys, for the line the log shows when the capture starts.</summary>
    public const string Help = "R records or stops, P pauses or resumes, N starts new files, Q quits";

    /// <summary>Listens for keys on a thread of its own. False when there is no keyboard to listen to (input is redirected).</summary>
    public static bool Start(CaptureSession session, Action quit)
    {
        if (Console.IsInputRedirected)
        {
            return false;
        }

        new Thread(() => Listen(session, quit)) { IsBackground = true, Name = "console-keys" }.Start();
        return true;
    }

    private static void Listen(CaptureSession session, Action quit)
    {
        while (true)
        {
            ConsoleKeyInfo key;
            try
            {
                key = Console.ReadKey(intercept: true);
            }
            catch (InvalidOperationException)
            {
                return; // no console after all (started without one)
            }

            try
            {
                if (char.ToUpperInvariant(key.KeyChar) == 'Q')
                {
                    Log.Info("Q pressed: stopping.");
                    quit();
                    return;
                }

                Handle(char.ToUpperInvariant(key.KeyChar), session);
            }
            catch (RefusedException ex)
            {
                Log.Warn(ex.Message);
            }
            catch (Exception ex)
            {
                Log.Error($"That key's command failed: {ex.Message}", ex);
            }
        }
    }

    private static void Handle(char key, CaptureSession session)
    {
        RecordingState state = session.RecordingState;
        switch (key)
        {
            case 'R':
                Run(session, "R", state == RecordingState.Stopped ? CommandAction.Start : CommandAction.Stop);
                break;
            case 'P':
                Run(session, "P", state == RecordingState.Paused ? CommandAction.Resume : CommandAction.Pause);
                break;
            case 'N':
                if (state != RecordingState.Stopped)
                {
                    Run(session, "N", CommandAction.Stop);
                }

                Run(session, "N", CommandAction.Start);
                break;
        }
    }

    private static void Run(CaptureSession session, string key, CommandAction action)
    {
        var command = new CommandRequest(CommandTarget.Recording, action);
        Log.Info($"{key} pressed: {command}.");
        using RequestContext.Scope asking = RequestContext.Asking($"the {key} key in the console");
        session.Execute(command);
    }
}
