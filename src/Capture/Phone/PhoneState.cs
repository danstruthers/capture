namespace Capture.Phone;

/// <summary>Where a call of the phone is.</summary>
internal enum PhoneCallState
{
    /// <summary>A call to this PC, ringing: it can be answered or declined.</summary>
    Ringing,

    /// <summary>A call from this PC, not answered yet: <see cref="PhoneCallInfo.Alerting"/> once the far end rings or plays something.</summary>
    Calling,

    /// <summary>Answered, either way.</summary>
    Connected,

    /// <summary>Over: <see cref="PhoneCallInfo.Ended"/> says why.</summary>
    Ended,
}

/// <summary>A call of the phone, as the phone window shows it.</summary>
/// <param name="Id">The call's number, which its sound and pictures go by (<see cref="PhoneDevices.Output"/>): negative, so as not to be taken for a viewer's.</param>
/// <param name="Incoming">Whether the other side called.</param>
/// <param name="Number">The other side's number: the caller's SIP user, or the number dialed.</param>
/// <param name="Name">Who the other side is: the name the SIP server gave the caller, or else their number.</param>
/// <param name="State">Where the call is.</param>
/// <param name="Alerting">For a call from this PC: whether the far end rings, or plays early media (an announcement).</param>
/// <param name="OnHold">Whether this PC has put the call on hold.</param>
/// <param name="HeldByOther">Whether the other side has put it on hold.</param>
/// <param name="Sending">The stream whose video the call sends now ("camera", "screen2"); null for none.</param>
/// <param name="ConnectedAt">When it was answered, on <see cref="Environment.TickCount64"/>; null before.</param>
/// <param name="Ended">Why it ended, once it has: "hung up", "declined", "missed", "404 Not Found".</param>
internal sealed record PhoneCallInfo(
    long Id,
    bool Incoming,
    string Number,
    string Name,
    PhoneCallState State,
    bool Alerting = false,
    bool OnHold = false,
    bool HeldByOther = false,
    string? Sending = null,
    long? ConnectedAt = null,
    string? Ended = null);

/// <summary>The phone as a whole, as the phone window and the tray icon show it (<see cref="PhoneLine.State"/>).</summary>
/// <param name="Registered">Whether the SIP server has it registered, so that it can be called.</param>
/// <param name="Number">Its own number: the user it registers as.</param>
/// <param name="DoNotDisturb">Whether calls to it are turned away as busy (calls to watch are not).</param>
/// <param name="Calls">The calls not over, in the order they came: at most <see cref="PhoneLine.MaxCalls"/>.</param>
/// <param name="LastEnded">The call that ended last, until another begins: what the window says about it.</param>
/// <param name="Muted">Whether the microphone is muted: silence is sent in its place.</param>
/// <param name="CameraOff">Whether the camera is off: no video is sent unless a screen is.</param>
/// <param name="Screen">The screen's stream sent instead of the camera; null for the camera.</param>
/// <param name="Camera">The camera's stream, if a camera is captured; null if none is.</param>
/// <param name="Screens">The screens' streams, which can be sent instead of the camera.</param>
/// <param name="CanTurnCameraOn">Whether the phone switches a camera on for a call when none is on (<see cref="PhoneDevices.Camera"/>).</param>
/// <param name="CameraForCalls">Whether the camera is on because the phone switched it on for a call.</param>
/// <param name="CameraProblem">Why no camera could be switched on for the call talked on, which goes on without video; null otherwise.</param>
/// <param name="DeviceProblem">Why the microphone or the camera chosen last is not used; null otherwise.</param>
internal sealed record PhoneState(
    bool Registered,
    string Number,
    bool DoNotDisturb,
    IReadOnlyList<PhoneCallInfo> Calls,
    PhoneCallInfo? LastEnded,
    bool Muted,
    bool CameraOff,
    string? Screen,
    string? Camera,
    IReadOnlyList<string> Screens,
    bool CanTurnCameraOn = false,
    bool CameraForCalls = false,
    string? CameraProblem = null,
    string? DeviceProblem = null)
{
    /// <summary>The call ringing at this PC, if one is.</summary>
    public PhoneCallInfo? Ringing => Calls.FirstOrDefault(call => call.State == PhoneCallState.Ringing);

    /// <summary>
    /// The call that Hang up, Hold, the dial pad and the video act on: one being placed, else the
    /// one answered and not on hold, else the newest one on hold; null if there is none.
    /// </summary>
    public PhoneCallInfo? Current =>
        Calls.FirstOrDefault(call => call.State == PhoneCallState.Calling)
        ?? Calls.FirstOrDefault(call => call.State == PhoneCallState.Connected && !call.OnHold)
        ?? Calls.LastOrDefault(call => call.State == PhoneCallState.Connected);
}
