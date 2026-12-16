using System.Text.Json;
using System.Text.Json.Serialization;
using Capture.Audio;
using Capture.Video;

namespace Capture.Output;

// The messages the capture client sends its viewers (see ViewerProtocol): the state and the parts
// it is made of, errors, and WebRTC signaling; and the answer to GET /recordings.

/// <summary>What the capture client is doing and what it offers.</summary>
/// <param name="RemoteControl">Whether this client may control the capture: false with --no-remote-control, and for a token that may only watch.</param>
/// <param name="Camera">The first camera, as it was when only one camera could be captured: what a page or script made for one camera reads.</param>
/// <param name="Cameras">Every camera, the first included (<see cref="CamerasState"/>).</param>
/// <param name="You">Who this client is, by its token (<see cref="YouInfo"/>); filled in for each client as it is sent.</param>
/// <param name="WebRtc">
/// How each stream this client receives over WebRTC reaches it (<see cref="WebRtcStreamInfo"/>):
/// its share of what the client's network takes, and whether it gets the stream as it is recorded
/// or reduced for a slow network, at what size and bit rate. Filled in for each client as it is
/// sent; null for a client without a WebRTC session, and without congestion control.
/// </param>
/// <param name="TalkBack">What viewers who talk back are to know (<see cref="TalkBackInfo"/>).</param>
internal sealed record StateMessage(
    bool RemoteControl,
    ScreenLayout Layout,
    RecordingInfo Recording,
    StreamingInfo Streaming,
    VideoInfo Video,
    IReadOnlyList<SourceInfo> Sources,
    AudioInfo Audio,
    CameraState Camera,
    CamerasState Cameras,
    PrivacyInfo Privacy,
    YouInfo? You = null,
    IReadOnlyList<WebRtcStreamInfo>? WebRtc = null,
    TalkBackInfo? TalkBack = null)
{
    /// <summary>The message's type, written first.</summary>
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
/// <param name="Saved">How many files this run of the capture client has finished, and moved off the PC (--copy-to): when it changes, a viewer that lists them (GET /recordings) asks again.</param>
/// <param name="PauseReason">Why it is paused (the reason the PAUSED card shows); null unless it is.</param>
internal sealed record RecordingInfo(RecordingState State, IReadOnlyList<string> Files, string Folder, double Seconds, long Bytes, string? Problem, int Saved = 0, PauseReason? PauseReason = null);

/// <summary>The answer to GET /recordings: the files this run of the capture client has recorded, newest first.</summary>
/// <param name="Folder">Where they are saved, on the capture PC.</param>
internal sealed record RecordingsList(string Folder, IReadOnlyList<RecordingFileInfo> Files);

/// <param name="Id">For downloading it: GET /recordings/{Id}.</param>
/// <param name="Name">The file name, without its folder.</param>
/// <param name="Bytes">Its size now.</param>
/// <param name="Finished">Whether it is complete. Only complete files can be downloaded.</param>
/// <param name="MovedTo">Where it was moved to off the capture PC (--copy-to): a full path there, or an address such as s3://bucket/prefix/take.mp4; it can no longer be downloaded from the capture client. Null if it was not moved.</param>
internal sealed record RecordingFileInfo(int Id, string Name, long Bytes, DateTimeOffset Started, bool Finished, string? MovedTo = null);

/// <param name="Viewers">Clients being sent media right now.</param>
/// <param name="Clients">Clients connected.</param>
internal sealed record StreamingInfo(StreamingState State, int Viewers, int Clients);

/// <summary>Who a client is, as its token says: for the page to show, and to know what it may do.</summary>
/// <param name="Name">The name of the person in the people file (--people) whose token it gave; null for the shared tokens (--token, --view-token), and when no token is needed.</param>
/// <param name="Role">What its token lets it do: control (and watch), or view (watch only). Whether it may control now is <see cref="StateMessage.RemoteControl"/>, which --no-remote-control also turns off.</param>
internal sealed record YouInfo(string? Name, PersonRole Role);

/// <param name="BitrateKbps">The H.264 bit rate set for every stream; null when each stream's is worked out from its size and frame rate (each source says what it is).</param>
/// <param name="Modes">The video modes a viewer may choose: h264, vp8 (unless VP8 cannot be encoded on this PC, <see cref="Vp8Support"/>) and jpeg.</param>
internal sealed record VideoInfo(VideoMode Mode, int FrameRate, int JpegQuality, int? BitrateKbps = null, IReadOnlyList<VideoMode>? Modes = null)
{
    /// <summary>The video modes this PC offers: VP8 only when libvpx loads.</summary>
    public static IReadOnlyList<VideoMode> Offered { get; } = Vp8Support.Problem is null ? [VideoMode.H264, VideoMode.Vp8, VideoMode.Jpeg] : [VideoMode.H264, VideoMode.Jpeg];
}

/// <summary>One video stream: a screen, the whole desktop, or a camera.</summary>
/// <param name="Id">"screen1", "screen2", ..., "desktop", or "camera", "camera2" and so on.</param>
/// <param name="Number">Identifies the stream in binary messages: the screen number, 0 for the desktop, 100 for the first camera (103 to 105 for the others).</param>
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
/// <param name="GpuPath">Whether its pictures go to the H.264 encoder without leaving the GPU now (--gpu-path).</param>
/// <param name="Vp8Failed">Whether its VP8 encoder failed, so viewers that get VP8 get none of its pictures: their own state says so in <paramref name="Problem"/>, not this.</param>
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
    string? Monitor = null,
    bool GpuPath = false,
    [property: JsonIgnore] bool Vp8Failed = false);

/// <param name="Source">"microphone", "desktop", "both" or "none" when the selection is just Windows' default devices; otherwise "devices".</param>
/// <param name="Selected">The entries being recorded: device ids, "default-input", "default-output".</param>
/// <param name="SampleRate">
/// The rate of the PCM audio viewers get over the WebSocket in JPEG mode (8000). Over WebRTC they get
/// Opus at 48000 (G.711 at 8000 if the browser does not take Opus); the recordings have 48000.
/// </param>
/// <param name="Channels">
/// How the recordings' sound is laid out: "mono", or "split" (the recording devices on the left, the
/// playback devices on the right). Viewers get the mono mix either way. Set at startup only
/// (--audio-channels): a viewer cannot change it.
/// </param>
internal sealed record AudioInfo(bool Enabled, string Source, IReadOnlyList<string> Selected, int SampleRate, AudioChannels Channels, IReadOnlyList<AudioDeviceEntry> Devices)
{
    /// <summary>The audio when there is none (--no-audio): nothing to choose from, and nothing recorded.</summary>
    public static AudioInfo Off { get; } = new(false, "none", [], StreamFormat.SampleRate, AudioChannels.Mono, []);
}

/// <summary>The first camera ("camera"): which one it captures, if any, and which cameras there are.</summary>
/// <param name="Selected">The id of the camera being captured; null when none is.</param>
/// <param name="FrameRate">The camera's frame rate, separate from the screens'.</param>
/// <param name="Mode">How the camera runs, for display: "NV12 1920x1080 at 30 fps".</param>
/// <param name="Problem">Why the camera is not delivering pictures, or why the last one asked for could not be used.</param>
/// <param name="Devices">The cameras connected, and the one captured even once unplugged; <see cref="CameraEntry.Selected"/> is about the first camera only.</param>
internal sealed record CameraState(string? Selected, int FrameRate, string? Mode, string? Problem, IReadOnlyList<CameraEntry> Devices);

/// <param name="Id">What to send as "camera" in a configure request to capture it.</param>
internal sealed record CameraEntry(string Id, string Name, bool Selected);

/// <summary>
/// Every camera (<see cref="CameraSlot"/>): each one's stream, and the cameras there are to choose
/// from. Each camera is a stream of its own, captured, recorded and switched on or off apart from
/// the others.
/// </summary>
/// <param name="Max">The most cameras captured at once.</param>
/// <param name="Streams">
/// Each camera, in order: the first ("camera") always, switched off or not; the others ("camera2"
/// and so on) from when they are added until they are removed, also while switched off or while
/// the camera chosen for them cannot be used.
/// </param>
/// <param name="Devices">The cameras connected, and those captured even once unplugged, each with the stream it is captured as.</param>
internal sealed record CamerasState(int Max, IReadOnlyList<CameraStreamState> Streams, IReadOnlyList<CameraDeviceEntry> Devices);

/// <summary>One camera's stream, captured or not.</summary>
/// <param name="Id">Its stream id: "camera", "camera2", ...; the stream's id in the sources too, while it is captured.</param>
/// <param name="Selected">The id of the camera it captures; null when it is switched off, or the camera chosen could not be used.</param>
/// <param name="FrameRate">Its frame rate, separate from the screens' and the other cameras'.</param>
/// <param name="Mode">How the camera runs, for display: "NV12 1920x1080 at 30 fps".</param>
/// <param name="Problem">Why the camera is not delivering pictures, or why the last one asked for could not be used.</param>
internal sealed record CameraStreamState(string Id, string? Selected, int FrameRate, string? Mode, string? Problem);

/// <param name="Id">What to send as a camera's "device" in a configure request to capture it.</param>
/// <param name="Stream">The id of the stream that captures it ("camera2"); null when none does.</param>
internal sealed record CameraDeviceEntry(string Id, string Name, string? Stream);

/// <summary>What is kept out of the capture apart from pausing the recording (see <see cref="Capture.Privacy"/>).</summary>
/// <param name="Redactions">The areas of the screens hidden, in desktop pixels (as the sources' left, top, width and height are): those set in the options (--redact) first, then the others, oldest first. They are painted in this order.</param>
/// <param name="Screens">The screens paused on their own, by number.</param>
/// <param name="Camera">Why the cameras are paused on their own, every one of them together; null if they are not.</param>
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
    /// <summary>Nothing hidden and nothing paused on its own.</summary>
    public static PrivacyInfo None { get; } = new([], [], null, null, null, RedactionAudio.None);
}

/// <summary>How an audio device of the list is doing (<see cref="AudioDeviceEntry.Status"/>).</summary>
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
    /// <summary>The message's type, written first.</summary>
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
    /// <summary>The message's type, written first.</summary>
    [JsonPropertyOrder(-1)]
    public string Type => "offer";
}

/// <summary>The capture client ended a WebRTC session: the viewer closes its side of it.</summary>
/// <param name="Reason">For people: "streaming stopped", "the connection failed".</param>
/// <param name="Failed">Whether it ended because it failed; the viewer may then ask for another ("restart").</param>
internal sealed record CloseMessage(int Session, string Reason, bool Failed)
{
    /// <summary>The message's type, written first.</summary>
    [JsonPropertyOrder(-1)]
    public string Type => "close";
}

/// <summary>What viewers who talk back are to know of how they are heard at the capture PC.</summary>
/// <param name="RecordedOn">
/// The playback device callers are heard on, when it is recorded with all it plays, so that what
/// they say is in the recording and other viewers hear it: every playback device is recorded, and
/// callers are heard all the same. Null while callers are not recorded, as they are not meant to be.
/// </param>
internal sealed record TalkBackInfo(string? RecordedOn);
