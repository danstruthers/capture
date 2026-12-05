using System.Net;
using System.Text.Json;
using Capture.Output;
using Capture.Video;
using static TerraFX.Interop.Windows.MOD;
using static TerraFX.Interop.Windows.VK;

namespace Capture.Tests;

/// <summary>
/// Control from outside the viewer page: POST /control (<see cref="ControlEndpoint"/>), the pipe
/// that <c>capture --pause</c> and <c>--resume</c> use (<see cref="ControlPipe"/>), and the keys
/// of --pause-key (<see cref="PauseKey"/>).
/// </summary>
public sealed class ExternalControlTests
{
    private const string Token = "a-test-token-0123";
    private const string PauseForPci = """{"type":"command","target":"recording","action":"pause","reason":"pci"}""";
    private static readonly IReadOnlySet<string> ThisPc = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CAPTURE-PC" };

    private readonly FakeRemoteControl _control = new();

    [Fact]
    public void A_program_can_pause_the_recording_with_a_post()
    {
        (int status, string? body) = Post(PauseForPci);

        Assert.Equal(204, status);
        Assert.Null(body);
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Pci), Assert.Single(_control.Requests));
    }

    [Theory]
    [InlineData("not json", 400, "invalid")]
    [InlineData("""{"type":"select","sources":[]}""", 400, "invalid")]
    [InlineData("""{"type":"command","target":"kettle","action":"start"}""", 400, "invalid")]
    public void A_post_that_cannot_be_understood_is_answered_400(string request, int expected, string code)
    {
        (int status, string? body) = Post(request);

        Assert.Equal(expected, status);
        Assert.Equal(code, JsonDocument.Parse(body!).RootElement.GetProperty("code").GetString());
        Assert.Empty(_control.Requests);
    }

    [Fact]
    public void A_refused_post_is_answered_409_with_the_reason_and_its_id()
    {
        _control.Refusal = "Recording is stopped, so there is nothing to pause.";

        (int status, string? body) = Post("""{"type":"command","target":"recording","action":"pause","id":12}""");

        Assert.Equal(409, status);
        JsonElement error = JsonDocument.Parse(body!).RootElement;
        Assert.Equal(_control.Refusal, error.GetProperty("message").GetString());
        Assert.Equal(12, error.GetProperty("request").GetInt32());
    }

    [Theory]
    [InlineData(null, null, true, "token")]                                // no token
    [InlineData(Token, "http://evil.example", true, "origin")]               // another site's page
    [InlineData(Token, null, false, "--no-remote-control")]                 // viewers may only watch
    public void Only_a_client_that_could_control_the_capture_may_post(string? token, string? origin, bool remoteControl, string why)
    {
        (int status, string? body) = Post(PauseForPci, token, origin, remoteControl);

        Assert.Equal(403, status);
        Assert.Contains(why, body!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_control.Requests);
    }

    [Fact]
    public void The_view_only_token_may_not_post()
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: true, Token, ViewToken: "a-view-token-4567");

        (int status, string? body) = ControlEndpoint.Decide(PauseForPci, "a-view-token-4567", null, "localhost:8081", settings, _control, "a test", ThisPc);

        Assert.Equal(403, status);
        Assert.Contains("view-only token", body!);
        Assert.Empty(_control.Requests);
        Assert.Equal(204, ControlEndpoint.Decide(PauseForPci, Token, null, "localhost:8081", settings, _control, "a test", ThisPc).Status);
    }

    [Fact]
    public void The_pipe_answers_ok_or_why_not()
    {
        Assert.Equal(ControlPipe.Done, ControlPipe.Answer(ControlPipe.RecordingCommand(CommandAction.Pause, PauseReason.Break), _control));
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Break), Assert.Single(_control.Requests));

        _control.Refusal = "Recording is stopped, so there is nothing to resume.";
        Assert.Equal(_control.Refusal, ControlPipe.Answer(ControlPipe.RecordingCommand(CommandAction.Resume), _control));
        Assert.Contains("could not be read", ControlPipe.Answer("pause please", _control));
        Assert.Contains("not a command", ControlPipe.Answer("""{"type":"select"}""", _control));
    }

    [Fact]
    public void Capture_resume_reaches_the_capture_client_on_its_port()
    {
        int port = 50_000 + Environment.ProcessId % 10_000; // not one a real capture client is using
        using (ControlPipe.Listen(port, _control))
        {
            Assert.Equal(0, ControlPipe.Send(port, ControlPipe.RecordingCommand(CommandAction.Resume)));
        }

        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Resume), Assert.Single(_control.Requests));
        Assert.Equal(1, ControlPipe.Send(port, ControlPipe.RecordingCommand(CommandAction.Resume))); // nobody listens any more
    }

    [Theory]
    [InlineData("Ctrl+Alt+P", (uint)(MOD_CONTROL | MOD_ALT), 'P', "manual")]
    [InlineData("ctrl + shift + f9 / pci", (uint)(MOD_CONTROL | MOD_SHIFT), VK_F9, "pci")]
    [InlineData("Win+3/break", (uint)MOD_WIN, '3', "break")]
    [InlineData("Pause", 0u, VK_PAUSE, "manual")]
    public void A_pause_key_is_modifiers_a_key_and_a_reason(string text, uint modifiers, int key, string reason)
    {
        PauseKey parsed = PauseKey.Parse(text);

        Assert.Equal((modifiers, (uint)key, Enum.Parse<PauseReason>(reason, ignoreCase: true)), (parsed.Modifiers, parsed.Key, parsed.Reason));
    }

    [Theory]
    [InlineData("P")]                 // could not be typed any more
    [InlineData("Shift+P")]
    [InlineData("Hyper+P")]
    [InlineData("Ctrl+Alt+Space")]
    [InlineData("Ctrl+Alt+P/lunch")]
    public void A_pause_key_that_would_not_do_is_refused(string text) =>
        Assert.Throws<FormatException>(() => PauseKey.Parse(text));

    private (int Status, string? Body) Post(string request, string? token = Token, string? origin = null, bool remoteControl = true)
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, remoteControl, Token);
        return ControlEndpoint.Decide(request, token, origin, "localhost:8081", settings, _control, "a test", ThisPc);
    }
}
