using System.Runtime.InteropServices;
using Capture.Audio;
using Capture.Interop;
using Capture.Video;

namespace Capture;

internal static class Program
{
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
        }
    }

    private static int Launch(string[] args)
    {
        // Must happen before anything asks Windows for monitor sizes.
        NativeMethods.EnableDpiAwareness();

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

        Log.Verbose = options.Verbose;
        if (options.ConfigFile is not null && !options.ListDevices)
        {
            Log.Info($"Configuration: {options.ConfigFile}");
        }

        try
        {
            Mf.Startup();
        }
        catch (Exception ex)
        {
            Log.Error($"Media Foundation is not available: {ex.Message}");
            return 1;
        }

        try
        {
            if (options.ListDevices)
            {
                ListDevices();
                return 0;
            }

            // Looked up before anything starts, so that naming a screen, camera or audio device that
            // is not there is reported like any other mistake in the options.
            IReadOnlyList<DisplayInfo> screens;
            string[] audioSelection;
            CameraDevice? camera;
            try
            {
                screens = DisplayInfo.Select(options.Screens);
                audioSelection = options.Audio
                    ? AudioSelection.FromOptions(options.AudioSource, options.AudioDeviceSelectors.Select(AudioDevices.Find))
                    : [];
                camera = options.CameraSelector is { } selector ? CameraDevices.Find(selector) : null;
            }
            catch (ArgumentException ex)
            {
                Log.Flush(TimeSpan.FromSeconds(1)); // so that this comes after what was logged
                Console.Error.WriteLine($"capture: {ex.Message}");
                Console.Error.WriteLine("Run 'capture --list-devices' to see the screens, cameras and audio devices.");
                return 2;
            }

            return Run(options, screens, audioSelection, camera);
        }
        catch (Exception ex)
        {
            Log.Error(ex.Message);
            Log.Debug(ex.ToString());
            return 1;
        }
        finally
        {
            Mf.Shutdown();
        }
    }

    private static int Run(Options options, IReadOnlyList<DisplayInfo> screens, string[] audioSelection, CameraDevice? camera)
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

        // Signing out and shutting down are not reported to the handler above (see SessionEndWatcher).
        using var sessionEnd = new SessionEndWatcher(
            patience =>
            {
                stopRequested.Set();
                return finished.Wait(patience);
            },
            TimeSpan.FromSeconds(30));

        try
        {
            using var session = new CaptureSession(options, screens, audioSelection, camera);
            session.Faulted += _ => stopRequested.Set();
            session.Start();

            Log.Info(options.DurationSeconds is { } duration
                ? $"Running for {duration:0.#} s. Press Ctrl+C to stop early."
                : "Running. Press Ctrl+C to stop.");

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

    private static void ListDevices()
    {
        Console.WriteLine("Screens (--screens):");
        foreach (DisplayInfo display in DisplayInfo.Enumerate())
        {
            string primary = display.IsPrimary ? "  [primary]" : string.Empty;
            Console.WriteLine($"  {display.Number}: {display.DeviceName}  {display.Width}x{display.Height} at ({display.Left},{display.Top}){primary}");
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
