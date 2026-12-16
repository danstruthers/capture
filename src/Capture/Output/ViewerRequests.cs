using System.Text.Json;
using Capture.Audio;
using Capture.Video;

namespace Capture.Output;

// The messages viewers send the capture client (see ViewerProtocol), read and checked:
// ViewerRequest.Read reads one, by its type.

/// <summary>
/// A message from a viewer, read (<see cref="Read"/>): a request, or WebRTC signaling. Control
/// requests (<see cref="ControlRequest"/>) need remote control; the others concern only the viewer
/// that sends them.
/// </summary>
internal abstract record ViewerRequest
{
    /// <summary>
    /// Reads a message from its JSON text, by its "type" (WebRTC answers and ICE candidates by their
    /// fields). <paramref name="id"/> is its "id", if it has one, as soon as that is known, so that
    /// a message that is refused is still answered by it. Throws <see cref="JsonException"/> for
    /// text that is not JSON, and <see cref="RefusedException"/>, saying why, for a message that is
    /// not one this capture client knows, or has a field that is not valid.
    /// </summary>
    public static ViewerRequest Read(string json, out JsonElement? id)
    {
        id = null;
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement message = document.RootElement;
        if (message.ValueKind != JsonValueKind.Object)
        {
            throw new RefusedException("A message has to be a JSON object.");
        }

        id = message.TryGetProperty("id", out JsonElement given) ? given.Clone() : null;
        string? type = ViewerProtocol.TypeOf(message);
        return type switch
        {
            "select" => SelectRequest.Parse(message),
            "command" => CommandRequest.Parse(message),
            "configure" => ConfigureRequest.Parse(message),
            "redact" => RedactRequest.Parse(message),
            "restart" => RestartRequest.Parse(message),
            _ when message.TryGetProperty("candidate", out JsonElement candidate) =>
                new IceCandidateMessage(ViewerProtocol.SessionOf(message), candidate.ValueKind == JsonValueKind.String ? candidate.GetString() : null, json),
            "answer" when message.TryGetProperty("sdp", out _) => new AnswerMessage(ViewerProtocol.SessionOf(message), json),
            null => throw new RefusedException("The message has no type."),
            _ => throw new RefusedException($"'{type}' is not a message type this capture client knows."),
        };
    }
}

/// <summary>
/// A request that changes the capture: "command", "configure" or "redact". Only a viewer allowed
/// to control the capture may send one, as may <see cref="ControlEndpoint"/> and
/// <see cref="ControlPipe"/>; <see cref="ControlRequests"/> carries it out.
/// </summary>
internal abstract record ControlRequest : ViewerRequest;

/// <summary>The viewer's WebRTC answer to an offer: the browser's JSON ("type":"answer" and "sdp"), with the "session" it answers.</summary>
internal sealed record AnswerMessage(int? Session, string Json) : ViewerRequest;

/// <summary>One of the viewer's ICE candidates: the browser's JSON, with the "session" it is for. An empty candidate is the browser's end-of-candidates marker.</summary>
internal sealed record IceCandidateMessage(int? Session, string? Candidate, string Json) : ViewerRequest;

/// <summary>{"type":"select","sources":["screen1",...],"audio":true,"video":"jpeg","maxFps":1}: what one viewer wants to be sent.</summary>
/// <param name="Sources">Stream ids; null (no "sources") means every stream.</param>
/// <param name="Audio">Whether to send the sound; without "audio", it is sent.</param>
/// <param name="Video">
/// How this viewer gets its video, whatever the others do: H.264 or VP8 over WebRTC, or JPEG
/// pictures over the WebSocket. Null (no "video", or null) follows the capture client's video mode.
/// </param>
/// <param name="MaxFps">
/// The most JPEG pictures of each stream this viewer wants a second, from 0.1 to 60 (an overview of
/// several PCs wants one, say): it gets the newest picture each time, and none in between. Null (no
/// "maxFps", or null) for every picture the capture client makes. H.264 over WebRTC is not limited.
/// </param>
/// <param name="TalkBack">
/// What the viewer sends back over WebRTC ("talkBack": {"audio": true, "video": true}): its
/// microphone, its camera, or both, played and shown at the capture PC. Nothing without
/// "talkBack", or with null. A change gets the viewer a new WebRTC session that takes it.
/// </param>
internal sealed record SelectRequest(IReadOnlySet<string>? Sources, bool Audio, VideoMode? Video = null, double? MaxFps = null, TalkBackRequest TalkBack = default) : ViewerRequest
{
    /// <summary>Throws <see cref="RefusedException"/> if "sources" is not a list of stream ids, "audio" not true or false, "video" not "h264", "vp8", "jpeg" or null, "maxFps" not a number from 0.1 to 60, or "talkBack" not an object of two true or false.</summary>
    public static SelectRequest Parse(JsonElement message)
    {
        // Without "sources" a viewer gets every stream, so a null (meant as "none", perhaps) is
        // refused here rather than read as not given, as it is elsewhere.
        const string sourcesRefusal = "select: sources has to be a list of the state's stream ids.";
        if (message.TryGetProperty("sources", out JsonElement given) && given.ValueKind == JsonValueKind.Null)
        {
            throw new RefusedException(sourcesRefusal);
        }

        string[]? sources = JsonFields.Strings(JsonFields.Get(message, "sources"), sourcesRefusal);
        bool audio = JsonFields.Bool(JsonFields.Get(message, "audio"), "select: audio has to be true or false.") ?? true;
        VideoMode? video = JsonFields.Get(message, "video") switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } mode => ParseVideoMode(mode.GetString()),
            _ => throw VideoModeRefused(),
        };
        double? maxFps = JsonFields.Number(JsonFields.Get(message, "maxFps"), "select: maxFps has to be a number from 0.1 to 60, or null for every picture.", 0.1, 60);
        const string talkBackRefusal = """select: talkBack has to be {"audio": true or false, "video": true or false}, or null for none.""";
        TalkBackRequest talkBack = JsonFields.Get(message, "talkBack") switch
        {
            null => default,
            { ValueKind: JsonValueKind.Object } sends => new TalkBackRequest(
                JsonFields.Bool(JsonFields.Get(sends, "audio"), talkBackRefusal) ?? false,
                JsonFields.Bool(JsonFields.Get(sends, "video"), talkBackRefusal) ?? false),
            _ => throw new RefusedException(talkBackRefusal),
        };
        return new SelectRequest(sources?.ToHashSet(), audio, video, maxFps, talkBack);
    }

    /// <summary>"h264", "vp8", "jpeg" (in any letter case), or null or empty for the capture client's own mode.</summary>
    public static VideoMode? ParseVideoMode(string? text) =>
        string.IsNullOrEmpty(text) ? null : EnumNames.Parse<VideoMode>(text) ?? throw VideoModeRefused();

    private static RefusedException VideoModeRefused() => new($"video has to be {EnumNames.List<VideoMode>()}, or null for the capture client's own.");
}

/// <summary>What a viewer sends back over WebRTC, to be played and shown at the capture PC (select's "talkBack").</summary>
/// <param name="Audio">Its microphone.</param>
/// <param name="Video">Its camera.</param>
internal readonly record struct TalkBackRequest(bool Audio, bool Video)
{
    /// <summary>Whether it sends anything back.</summary>
    public bool Any => Audio || Video;

    /// <summary>"its microphone and camera", for the log.</summary>
    public override string ToString() => (Audio, Video) switch
    {
        (true, true) => "its microphone and camera",
        (true, false) => "its microphone",
        (false, true) => "its camera",
        _ => "nothing",
    };
}

/// <summary>
/// {"type":"restart","session":3}: the viewer's WebRTC session failed on its side, or the capture
/// client said it ended because it failed; the viewer asks for a new one. Allowed without remote
/// control: it only concerns this viewer.
/// </summary>
/// <param name="Session">The session that failed. A request about an earlier session than the current one is ignored: the new one is already on its way.</param>
internal sealed record RestartRequest(int? Session) : ViewerRequest
{
    /// <summary>Reads the request; a missing or unreadable "session" leaves <see cref="Session"/> null.</summary>
    public static RestartRequest Parse(JsonElement message) => new(ViewerProtocol.SessionOf(message));
}

/// <summary>What a command acts on ("target").</summary>
internal enum CommandTarget
{
    /// <summary>The recording: every stream's files.</summary>
    Recording,

    /// <summary>Sending media to the viewers.</summary>
    Streaming,

    /// <summary>One screen ("screen": its number), paused on its own.</summary>
    Screen,

    /// <summary>The cameras, every one of them together, paused on their own.</summary>
    Camera,

    /// <summary>Every recording device being recorded, paused on its own.</summary>
    Microphone,

    /// <summary>Every playback device being recorded, paused on its own.</summary>
    Speakers,
}

/// <summary>What a command does ("action").</summary>
internal enum CommandAction
{
    /// <summary>Starts the recording or streaming, or goes on after a pause.</summary>
    Start,

    /// <summary>Stops the recording or streaming.</summary>
    Stop,

    /// <summary>Pauses the target, optionally with a reason.</summary>
    Pause,

    /// <summary>Ends the target's pause.</summary>
    Resume,

    /// <summary>The recording only: puts a marker in its files' event logs now, with a label for people.</summary>
    Mark,
}

/// <summary>
/// {"type":"command","target":"recording","action":"start"}; pausing can say why:
/// {"type":"command","target":"recording","action":"pause","reason":"pci"}. Besides the recording
/// and streaming, one screen, the cameras, the microphones or the speakers can be paused and resumed
/// on their own: {"type":"command","target":"screen","screen":2,"action":"pause","reason":"pci"},
/// {"type":"command","target":"microphone","action":"pause"}.
/// </summary>
/// <param name="Reason">Why to pause; null for <see cref="PauseReason.Manual"/>.</param>
/// <param name="Screen">For the target "screen": its number, as in the sources' screens.</param>
/// <param name="Label">For "mark": what the marker says, for people ("complaint"); null for none.</param>
internal sealed record CommandRequest(CommandTarget Target, CommandAction Action, PauseReason? Reason = null, int? Screen = null, string? Label = null) : ControlRequest
{
    /// <summary>The longest label a marker may have.</summary>
    public const int MaxLabelLength = 200;

    /// <summary>Throws <see cref="RefusedException"/> if the message is not a command this capture client knows.</summary>
    public static CommandRequest Parse(JsonElement message)
    {
        string? target = ViewerProtocol.GetString(message, "target");
        string? action = ViewerProtocol.GetString(message, "action");
        if (EnumNames.Parse<CommandTarget>(target) is not { } t || EnumNames.Parse<CommandAction>(action) is not { } a)
        {
            throw new RefusedException($"'{action} {target}' is not a command this capture client knows.");
        }

        if (a == CommandAction.Mark)
        {
            if (t != CommandTarget.Recording)
            {
                throw new RefusedException("Only the recording takes a marker.");
            }

            string labelRefusal = $"A marker's label has to be text of at most {MaxLabelLength} characters.";
            string? label = JsonFields.Text(JsonFields.Get(message, "label"), labelRefusal);
            return label is { Length: > MaxLabelLength } ? throw new RefusedException(labelRefusal) : new CommandRequest(t, a, Label: label);
        }

        if (t is not (CommandTarget.Recording or CommandTarget.Streaming) && a is not (CommandAction.Pause or CommandAction.Resume))
        {
            throw new RefusedException($"The {target} can only be paused and resumed.");
        }

        int? screen = null;
        if (t == CommandTarget.Screen)
        {
            const string needsScreen = "Pausing a screen needs \"screen\": its number, as in the sources' screens.";
            screen = JsonFields.Int(JsonFields.Get(message, "screen"), needsScreen, min: 1) ?? throw new RefusedException(needsScreen);
        }

        if (!message.TryGetProperty("reason", out JsonElement given) || given.ValueKind == JsonValueKind.Null)
        {
            return new CommandRequest(t, a, Screen: screen);
        }

        if (a != CommandAction.Pause || t == CommandTarget.Streaming)
        {
            throw new RefusedException("Only pausing takes a reason, and pausing streaming does not.");
        }

        return given.ValueKind == JsonValueKind.String && EnumNames.Parse<PauseReason>(given.GetString()) is { } reason
            ? new CommandRequest(t, a, reason, screen)
            : throw new RefusedException($"The reason for a pause has to be {EnumNames.List<PauseReason>()}.");
    }

    public override string ToString() =>
        $"{Action.ToString().ToLowerInvariant()} {(Target == CommandTarget.Screen ? $"screen {Screen}" : Target.ToString().ToLowerInvariant())}{(Reason is { } reason ? $" ({reason.Label()})" : string.Empty)}{(Label is { } label ? $": {label}" : string.Empty)}";
}

/// <summary>What a redact request does ("action").</summary>
internal enum RedactAction
{
    /// <summary>Hides a new area.</summary>
    Add,

    /// <summary>Moves or resizes a redaction, or changes what it does.</summary>
    Update,

    /// <summary>Ends one redaction.</summary>
    Remove,

    /// <summary>Ends every redaction but those set in the capture client's options.</summary>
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
    RedactionAudio? Audio = null) : ControlRequest
{
    private static readonly string[] AreaFields = ["left", "top", "width", "height"];

    /// <summary>Throws <see cref="RefusedException"/> if the message is not a redact request this capture client knows.</summary>
    public static RedactRequest Parse(JsonElement message)
    {
        string? action = ViewerProtocol.GetString(message, "action");
        if (EnumNames.Parse<RedactAction>(action) is not { } a)
        {
            throw new RefusedException($"redact: action has to be {EnumNames.List<RedactAction>()}.");
        }

        int? redaction = JsonFields.Int(JsonFields.Get(message, "redaction"), "redact: redaction has to be the id of one of the state's privacy.redactions.");
        const string screenRefusal = "redact: screen has to be a screen's number, as in the sources' screens, or \"all\".";
        int? screen = JsonFields.Get(message, "screen") switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } all when all.GetString() == "all" => RedactionPlace.AllScreens,
            { } number => JsonFields.Int(number, screenRefusal, min: 1),
        };

        RedactionKind? kind = JsonFields.Name<RedactionKind>(JsonFields.Get(message, "kind"), $"redact: kind has to be {EnumNames.List<RedactionKind>()}.");
        RedactionVideo? video = JsonFields.Name<RedactionVideo>(JsonFields.Get(message, "video"), $"redact: video has to be {EnumNames.List<RedactionVideo>()}.");
        RedactionColor? color = JsonFields.Name<RedactionColor>(JsonFields.Get(message, "color"), $"redact: color has to be {EnumNames.List<RedactionColor>()}.");
        RedactionAudio? audio = JsonFields.Name<RedactionAudio>(JsonFields.Get(message, "audio"), $"redact: audio has to be {EnumNames.List<RedactionAudio>()} (none only for a display redaction).");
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

    /// <summary>The area, if the message gives one: all four of left, top, width and height, whole numbers, the size at least 1.</summary>
    private static DesktopRect? ParseArea(JsonElement message)
    {
        if (AreaFields.All(field => JsonFields.Get(message, field) is null))
        {
            return null;
        }

        const string needsAll = "redact: the area needs left, top, width and height, each a whole number of pixels.";
        int[] values = [.. AreaFields.Select(field => JsonFields.Int(JsonFields.Get(message, field), needsAll) ?? throw new RefusedException(needsAll))];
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
/// "camera" and "cameraFrameRate" are about the first camera, as they were when only one camera
/// could be captured; "cameras" changes any camera, adds one or removes one (<see cref="CameraChange"/>).
/// </summary>
internal sealed record ConfigureRequest : ControlRequest
{
    /// <summary>The value of <see cref="Camera"/> (and of <see cref="CameraChange.Device"/>) that switches the camera off.</summary>
    public const string NoCamera = "none";

    /// <summary>The screens' frame rate.</summary>
    public int? FrameRate { get; init; }

    /// <summary>The id of the camera for the first camera to capture (from the state's camera.devices), or <see cref="NoCamera"/>.</summary>
    public string? Camera { get; init; }

    /// <summary>The first camera's frame rate, separate from the screens'.</summary>
    public int? CameraFrameRate { get; init; }

    /// <summary>Changes to the cameras, each about a camera of its own ("cameras").</summary>
    public IReadOnlyList<CameraChange>? Cameras { get; init; }

    /// <summary>
    /// Every change to the cameras this request asks for: <see cref="Camera"/> and
    /// <see cref="CameraFrameRate"/>, as a change to the first camera, then <see cref="Cameras"/>.
    /// </summary>
    public IReadOnlyList<CameraChange> CameraChanges =>
        [.. Camera is not null || CameraFrameRate is not null ? [new CameraChange(CameraDevices.StreamId, Camera, CameraFrameRate)] : Array.Empty<CameraChange>(), .. Cameras ?? []];

    /// <summary>The capture client's video mode, which every viewer gets unless it chose its own.</summary>
    public VideoMode? VideoMode { get; init; }

    /// <summary>Whether the screens are captured each on its own or as one desktop.</summary>
    public ScreenLayout? Layout { get; init; }

    /// <summary>Exactly the audio entries to record.</summary>
    public IReadOnlyList<string>? AudioDevices { get; init; }

    /// <summary>The H.264 bit rate of every stream, in kbit/s; <see cref="AutomaticBitrate"/> to work it out from each stream's size and frame rate.</summary>
    public int? BitrateKbps { get; init; }

    /// <summary>The value of <see cref="BitrateKbps"/> that lets each stream's bit rate follow its size and frame rate.</summary>
    public const int AutomaticBitrate = 0;

    /// <summary>The JPEG pictures' quality, 1-100.</summary>
    public int? JpegQuality { get; init; }

    /// <summary>Whether it asks for nothing: every setting is null, as in a new request (so a setting added later is counted too).</summary>
    public bool IsEmpty => this == new ConfigureRequest();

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
                        : JsonFields.Text(value, "camera has to be the id of one of the state's camera.devices, or \"none\"."),
                },
                "cameras" => request with { Cameras = CameraChange.ParseList(value) },
                "videoMode" => request with { VideoMode = JsonFields.Name<VideoMode>(value, $"The video mode has to be {EnumNames.List<VideoMode>()}.") },
                "layout" => request with { Layout = JsonFields.Name<ScreenLayout>(value, $"The layout has to be {EnumNames.List<ScreenLayout>()}.") },
                "audioSource" => request with
                {
                    AudioDevices = JsonFields.Name<AudioSourceKind>(value, $"The audio source has to be {EnumNames.List<AudioSourceKind>()}.") is { } source
                        ? AudioSelection.For(source)
                        : null,
                },
                "audioDevices" => request with { AudioDevices = JsonFields.Strings(value, "audioDevices has to be a list of the ids in the state's audio.devices.") },
                "bitrateKbps" => request with { BitrateKbps = BitrateOf(value) },
                "jpegQuality" => request with
                {
                    JpegQuality = JsonFields.Int(
                        value,
                        $"jpegQuality has to be a whole number from {VideoSettings.MinJpegQuality} to {VideoSettings.MaxJpegQuality}.",
                        VideoSettings.MinJpegQuality,
                        VideoSettings.MaxJpegQuality),
                },
                _ => throw new RefusedException($"'{setting.Name}' is not a setting this capture client knows."),
            };
        }

        if ((request.Camera is not null || request.CameraFrameRate is not null) && request.Cameras?.Any(change => change.Stream == CameraDevices.StreamId) == true)
        {
            throw new RefusedException("camera and cameraFrameRate are about the first camera, which cameras changes too: give it in one place only.");
        }

        return request;
    }

    /// <summary>The settings given, for the log ("configure frameRate 10, layout desktop"); a setting added later goes here too.</summary>
    public override string ToString()
    {
        (string Name, object? Value)[] settings =
        [
            ("frameRate", FrameRate),
            ("camera", Camera),
            ("cameraFrameRate", CameraFrameRate),
            ("cameras", Cameras is null ? null : $"[{string.Join(", ", Cameras)}]"),
            ("videoMode", VideoMode),
            ("layout", Layout),
            ("audioDevices", AudioDevices is null ? null : $"[{string.Join(", ", AudioDevices)}]"),
            ("bitrateKbps", BitrateKbps),
            ("jpegQuality", JpegQuality),
        ];
        string[] given = [.. settings.Where(setting => setting.Value is not null).Select(setting => $"{setting.Name} {(setting.Value is Enum value ? value.ToString().ToLowerInvariant() : setting.Value)}")];
        return given.Length == 0 ? "configure nothing" : $"configure {string.Join(", ", given)}";
    }

    private static int? FrameRateOf(JsonElement value, string what) =>
        JsonFields.Int(value, $"{what} has to be a whole number from {VideoSettings.MinFps} to {VideoSettings.MaxFps}.", VideoSettings.MinFps, VideoSettings.MaxFps);

    /// <summary>A bit rate in kbit/s within the limits, or <see cref="AutomaticBitrate"/>.</summary>
    private static int? BitrateOf(JsonElement value)
    {
        string refusal = $"bitrateKbps has to be a whole number from {VideoSettings.MinBitrateKbps} to {VideoSettings.MaxBitrateKbps}, or {AutomaticBitrate} for automatic.";
        int? kbps = JsonFields.Int(value, refusal, AutomaticBitrate, VideoSettings.MaxBitrateKbps);
        return kbps is > AutomaticBitrate and < VideoSettings.MinBitrateKbps ? throw new RefusedException(refusal) : kbps;
    }
}

/// <summary>
/// One camera's part of a configure request's "cameras". {"id":"camera2","device":"&lt;id&gt;"}
/// captures that camera as camera2, adding camera2 if it is not there; "device":"none" switches it
/// off, and it stays to be switched on again; {"id":"camera2","frameRate":15} changes its frame
/// rate; {"id":"camera2","remove":true} takes it away. Without an id, {"device":"&lt;id&gt;"} adds a
/// camera as the first stream id that is free.
/// </summary>
/// <param name="Stream">The camera's stream id ("camera", "camera2", ...: <see cref="CameraSlot"/>); null to add a camera.</param>
/// <param name="Device">The id of the camera to capture (from the state's cameras.devices), or <see cref="ConfigureRequest.NoCamera"/> for none; null to leave it as it is.</param>
/// <param name="FrameRate">Its frame rate; null to leave it as it is.</param>
/// <param name="Remove">Whether to take the camera away. The first camera is always there, so removing it switches it off.</param>
internal sealed record CameraChange(string? Stream, string? Device, int? FrameRate, bool Remove = false)
{
    /// <summary>Whether it adds a camera, as the first stream id that is free.</summary>
    public bool Adds => Stream is null;

    /// <summary>Whether it leaves the camera captured as it was, or switches it to another, rather than off.</summary>
    public bool KeepsOn => !Remove && Device != ConfigureRequest.NoCamera;

    /// <summary>
    /// Reads "cameras": a list of changes, each about a camera of its own. Throws
    /// <see cref="RefusedException"/>, saying what is wrong, if one is not valid.
    /// </summary>
    public static IReadOnlyList<CameraChange> ParseList(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new RefusedException("cameras has to be a list of changes to the cameras, such as {\"id\":\"camera2\",\"device\":\"<id from cameras.devices>\"}.");
        }

        var changes = new List<CameraChange>();
        foreach (JsonElement item in value.EnumerateArray())
        {
            CameraChange change = Parse(item);
            if (change.Stream is not null && changes.Any(other => other.Stream == change.Stream))
            {
                throw new RefusedException($"cameras: {change.Stream} is given more than once.");
            }

            changes.Add(change);
        }

        return changes;
    }

    /// <summary>For the log: "camera2 &lt;id&gt; 15 fps", "add &lt;id&gt;", "remove camera3".</summary>
    public override string ToString()
    {
        if (Remove)
        {
            return $"remove {Stream}";
        }

        string device = Device is null ? string.Empty : $" {Device}";
        string fps = FrameRate is { } rate ? $" {rate} fps" : string.Empty;
        return $"{Stream ?? "add"}{device}{fps}";
    }

    private static CameraChange Parse(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new RefusedException("cameras: each change has to be an object, such as {\"id\":\"camera2\",\"device\":\"<id from cameras.devices>\"}.");
        }

        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (property.Name is not ("id" or "device" or "frameRate" or "remove"))
            {
                throw new RefusedException($"cameras: '{property.Name}' is not something a camera has; give id, device, frameRate or remove.");
            }
        }

        string idRefusal = $"cameras: id has to be {CameraSlot.ListIds()}.";
        string? stream = JsonFields.Text(JsonFields.Get(item, "id"), idRefusal);
        if (stream is not null && CameraSlot.FromStreamId(stream) is null)
        {
            throw new RefusedException(idRefusal);
        }

        // An id, or "none" (also false or null) for no camera, as "camera" takes it.
        string? device = !item.TryGetProperty("device", out JsonElement given) ? null
            : given.ValueKind is JsonValueKind.False or JsonValueKind.Null ? ConfigureRequest.NoCamera
            : JsonFields.Text(given, "cameras: device has to be the id of one of the state's cameras.devices, or \"none\".");
        int? fps = JsonFields.Int(
            JsonFields.Get(item, "frameRate"),
            $"cameras: a camera's frame rate has to be a whole number from {VideoSettings.MinFps} to {VideoSettings.MaxFps}.",
            VideoSettings.MinFps,
            VideoSettings.MaxFps);
        bool remove = JsonFields.Bool(JsonFields.Get(item, "remove"), "cameras: remove has to be true or false.") ?? false;

        if (remove && (stream is null || device is not null || fps is not null))
        {
            throw new RefusedException("cameras: remove takes the id of the camera to remove, and nothing else.");
        }

        if (stream is null && (device is null || device == ConfigureRequest.NoCamera))
        {
            throw new RefusedException("cameras: a change without an id adds a camera, and needs the device to capture: the id of one of the state's cameras.devices.");
        }

        if (!remove && device is null && fps is null)
        {
            throw new RefusedException($"cameras: nothing to change for {stream}; give device, frameRate or remove.");
        }

        return new CameraChange(stream, device, fps, remove);
    }
}
