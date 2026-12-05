using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Capture.Audio;
using Capture.Video;

namespace Capture.Output;

internal enum StreamingState
{
    Stopped,
    Streaming,
    Paused,
}

internal enum VideoMode
{
    /// <summary>H.264 video and G.711 audio over WebRTC.</summary>
    H264,

    /// <summary>JPEG pictures and raw PCM audio over the WebSocket itself.</summary>
    Jpeg,
}

/// <summary>
/// The messages between the capture client and its viewers: their JSON, the binary framing of
/// media on the WebSocket, and the checks on what viewers send. This file is the one definition
/// on this side; the README's "WebSocket protocol" section describes it for people, and
/// src/Capture/wwwroot/protocol.js is the other side: the messages the page builds, and the values
/// of the state it compares against (keep them in step with the enums the state uses, here and
/// beside the code they belong to: PauseReason, RedactionKind, SourceKind and so on).
/// <para>
/// From the capture client: "state" (<see cref="StateMessage"/>, on connect, on every change and
/// once a second), "error" (<see cref="ErrorMessage"/>), "offer" (<see cref="OfferMessage"/>),
/// "close" (<see cref="CloseMessage"/>) and ICE candidates. From a viewer: "select"
/// (<see cref="SelectRequest"/>), "command" (<see cref="CommandRequest"/>), "configure"
/// (<see cref="ConfigureRequest"/>), "redact" (<see cref="RedactRequest"/>), "restart" (<see cref="RestartRequest"/>), and the WebRTC
/// answer and ICE candidates. JSON names are camelCase, and so are enum values ("h264").
/// </para>
/// <para>
/// A WebRTC session is numbered: its offer, its ICE candidates and its close carry the number as
/// "session", and so must the viewer's answer and candidates. Either side ignores signaling for a
/// session other than its current one, so that nothing meant for a session that has been replaced
/// reaches the new one. Only these messages end or start a session; the state does not.
/// </para>
/// <para>
/// Both sides ignore fields they do not know, except that a "configure" request refuses a setting
/// it does not know, so that a mistyped one changes nothing. A message the capture client does not
/// understand gets an error with code "invalid".
/// </para>
/// </summary>
internal static class ViewerProtocol
{
    /// <summary>Binary message type: a JPEG picture of one stream.</summary>
    public const byte PictureMessage = 1;

    /// <summary>Binary message type: 20 ms of 16-bit little-endian PCM, 8 kHz mono.</summary>
    public const byte AudioMessage = 2;

    /// <summary>[type: 1 byte][stream number: 1 byte][timestamp: int64 little-endian, 100 ns units], then the payload.</summary>
    public const int MediaHeaderLength = 10;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, Json);

    /// <param name="request">The "id" of the request this refuses, when the viewer gave one.</param>
    /// <param name="code">For an error that answers no request: what it is about (<see cref="ErrorCodes"/>).</param>
    public static string Error(string message, JsonElement? request = null, string? code = null) => Serialize(new ErrorMessage(message, request, code));

    /// <summary>An ICE candidate of the WebRTC session with this number: the browser's candidate JSON, with "session" added.</summary>
    public static string Candidate(string candidateJson, int session)
    {
        JsonObject candidate = JsonNode.Parse(candidateJson)?.AsObject() ?? throw new ArgumentException("An ICE candidate has to be a JSON object.", nameof(candidateJson));
        candidate["session"] = session;
        return candidate.ToJsonString();
    }

    /// <summary>The "session" of a WebRTC answer or ICE candidate from a viewer; null if it has none.</summary>
    public static int? SessionOf(JsonElement message) =>
        message.TryGetProperty("session", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int session) ? session : null;

    /// <summary>A binary media message: the header, then <paramref name="payload"/>.</summary>
    /// <param name="number">The stream's <see cref="EncodedStream.Number"/> (0-255); 0 for audio.</param>
    public static byte[] MediaMessage(byte type, int number, long timestamp, ReadOnlySpan<byte> payload)
    {
        byte[] message = new byte[MediaHeaderLength + payload.Length];
        message[0] = type;
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)number, 255u, nameof(number));
        message[1] = (byte)number;
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(2), timestamp);
        payload.CopyTo(message.AsSpan(MediaHeaderLength));
        return message;
    }

    /// <summary>The message's "type", or null when it has none (WebRTC answers and ICE candidates are recognised by their fields).</summary>
    public static string? TypeOf(JsonElement message) =>
        message.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    internal static string? GetString(JsonElement message, string name) =>
        message.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>One enum value given by its name ("desktop"): not a number, and not a combination ("separate,desktop").</summary>
    internal static T? ParseName<T>(string? text) where T : struct, Enum =>
        text is not null && !text.Contains(',') && !int.TryParse(text, out _) && Enum.TryParse(text, ignoreCase: true, out T value) && Enum.IsDefined(value)
            ? value
            : null;
}

// ---------------------------------------------------------------------------------------------
// From the capture client
// ---------------------------------------------------------------------------------------------

/// <summary>What the capture client is doing and what it offers.</summary>
internal sealed record StateMessage(
    bool RemoteControl,
    ScreenLayout Layout,
    RecordingInfo Recording,
    StreamingInfo Streaming,
    VideoInfo Video,
    IReadOnlyList<SourceInfo> Sources,
    AudioInfo Audio,
    CameraState Camera,
    PrivacyInfo Privacy)
{
    [JsonPropertyOrder(-1)]
    public string Type => "state";

    /// <summary>The capture client's version, as <c>capture --version</c> prints it.</summary>
    [JsonPropertyOrder(-1)]
    public string Version => AppVersion.Text;
}

/// <param name="Files">The file names (without folder) being written.</param>
/// <param name="Folder">The folder on the capture PC the files are saved in.</param>
/// <param name="Seconds">Recorded so far, pauses included, across all the recording's files.</param>
/// <param name="Problem">Why the last recording stopped by itself (a write error, a full disk); null once a new one starts.</param>
/// <param name="Saved">How many files this run of the capture client has finished: when it changes, a viewer that lists them (GET /recordings) asks again.</param>
/// <param name="PauseReason">Why it is paused (the reason the PAUSED card shows); null unless it is.</param>
internal sealed record RecordingInfo(RecordingState State, IReadOnlyList<string> Files, string Folder, double Seconds, long Bytes, string? Problem, int Saved = 0, PauseReason? PauseReason = null);

/// <summary>The answer to GET /recordings: the files this run of the capture client has recorded, newest first.</summary>
/// <param name="Folder">Where they are saved, on the capture PC.</param>
internal sealed record RecordingsList(string Folder, IReadOnlyList<RecordingFileInfo> Files);

/// <param name="Id">For downloading it: GET /recordings/{Id}.</param>
/// <param name="Name">The file name, without its folder.</param>
/// <param name="Bytes">Its size now.</param>
/// <param name="Finished">Whether it is complete. Only complete files can be downloaded.</param>
internal sealed record RecordingFileInfo(int Id, string Name, long Bytes, DateTimeOffset Started, bool Finished);

/// <param name="Viewers">Clients being sent media right now.</param>
/// <param name="Clients">Clients connected.</param>
internal sealed record StreamingInfo(StreamingState State, int Viewers, int Clients);

/// <param name="BitrateKbps">The H.264 bit rate set for every stream; null when each stream's is worked out from its size and frame rate (each source says what it is).</param>
internal sealed record VideoInfo(VideoMode Mode, int FrameRate, int JpegQuality, int? BitrateKbps = null);

/// <summary>One video stream: a screen, the whole desktop, or the camera.</summary>
/// <param name="Id">"screen1", "screen2", ..., "desktop" or "camera".</param>
/// <param name="Number">Identifies the stream in binary messages: the screen number, 0 for the desktop, 100 for the camera.</param>
/// <param name="Name">"Screen 1", "Desktop", or the camera's name.</param>
/// <param name="Screens">The numbers of the screens it shows (none for the camera).</param>
/// <param name="Left">Position and size on the desktop, in pixels; for the camera, 0, 0 and its picture size.</param>
/// <param name="VideoWidth">The encoded size (smaller when scaled down).</param>
/// <param name="FrameRate">The frame rate it is captured and encoded at.</param>
/// <param name="Capturing">Whether anything uses it, so that it is being captured.</param>
/// <param name="Viewers">Clients receiving it.</param>
/// <param name="Capture">How it is read: "DXGI desktop duplication", "GDI", or "camera, NV12 1920x1080 at 30 fps".</param>
/// <param name="Hardware">Whether the encoder is a hardware one.</param>
/// <param name="Problem">Why its pictures are missing, frozen or wrong ("the PC is locked or showing a secure prompt"); null when they are fine.</param>
/// <param name="Monitor">For a screen, the name of the monitor showing it ("DELL U2720Q"), when Windows has one.</param>
internal sealed record SourceInfo(
    string Id,
    int Number,
    SourceKind Kind,
    string Name,
    IReadOnlyList<int> Screens,
    bool Primary,
    int Left,
    int Top,
    int Width,
    int Height,
    int VideoWidth,
    int VideoHeight,
    int FrameRate,
    int BitrateKbps,
    bool Capturing,
    int Viewers,
    string Capture,
    string Encoder,
    bool Hardware,
    string? Problem,
    string? Monitor = null);

/// <param name="Source">"microphone", "desktop", "both" or "none" when the selection is just Windows' default devices; otherwise "devices".</param>
/// <param name="Selected">The entries being recorded: device ids, "default-input", "default-output".</param>
internal sealed record AudioInfo(bool Enabled, string Source, IReadOnlyList<string> Selected, int SampleRate, IReadOnlyList<AudioDeviceEntry> Devices)
{
    public static AudioInfo Off { get; } = new(false, "none", [], StreamFormat.SampleRate, []);
}

/// <summary>The camera: which one is captured, if any, and which ones there are.</summary>
/// <param name="Selected">The id of the camera being captured; null when none is.</param>
/// <param name="FrameRate">The camera's frame rate, separate from the screens'.</param>
/// <param name="Mode">How the camera runs, for display: "NV12 1920x1080 at 30 fps".</param>
/// <param name="Problem">Why the camera is not delivering pictures, or why the last one asked for could not be used.</param>
internal sealed record CameraState(string? Selected, int FrameRate, string? Mode, string? Problem, IReadOnlyList<CameraEntry> Devices);

/// <param name="Id">What to send as "camera" in a configure request to capture it.</param>
internal sealed record CameraEntry(string Id, string Name, bool Selected);

/// <summary>What is kept out of the capture apart from pausing the recording (see <see cref="Capture.Privacy"/>).</summary>
/// <param name="Redactions">The areas of the screens hidden, in desktop pixels (as the sources' left, top, width and height are): those set in the options (--redact) first, then the others, oldest first. They are painted in this order.</param>
/// <param name="Screens">The screens paused on their own, by number.</param>
/// <param name="Camera">Why the camera is paused on its own; null if it is not.</param>
/// <param name="Microphone">Why the recording devices are paused on their own; null if they are not.</param>
/// <param name="Speakers">Why the playback devices are paused on their own; null if they are not.</param>
/// <param name="Audio">What the redactions do to the sound now: "none", "mute" or "garble" (muting wins over garbling).</param>
internal sealed record PrivacyInfo(
    IReadOnlyList<Redaction> Redactions,
    IReadOnlyList<PausedScreen> Screens,
    PauseReason? Camera,
    PauseReason? Microphone,
    PauseReason? Speakers,
    RedactionAudio Audio)
{
    public static PrivacyInfo None { get; } = new([], [], null, null, null, RedactionAudio.None);
}

internal enum AudioDeviceStatus
{
    /// <summary>Not selected, and not recorded through the default-device entry either.</summary>
    Off,

    /// <summary>Selected; nothing is being recorded or watched, so it is not open.</summary>
    Idle,

    /// <summary>Selected and being opened.</summary>
    Starting,

    /// <summary>Being recorded.</summary>
    Capturing,

    /// <summary>Selected but cannot be recorded; the entry's problem says why.</summary>
    Unavailable,
}

/// <summary>One choice in the audio device list.</summary>
/// <param name="Id">The Windows endpoint ID, or "default-input" / "default-output" for the entries that stand for Windows' default devices.</param>
/// <param name="Device">For the default-device entries: the name of the device they stand for now.</param>
/// <param name="IsDefault">Whether it is Windows' default device of its kind.</param>
/// <param name="Present">Whether it is connected (for a default-device entry: whether there is a default device).</param>
/// <param name="Format">What the device delivers, while it is recorded.</param>
internal sealed record AudioDeviceEntry(
    string Id,
    AudioDeviceKind Kind,
    string Name,
    string? Device,
    [property: JsonPropertyName("default")] bool IsDefault,
    bool Present,
    bool Selected,
    AudioDeviceStatus Status,
    string? Problem,
    string? Format);

/// <summary>A request was refused or failed, or something went wrong that the viewer should know about.</summary>
/// <param name="Request">The "id" the viewer gave the request, if it gave one.</param>
/// <param name="Code">What kind of error it is (<see cref="ErrorCodes"/>), whether or not it answers a request: "invalid" for a message the capture client could not understand, also when it had an "id". Null for a request that was understood and then refused, or failed.</param>
internal sealed record ErrorMessage(string Message, JsonElement? Request, string? Code)
{
    [JsonPropertyOrder(-1)]
    public string Type => "error";
}

/// <summary>The "code" of an error that answers no request.</summary>
internal static class ErrorCodes
{
    /// <summary>A WebRTC session could not be set up; the viewer may ask for another ("restart").</summary>
    public const string WebRtc = "webrtc";

    /// <summary>
    /// A message from the viewer that this capture client does not understand: not JSON, no type or one
    /// it does not know, or a field it cannot take. It answers the message's "id", if it had one.
    /// </summary>
    public const string Invalid = "invalid";

    /// <summary>
    /// The connection is not accepted (no token or the wrong one, too many clients); the capture
    /// client closes it straight after. Trying again with the same address will not help.
    /// </summary>
    public const string Refused = "refused";
}

/// <summary>A WebRTC offer (H.264 mode).</summary>
/// <param name="Session">
/// Numbers this viewer's WebRTC sessions, counting up from 1. The answer and ICE candidates echo
/// it, so that ones meant for an earlier session are told apart and ignored.
/// </param>
/// <param name="Sources">Which stream each video section carries, by the section's media id (mid).</param>
internal sealed record OfferMessage(int Session, string Sdp, IReadOnlyDictionary<string, string> Sources)
{
    [JsonPropertyOrder(-1)]
    public string Type => "offer";
}

/// <summary>The capture client ended a WebRTC session: the viewer closes its side of it.</summary>
/// <param name="Reason">For people: "streaming stopped", "the connection failed".</param>
/// <param name="Failed">Whether it ended because it failed; the viewer may then ask for another ("restart").</param>
internal sealed record CloseMessage(int Session, string Reason, bool Failed)
{
    [JsonPropertyOrder(-1)]
    public string Type => "close";
}

// ---------------------------------------------------------------------------------------------
// From a viewer
// ---------------------------------------------------------------------------------------------

/// <summary>{"type":"select","sources":["screen1",...],"audio":true,"video":"jpeg"}: what one viewer wants to be sent.</summary>
/// <param name="Sources">Stream ids; null (no "sources") means every stream.</param>
/// <param name="Audio">Whether to send the sound; without "audio", it is sent.</param>
/// <param name="Video">
/// How this viewer gets its video, whatever the others do: H.264 over WebRTC, or JPEG pictures over
/// the WebSocket. Null (no "video", or null) follows the capture client's video mode.
/// </param>
internal sealed record SelectRequest(IReadOnlySet<string>? Sources, bool Audio, VideoMode? Video = null)
{
    /// <summary>Throws <see cref="RefusedException"/> if "sources" is not a list of stream ids, "audio" not true or false, or "video" not "h264", "jpeg" or null.</summary>
    public static SelectRequest Parse(JsonElement message)
    {
        HashSet<string>? sources = null;
        if (message.TryGetProperty("sources", out JsonElement list))
        {
            sources = list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                ? [.. list.EnumerateArray().Select(item => item.GetString()!)]
                : throw new RefusedException("select: sources has to be a list of the state's stream ids.");
        }

        bool audio = true;
        if (message.TryGetProperty("audio", out JsonElement value))
        {
            audio = value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new RefusedException("select: audio has to be true or false."),
            };
        }

        VideoMode? video = message.TryGetProperty("video", out JsonElement mode) ? ParseVideoMode(mode) : null;
        return new SelectRequest(sources, audio, video);
    }

    /// <summary>"h264", "jpeg", or null for the capture client's own mode; also what ?video= says.</summary>
    public static VideoMode? ParseVideoMode(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => ParseVideoMode(value.GetString()),
        _ => throw new RefusedException("select: video has to be \"h264\", \"jpeg\" or null."),
    };

    public static VideoMode? ParseVideoMode(string? text) => text switch
    {
        null or "" => null,
        "h264" => VideoMode.H264,
        "jpeg" => VideoMode.Jpeg,
        _ => throw new RefusedException("select: video has to be \"h264\", \"jpeg\" or null."),
    };
}

/// <summary>
/// {"type":"restart","session":3}: the viewer's WebRTC session failed on its side, or the capture
/// client said it ended because it failed; the viewer asks for a new one. Allowed without remote
/// control: it only concerns this viewer.
/// </summary>
/// <param name="Session">The session that failed. A request about an earlier session than the current one is ignored: the new one is already on its way.</param>
internal sealed record RestartRequest(int? Session)
{
    public static RestartRequest Parse(JsonElement message) => new(ViewerProtocol.SessionOf(message));
}

internal enum CommandTarget
{
    Recording,
    Streaming,

    /// <summary>One screen ("screen": its number), paused on its own.</summary>
    Screen,

    /// <summary>The camera, paused on its own.</summary>
    Camera,

    /// <summary>Every recording device being recorded, paused on its own.</summary>
    Microphone,

    /// <summary>Every playback device being recorded, paused on its own.</summary>
    Speakers,
}

internal enum CommandAction
{
    Start,
    Stop,
    Pause,
    Resume,
}

/// <summary>
/// {"type":"command","target":"recording","action":"start"}; pausing can say why:
/// {"type":"command","target":"recording","action":"pause","reason":"pci"}. Besides the recording
/// and streaming, one screen, the camera, the microphones or the speakers can be paused and resumed
/// on their own: {"type":"command","target":"screen","screen":2,"action":"pause","reason":"pci"},
/// {"type":"command","target":"microphone","action":"pause"}.
/// </summary>
/// <param name="Reason">Why to pause; null for <see cref="PauseReason.Manual"/>.</param>
/// <param name="Screen">For the target "screen": its number, as in the sources' screens.</param>
internal sealed record CommandRequest(CommandTarget Target, CommandAction Action, PauseReason? Reason = null, int? Screen = null)
{
    /// <summary>Throws <see cref="RefusedException"/> if the message is not a command this capture client knows.</summary>
    public static CommandRequest Parse(JsonElement message)
    {
        string? target = ViewerProtocol.GetString(message, "target");
        string? action = ViewerProtocol.GetString(message, "action");
        if (ViewerProtocol.ParseName<CommandTarget>(target) is not { } t || ViewerProtocol.ParseName<CommandAction>(action) is not { } a)
        {
            throw new RefusedException($"'{action} {target}' is not a command this capture client knows.");
        }

        if (t is not (CommandTarget.Recording or CommandTarget.Streaming) && a is not (CommandAction.Pause or CommandAction.Resume))
        {
            throw new RefusedException($"The {target} can only be paused and resumed.");
        }

        int? screen = null;
        if (t == CommandTarget.Screen)
        {
            screen = message.TryGetProperty("screen", out JsonElement number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out int n) && n >= 1
                ? n
                : throw new RefusedException("Pausing a screen needs \"screen\": its number, as in the sources' screens.");
        }

        if (!message.TryGetProperty("reason", out JsonElement given) || given.ValueKind == JsonValueKind.Null)
        {
            return new CommandRequest(t, a, Screen: screen);
        }

        if (a != CommandAction.Pause || t == CommandTarget.Streaming)
        {
            throw new RefusedException("Only pausing takes a reason, and pausing streaming does not.");
        }

        string reasons = string.Join(", ", Enum.GetNames<PauseReason>().Select(name => name.ToLowerInvariant()));
        return given.ValueKind == JsonValueKind.String && ViewerProtocol.ParseName<PauseReason>(given.GetString()) is { } reason
            ? new CommandRequest(t, a, reason, screen)
            : throw new RefusedException($"The reason for a pause has to be one of: {reasons}.");
    }

    public override string ToString() =>
        $"{Action.ToString().ToLowerInvariant()} {(Target == CommandTarget.Screen ? $"screen {Screen}" : Target.ToString().ToLowerInvariant())}{(Reason is { } reason ? $" ({reason.Label()})" : string.Empty)}";
}

internal enum RedactAction
{
    Add,
    Update,
    Remove,
    Clear,
}

/// <summary>
/// Hides an area of the screens, or stops:
/// {"type":"redact","action":"add","kind":"pci","left":100,"top":80,"width":400,"height":120}.
/// The area is in desktop pixels, as the sources' are; with "screen" (a screen's number) it is
/// relative to that screen's top-left corner, and without left, top, width and height it is that
/// whole screen; "screen":"all" is every screen captured. "kind" is what it hides: "pci" or
/// "sensitive" mute or garble the sound while it is there ("audio": "mute", the default, or
/// "garble"), "display" leaves it alone. "video" is "blank" (the default, in "color": "black",
/// "white" or "gray") or "blur". "update" moves or resizes one, or changes any of that
/// ({"type":"redact","action":"update","redaction":3,"left":...}); "remove" ends one
/// ({"type":"redact","action":"remove","redaction":3}); "clear" ends them all, but for those set in
/// the capture client's options. "redaction" is an id from the state's privacy.redactions.
/// </summary>
/// <param name="Redaction">The redaction to update or remove.</param>
/// <param name="Area">The area as given: relative to <paramref name="Screen"/> when there is one. For update, null to leave it where it is (unless a screen is given).</param>
/// <param name="Screen">The screen the area is on, or (without an area) the screen to cover; <see cref="RedactionPlace.AllScreens"/> for every screen.</param>
/// <param name="Kind">For add, what it hides (required); for update, null to leave it.</param>
/// <param name="Video">How it hides the area; null for blank (add) or to leave it (update).</param>
/// <param name="Color">A blank one's colour; null for black (add) or to leave it (update).</param>
/// <param name="Audio">What it does to the sound (pci and sensitive only); null for mute (add) or to leave it (update).</param>
internal sealed record RedactRequest(
    RedactAction Action,
    int? Redaction = null,
    DesktopRect? Area = null,
    int? Screen = null,
    RedactionKind? Kind = null,
    RedactionVideo? Video = null,
    RedactionColor? Color = null,
    RedactionAudio? Audio = null)
{
    private static readonly string[] AreaFields = ["left", "top", "width", "height"];

    /// <summary>Throws <see cref="RefusedException"/> if the message is not a redact request this capture client knows.</summary>
    public static RedactRequest Parse(JsonElement message)
    {
        string? action = ViewerProtocol.GetString(message, "action");
        if (ViewerProtocol.ParseName<RedactAction>(action) is not { } a)
        {
            throw new RefusedException("redact: action has to be add, update, remove or clear.");
        }

        int? redaction = WholeNumber(message, "redaction", "redact: redaction has to be the id of one of the state's privacy.redactions.");
        int? screen = message.TryGetProperty("screen", out JsonElement all) && all.ValueKind == JsonValueKind.String && all.GetString() == "all"
            ? RedactionPlace.AllScreens
            : WholeNumber(message, "screen", "redact: screen has to be a screen's number, as in the sources' screens, or \"all\".");
        if (screen is <= 0 and not RedactionPlace.AllScreens || (screen == RedactionPlace.AllScreens && all.ValueKind == JsonValueKind.Number))
        {
            throw new RefusedException("redact: screen has to be a screen's number, as in the sources' screens, or \"all\".");
        }

        RedactionKind? kind = Name<RedactionKind>(message, "kind", "redact: kind has to be pci, sensitive or display.");
        RedactionVideo? video = Name<RedactionVideo>(message, "video", "redact: video has to be blank or blur.");
        RedactionColor? color = Name<RedactionColor>(message, "color", "redact: color has to be black, white or gray.");
        RedactionAudio? audio = Name<RedactionAudio>(message, "audio", "redact: audio has to be mute or garble (or none, for a display redaction).");
        bool styled = video is not null || color is not null || audio is not null;

        DesktopRect? area = ParseArea(message);
        bool placed = area is not null || screen is not null;
        return a switch
        {
            RedactAction.Add when !placed => throw new RefusedException("redact: add needs the area (left, top, width and height, in desktop pixels), a screen, or both."),
            RedactAction.Add when kind is null => throw new RefusedException("redact: add needs the kind: pci or sensitive (which mute the sound), or display."),
            RedactAction.Add => new RedactRequest(a, null, area, screen, kind, video, color, audio),
            RedactAction.Update when redaction is null => throw new RefusedException("redact: update needs the redaction's id."),
            RedactAction.Update when !placed && kind is null && !styled => throw new RefusedException("redact: update needs a new area, a screen, a kind, a video, a color or an audio."),
            RedactAction.Update => new RedactRequest(a, redaction, area, screen, kind, video, color, audio),
            RedactAction.Remove when redaction is null => throw new RefusedException("redact: remove needs the redaction's id."),
            RedactAction.Remove => new RedactRequest(a, redaction),
            _ => new RedactRequest(a),
        };
    }

    private static T? Name<T>(JsonElement message, string name, string refusal) where T : struct, Enum =>
        !message.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null ? null
            : (value.ValueKind == JsonValueKind.String ? ViewerProtocol.ParseName<T>(value.GetString()) : null) ?? throw new RefusedException(refusal);

    private static int? WholeNumber(JsonElement message, string name, string refusal) =>
        !message.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null ? null
            : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number
            : throw new RefusedException(refusal);

    /// <summary>The area, if the message gives one: all four of left, top, width and height, whole numbers, the size at least 1.</summary>
    private static DesktopRect? ParseArea(JsonElement message)
    {
        int given = AreaFields.Count(field => message.TryGetProperty(field, out JsonElement value) && value.ValueKind != JsonValueKind.Null);
        if (given == 0)
        {
            return null;
        }

        int[] values = new int[AreaFields.Length];
        for (int i = 0; i < AreaFields.Length; i++)
        {
            values[i] = message.TryGetProperty(AreaFields[i], out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
                ? number
                : throw new RefusedException("redact: the area needs left, top, width and height, each a whole number of pixels.");
        }

        return values[2] > 0 && values[3] > 0
            ? new DesktopRect(values[0], values[1], values[2], values[3])
            : throw new RefusedException("redact: width and height have to be more than 0.");
    }

    public override string ToString()
    {
        string where = (Area, Screen) switch
        {
            (null, null) => string.Empty,
            (null, RedactionPlace.AllScreens) => " every screen",
            (null, { } screen) => $" all of screen {screen}",
            ({ } area, null) => $" {area}",
            ({ } area, { } screen) => $" {area} on screen {screen}",
        };
        string[] how = [.. new object?[] { Kind, Video, Video == RedactionVideo.Blur ? null : Color, Audio }.OfType<object>().Select(part => part.ToString()!.ToLowerInvariant())];
        string kind = how.Length > 0 ? $" ({string.Join(", ", how)})" : string.Empty;
        return Action switch
        {
            RedactAction.Add => $"redact{where}{kind}",
            RedactAction.Update => $"redaction {Redaction}:{where}{kind}",
            RedactAction.Remove => $"stop redaction {Redaction}",
            _ => "stop every redaction",
        };
    }
}

/// <summary>
/// {"type":"configure", ...settings}: the settings to change; a setting that is null stays as it
/// is. "audioSource" (microphone, desktop, both, none) is shorthand for <see cref="AudioDevices"/>.
/// </summary>
internal sealed record ConfigureRequest
{
    /// <summary>The value of <see cref="Camera"/> that switches the camera off.</summary>
    public const string NoCamera = "none";

    /// <summary>The screens' frame rate.</summary>
    public int? FrameRate { get; init; }

    /// <summary>The id of the camera to capture (from the state's camera.devices), or <see cref="NoCamera"/>.</summary>
    public string? Camera { get; init; }

    public int? CameraFrameRate { get; init; }

    public VideoMode? VideoMode { get; init; }

    public ScreenLayout? Layout { get; init; }

    /// <summary>Exactly the audio entries to record.</summary>
    public IReadOnlyList<string>? AudioDevices { get; init; }

    /// <summary>The H.264 bit rate of every stream, in kbit/s; <see cref="AutomaticBitrate"/> to work it out from each stream's size and frame rate.</summary>
    public int? BitrateKbps { get; init; }

    /// <summary>The value of <see cref="BitrateKbps"/> that lets each stream's bit rate follow its size and frame rate.</summary>
    public const int AutomaticBitrate = 0;

    /// <summary>The bit rates a viewer may ask for, in kbit/s: as --bitrate allows.</summary>
    public const int MinBitrateKbps = 100;

    public const int MaxBitrateKbps = 100_000;

    /// <summary>The JPEG pictures' quality, 1-100.</summary>
    public int? JpegQuality { get; init; }

    public bool IsEmpty =>
        FrameRate is null && Camera is null && CameraFrameRate is null && VideoMode is null && Layout is null && AudioDevices is null && BitrateKbps is null && JpegQuality is null;

    /// <summary>
    /// Reads and checks every setting; throws <see cref="RefusedException"/>, saying what is wrong,
    /// if any is unknown or not valid. So a request with a mistake in it changes nothing.
    /// </summary>
    public static ConfigureRequest Parse(JsonElement message)
    {
        var request = new ConfigureRequest();
        foreach (JsonProperty setting in message.EnumerateObject())
        {
            JsonElement value = setting.Value;
            request = setting.Name switch
            {
                "type" or "id" => request, // the message's envelope, not settings
                "frameRate" => request with { FrameRate = FrameRateOf(value, "The frame rate") },
                "cameraFrameRate" => request with { CameraFrameRate = FrameRateOf(value, "The camera's frame rate") },
                "camera" => request with
                {
                    // An id, or "none" (also false or null) for no camera.
                    Camera = value.ValueKind is JsonValueKind.False or JsonValueKind.Null ? NoCamera
                        : Text(value) is { Length: > 0 } id ? id
                        : throw new RefusedException("camera has to be the id of one of the state's camera.devices, or \"none\"."),
                },
                "videoMode" => request with
                {
                    VideoMode = ViewerProtocol.ParseName<VideoMode>(Text(value)) ?? throw new RefusedException("The video mode has to be h264 or jpeg."),
                },
                "layout" => request with
                {
                    Layout = ViewerProtocol.ParseName<ScreenLayout>(Text(value)) ?? throw new RefusedException("The layout has to be separate or desktop."),
                },
                "audioSource" => request with
                {
                    AudioDevices = AudioSelection.For(ViewerProtocol.ParseName<AudioSourceKind>(Text(value))
                        ?? throw new RefusedException("The audio source has to be microphone, desktop, both or none.")),
                },
                "audioDevices" => request with
                {
                    AudioDevices = value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(entry => entry.ValueKind == JsonValueKind.String)
                        ? [.. value.EnumerateArray().Select(entry => entry.GetString()!)]
                        : throw new RefusedException("audioDevices has to be a list of the ids in the state's audio.devices."),
                },
                "bitrateKbps" => request with
                {
                    BitrateKbps = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int kbps) && (kbps == AutomaticBitrate || kbps is >= MinBitrateKbps and <= MaxBitrateKbps)
                        ? kbps
                        : throw new RefusedException($"bitrateKbps has to be a whole number from {MinBitrateKbps} to {MaxBitrateKbps}, or {AutomaticBitrate} for automatic."),
                },
                "jpegQuality" => request with
                {
                    JpegQuality = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int quality) && quality is >= 1 and <= 100
                        ? quality
                        : throw new RefusedException("jpegQuality has to be a whole number from 1 to 100."),
                },
                _ => throw new RefusedException($"'{setting.Name}' is not a setting this capture client knows."),
            };
        }

        return request;
    }

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int FrameRateOf(JsonElement value, string what) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int fps) && fps is >= VideoSettings.MinFps and <= VideoSettings.MaxFps
            ? fps
            : throw new RefusedException($"{what} has to be a whole number from {VideoSettings.MinFps} to {VideoSettings.MaxFps}.");
}
