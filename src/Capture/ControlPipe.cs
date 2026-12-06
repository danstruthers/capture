using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Capture.Output;

namespace Capture;

/// <summary>
/// Control requests from this PC's command line: <c>capture --pause pci</c> and
/// <c>capture --resume</c> reach the capture client on the same port, in the same Windows session,
/// through a named pipe that only the same Windows user can open. A request is one line of the
/// same JSON as over the WebSocket (<see cref="ControlRequests"/>); the answer is one line,
/// <see cref="Done"/> or the error message. It works without the server (--no-server), and with
/// --no-remote-control too, which is about viewers: whoever can use the pipe could end the process.
/// </summary>
internal static class ControlPipe
{
    /// <summary>The answer to a request that was carried out.</summary>
    public const string Done = "ok";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>The pipe's name: one per Windows session and port, like the console a capture runs in.</summary>
    public static string NameFor(int port) => $"capture-control-{Process.GetCurrentProcess().SessionId}-{port}";

    /// <summary>
    /// Carries out the requests sent to this port's pipe, on a thread of its own, until disposed.
    /// The pipe is there when this returns, so a client can connect even before that thread starts.
    /// </summary>
    public static IDisposable Listen(int port, IRemoteControl control)
    {
        string name = NameFor(port);
        NamedPipeServerStream? first;
        try
        {
            first = Open(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            first = null; // another capture client on this port has it: the loop keeps trying
        }

        var stop = new CancellationTokenSource();
        Task loop = Task.Run(() => ServeAsync(name, first, control, stop.Token));
        return new Listening(stop, loop);
    }

    /// <summary>
    /// Sends one request to the capture client on this port and prints its answer. Returns the exit
    /// code: 0 when it was done, 1 when it was refused or no capture client is listening.
    /// </summary>
    public static int Send(int port, string request)
    {
        using var pipe = new NamedPipeClientStream(".", NameFor(port), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(Patience);
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"capture: no capture client is running on port {port} in this Windows session.");
            return 1;
        }

        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        writer.WriteLine(request);
        string answer = reader.ReadLine() ?? "The capture client closed the connection without answering.";
        if (answer == Done)
        {
            Console.WriteLine("Done.");
            return 0;
        }

        Console.Error.WriteLine($"capture: {answer}");
        return 1;
    }

    /// <summary>A command to the recording, as the pipe takes it: <c>{"type":"command","target":"recording","action":"pause","reason":"pci"}</c>.</summary>
    public static string RecordingCommand(CommandAction action, PauseReason? reason = null, string? label = null) =>
        JsonSerializer.Serialize(new { type = "command", target = "recording", action = Name(action), reason = reason is { } r ? Name(r) : null, label });

    /// <summary>The answer to one line: <see cref="Done"/>, or why not.</summary>
    internal static string Answer(string? line, IRemoteControl control)
    {
        return ControlRequests.Handle(line ?? string.Empty, control, "this PC's command line", out _) is { } error ? error.Message : Done;
    }

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static NamedPipeServerStream Open(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Answers one client at a time, starting with <paramref name="first"/> (the pipe Listen opened) if it has one.</summary>
    private static async Task ServeAsync(string name, NamedPipeServerStream? first, IRemoteControl control, CancellationToken stop)
    {
        using NamedPipeServerStream? unused = first; // closed here if stopped before it is used

        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using NamedPipeServerStream pipe = first ?? Open(name);
                first = null;
                await pipe.WaitForConnectionAsync(stop);

                // A client that connects and says nothing is let go, so that the next one gets its turn.
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
                patience.CancelAfter(Patience);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
                string? line = await reader.ReadLineAsync(patience.Token);
                await writer.WriteLineAsync(Answer(line, control).ReplaceLineEndings(" "));
                await writer.FlushAsync(patience.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Another capture client on this port has the pipe (with --no-server two can run), or a client went away mid-request.
                Log.Debug($"The control pipe {name}: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), stop).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    private sealed class Listening(CancellationTokenSource stop, Task loop) : IDisposable
    {
        /// <summary>Stops listening, waiting up to 2 s for the listening loop to end (with any request it is carrying out).</summary>
        public void Dispose()
        {
            stop.Cancel();
            loop.Wait(TimeSpan.FromSeconds(2));
            stop.Dispose();
        }
    }
}
