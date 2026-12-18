using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Capture.Audio;
using Capture.Interop;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Video;

namespace Capture;

/// <summary>
/// The command line: reads the options, then prints help or the version, makes a token, sets up the
/// logon task, sends a request to a running capture client, decrypts recordings, lists the devices,
/// or runs a capture session until it is stopped.
/// A capture exits with 0 when all went well; 1 when it failed, or a recording stopped by itself;
/// 2 for options, devices, a log file, a certificate, a people file or --copy-to credentials that cannot be used; and 3
/// when the server cannot listen on its port. A request to a running client, the logon task and --decrypt
/// (<see cref="DecryptCommand"/>) have their own.
/// </summary>
internal static class Program
{
    /// <summary>The port is taken, or listening on it is not allowed.</summary>
    private const int PortUnavailable = 3;

    private static int Main(string[] args)
    {
        try
        {
            return Launch(args);
        }
        finally
        {
            // The log is written in the background; let it catch up before the process ends.
            Log.Flush(TimeSpan.FromSeconds(2));
            Log.CloseFile();
        }
    }

    private static int Launch(string[] args)
    {
        // Must happen before anything asks Windows for monitor sizes.
        Win32.EnableDpiAwareness();

        Options options;
        try
        {
            options = Options.Load(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"capture: {ex.Message}");
            Console.Error.WriteLine("Run 'capture --help' for the list of options.");
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        if (options.ShowVersion)
        {
            Console.WriteLine($"capture {AppVersion.Text}");
            return 0;
        }

        // capture --new-token: prints a token for a person in the people file, and ends.
        if (options.NewTokenRequest)
        {
            return NewTokenCommand.Run(Console.Out);
        }

        // capture --install-logon-task [options] and --uninstall-logon-task: sets up Task Scheduler, and ends.
        if (options.InstallLogonTask)
        {
            return LogonTask.Install(args, LogonTaskTarget.Current(), LogonTask.RunSchtasks, Console.Out, Console.Error);
        }

        if (options.UninstallLogonTask)
        {
            return LogonTask.Uninstall(LogonTaskTarget.Current(), LogonTask.RunSchtasks, Console.Out, Console.Error);
        }

        if (options.Stop)
        {
            return StopSignal.Send(options.Port, TimeSpan.FromSeconds(60));
        }

        // capture --pause <reason> and --resume: asks the capture client on this port, and ends.
        if (options.PauseRequest is { } reason)
        {
            return ControlPipe.Send(options.Port, ControlPipe.RecordingCommand(CommandAction.Pause, reason));
        }

        if (options.ResumeRequest)
        {
            return ControlPipe.Send(options.Port, ControlPipe.RecordingCommand(CommandAction.Resume));
        }

        if (options.MarkRequest is { } label)
        {
            return ControlPipe.Send(options.Port, ControlPipe.RecordingCommand(CommandAction.Mark, label: label));
        }

        // capture --decrypt <file>...: decrypts recordings made with --encrypt-to, and ends.
        if (options.DecryptFiles.Count > 0)
        {
            return DecryptCommand.Run(options, Console.Out, Console.Error);
        }

        Log.Verbose = options.Verbose;
        if (options.LogFile is { } logFile && !options.ListDevices)
        {
            try
            {
                Log.OpenFile(logFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"capture: the log file {logFile} cannot be written: {ex.Message}");
                return 2;
            }
        }

        if (!options.ListDevices)
        {
            Log.Info($"capture {AppVersion.Text}, process {Environment.ProcessId}");
        }

        if (options.ConfigFile is not null && !options.ListDevices)
        {
            Log.Info($"Configuration: {options.ConfigFile}{(options.ConfigFromCurrentFolder ? " (found in the current folder)" : string.Empty)}");
        }

        // The certificate the recordings are encrypted to (--encrypt-to) and the server's (--cert,
        // --cert-thumbprint), opened before anything starts: one that cannot be used is a mistake
        // in the options.
        // So is the people file (--people), read here too; once running, it is read again whenever it changes.
        EncryptionRecipient? encryptTo = null;
        X509Certificate2? certificate = null;
        // And the store --copy-to sends the recordings to, with the credentials the environment gives.
        IRecordingStore? copyTo = null;
        PeopleFile? people = null;
        if (!options.ListDevices)
        {
            try
            {
                encryptTo = EncryptionRecipient.Load(options);
                certificate = options.Server ? ServerCertificate.Load(options) : null;
                people = options.Server && options.People is { } peopleFile ? PeopleFile.Load(peopleFile) : null;
                if (options.SipAuthorityFile is { } authorityFile)
                {
                    SipServerTrust.LoadAuthorities(authorityFile); // only to say now if it cannot be used
                }

                if (options.Server && options.VideoMode == VideoMode.Vp8 && Vp8Support.Problem is { } vp8Problem)
                {
                    throw new ArgumentException($"--video-mode vp8: VP8 cannot be encoded on this PC: {vp8Problem}.");
                }

                copyTo = RecordingStores.Create(options);
            }
            catch (ArgumentException ex)
            {
                encryptTo?.Dispose();
                certificate?.Dispose();
                people?.Dispose();
                Log.Flush(TimeSpan.FromSeconds(1)); // so that this comes after what was logged
                Console.Error.WriteLine($"capture: {ex.Message}");
                return 2;
            }
        }

        using (encryptTo)
        using (certificate)
        using (people)
        {
            people?.Watch();
            return StartCapture(options, certificate, encryptTo, people, copyTo);
        }
    }

    /// <summary>Starts Media Foundation, then lists the devices or runs the capture.</summary>
    /// <param name="copyTo">Where --copy-to sends the recordings, or null; the capture session takes it over, and it is disposed of here if none is started.</param>
    private static int StartCapture(Options options, X509Certificate2? certificate, EncryptionRecipient? encryptTo, PeopleFile? people, IRecordingStore? copyTo)
    {
        try
        {
            Mf.Startup();
        }
        catch (Exception ex)
        {
            Log.Error($"Media Foundation is not available: {ex.Message}");
            copyTo?.Dispose();
            return 1;
        }

        try
        {
            if (options.ListDevices)
            {
                ListDevices(options);
                return 0;
            }

            // Looked up before anything starts, so that naming a screen, camera or audio device that
            // is not there is reported like any other mistake in the options.
            IReadOnlyList<DisplayInfo> screens;
            string[] audioSelection;
            CameraDevice[] cameras;
            try
            {
                screens = DisplayInfo.Select(options.Screens);
                AudioDeviceInfo[] named = options.Audio ? [.. options.AudioDeviceSelectors.Select(AudioDevices.Find)] : [];
                foreach (AudioDeviceInfo device in named.Where(device => !device.IsConnected))
                {
                    Log.Warn($"{device.Name} is not connected; it is recorded once it is.");
                }

                audioSelection = options.Audio ? AudioSelection.FromOptions(options.AudioSource, named) : [];
                cameras = CameraDevices.FindAll(options.CameraSelectors);
            }
            catch (ArgumentException ex)
            {
                copyTo?.Dispose();
                Log.Flush(TimeSpan.FromSeconds(1)); // so that this comes after what was logged
                Console.Error.WriteLine($"capture: {ex.Message}");
                Console.Error.WriteLine("Run 'capture --list-devices' to see the screens, cameras and audio devices.");
                return 2;
            }

            return Run(options, certificate, encryptTo, people, screens, audioSelection, cameras, copyTo);
        }
        catch (ListenFailedException ex)
        {
            Log.Error(ex.Message, ex);
            return PortUnavailable;
        }
        catch (Exception ex)
        {
            Log.Error(ex.Message, ex);
            return 1;
        }
        finally
        {
            Mf.Shutdown();
        }
    }

    private static int Run(Options options, X509Certificate2? certificate, EncryptionRecipient? encryptTo, PeopleFile? people, IReadOnlyList<DisplayInfo> screens, string[] audioSelection, IReadOnlyList<CameraDevice> cameras, IRecordingStore? copyTo)
    {
        using var stopRequested = new ManualResetEventSlim(false);
        using var finished = new ManualResetEventSlim(false);

        Console.CancelKeyPress += (_, e) =>
        {
            // First Ctrl+C stops cleanly so the MP4 gets finalized; a second one ends the process.
            if (!stopRequested.IsSet)
            {
                e.Cancel = true;
                stopRequested.Set();
            }
        };

        // Closing the console window: Windows ends the process as soon as the handler returns, so
        // hold it until the recording has been finalized. (Windows allows five seconds.)
        void OnTerminate(PosixSignalContext context)
        {
            context.Cancel = true;
            stopRequested.Set();
            finished.Wait(TimeSpan.FromSeconds(4));
            Log.Flush(TimeSpan.FromMilliseconds(500));
        }

        using PosixSignalRegistration closeRegistration = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate);
        using PosixSignalRegistration terminateRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);

        // capture --stop, from another console or a script.
        using IDisposable stopSignal = StopSignal.Listen(options.Port, stopRequested.Set);

        // Signing out and shutting down are not reported to the handler above (see SessionEndWatcher).
        using var sessionEnd = new SessionEndWatcher(
            patience =>
            {
                stopRequested.Set();
                return finished.Wait(patience);
            },
            TimeSpan.FromSeconds(30));

        ProcessPriorities.Apply(options.Priority);

        try
        {
            using var session = new CaptureSession(options, screens, audioSelection, cameras, certificate: certificate, encryptTo: encryptTo, people: people, copyTo: copyTo);
            session.Faulted += _ => stopRequested.Set();
            session.Start();

            // capture --pause and --resume from another console or a script, and --pause-key from any program.
            using IDisposable controlPipe = ControlPipe.Listen(options.Port, session);
            using PauseHotkey? pauseKey = options.PauseKey is { } key ? PauseHotkey.Start(key, session) : null;

            // The notification-area icon: the state for the person at this PC, and a menu; its Quit stops as Ctrl+C does.
            using TrayIcon? tray = options.Tray ? TrayIcon.Start(session, stopRequested.Set) : null;

            string keys = ConsoleKeys.Start(session, stopRequested.Set) ? $" Keys: {ConsoleKeys.Help}." : string.Empty;
            Log.Info(options.DurationSeconds is { } duration
                ? $"Running for {duration:0.#} s. Press Ctrl+C (or run capture --stop) to stop early.{keys}"
                : $"Running. Press Ctrl+C (or run capture --stop) to stop.{keys}");

            if (options.DurationSeconds is { } seconds)
            {
                stopRequested.Wait(TimeSpan.FromSeconds(seconds));
            }
            else
            {
                stopRequested.Wait();
            }

            Log.Info("Stopping...");
            session.Dispose();
            Log.Info("Stopped.");
            // A recording that stopped by itself, and was not started again, is a failed run too.
            return session.Failure is null && session.RecordingProblem is null ? 0 : 1;
        }
        finally
        {
            finished.Set();
        }
    }

    private static void ListDevices(Options options)
    {
        Console.WriteLine("Screens (--screens):");
        foreach (DisplayInfo display in DisplayInfo.Enumerate())
        {
            string primary = display.IsPrimary ? "  [primary]" : string.Empty;
            string monitor = display.Monitor is { } name ? $"  {name}" : string.Empty;
            Console.WriteLine($"  {display.Number}: {display.DeviceName}{monitor}  {display.Width}x{display.Height} at ({display.Left},{display.Top}){primary}");
        }

        Console.WriteLine();
        Console.WriteLine("Cameras (--camera):");
        IReadOnlyList<CameraDevice> cameras = CameraDevices.Enumerate();
        if (cameras.Count == 0)
        {
            Console.WriteLine("  (none)");
        }

        foreach (CameraDevice camera in cameras)
        {
            Console.WriteLine($"  {camera.Number}: {camera.Name}");
            IReadOnlyList<CameraMode> modes;
            try
            {
                modes = CameraCapturer.ReadModes(camera);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"     (its modes cannot be read: {ex.Message})");
                continue;
            }

            foreach (string line in CameraDevices.DescribeModes(modes))
            {
                Console.WriteLine($"     {line}");
            }

            if (CameraDevices.ChooseMode(modes, options.CameraFps, VideoSize.MaxEncodeWidth, options.CameraMaxHeight) is { } chosen)
            {
                Console.WriteLine($"     Used at --camera-fps {options.CameraFps} and --camera-max-height {options.CameraMaxHeight}: {chosen}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Audio devices (--audio-device):");
        IReadOnlyList<AudioDeviceInfo> audioDevices = AudioDevices.Enumerate();
        foreach ((AudioDeviceKind kind, string heading) in new[] { (AudioDeviceKind.Input, "Recording"), (AudioDeviceKind.Output, "Playback, recorded as what they play") })
        {
            Console.WriteLine($"  {heading}:");
            AudioDeviceInfo[] devices = [.. audioDevices.Where(device => device.Kind == kind)];
            if (devices.Length == 0)
            {
                Console.WriteLine("    (none)");
            }

            foreach (AudioDeviceInfo device in devices)
            {
                Console.WriteLine($"    {device.Number}: {device.Name}{(device.IsDefault ? "  [default]" : string.Empty)}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("H.264 encoders (--encoder):");
        IReadOnlyList<string> hardware = H264Encoders.ListHardware();
        foreach (string name in hardware)
        {
            Console.WriteLine($"  hardware: {name}");
        }

        if (hardware.Count == 0)
        {
            Console.WriteLine("  hardware: (none found)");
        }

        Console.WriteLine($"  software: {H264Encoders.SoftwareEncoderName}");
    }
}
