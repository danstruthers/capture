using System.Drawing;
using Capture.Appearance;
using Capture.Output;
using Capture.Phone;
using TerraFX.Interop.Windows;
using static Capture.Tests.SipTesting;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// The phone window (<see cref="PhoneWindow"/>, R37), worked through its own buttons as the person
/// at this PC would: it says who calls, answers, sends the dial pad's keys as tones in a call and
/// types them into the number otherwise, calls the number, and hangs up. It is never shown here.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class PhoneWindowTests : IDisposable
{
    private readonly TestStreamServers _servers = new();
    private readonly StandInRegistrar _registrar = new();
    private readonly FakeTalkBackOutput _output = new();
    private readonly FakeMicrophone _microphone = new();

    public void Dispose()
    {
        _servers.Dispose();
        _registrar.Dispose();
    }

    [Fact]
    public async Task A_call_that_rings_brings_the_window_up_and_its_buttons_answer_it_send_tones_and_hang_up()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        HWND handle = window.Handle;
        WaitUntil(() => Title(handle) == "Phone", "the window to be named");
        Assert.False(Shown(window, PhoneWindow.AnswerId));

        // Never in a screen capture: the other side's picture is never recorded or sent on.
        Assert.Equal((uint)WDA_EXCLUDEFROMCAPTURE, Affinity(handle));

        using var caller = new StandInPhone(_registrar, video: false, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null, displayName: "Front desk");
        WaitUntil(() => Title(handle) == "Phone: Front desk (400001) is calling", "the window to say who calls");
        Assert.Equal(1, window.RaisedForRinging);
        WaitUntil(() => Shown(window, PhoneWindow.AnswerId) && Shown(window, PhoneWindow.DeclineId), "Answer and Decline to be offered");

        Click(window, PhoneWindow.AnswerId);
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => !Shown(window, PhoneWindow.AnswerId) && Text(window, PhoneWindow.HoldId) == "Hold" && Enabled(window, PhoneWindow.HoldId), "the call to be shown answered");

        // In a call, the dial pad sends tones, and types nothing.
        Click(window, PhoneWindow.KeyId('5'));
        Assert.True(caller.Tones.TryTake(out byte tone, TestTimeouts.Patience), "no tone came");
        Assert.Equal(5, tone);
        Assert.Equal(string.Empty, Text(window, PhoneWindow.NumberId));

        Click(window, PhoneWindow.HoldId);
        WaitUntil(() => caller.Held && Text(window, PhoneWindow.HoldId) == "Resume", "the call to be held");
        Click(window, PhoneWindow.HoldId);
        WaitUntil(() => !caller.Held && Text(window, PhoneWindow.HoldId) == "Hold", "the call to be taken off hold");

        Click(window, PhoneWindow.HangUpId);
        WaitUntil(() => caller.HungUp, "the caller to be hung up on");
        WaitUntil(() => window.View?.Calls is ["Call from Front desk (400001): hung up"], "the window to say how the call ended");
        Assert.Equal("Phone", Title(handle));
    }

    [Fact]
    public async Task A_card_over_everything_says_who_calls_and_answers_them()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        Assert.Equal(HWND.NULL, window.Card);

        using var caller = new StandInPhone(_registrar, video: false, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null, displayName: "Front desk");
        WaitUntil(() => window.Card != HWND.NULL && Title(window.Card) == "Front desk (400001) is calling", "the card to say who calls");
        HWND card = window.Card;

        // Over every window, in no taskbar, and it never takes the keyboard from what the person is typing.
        uint style = (uint)GetWindowLongW(card, GWL.GWL_EXSTYLE);
        Assert.Equal((uint)(WS.WS_EX_TOPMOST | WS.WS_EX_NOACTIVATE | WS.WS_EX_TOOLWINDOW), style & (WS.WS_EX_TOPMOST | WS.WS_EX_NOACTIVATE | WS.WS_EX_TOOLWINDOW));
        Assert.Equal(MA.MA_NOACTIVATE, (int)(nint)SendMessageW(card, WM.WM_MOUSEACTIVATE, 0, 0));

        // Who calls is their own business: never in a screen capture.
        Assert.Equal((uint)WDA_EXCLUDEFROMCAPTURE, Affinity(card));

        Assert.Equal("Answer", Title(GetDlgItem(card, PhoneWindow.AnswerId)));
        Press(card, PhoneWindow.AnswerId);
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => window.Card == HWND.NULL && !IsWindow(card), "the card to go");
        WaitUntil(() => window.RaisedToTalk == 1, "the phone window to be brought up for the call");
        Click(window, PhoneWindow.HangUpId);
        WaitUntil(() => caller.HungUp, "the caller to be hung up on");
    }

    [Fact]
    public async Task The_card_declines_a_call_and_goes()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        using var caller = new StandInPhone(_registrar, video: false, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null, displayName: "Front desk");
        WaitUntil(() => window.Card != HWND.NULL, "the card to come");

        Assert.Equal("Decline", Title(GetDlgItem(window.Card, PhoneWindow.DeclineId)));
        Press(window.Card, PhoneWindow.DeclineId);
        Assert.False(await answered);
        WaitUntil(() => window.Card == HWND.NULL, "the card to go");
        Assert.Equal(0, window.RaisedToTalk);
    }

    [Fact]
    public async Task The_card_goes_when_the_call_is_answered_in_the_phone_window()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        using var caller = new StandInPhone(_registrar, video: false, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null, displayName: "Front desk");
        WaitUntil(() => window.Card != HWND.NULL && Shown(window, PhoneWindow.AnswerId), "the card to come");

        Click(window, PhoneWindow.AnswerId);
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => window.Card == HWND.NULL, "the card to go");
    }

    [Fact]
    public void The_dial_pad_types_the_number_and_Call_calls_it()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        using var callee = new StandInCallee(_registrar);

        foreach (char key in "*9400002")
        {
            Click(window, PhoneWindow.KeyId(key));
        }

        Assert.Equal("*9400002", Text(window, PhoneWindow.NumberId));
        Click(window, PhoneWindow.CallId);
        callee.Arrived();
        Assert.Equal("*9400002", callee.Invite!.URI.User);
        WaitUntil(() => Title(window.Handle) == "Phone: calling *9400002" && Enabled(window, PhoneWindow.HangUpId) && !Enabled(window, PhoneWindow.CallId), "the window to say it calls");

        callee.Answer();
        WaitUntil(() => Title(window.Handle) == "Phone: *9400002", "the call to be shown answered");
        Click(window, PhoneWindow.HangUpId);
        WaitUntil(() => callee.HungUp, "the callee to be hung up on");
    }

    [Fact]
    public void Call_for_help_calls_the_help_line_in_one_press()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        using var helpLine = new StandInCallee(_registrar);
        WaitUntil(() => Text(window, PhoneWindow.HelpId) == "Call for help" && Enabled(window, PhoneWindow.HelpId), "Call for help to be offered");

        Click(window, PhoneWindow.HelpId);
        helpLine.Arrived();
        Assert.Equal("0", helpLine.Invite!.URI.User);
        WaitUntil(() => Title(window.Handle) == "Phone: calling 0" && !Enabled(window, PhoneWindow.HelpId), "the window to say it calls the help line");
        Click(window, PhoneWindow.HangUpId);
        WaitUntil(() => helpLine.Cancelled, "the call to the help line to be cancelled");
    }

    [Fact]
    public void The_microphone_and_the_camera_are_chosen_from_menus_that_tick_the_ones_chosen()
    {
        var camera = new FakePhoneCamera();
        StreamServer server = _servers.Create(token: "sip-test-token-1", mode: VideoMode.H264, hasAudio: true, phone: new PhoneDevices(_output, _ => _microphone.Open())
        {
            Camera = camera,
            ListMicrophones = () => [("headset", "Head & set")],
        });
        camera.Server = server;
        using SipEndpoint endpoint = Start(server);
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        IReadOnlyList<PhoneDevice>? offered = null;
        window.Pick = devices =>
        {
            offered = devices;
            return devices[1];
        };

        Click(window, PhoneWindow.MicrophoneListId);
        WaitUntil(() => endpoint.Line.Microphones()[1].Chosen, "the microphone to be chosen");
        Assert.Equal([new PhoneDevice(null, "Windows' default", true), new("headset", "Head & set", false)], offered);

        Click(window, PhoneWindow.CameraListId);
        WaitUntil(() => camera.Chosen == "cam-2", "the camera to be chosen");
        Assert.Equal(["Webcam", "Document camera"], offered!.Select(device => device.Name));

        // Nothing picked, nothing changed.
        window.Pick = devices =>
        {
            offered = null;
            return null;
        };
        Click(window, PhoneWindow.MicrophoneListId);
        WaitUntil(() => offered is null, "the menu to be shown again");
        Assert.True(endpoint.Line.Microphones()[1].Chosen);
    }

    [Fact]
    public void It_has_the_phones_state_from_the_start_so_that_no_press_is_lost()
    {
        using SipEndpoint endpoint = Start(Server());
        for (int i = 0; i < 10; i++)
        {
            using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
            Assert.NotNull(window.View);
        }
    }

    [Fact]
    public void Enter_presses_the_button_that_has_the_keyboard_and_two_quick_presses_of_a_key_are_two()
    {
        using SipEndpoint endpoint = Start(Server());
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false);
        int offered = 0;
        window.Pick = _ =>
        {
            Interlocked.Increment(ref offered);
            return null;
        };
        PostMessageW(Control(window, PhoneWindow.MicrophoneListId), WM.WM_KEYDOWN, VK.VK_RETURN, 0);
        WaitUntil(() => Volatile.Read(ref offered) == 1, "Enter to press Choose mic");

        // The second of two quick presses comes as a double click.
        Click(window, PhoneWindow.KeyId('9'));
        SendMessageW(window.Handle, WM.WM_COMMAND, (WPARAM)(nuint)(uint)(PhoneWindow.KeyId('9') | (BN.BN_DOUBLECLICKED << 16)), (LPARAM)(nint)Control(window, PhoneWindow.KeyId('9')));
        Assert.Equal("99", Text(window, PhoneWindow.NumberId));
    }

    [Fact]
    public void It_has_the_admin_UIs_look_and_changes_with_Windows_between_dark_and_light()
    {
        using SipEndpoint endpoint = Start(Server());
        Look look = Look.Dark;
        using var window = new PhoneWindow(endpoint.Line, () => null, visible: false, look: () => look);
        WaitUntil(() => Title(window.Handle) == "Phone", "the window to be named");
        Assert.Equal((Look.Dark.Page, Look.Dark.Video, Look.Dark.Field), Colors(window));

        look = Look.Light;
        SendMessageW(window.Handle, WM.WM_SETTINGCHANGE, 0, 0);
        Assert.Equal((Look.Light.Page, Look.Light.Video, Look.Light.Field), Colors(window));
    }

    /// <summary>The colours drawn at the window's corner, in the middle of the picture, and behind the number typed.</summary>
    private static (Color Page, Color Video, Color Field) Colors(PhoneWindow window)
    {
        int width, height;
        POINT number = default;
        unsafe
        {
            RECT client;
            GetClientRect(window.Handle, &client);
            (width, height) = (client.right, client.bottom);
            MapWindowPoints(Control(window, PhoneWindow.NumberId), window.Handle, &number, 1);
        }

        uint[] pixels = PaintTests.Picture(width, height, dc => SendMessageW(window.Handle, WM.WM_PRINTCLIENT, (WPARAM)(nuint)(nint)dc, 0));
        Color At(int x, int y) => Color.FromArgb(255, Color.FromArgb((int)pixels[(y * width) + x]));
        return (At(2, 2), At(width - 40, height / 2), At(number.x - 3, number.y));
    }

    private static HWND Control(PhoneWindow window, int id) => GetDlgItem(window.Handle, id);

    private static bool Shown(PhoneWindow window, int id) => (GetWindowLongW(Control(window, id), GWL.GWL_STYLE) & WS.WS_VISIBLE) != 0;

    private static bool Enabled(PhoneWindow window, int id) => IsWindowEnabled(Control(window, id));

    /// <summary>Presses a button as a click does: BN_CLICKED from it to the window, on the window's thread.</summary>
    private static void Click(PhoneWindow window, int id) => SendMessageW(window.Handle, WM.WM_COMMAND, (WPARAM)(nuint)(uint)id, (LPARAM)(nint)Control(window, id));

    /// <summary>Presses one of the card's buttons, as a click does.</summary>
    private static void Press(HWND card, int id) => SendMessageW(card, WM.WM_COMMAND, (WPARAM)(nuint)(uint)id, (LPARAM)(nint)GetDlgItem(card, id));

    private static unsafe uint Affinity(HWND window)
    {
        uint affinity;
        Assert.True(GetWindowDisplayAffinity(window, &affinity));
        return affinity;
    }

    private static string Text(PhoneWindow window, int id) => Title(Control(window, id));

    private static unsafe string Title(HWND window)
    {
        char* text = stackalloc char[256];
        int length = GetWindowTextW(window, text, 256);
        return new string(text, 0, length);
    }

    private StreamServer Server() =>
        _servers.Create(token: "sip-test-token-1", mode: VideoMode.H264, hasAudio: true, phone: new PhoneDevices(_output, _ => _microphone.Open()));

    private SipEndpoint Start(StreamServer server)
    {
        var endpoint = new SipEndpoint(new SipAccount("capture", "127.0.0.1", _registrar.Port, SipTransportKind.Tcp, "secret-1", TrustsServer: true), server);
        endpoint.Start();
        WaitUntil(() => _registrar.Registered is not null && endpoint.IsRegistered, "the capture client to register");
        return endpoint;
    }
}
