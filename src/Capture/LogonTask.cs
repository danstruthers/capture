using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace Capture;

/// <summary>Runs schtasks.exe with these arguments; returns its exit code and what it printed.</summary>
internal delegate (int ExitCode, string Output) TaskSchedulerRunner(IReadOnlyList<string> arguments);

/// <summary>
/// Who a logon task is for, and what it starts.
/// </summary>
/// <param name="User">The Windows account, as DOMAIN\name: the task starts when it signs in, and runs as it.</param>
/// <param name="Program">capture.exe, as a full path.</param>
/// <param name="WorkingDirectory">The folder the task starts it in: the one --install-logon-task was run in, so that relative paths in the options, and a capture.json there, mean what they meant then.</param>
internal sealed record LogonTaskTarget(string User, string Program, string WorkingDirectory)
{
    /// <summary>The user running this program, this capture.exe, and the current folder.</summary>
    public static LogonTaskTarget Current()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string program = Environment.ProcessPath is { } path && !Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? path
            : Path.Combine(AppContext.BaseDirectory, "capture.exe");
        return new LogonTaskTarget(identity.Name, program, Environment.CurrentDirectory);
    }

    /// <summary>The account's name without its domain, for the task's name.</summary>
    public string UserName => User[(User.LastIndexOf('\\') + 1)..];
}

/// <summary>
/// <c>capture --install-logon-task [options]</c> and <c>capture --uninstall-logon-task</c>: a Task
/// Scheduler task of the user's own that starts capture.exe each time they sign in, in their
/// desktop session (a service could not capture it), with the options given beside the flag. The
/// task runs with the user's ordinary rights, not elevated, and for as long as it likes (Task
/// Scheduler would otherwise end it after three days, and not start it on battery power).
/// <para>
/// It is registered with schtasks.exe from an XML definition, since schtasks' own options cannot
/// lift the time limit or the battery conditions. Everything that decides what is run is worked out
/// by the functions here, which do not touch Task Scheduler; only the <see cref="TaskSchedulerRunner"/>
/// does, so that tests never register a task.
/// </para>
/// </summary>
internal static class LogonTask
{
    /// <summary>The option that asks for the task: left out of the options the task runs capture with.</summary>
    public const string InstallFlag = "--install-logon-task";

    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>The task's name: one per user, as Task Scheduler's names are the whole PC's.</summary>
    public static string TaskName(LogonTaskTarget target) => $"capture at sign-in ({target.UserName})";

    /// <summary>The options the task runs capture with: those given, without --install-logon-task.</summary>
    public static string[] TaskArguments(IEnumerable<string> args) =>
        [.. args.Where(argument => argument != InstallFlag && !argument.StartsWith(InstallFlag + "=", StringComparison.Ordinal))];

    /// <summary>
    /// One argument as it has to be written on a command line for a program to get it back as it
    /// was (CommandLineToArgvW's rules, which .NET follows too): as it is unless it is empty or has a
    /// space, tab or quote in it; otherwise in quotes, with quotes and the backslashes before them
    /// escaped by backslashes.
    /// </summary>
    public static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return argument;
        }

        var quoted = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            // Backslashes are only special before a quote: then each is doubled, and the quote escaped.
            quoted.Append('\\', c == '"' ? (2 * backslashes) + 1 : backslashes);
            quoted.Append(c);
            backslashes = 0;
        }

        // Before the closing quote, likewise doubled.
        return quoted.Append('\\', 2 * backslashes).Append('"').ToString();
    }

    /// <summary>Arguments as one command line (<see cref="QuoteArgument"/>), separated by spaces.</summary>
    public static string JoinArguments(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(QuoteArgument));

    /// <summary>
    /// The task's definition, as Task Scheduler's XML: at the user's sign-in, run capture.exe with
    /// <paramref name="arguments"/> in the working directory, in their desktop session (an
    /// interactive token), with limited rights, with no time limit, on battery power as well, and
    /// not a second time while it still runs.
    /// </summary>
    public static string TaskXml(LogonTaskTarget target, IReadOnlyList<string> arguments)
    {
        static XElement Element(string name, params object[] content) => new(Schema + name, content);

        var exec = Element("Exec", Element("Command", target.Program));
        if (arguments.Count > 0)
        {
            exec.Add(Element("Arguments", JoinArguments(arguments)));
        }

        exec.Add(Element("WorkingDirectory", target.WorkingDirectory));
        var document = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            Element("Task",
                new XAttribute("version", "1.2"),
                Element("RegistrationInfo",
                    Element("Author", target.User),
                    Element("Description", $"Starts capture.exe when {target.User} signs in. Made by capture --install-logon-task; capture --uninstall-logon-task removes it.")),
                Element("Triggers",
                    Element("LogonTrigger",
                        Element("Enabled", "true"),
                        Element("UserId", target.User))),
                Element("Principals",
                    Element("Principal",
                        new XAttribute("id", "Author"),
                        Element("UserId", target.User),
                        Element("LogonType", "InteractiveToken"),
                        Element("RunLevel", "LeastPrivilege"))),
                Element("Settings",
                    Element("MultipleInstancesPolicy", "IgnoreNew"),
                    Element("DisallowStartIfOnBatteries", "false"),
                    Element("StopIfGoingOnBatteries", "false"),
                    Element("AllowHardTerminate", "true"),
                    Element("StartWhenAvailable", "false"),
                    Element("RunOnlyIfNetworkAvailable", "false"),
                    Element("IdleSettings",
                        Element("StopOnIdleEnd", "false"),
                        Element("RestartOnIdle", "false")),
                    Element("AllowStartOnDemand", "true"),
                    Element("Enabled", "true"),
                    Element("Hidden", "false"),
                    Element("RunOnlyIfIdle", "false"),
                    Element("WakeToRun", "false"),
                    Element("ExecutionTimeLimit", "PT0S"), // no limit
                    Element("Priority", "5")),             // normal; a task's default (7) is below normal
                Element("Actions",
                    new XAttribute("Context", "Author"),
                    exec)));

        return $"{document.Declaration}\r\n{document}";
    }

    /// <summary>schtasks' arguments that register the task from its XML file, replacing one of the same name.</summary>
    public static string[] CreateCommand(string taskName, string xmlFile) => ["/Create", "/TN", taskName, "/XML", xmlFile, "/F"];

    /// <summary>schtasks' arguments that ask whether the task is there.</summary>
    public static string[] QueryCommand(string taskName) => ["/Query", "/TN", taskName];

    /// <summary>schtasks' arguments that remove the task without asking.</summary>
    public static string[] DeleteCommand(string taskName) => ["/Delete", "/TN", taskName, "/F"];

    /// <summary>
    /// Registers the task that starts capture with <paramref name="args"/> (less --install-logon-task)
    /// at each sign-in, replacing an earlier one, and says what it did. Returns the exit code: 0 when
    /// it is registered, 1 when not.
    /// </summary>
    public static int Install(IEnumerable<string> args, LogonTaskTarget target, TaskSchedulerRunner schtasks, TextWriter output, TextWriter error)
    {
        string name = TaskName(target);
        string[] arguments = TaskArguments(args);

        // schtasks reads the definition from a file, in UTF-16 as it says it is.
        string file = Path.Combine(Path.GetTempPath(), $"capture-logon-task-{Guid.NewGuid():N}.xml");
        (int exitCode, string printed) result;
        try
        {
            File.WriteAllText(file, TaskXml(target, arguments), Encoding.Unicode);
            result = schtasks(CreateCommand(name, file));
        }
        finally
        {
            File.Delete(file);
        }

        if (result.exitCode != 0)
        {
            error.WriteLine($"capture: the task \"{name}\" could not be registered (schtasks exit code {result.exitCode}): {result.printed.Trim()}");
            return 1;
        }

        string command = JoinArguments([target.Program, .. arguments]);
        output.WriteLine($"Registered the Task Scheduler task \"{name}\". Each time {target.User} signs in, it runs");
        output.WriteLine($"  {command}");
        output.WriteLine($"in {target.WorkingDirectory}, with your ordinary rights and no time limit. capture.json, looked for there and then next to capture.exe, still supplies the defaults.");
        output.WriteLine("Run capture --install-logon-task again to change the options, or capture --uninstall-logon-task to remove it.");
        return 0;
    }

    /// <summary>Removes the task, if it is there, and says what it did. Returns the exit code: 0 when it is gone, 1 when it could not be removed.</summary>
    public static int Uninstall(LogonTaskTarget target, TaskSchedulerRunner schtasks, TextWriter output, TextWriter error)
    {
        string name = TaskName(target);
        if (schtasks(QueryCommand(name)).ExitCode != 0)
        {
            output.WriteLine($"There is no Task Scheduler task \"{name}\" to remove.");
            return 0;
        }

        (int exitCode, string printed) = schtasks(DeleteCommand(name));
        if (exitCode != 0)
        {
            error.WriteLine($"capture: the task \"{name}\" could not be removed (schtasks exit code {exitCode}): {printed.Trim()}");
            return 1;
        }

        output.WriteLine($"Removed the Task Scheduler task \"{name}\": capture no longer starts when {target.User} signs in.");
        return 0;
    }

    /// <summary>The real <see cref="TaskSchedulerRunner"/>: Windows' own schtasks.exe, from the system folder.</summary>
    public static (int ExitCode, string Output) RunSchtasks(IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("schtasks.exe did not start.");
        Task<string> errors = process.StandardError.ReadToEndAsync();
        string printed = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, $"{printed}{errors.Result}");
    }
}
