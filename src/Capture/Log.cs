using System.Diagnostics;

namespace Capture;

/// <summary>
/// The log: the console, and a file as well with --log-file (<see cref="OpenFile"/>). Callers
/// never wait for either: a line is queued, and one background thread writes the queue out. That
/// matters because writing to a console can block for as long as someone holds a selection in
/// its window (QuickEdit mode), and lines are logged from the capture, recorder and viewer
/// threads. If the queue fills up meanwhile, further lines are dropped and a line saying how many
/// takes their place.
/// </summary>
internal static class Log
{
    private const int Capacity = 1000;

    private static readonly object Gate = new();
    private static readonly Queue<Entry> Pending = new();

    /// <summary>Whether standard output goes to a file or a pipe rather than a console window: its lines then carry the date.</summary>
    private static readonly bool ConsoleIsFile = Console.IsOutputRedirected;

    private static Thread? s_writer;
    private static StreamWriter? s_file;
    private static long s_queued;
    private static long s_written;
    private static int s_dropped;

    /// <summary>Whether <see cref="Log.Debug"/> lines are logged, and the full details of errors shown on the console as well (--verbose). Set once at startup.</summary>
    public static bool Verbose { get; set; }

    /// <summary>Where lines go: the console, unless a test looks at them instead. Called on the writer thread only.</summary>
    internal static Action<string, ConsoleColor?> Output { get; set; } = WriteToConsole;

    /// <summary>Logs a line about what the program does, for people. Any thread; it does not wait for the line to be written.</summary>
    public static void Info(string message) => Write("info", message, null);

    /// <param name="exception">What went wrong, in full: written to the log file, and to the console with --verbose.</param>
    public static void Warn(string message, Exception? exception = null) => Write("warn", message, ConsoleColor.Yellow, exception);

    /// <param name="exception">What went wrong, in full: written to the log file, and to the console with --verbose.</param>
    public static void Error(string message, Exception? exception = null) => Write("fail", message, ConsoleColor.Red, exception);

    /// <summary>Logs a detail, only with <see cref="Verbose"/>; otherwise does nothing. Any thread; it does not wait for the line to be written.</summary>
    public static void Debug(string message)
    {
        if (Verbose)
        {
            Write("dbg ", message, ConsoleColor.DarkGray);
        }
    }

    /// <summary>
    /// Waits until every line logged so far has been written, or until <paramref name="timeout"/>
    /// has passed. Returns whether everything was written.
    /// </summary>
    public static bool Flush(TimeSpan timeout)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (Gate)
        {
            EnqueueDroppedNoticeLocked(DateTime.Now);
            long target = s_queued;
            while (s_written < target)
            {
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining <= 0)
                {
                    return false;
                }

                Monitor.Wait(Gate, TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
            }

            return true;
        }
    }

    /// <summary>
    /// A message as it is written: control characters (which a viewer's text can carry) become
    /// '?', the lines after the first are indented so that none of them passes for a log line of
    /// its own, and a very long message is cut short.
    /// </summary>
    internal static string Printable(string message)
    {
        const int MaxLength = 8000;
        var text = new System.Text.StringBuilder(Math.Min(message.Length, MaxLength) + 16);
        foreach (char c in message.Length > MaxLength ? message.AsSpan(0, MaxLength) : message)
        {
            if (c == '\n')
            {
                text.Append("\n    ");
            }
            else if (c == '\r')
            {
                // Dropped: line breaks are written as '\n' above.
            }
            else
            {
                text.Append(char.IsControl(c) && c != '\t' ? '?' : c);
            }
        }

        if (message.Length > MaxLength)
        {
            text.Append($" ... ({message.Length - MaxLength} more characters)");
        }

        return text.ToString();
    }

    /// <summary>
    /// Writes the log to this file as well, from now on, added to its end. Its lines carry the
    /// date, and errors their full details whatever <see cref="Verbose"/> says. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> if it cannot be opened.
    /// </summary>
    public static void OpenFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        lock (Gate)
        {
            s_file?.Dispose();
            s_file = writer;
        }
    }

    /// <summary>Closes the log file, after <see cref="Flush"/>.</summary>
    public static void CloseFile()
    {
        lock (Gate)
        {
            s_file?.Dispose();
            s_file = null;
        }
    }

    private static void Write(string level, string message, ConsoleColor? color, Exception? exception = null)
    {
        message = Printable(message);
        string? detail = exception is null ? null : Printable(exception.ToString());
        DateTime now = DateTime.Now;
        lock (Gate)
        {
            if (Pending.Count >= Capacity)
            {
                s_dropped++;
                return;
            }

            // Lines were dropped since the last one that made it: say so, in its place.
            EnqueueDroppedNoticeLocked(now);
            EnqueueLocked(new Entry(now, level, message, color, detail));
        }
    }

    private static void EnqueueDroppedNoticeLocked(DateTime now)
    {
        if (s_dropped > 0)
        {
            EnqueueLocked(new Entry(now, "warn", $"{s_dropped} log lines were dropped because the console was not taking any output.", ConsoleColor.Yellow, null));
            s_dropped = 0;
        }
    }

    private static void EnqueueLocked(Entry entry)
    {
        Pending.Enqueue(entry);
        s_queued++;
        if (s_writer is null)
        {
            s_writer = new Thread(WriteLoop) { IsBackground = true, Name = "log" };
            s_writer.Start();
        }

        Monitor.PulseAll(Gate);
    }

    private static void WriteLoop()
    {
        while (true)
        {
            Entry entry;
            StreamWriter? file;
            lock (Gate)
            {
                while (Pending.Count == 0)
                {
                    Monitor.Wait(Gate);
                }

                entry = Pending.Dequeue();
                file = s_file;
            }

            string details = entry.Detail is null ? string.Empty : $"\n    {entry.Detail}";
            try
            {
                // A console window shows the time only; output that goes to a file gets the date too.
                string stamp = ConsoleIsFile ? $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}" : $"{entry.Time:HH:mm:ss.fff}";
                Output($"{stamp} {entry.Level}  {entry.Message}{(Verbose ? details : string.Empty)}", entry.Color);
            }
            catch (Exception)
            {
                // No console (closed, or its handle is gone): there is nowhere to report this.
            }

            if (file is not null)
            {
                try
                {
                    file.WriteLine($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} {entry.Level}  {entry.Message}{details}");
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // A full disk, a removed drive: say so where it can still be seen, once.
                    lock (Gate)
                    {
                        if (s_file == file)
                        {
                            s_file = null;
                            file.Dispose();
                        }
                    }

                    TryOutput($"The log file can no longer be written ({ex.Message}); logging to the console only.", ConsoleColor.Yellow);
                }
            }

            lock (Gate)
            {
                s_written++;
                Monitor.PulseAll(Gate);
            }
        }
    }

    private static void TryOutput(string message, ConsoleColor? color)
    {
        try
        {
            Output($"{DateTime.Now:HH:mm:ss.fff} warn  {message}", color);
        }
        catch (Exception)
        {
            // No console either.
        }
    }

    private static void WriteToConsole(string line, ConsoleColor? color)
    {
        if (color is { } c)
        {
            Console.ForegroundColor = c;
        }

        Console.WriteLine(line);

        if (color is not null)
        {
            Console.ResetColor();
        }
    }

    /// <param name="Detail">An exception in full, for the log file (and the console with --verbose).</param>
    private readonly record struct Entry(DateTime Time, string Level, string Message, ConsoleColor? Color, string? Detail);
}
