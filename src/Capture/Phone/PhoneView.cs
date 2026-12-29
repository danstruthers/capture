using System.Globalization;
using System.Text;

namespace Capture.Phone;

/// <summary>What a button of the phone window does.</summary>
internal enum PhoneCommand
{
    /// <summary>Calls the number typed.</summary>
    Call,

    /// <summary>Calls the help line (<see cref="PhoneLine.CallForHelp"/>).</summary>
    CallForHelp,

    /// <summary>Ends the call talked on, or cancels the one being placed (<see cref="PhoneState.Current"/>).</summary>
    HangUp,

    /// <summary>Answers the call that rings, holding any other.</summary>
    Answer,

    /// <summary>Turns away the call that rings (486 Busy Here).</summary>
    Decline,

    /// <summary>Puts the call talked on on hold.</summary>
    Hold,

    /// <summary>Takes the call on hold off hold.</summary>
    Resume,

    /// <summary>Sends silence in place of the microphone.</summary>
    Mute,

    /// <summary>Sends the microphone again.</summary>
    Unmute,

    /// <summary>Sends no camera.</summary>
    CameraOff,

    /// <summary>Sends the camera again.</summary>
    CameraOn,

    /// <summary>Offers the cameras, one of which the phone's calls send.</summary>
    ChooseCamera,

    /// <summary>Offers the microphones, one of which the phone's calls send.</summary>
    ChooseMicrophone,

    /// <summary>Offers the screens, one of which is sent in place of the camera.</summary>
    ChooseScreen,

    /// <summary>Stops sending a screen: the camera is sent again, unless it is off.</summary>
    SendCamera,
}

/// <summary>A button of the phone window: what it does, what it says, and whether it can be pressed.</summary>
internal readonly record struct PhoneButton(PhoneCommand Command, string Label, bool Enabled = true)
{
    /// <summary>What is written under it, where there is room for a word or two: its label, unless that is longer.</summary>
    public string Short => Command switch
    {
        PhoneCommand.ChooseScreen => "Screen",
        PhoneCommand.SendCamera => "Stop screen",
        _ => Label,
    };

    /// <summary>Whether something is off, held or sent in place of the camera, which pressing it ends: it is then drawn lit.</summary>
    public bool Lit => Command is PhoneCommand.Unmute or PhoneCommand.CameraOn or PhoneCommand.Resume or PhoneCommand.SendCamera;
}

/// <summary>The other side of the call the window shows, as it is written over their picture.</summary>
/// <param name="Name">Their name, or their number when they have none.</param>
/// <param name="Detail">Their number, if that is not their name, and how the call stands: "400003 · 1:05", "Calling…".</param>
internal sealed record PhoneOther(string Name, string Detail)
{
    /// <summary>The letters that stand for someone where their picture would be, at most two: "FD" for Front desk; none for a number.</summary>
    public static string InitialsOf(string name) => string.Concat(name
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(word => Rune.GetRuneAt(word, 0))
        .Where(Rune.IsLetter)
        .Take(2)
        .Select(letter => Rune.ToUpper(letter, CultureInfo.CurrentCulture)));
}

/// <summary>A call that rings, as the card over everything (<see cref="CallCard"/>) and the phone window's band show it.</summary>
/// <param name="Id">The call's (<see cref="PhoneCallInfo.Id"/>).</param>
/// <param name="Name">Who calls, large: their name, or their number when they have none.</param>
/// <param name="Number">Their number; null when that is all there is to call them, and so their <paramref name="Name"/>.</param>
/// <param name="Notice">What answering does to the call talked on; null when there is none.</param>
internal sealed record PhoneRinging(long Id, string Name, string? Number, string? Notice)
{
    /// <summary>Under their name: "400003 is calling".</summary>
    public string Line => Number is null ? "is calling" : $"{Number} is calling";

    /// <summary>Under their name where there is only one line, as in the phone window's band: what answering does, if anything, or else <see cref="Line"/>.</summary>
    public string OneLine => Notice ?? Line;

    /// <summary>All of it in one line, as a screen reader says it: "Front desk (400003) is calling".</summary>
    public string Title => Number is null ? $"{Name} is calling" : $"{Name} ({Number}) is calling";

    /// <summary>The call that rings, if one does.</summary>
    public static PhoneRinging? For(PhoneState state)
    {
        if (state.Ringing is not { } ringing)
        {
            return null;
        }

        PhoneCallInfo? talking = state.Calls.FirstOrDefault(call => call is { State: PhoneCallState.Connected, OnHold: false });
        return new PhoneRinging(
            ringing.Id,
            ringing.Name,
            ringing.Name == ringing.Number ? null : ringing.Number,
            talking is null ? null : $"Answering puts {talking.Name} on hold.");
    }
}

/// <summary>
/// What the phone window shows for a <see cref="PhoneState"/>: its title, its status line, a line
/// for each call and for the last one that ended, the warning that callers are recorded, and its
/// buttons. Pure, for tests; the phone window draws it.
/// </summary>
/// <param name="Title">The window's title: "Phone", or "Phone: " and the call talked on, or the one that rings.</param>
/// <param name="Status">"400001 · registered": the phone's own number, whether calls can reach it, and Do not disturb.</param>
/// <param name="Calls">A line for each call, in the order they came, then how the last one ended.</param>
/// <param name="Warning">That the other side is recorded (<see cref="Capture.TalkBack.CallerPlayback.Warning"/>), while a call is answered; null otherwise.</param>
/// <param name="Call">Calls the number typed: while no call is being placed or rings, and a line is free.</param>
/// <param name="Help">Calls the help line, when Call could; a call up is put on hold.</param>
/// <param name="HangUp">Ends the call talked on, or the one being placed.</param>
/// <param name="Answer">Answers the call that rings; null while none does.</param>
/// <param name="Decline">Turns that call away; null while none rings.</param>
/// <param name="Hold">Hold or Resume.</param>
/// <param name="Mute">Mute or Unmute.</param>
/// <param name="Camera">Camera off or Camera on.</param>
/// <param name="Screen">Send a screen…, or Send the camera while a screen is sent.</param>
/// <param name="KeysSendTones">Whether the dial pad's keys go to the call talked on as tones, rather than into the number.</param>
/// <param name="CameraNotice">That the phone switched the camera on for the call (so it is recorded), or why there is no video; null otherwise.</param>
internal sealed record PhoneView(
    string Title,
    string Status,
    IReadOnlyList<string> Calls,
    string? Warning,
    PhoneButton Call,
    PhoneButton Help,
    PhoneButton HangUp,
    PhoneButton? Answer,
    PhoneButton? Decline,
    PhoneButton Hold,
    PhoneButton Mute,
    PhoneButton Camera,
    PhoneButton Screen,
    bool KeysSendTones,
    string? CameraNotice = null)
{
    /// <summary>Choose camera…: at any time, where the phone has cameras to choose from.</summary>
    public PhoneButton ChooseCamera { get; init; }

    /// <summary>Choose mic…: at any time.</summary>
    public PhoneButton ChooseMicrophone { get; init; }

    /// <summary>Why the microphone or the camera chosen is not used (<see cref="PhoneState.DeviceProblem"/>); null otherwise.</summary>
    public string? DeviceNotice { get; init; }

    /// <summary>The call that rings; null while none does.</summary>
    public PhoneRinging? Ringing { get; init; }

    /// <summary>Who the call shown (<see cref="PhoneState.Current"/>) is with; null without one.</summary>
    public PhoneOther? Other { get; init; }

    /// <summary>Whether calls can reach the phone: it is registered, and Do not disturb is off.</summary>
    public bool Ready { get; init; }

    /// <summary>A device's name as a menu's text, where an &amp; has to be written twice to be shown.</summary>
    public static string MenuText(string name) => name.Replace("&", "&&", StringComparison.Ordinal);

    /// <summary>The view of <paramref name="state"/> at <paramref name="now"/> (<see cref="Environment.TickCount64"/>), with <paramref name="callersRecorded"/> said while a call is answered.</summary>
    public static PhoneView For(PhoneState state, long now, string? callersRecorded = null)
    {
        PhoneCallInfo? ringing = state.Ringing;
        PhoneCallInfo? current = state.Current;
        PhoneCallInfo? talking = state.Calls.FirstOrDefault(Talking);
        bool answered = state.Calls.Any(call => call.State == PhoneCallState.Connected);

        string title = ringing is not null
            ? $"Phone: {Describe(ringing)} is calling"
            : current switch
            {
                { State: PhoneCallState.Calling } calling => $"Phone: calling {calling.Number}",
                { } call => $"Phone: {Describe(call)}",
                null => "Phone",
            };

        string status = $"{state.Number} · {(state.Registered ? "registered" : "not registered: calls cannot reach it")}{(state.DoNotDisturb ? " · do not disturb" : string.Empty)}";

        var lines = new List<string>();
        foreach (PhoneCallInfo call in state.Calls)
        {
            lines.Add(Line(call, now, waiting: call.State == PhoneCallState.Ringing && answered));
        }

        if (state.LastEnded is { } ended)
        {
            lines.Add(ended.Ended == "missed"
                ? $"Missed call from {Describe(ended)}"
                : $"Call {(ended.Incoming ? "from" : "to")} {Describe(ended)}: {ended.Ended}");
        }

        bool canDial = state.Calls.Count < PhoneLine.MaxCalls && state.Calls.All(call => call.State == PhoneCallState.Connected);
        bool anyHeld = state.Calls.Any(call => call is { State: PhoneCallState.Connected, OnHold: true });
        PhoneButton hold = talking is null && anyHeld
            ? new PhoneButton(PhoneCommand.Resume, "Resume")
            : new PhoneButton(PhoneCommand.Hold, "Hold", Enabled: state.Calls.Any(call => call is { State: PhoneCallState.Connected, OnHold: false }));

        // With no camera on, Camera off still says no beforehand to one the phone would switch on.
        PhoneButton camera = state.Camera is null && !state.CanTurnCameraOn
            ? new PhoneButton(PhoneCommand.CameraOff, "No camera", Enabled: false)
            : state.CameraOff ? new PhoneButton(PhoneCommand.CameraOn, "Camera on") : new PhoneButton(PhoneCommand.CameraOff, "Camera off");
        string? cameraNotice = state.CameraProblem is { } problem ? $"No video: {problem}"
            : state.CameraForCalls ? "The camera is on for the call, and is recorded while it is on."
            : null;
        PhoneButton screen = state.Screen is not null
            ? new PhoneButton(PhoneCommand.SendCamera, state.Camera is null || state.CameraOff ? "Stop sending the screen" : "Send the camera")
            : new PhoneButton(PhoneCommand.ChooseScreen, "Send a screen…", Enabled: state.Screens.Count > 0);

        return new PhoneView(
            title,
            status,
            lines,
            answered ? callersRecorded : null,
            new PhoneButton(PhoneCommand.Call, "Call", Enabled: canDial),
            new PhoneButton(PhoneCommand.CallForHelp, "Call for help", Enabled: canDial),
            new PhoneButton(PhoneCommand.HangUp, "Hang up", Enabled: current is not null),
            ringing is null ? null : new PhoneButton(PhoneCommand.Answer, "Answer"),
            ringing is null ? null : new PhoneButton(PhoneCommand.Decline, "Decline"),
            hold,
            state.Muted ? new PhoneButton(PhoneCommand.Unmute, "Unmute") : new PhoneButton(PhoneCommand.Mute, "Mute", Enabled: answered),
            camera,
            screen,
            talking is not null,
            cameraNotice)
        {
            ChooseCamera = new PhoneButton(PhoneCommand.ChooseCamera, "Choose camera…", Enabled: state.CanTurnCameraOn),
            ChooseMicrophone = new PhoneButton(PhoneCommand.ChooseMicrophone, "Choose mic…"),
            DeviceNotice = state.DeviceProblem,
            Ringing = PhoneRinging.For(state),
            Other = current is null ? null : new PhoneOther(current.Name, Detail(current, now)),
            Ready = state is { Registered: true, DoNotDisturb: false },
        };
    }

    /// <summary>"Screen 1", "All screens", "Part of the screen", "A window": a screen's stream, as the phone window offers it.</summary>
    public static string ScreenLabel(string id) => id switch
    {
        "desktop" => "All screens",
        "region" => "Part of the screen",
        "window" => "A window",
        _ when id.StartsWith("screen", StringComparison.Ordinal) && int.TryParse(id.AsSpan("screen".Length), out int number) => $"Screen {number}",
        _ => id,
    };

    /// <summary>"Front desk (400003)", or the number alone when that is all there is to say.</summary>
    private static string Describe(PhoneCallInfo call) => PhoneCall.Describe(call);

    /// <summary>A call talked on: answered, and held by neither side.</summary>
    private static bool Talking(PhoneCallInfo call) => call is { State: PhoneCallState.Connected, OnHold: false, HeldByOther: false };

    private static string Line(PhoneCallInfo call, long now, bool waiting) => call.State switch
    {
        PhoneCallState.Ringing => $"{Describe(call)} is calling{(waiting ? " (waiting)" : string.Empty)}",
        PhoneCallState.Calling => call.Alerting ? $"{call.Number} is ringing…" : $"Calling {call.Number}…",
        _ => string.Join(" · ", Parts(call, now)),
    };

    private static string Detail(PhoneCallInfo call, long now) => call.State == PhoneCallState.Calling
        ? call.Alerting ? "Ringing…" : "Calling…"
        : string.Join(" · ", (call.Name == call.Number ? [] : new[] { call.Number }).Concat(Standing(call, now)));

    private static IEnumerable<string> Parts(PhoneCallInfo call, long now) => Standing(call, now).Prepend(Describe(call));

    private static IEnumerable<string> Standing(PhoneCallInfo call, long now)
    {
        yield return Duration(TimeSpan.FromMilliseconds(Math.Max(0, now - (call.ConnectedAt ?? now))));
        if (call.OnHold)
        {
            yield return "on hold";
        }
        else if (call.HeldByOther)
        {
            yield return "they put you on hold";
        }
        else if (call.Sending is { } sending && !sending.StartsWith("camera", StringComparison.Ordinal))
        {
            yield return $"sending {ScreenLabel(sending)}";
        }
    }

    /// <summary>"2:15", "1:02:03".</summary>
    private static string Duration(TimeSpan length) => length.TotalHours >= 1
        ? $"{(int)length.TotalHours}:{length.Minutes:00}:{length.Seconds:00}"
        : $"{length.Minutes}:{length.Seconds:00}";
}
