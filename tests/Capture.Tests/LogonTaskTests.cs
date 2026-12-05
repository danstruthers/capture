using System.Text;
using System.Xml.Linq;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>
/// capture --install-logon-task and --uninstall-logon-task: the task's definition, the command
/// lines for capture.exe and schtasks.exe, and what is said. schtasks is a stand-in throughout:
/// no test registers, changes or removes a real task.
/// </summary>
public sealed class LogonTaskTests
{
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static readonly LogonTaskTarget Target = new(@"PC-7\Jo Agent", @"C:\Program Files\Capture\capture.exe", @"D:\Call Recordings");

    [Theory]
    [InlineData("--port", "--port")]
    [InlineData(@"C:\Videos\", @"C:\Videos\")]
    [InlineData("", "\"\"")]
    [InlineData(@"D:\Call Recordings", "\"D:\\Call Recordings\"")]
    [InlineData(@"D:\Call Recordings\", "\"D:\\Call Recordings\\\\\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("pause:pci; window=*Pay\\\"ment*", "\"pause:pci; window=*Pay\\\\\\\"ment*\"")]
    public void An_argument_is_quoted_only_when_it_has_to_be(string argument, string written)
    {
        Assert.Equal(written, LogonTask.QuoteArgument(argument));
    }

    [Fact]
    public void Arguments_joined_into_a_command_line_come_back_as_they_were()
    {
        string[] arguments =
        [
            "--output-dir", @"D:\Call Recordings\", "--privacy-rule", "redact:pci/blur; window=*Payment*", "", "a\"b", @"\\server\share\x y", "tab\there", "--port", "9000", @"ends with \\",
        ];

        Assert.Equal(arguments, SplitAsWindowsDoes($"capture.exe {LogonTask.JoinArguments(arguments)}")[1..]);
    }

    [Fact]
    public void The_task_runs_capture_with_the_options_given_beside_the_flag()
    {
        Assert.Equal(
            ["--port", "9000", "--output-dir", "D:\\x y"],
            LogonTask.TaskArguments(["--port", "9000", "--install-logon-task", "--output-dir", "D:\\x y", "--install-logon-task=true"]));
        Assert.Empty(LogonTask.TaskArguments(["--install-logon-task"]));
    }

    [Fact]
    public void The_task_starts_capture_at_the_users_sign_in_in_their_session_not_elevated_and_without_a_time_limit()
    {
        string xml = LogonTask.TaskXml(Target, ["--port", "9000", "--output-dir", @"D:\Call Recordings"]);

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>", xml);
        XElement task = XDocument.Parse(xml).Root!;
        Assert.Equal(Schema + "Task", task.Name);
        string Value(params string[] path) => path.Aggregate(task, (element, name) => element.Element(Schema + name)!).Value;

        Assert.Equal(@"PC-7\Jo Agent", Value("Triggers", "LogonTrigger", "UserId"));
        Assert.Equal(@"PC-7\Jo Agent", Value("Principals", "Principal", "UserId"));
        Assert.Equal("InteractiveToken", Value("Principals", "Principal", "LogonType"));
        Assert.Equal("LeastPrivilege", Value("Principals", "Principal", "RunLevel"));
        Assert.Equal("PT0S", Value("Settings", "ExecutionTimeLimit"));
        Assert.Equal("false", Value("Settings", "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value("Settings", "StopIfGoingOnBatteries"));
        Assert.Equal("IgnoreNew", Value("Settings", "MultipleInstancesPolicy"));
        Assert.Equal(@"C:\Program Files\Capture\capture.exe", Value("Actions", "Exec", "Command"));
        Assert.Equal("--port 9000 --output-dir \"D:\\Call Recordings\"", Value("Actions", "Exec", "Arguments"));
        Assert.Equal(@"D:\Call Recordings", Value("Actions", "Exec", "WorkingDirectory"));

        // Without options, capture runs with its defaults and capture.json: no arguments at all.
        XElement bare = XDocument.Parse(LogonTask.TaskXml(Target, [])).Root!;
        Assert.Null(bare.Element(Schema + "Actions")!.Element(Schema + "Exec")!.Element(Schema + "Arguments"));
    }

    [Fact]
    public void Installing_registers_the_definition_from_a_utf16_file_under_the_users_own_task_name_and_says_so()
    {
        var calls = new List<string[]>();
        string? definition = null;
        byte[]? start = null;
        (int, string) Schtasks(IReadOnlyList<string> arguments)
        {
            calls.Add([.. arguments]);
            string file = arguments[4];
            start = File.ReadAllBytes(file)[..2];
            definition = File.ReadAllText(file);
            return (0, "SUCCESS: The scheduled task \"capture at sign-in (Jo Agent)\" has successfully been created.");
        }

        var output = new StringWriter();
        var error = new StringWriter();
        int exitCode = LogonTask.Install(["--install-logon-task", "--port", "9000"], Target, Schtasks, output, error);

        Assert.Equal(0, exitCode);
        string[] call = Assert.Single(calls);
        Assert.Equal(["/Create", "/TN", "capture at sign-in (Jo Agent)", "/XML", call[4], "/F"], call);
        Assert.Equal(Encoding.Unicode.GetPreamble(), start);
        Assert.Equal(LogonTask.TaskXml(Target, ["--port", "9000"]), definition);
        Assert.False(File.Exists(call[4]), "the definition's file was left behind");
        Assert.Contains("\"C:\\Program Files\\Capture\\capture.exe\" --port 9000", output.ToString());
        Assert.Contains("capture --uninstall-logon-task", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void A_task_that_cannot_be_registered_is_reported_with_what_schtasks_said()
    {
        var error = new StringWriter();
        int exitCode = LogonTask.Install([], Target, _ => (1, "ERROR: Access is denied.\r\n"), new StringWriter(), error);

        Assert.Equal(1, exitCode);
        Assert.Contains("ERROR: Access is denied.", error.ToString());
    }

    [Fact]
    public void Uninstalling_removes_the_task_when_it_is_there_and_says_so_when_it_is_not()
    {
        var calls = new List<string[]>();
        var output = new StringWriter();
        Assert.Equal(0, LogonTask.Uninstall(Target, arguments => { calls.Add([.. arguments]); return (0, string.Empty); }, output, new StringWriter()));
        Assert.Equal([["/Query", "/TN", "capture at sign-in (Jo Agent)"], ["/Delete", "/TN", "capture at sign-in (Jo Agent)", "/F"]], calls);
        Assert.Contains("Removed", output.ToString());

        calls.Clear();
        output = new StringWriter();
        Assert.Equal(0, LogonTask.Uninstall(Target, arguments => { calls.Add([.. arguments]); return (1, "ERROR: The system cannot find the file specified."); }, output, new StringWriter()));
        Assert.Single(calls); // asked, and nothing removed
        Assert.Contains("no Task Scheduler task", output.ToString());

        var error = new StringWriter();
        Assert.Equal(1, LogonTask.Uninstall(Target, arguments => arguments[0] == "/Query" ? (0, string.Empty) : (1, "ERROR: Access is denied."), new StringWriter(), error));
        Assert.Contains("Access is denied", error.ToString());
    }

    /// <summary>A command line split into arguments as Windows does for a program (CommandLineToArgvW).</summary>
    private static unsafe string[] SplitAsWindowsDoes(string commandLine)
    {
        int count;
        char** arguments;
        fixed (char* line = commandLine)
        {
            arguments = TerraFX.Interop.Windows.Windows.CommandLineToArgvW(line, &count);
        }

        Assert.True(arguments != null);
        try
        {
            return [.. Enumerable.Range(0, count).Select(i => new string(arguments[i]))];
        }
        finally
        {
            TerraFX.Interop.Windows.Windows.LocalFree((HLOCAL)arguments);
        }
    }
}
