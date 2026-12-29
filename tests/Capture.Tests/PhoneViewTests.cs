using Capture.Phone;

namespace Capture.Tests;

/// <summary>What the phone window says and offers for each state of the phone (<see cref="PhoneView"/>, R37).</summary>
public sealed class PhoneViewTests
{
    private static readonly PhoneState Idle = new(
        Registered: true,
        Number: "400001",
        DoNotDisturb: false,
        Calls: [],
        LastEnded: null,
        Muted: false,
        CameraOff: false,
        Screen: null,
        Camera: "camera",
        Screens: ["screen1", "screen2"]);

    private static readonly PhoneCallInfo Talking = new(-1, Incoming: false, "400002", "400002", PhoneCallState.Connected, Sending: "camera", ConnectedAt: 1_000);
    private static readonly PhoneCallInfo FrontDesk = new(-2, Incoming: true, "400003", "Front desk", PhoneCallState.Ringing);

    [Fact]
    public void Idle_it_says_its_number_and_whether_it_can_be_called_and_offers_to_call()
    {
        PhoneView view = PhoneView.For(Idle, now: 0);
        Assert.Equal("Phone", view.Title);
        Assert.Equal("400001 · registered", view.Status);
        Assert.Empty(view.Calls);
        Assert.Null(view.Warning);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call"), view.Call);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up", Enabled: false), view.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.CallForHelp, "Call for help"), view.Help);
        Assert.Null(view.Answer);
        Assert.Null(view.Decline);
        Assert.Equal(new PhoneButton(PhoneCommand.Hold, "Hold", Enabled: false), view.Hold);
        Assert.Equal(new PhoneButton(PhoneCommand.Mute, "Mute", Enabled: false), view.Mute);
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOff, "Camera off"), view.Camera);
        Assert.Equal(new PhoneButton(PhoneCommand.ChooseScreen, "Send a screen…"), view.Screen);
        Assert.False(view.KeysSendTones);

        // Not registered, it can still call out (911 above all); it says it cannot be called.
        PhoneView away = PhoneView.For(Idle with { Registered = false, DoNotDisturb = true, Camera = null, Screens = [] }, now: 0);
        Assert.Equal("400001 · not registered: calls cannot reach it · do not disturb", away.Status);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call"), away.Call);
        Assert.Equal(new PhoneButton(PhoneCommand.CallForHelp, "Call for help"), away.Help); // the help line, above all
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOff, "No camera", Enabled: false), away.Camera);
        Assert.Equal(new PhoneButton(PhoneCommand.ChooseScreen, "Send a screen…", Enabled: false), away.Screen);
    }

    [Fact]
    public void Over_their_picture_it_says_who_the_call_is_with_and_how_it_stands()
    {
        Assert.Null(PhoneView.For(Idle, now: 0).Other);
        Assert.Null(PhoneView.For(Idle with { Calls = [FrontDesk] }, now: 0).Other); // the band says who calls

        PhoneCallInfo placed = new(-3, Incoming: false, "9", "9", PhoneCallState.Calling);
        Assert.Equal(new PhoneOther("9", "Calling…"), PhoneView.For(Idle with { Calls = [placed] }, now: 0).Other);
        Assert.Equal(new PhoneOther("9", "Ringing…"), PhoneView.For(Idle with { Calls = [placed with { Alerting = true }] }, now: 0).Other);

        PhoneCallInfo answered = FrontDesk with { State = PhoneCallState.Connected, ConnectedAt = 1_000 };
        Assert.Equal(new PhoneOther("Front desk", "400003 · 1:05"), PhoneView.For(Idle with { Calls = [answered] }, now: 66_000).Other);
        Assert.Equal(new PhoneOther("400002", "0:00 · on hold"), PhoneView.For(Idle with { Calls = [Talking with { OnHold = true }] }, now: 1_000).Other);
    }

    [Theory]
    [InlineData("Front desk", "FD")]
    [InlineData("Dan's Desk (upstairs)", "DD")]
    [InlineData("élodie", "É")]
    [InlineData("400003", "")] // a number: a handset stands for it
    [InlineData("+1 206 555 0100", "")]
    [InlineData("", "")]
    public void Someone_without_a_picture_is_shown_by_their_initials(string name, string initials)
    {
        Assert.Equal(initials, PhoneOther.InitialsOf(name));
    }

    [Fact]
    public void A_call_button_says_in_a_word_or_two_what_it_does_and_is_lit_while_it_has_something_off_or_held()
    {
        PhoneView plain = PhoneView.For(Idle with { Calls = [Talking] }, now: 0);
        Assert.Equal(["Mute", "Camera off", "Screen", "Hold", "Hang up"], new[] { plain.Mute, plain.Camera, plain.Screen, plain.Hold, plain.HangUp }.Select(button => button.Short));
        Assert.DoesNotContain(new[] { plain.Mute, plain.Camera, plain.Screen, plain.Hold, plain.HangUp }, button => button.Lit);

        PhoneView changed = PhoneView.For(Idle with { Calls = [Talking with { OnHold = true }], Muted = true, CameraOff = true, Screen = "screen1" }, now: 0);
        Assert.Equal(["Unmute", "Camera on", "Stop screen", "Resume"], new[] { changed.Mute, changed.Camera, changed.Screen, changed.Hold }.Select(button => button.Short));
        Assert.All(new[] { changed.Mute, changed.Camera, changed.Screen, changed.Hold }, button => Assert.True(button.Lit));
    }

    [Fact]
    public void The_camera_and_the_microphone_can_be_chosen_at_any_time_and_one_that_cannot_be_used_says_why()
    {
        PhoneView view = PhoneView.For(Idle with { CanTurnCameraOn = true }, now: 0);
        Assert.Equal(new PhoneButton(PhoneCommand.ChooseCamera, "Choose camera…"), view.ChooseCamera);
        Assert.Equal(new PhoneButton(PhoneCommand.ChooseMicrophone, "Choose mic…"), view.ChooseMicrophone);
        Assert.Equal(view.ChooseMicrophone, PhoneView.For(Idle with { Calls = [Talking] }, now: 0).ChooseMicrophone);
        Assert.False(PhoneView.For(Idle, now: 0).ChooseCamera.Enabled); // a phone with no cameras of its own

        PhoneView refused = PhoneView.For(Idle with { DeviceProblem = "The microphone was not changed: it is in use", CameraForCalls = true }, now: 0);
        Assert.Equal("The microphone was not changed: it is in use", refused.DeviceNotice);
        Assert.Equal("The camera is on for the call, and is recorded while it is on.", refused.CameraNotice); // both are said
        Assert.Equal("Head && set", PhoneView.MenuText("Head & set")); // in a menu, a single & underlines the next letter
    }

    [Fact]
    public void A_call_that_rings_says_who_calls_apart_from_the_rest_and_what_answering_does_to_another()
    {
        Assert.Null(PhoneView.For(Idle, now: 0).Ringing);
        Assert.Null(PhoneView.For(Idle with { Calls = [Talking] }, now: 0).Ringing);

        PhoneRinging alone = PhoneView.For(Idle with { Calls = [FrontDesk] }, now: 0).Ringing!;
        Assert.Equal(new PhoneRinging(-2, "Front desk", "400003", null), alone);
        Assert.Equal("400003 is calling", alone.Line);
        Assert.Equal("Front desk (400003) is calling", alone.Title);

        // Someone with no name but their number is not named twice.
        PhoneCallInfo unnamed = FrontDesk with { Name = "400003" };
        PhoneRinging number = PhoneView.For(Idle with { Calls = [unnamed] }, now: 0).Ringing!;
        Assert.Equal(new PhoneRinging(-2, "400003", null, null), number);
        Assert.Equal("is calling", number.Line);
        Assert.Equal("400003 is calling", number.Title);

        // Over another call, answering puts that one on hold, unless it is already.
        Assert.Equal("Answering puts 400002 on hold.", PhoneView.For(Idle with { Calls = [Talking, FrontDesk] }, now: 0).Ringing!.Notice);
        Assert.Null(PhoneView.For(Idle with { Calls = [Talking with { OnHold = true }, FrontDesk] }, now: 0).Ringing!.Notice);

        // Where there is one line under the name, it is that, or the number: together they are cut short.
        Assert.Equal("400003 is calling", alone.OneLine);
        Assert.Equal("Answering puts 400002 on hold.", PhoneView.For(Idle with { Calls = [Talking, FrontDesk] }, now: 0).Ringing!.OneLine);
    }

    [Fact]
    public void A_call_that_rings_can_be_answered_or_declined_and_no_other_placed()
    {
        PhoneView view = PhoneView.For(Idle with { Calls = [FrontDesk] }, now: 0);
        Assert.Equal("Phone: Front desk (400003) is calling", view.Title);
        Assert.Equal(["Front desk (400003) is calling"], view.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.Answer, "Answer"), view.Answer);
        Assert.Equal(new PhoneButton(PhoneCommand.Decline, "Decline"), view.Decline);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call", Enabled: false), view.Call);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up", Enabled: false), view.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.CallForHelp, "Call for help", Enabled: false), view.Help); // as for any call: answer or decline first
        Assert.False(view.KeysSendTones);
    }

    [Fact]
    public void A_call_placed_says_so_until_it_is_answered_and_can_be_hung_up()
    {
        PhoneCallInfo calling = new(-3, Incoming: false, "*9400005", "*9400005", PhoneCallState.Calling);
        PhoneView view = PhoneView.For(Idle with { Calls = [calling] }, now: 0);
        Assert.Equal("Phone: calling *9400005", view.Title);
        Assert.Equal(["Calling *9400005…"], view.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up"), view.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call", Enabled: false), view.Call); // one at a time
        Assert.Equal(new PhoneButton(PhoneCommand.Hold, "Hold", Enabled: false), view.Hold);

        Assert.Equal(["*9400005 is ringing…"], PhoneView.For(Idle with { Calls = [calling with { Alerting = true }] }, now: 0).Calls);
    }

    [Fact]
    public void An_answered_call_says_how_long_it_has_lasted_and_the_dial_pad_sends_tones()
    {
        PhoneView view = PhoneView.For(Idle with { Calls = [Talking] }, now: 1_000 + 135_000);
        Assert.Equal("Phone: 400002", view.Title);
        Assert.Equal(["400002 · 2:15"], view.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up"), view.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.Hold, "Hold"), view.Hold);
        Assert.Equal(new PhoneButton(PhoneCommand.Mute, "Mute"), view.Mute);
        Assert.True(view.KeysSendTones);

        Assert.Equal(["400002 · 1:02:03"], PhoneView.For(Idle with { Calls = [Talking] }, now: 1_000 + 3_723_000).Calls);

        PhoneView quiet = PhoneView.For(Idle with { Calls = [Talking with { Sending = null }], Muted = true, CameraOff = true }, now: 1_000);
        Assert.Equal(new PhoneButton(PhoneCommand.Unmute, "Unmute"), quiet.Mute);
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOn, "Camera on"), quiet.Camera);
    }

    [Fact]
    public void A_screen_sent_is_named_and_the_camera_can_be_sent_again()
    {
        PhoneView view = PhoneView.For(Idle with { Calls = [Talking with { Sending = "screen2" }], Screen = "screen2" }, now: 1_000);
        Assert.Equal(["400002 · 0:00 · sending Screen 2"], view.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.SendCamera, "Send the camera"), view.Screen);
        Assert.Equal(new PhoneButton(PhoneCommand.SendCamera, "Stop sending the screen"), PhoneView.For(Idle with { Screen = "screen2", CameraOff = true }, now: 0).Screen);

        Assert.Equal("Screen 1", PhoneView.ScreenLabel("screen1"));
        Assert.Equal("All screens", PhoneView.ScreenLabel("desktop"));
        Assert.Equal("Part of the screen", PhoneView.ScreenLabel("region"));
        Assert.Equal("A window", PhoneView.ScreenLabel("window"));
    }

    [Fact]
    public void A_call_on_hold_can_be_resumed_and_one_the_other_side_holds_says_so()
    {
        PhoneView held = PhoneView.For(Idle with { Calls = [Talking with { OnHold = true, Sending = null }] }, now: 1_000);
        Assert.Equal(["400002 · 0:00 · on hold"], held.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.Resume, "Resume"), held.Hold);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up"), held.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call"), held.Call); // another call can be placed while this one waits
        Assert.Equal(new PhoneButton(PhoneCommand.CallForHelp, "Call for help"), held.Help);
        Assert.False(held.KeysSendTones);

        PhoneView theirs = PhoneView.For(Idle with { Calls = [Talking with { HeldByOther = true, Sending = null }] }, now: 1_000);
        Assert.Equal(["400002 · 0:00 · they put you on hold"], theirs.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.Hold, "Hold"), theirs.Hold);
        Assert.False(theirs.KeysSendTones);
    }

    [Fact]
    public void A_second_call_waits_and_answering_it_is_offered()
    {
        PhoneView view = PhoneView.For(Idle with { Calls = [Talking, FrontDesk] }, now: 1_000);
        Assert.Equal("Phone: Front desk (400003) is calling", view.Title);
        Assert.Equal(["400002 · 0:00", "Front desk (400003) is calling (waiting)"], view.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.Answer, "Answer"), view.Answer);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up"), view.HangUp);
        Assert.True(view.KeysSendTones);

        // Two answered, one on hold: Hold and Hang up act on the one talked on.
        PhoneView two = PhoneView.For(Idle with { Calls = [Talking with { OnHold = true, Sending = null }, FrontDesk with { State = PhoneCallState.Connected, ConnectedAt = 1_000 }] }, now: 1_000);
        Assert.Equal("Phone: Front desk (400003)", two.Title);
        Assert.Equal(["400002 · 0:00 · on hold", "Front desk (400003) · 0:00"], two.Calls);
        Assert.Equal(new PhoneButton(PhoneCommand.Hold, "Hold"), two.Hold);
        Assert.Equal(new PhoneButton(PhoneCommand.HangUp, "Hang up"), two.HangUp);
        Assert.Equal(new PhoneButton(PhoneCommand.Call, "Call", Enabled: false), two.Call); // every line in use
        Assert.Equal(new PhoneButton(PhoneCommand.CallForHelp, "Call for help", Enabled: false), two.Help);
    }

    [Fact]
    public void How_the_last_call_ended_is_said()
    {
        PhoneCallInfo refused = new(-4, Incoming: false, "5551234", "5551234", PhoneCallState.Ended, Ended: "404 Not Found");
        Assert.Equal(["Call to 5551234: 404 Not Found"], PhoneView.For(Idle with { LastEnded = refused }, now: 0).Calls);
        Assert.Equal(["Missed call from Front desk (400003)"], PhoneView.For(Idle with { LastEnded = FrontDesk with { State = PhoneCallState.Ended, Ended = "missed" } }, now: 0).Calls);
        Assert.Equal(["Call from Front desk (400003): declined"], PhoneView.For(Idle with { LastEnded = FrontDesk with { State = PhoneCallState.Ended, Ended = "declined" } }, now: 0).Calls);

        // Under the calls still going.
        Assert.Equal(["400002 · 0:00", "Call to 5551234: 404 Not Found"], PhoneView.For(Idle with { Calls = [Talking], LastEnded = refused }, now: 1_000).Calls);
    }

    [Fact]
    public void While_a_call_is_answered_and_callers_are_recorded_the_window_says_so()
    {
        const string Recorded = "Callers are heard on Speakers, which is recorded.";
        Assert.Equal(Recorded, PhoneView.For(Idle with { Calls = [Talking] }, now: 1_000, Recorded).Warning);
        Assert.Null(PhoneView.For(Idle with { Calls = [FrontDesk] }, now: 1_000, Recorded).Warning);
        Assert.Null(PhoneView.For(Idle, now: 1_000, Recorded).Warning);
    }

    [Fact]
    public void With_no_camera_on_the_phone_offers_camera_off_and_says_when_it_switched_one_on_or_why_it_could_not()
    {
        // No camera on, but the phone switches one on for a call: Camera off can say no to that beforehand.
        PhoneState none = Idle with { Camera = null, CanTurnCameraOn = true };
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOff, "Camera off"), PhoneView.For(none, now: 0).Camera);
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOn, "Camera on"), PhoneView.For(none with { CameraOff = true }, now: 0).Camera);
        Assert.Null(PhoneView.For(none, now: 0).CameraNotice);

        // Switched on for the call: the window says so, and that it is recorded.
        PhoneView on = PhoneView.For(Idle with { Calls = [Talking], CanTurnCameraOn = true, CameraForCalls = true }, now: 1_000);
        Assert.Equal("The camera is on for the call, and is recorded while it is on.", on.CameraNotice);
        Assert.Equal(new PhoneButton(PhoneCommand.CameraOff, "Camera off"), on.Camera);

        // None could be: the call goes on without video, and the window says why.
        PhoneView without = PhoneView.For(none with { Calls = [Talking with { Sending = null }], CameraProblem = "Webcam cannot be used: another program has it" }, now: 1_000);
        Assert.Equal("No video: Webcam cannot be used: another program has it", without.CameraNotice);
        Assert.Equal(["400002 · 0:00"], without.Calls);
    }
}
