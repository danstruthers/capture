using System.Text.Json;
using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The messages between the capture client and its viewers: what is accepted, what is refused, and the JSON the viewer page reads.</summary>
public sealed class ViewerProtocolTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public void A_configure_request_reads_every_setting_and_ignores_the_envelope()
    {
        ConfigureRequest request = ConfigureRequest.Parse(Json("""
            {"type":"configure","id":7,"frameRate":15,"videoMode":"jpeg","layout":"desktop","audioDevices":["default-input","{0.0.1}.{x}"]}
            """));

        Assert.Equal(15, request.FrameRate);
        Assert.Equal(VideoMode.Jpeg, request.VideoMode);
        Assert.Equal(ScreenLayout.Desktop, request.Layout);
        Assert.Equal(["default-input", "{0.0.1}.{x}"], request.AudioDevices);
        Assert.True(ConfigureRequest.Parse(Json("""{"type":"configure","id":8}""")).IsEmpty);
    }

    [Fact]
    public void The_audio_source_is_shorthand_for_the_default_devices()
    {
        Assert.Equal([AudioSelection.DefaultInput, AudioSelection.DefaultOutput], ConfigureRequest.Parse(Json("""{"audioSource":"both"}""")).AudioDevices);
        Assert.Empty(ConfigureRequest.Parse(Json("""{"audioSource":"none"}""")).AudioDevices!);
    }

    [Fact]
    public void The_bit_rate_and_the_JPEG_quality_can_be_set_and_the_bit_rate_made_automatic_again()
    {
        ConfigureRequest request = ConfigureRequest.Parse(Json("""{"bitrateKbps":2500,"jpegQuality":40}"""));
        Assert.Equal((2500, 40), (request.BitrateKbps, request.JpegQuality));
        Assert.False(request.IsEmpty);

        Assert.Equal(ConfigureRequest.AutomaticBitrate, ConfigureRequest.Parse(Json("""{"bitrateKbps":0}""")).BitrateKbps);
    }

    [Theory]
    [InlineData("""{"frameRate":0}""", "frame rate")]
    [InlineData("""{"frameRate":61}""", "frame rate")]
    [InlineData("""{"frameRate":"15"}""", "frame rate")]
    [InlineData("""{"frameRate":12.5}""", "frame rate")]
    [InlineData("""{"videoMode":"av1"}""", "video mode")]
    [InlineData("""{"videoMode":1}""", "video mode")]
    [InlineData("""{"layout":"1"}""", "layout")]
    [InlineData("""{"layout":"separate,desktop"}""", "layout")]
    [InlineData("""{"audioSource":"everything"}""", "audio source")]
    [InlineData("""{"audioDevices":"default-input"}""", "audioDevices")]
    [InlineData("""{"audioDevices":[1]}""", "audioDevices")]
    [InlineData("""{"cameraFrameRate":0}""", "camera's frame rate")]
    [InlineData("""{"camera":""}""", "camera")]
    [InlineData("""{"camera":1}""", "camera")]
    [InlineData("""{"frameRate":15,"volume":3}""", "'volume'")]
    [InlineData("""{"bitrateKbps":50}""", "bitrateKbps")]
    [InlineData("""{"bitrateKbps":200000}""", "bitrateKbps")]
    [InlineData("""{"bitrateKbps":"2000"}""", "bitrateKbps")]
    [InlineData("""{"jpegQuality":0}""", "jpegQuality")]
    [InlineData("""{"jpegQuality":101}""", "jpegQuality")]
    public void A_setting_that_is_not_valid_is_refused_saying_what_is_wrong(string json, string expected)
    {
        RefusedException error = Assert.Throws<RefusedException>(() => ConfigureRequest.Parse(Json(json)));

        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_null_field_is_not_given_except_a_selections_sources()
    {
        Assert.True(ConfigureRequest.Parse(Json("""{"bitrateKbps":null,"frameRate":null}""")).IsEmpty);
        Assert.Equal(new SelectRequest(null, Audio: true), SelectRequest.Parse(Json("""{"type":"select","audio":null}""")));
        Assert.Null(RedactRequest.Parse(Json("""{"type":"redact","action":"update","redaction":3,"kind":"pci","screen":null}""")).Screen);

        // Without sources a viewer gets every stream: a null is refused, not read as that.
        Assert.Throws<RefusedException>(() => SelectRequest.Parse(Json("""{"type":"select","sources":null}""")));
    }

    [Fact]
    public void A_marker_goes_in_the_recording_with_a_label_or_none()
    {
        Assert.Equal(
            new CommandRequest(CommandTarget.Recording, CommandAction.Mark, Label: "complaint"),
            CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"mark","label":"complaint"}""")));
        Assert.Equal(
            new CommandRequest(CommandTarget.Recording, CommandAction.Mark),
            CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"mark"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"screen","screen":1,"action":"mark"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json($$"""{"type":"command","target":"recording","action":"mark","label":"{{new string('x', 201)}}"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"mark","label":5}""")));
    }

    [Fact]
    public void Commands_are_read_by_name()
    {
        Assert.Equal(
            new CommandRequest(CommandTarget.Recording, CommandAction.Start),
            CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"start","id":1}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"rewind"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","action":"start"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"0","action":"0"}""")));
    }

    [Fact]
    public void Pausing_a_recording_can_say_why()
    {
        Assert.Equal(
            new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Pci),
            CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"pause","reason":"pci"}""")));
        Assert.Equal(
            new CommandRequest(CommandTarget.Recording, CommandAction.Pause),
            CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"pause","reason":null}""")));

        RefusedException unknown = Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"pause","reason":"lunch"}""")));
        Assert.Equal("The reason for a pause has to be manual, pci, privacy or break.", unknown.Message);
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"streaming","action":"pause","reason":"pci"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"recording","action":"stop","reason":"pci"}""")));
    }

    [Fact]
    public void A_select_request_without_sources_means_every_stream()
    {
        Assert.Null(SelectRequest.Parse(Json("""{"type":"select"}""")).Sources);

        SelectRequest some = SelectRequest.Parse(Json("""{"type":"select","sources":["screen2"],"audio":false}"""));
        Assert.Equal(["screen2"], some.Sources!);
        Assert.False(some.Audio);
        Assert.Empty(SelectRequest.Parse(Json("""{"type":"select","sources":[]}""")).Sources!);
    }

    [Fact]
    public void A_select_request_may_ask_for_fewer_jpeg_pictures_and_without_it_gets_every_one()
    {
        Assert.Null(SelectRequest.Parse(Json("""{"type":"select","sources":["screen1"]}""")).MaxFps);
        Assert.Null(SelectRequest.Parse(Json("""{"type":"select","maxFps":null}""")).MaxFps);
        Assert.Equal(1, SelectRequest.Parse(Json("""{"type":"select","sources":["screen1"],"audio":false,"video":"jpeg","maxFps":1}""")).MaxFps);
        Assert.Equal(0.5, SelectRequest.Parse(Json("""{"type":"select","maxFps":0.5}""")).MaxFps);
        Assert.Equal(60, SelectRequest.Parse(Json("""{"type":"select","maxFps":60}""")).MaxFps);
    }

    [Theory]
    [InlineData("""{"type":"select","sources":"screen1"}""", "sources")]
    [InlineData("""{"type":"select","sources":["screen1",2]}""", "sources")]
    [InlineData("""{"type":"select","sources":null}""", "sources")]
    [InlineData("""{"type":"select","audio":"no"}""", "audio")]
    [InlineData("""{"type":"select","audio":0}""", "audio")]
    [InlineData("""{"type":"select","maxFps":0}""", "maxFps")]
    [InlineData("""{"type":"select","maxFps":-1}""", "maxFps")]
    [InlineData("""{"type":"select","maxFps":61}""", "maxFps")]
    [InlineData("""{"type":"select","maxFps":"1"}""", "maxFps")]
    public void A_select_request_that_says_something_else_is_refused_rather_than_read_as_every_stream(string message, string setting)
    {
        Assert.Contains(setting, Assert.Throws<RefusedException>(() => SelectRequest.Parse(Json(message))).Message);
    }

    [Fact]
    public void WebRTC_signaling_carries_the_session_it_belongs_to()
    {
        JsonElement offer = Json(ViewerProtocol.Serialize(new OfferMessage(3, "v=0", new Dictionary<string, string> { ["0"] = "screen1" })));
        Assert.Equal(["type", "session", "sdp", "sources"], offer.EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, offer.GetProperty("session").GetInt32());

        JsonElement candidate = Json(ViewerProtocol.Candidate("""{"candidate":"candidate:1 1 udp 1 10.0.0.1 5000 typ host","sdpMid":"0","sdpMLineIndex":0}""", 3));
        Assert.Equal("candidate:1 1 udp 1 10.0.0.1 5000 typ host", candidate.GetProperty("candidate").GetString());
        Assert.Equal(3, ViewerProtocol.SessionOf(candidate));

        JsonElement close = Json(ViewerProtocol.Serialize(new CloseMessage(3, "the connection failed", true)));
        Assert.Equal(("close", 3, true), (close.GetProperty("type").GetString(), close.GetProperty("session").GetInt32(), close.GetProperty("failed").GetBoolean()));

        Assert.Equal(4, RestartRequest.Parse(Json("""{"type":"restart","session":4}""")).Session);
        Assert.Null(ViewerProtocol.SessionOf(Json("""{"type":"answer","sdp":"v=0","session":"4"}""")));
    }

    [Fact]
    public void A_message_is_read_once_by_its_type_or_its_fields_and_keeps_its_id_even_when_refused()
    {
        Assert.Equal(new CommandRequest(CommandTarget.Recording, CommandAction.Start), ViewerRequest.Read("""{"type":"command","target":"recording","action":"start","id":7}""", out JsonElement? id));
        Assert.Equal(7, id!.Value.GetInt32());
        Assert.IsType<SelectRequest>(ViewerRequest.Read("""{"type":"select"}""", out id));
        Assert.Null(id);

        var answer = Assert.IsType<AnswerMessage>(ViewerRequest.Read("""{"type":"answer","sdp":"v=0","session":2}""", out _));
        Assert.Equal(2, answer.Session);
        var candidate = Assert.IsType<IceCandidateMessage>(ViewerRequest.Read("""{"candidate":"","sdpMid":"0","session":2}""", out _));
        Assert.Equal(("", 2), (candidate.Candidate, candidate.Session));

        // Refused, but answered by its id.
        id = null;
        Assert.Throws<RefusedException>(() => ViewerRequest.Read("""{"type":"command","target":"recording","action":"jump","id":"a"}""", out id));
        Assert.Equal("a", id!.Value.GetString());
        Assert.Throws<RefusedException>(() => ViewerRequest.Read("""{"type":"dance"}""", out _));
        Assert.Throws<RefusedException>(() => ViewerRequest.Read("[1, 2]", out _));
        Assert.ThrowsAny<JsonException>(() => ViewerRequest.Read("not json", out _));
    }

    [Fact]
    public void A_configure_request_is_logged_as_the_settings_it_gives()
    {
        Assert.Equal("configure frameRate 10, layout desktop, audioDevices [default-input]", ConfigureRequest.Parse(Json("""{"type":"configure","frameRate":10,"layout":"desktop","audioDevices":["default-input"]}""")).ToString());
        Assert.Equal("configure nothing", new ConfigureRequest().ToString());
    }

    [Fact]
    public void The_state_has_the_names_and_values_the_viewer_reads()
    {
        var state = new StateMessage(
            RemoteControl: true,
            Layout: ScreenLayout.Separate,
            Recording: new RecordingInfo(RecordingState.Paused, ["a.mp4"], @"C:\Users\me\Videos\Capture", 1.5, 2048, null, PauseReason: PauseReason.Pci),
            Streaming: new StreamingInfo(StreamingState.Streaming, 1, 2),
            Video: new VideoInfo(VideoMode.H264, 30, 60, Modes: [VideoMode.H264, VideoMode.Vp8, VideoMode.Jpeg]),
            Sources:
            [
                new SourceInfo("screen1", 1, SourceKind.Screen, "Screen 1", [1], true, 0, 0, 2560, 1440, 2560, 1440, 30, 7741, true, 1, "GDI", "Microsoft H264 Encoder MFT", false, "the PC is locked or showing a secure prompt", "DELL U2720Q"),
                new SourceInfo("region", 101, SourceKind.Region, "Region", [1, 2], false, -320, 0, 1280, 720, 1280, 720, 30, 2000, true, 0, "GDI", "Microsoft H264 Encoder MFT", false, null),
                new SourceInfo("window", 102, SourceKind.Window, "Window \"*Notepad*\"", [1, 2], false, 100, 50, 800, 600, 800, 600, 30, 2000, true, 0, "GDI", "Microsoft H264 Encoder MFT", false, "no window matching \"*Notepad*\" can be seen"),
            ],
            Audio: new AudioInfo(true, "microphone", ["default-input"], 8000, AudioChannels.Split,
                [new AudioDeviceEntry("default-input", AudioDeviceKind.Input, "Default recording device", "Microphone", false, true, true, AudioDeviceStatus.Capturing, null, "48000 Hz, 1 ch")]),
            Camera: new CameraState(@"\\?\usb#cam", 30, "NV12 1920x1080 at 30 fps", null, [new CameraEntry(@"\\?\usb#cam", "USB Live Camera", true)]),
            Cameras: new CamerasState(
                4,
                [new CameraStreamState("camera", @"\\?\usb#cam", 30, "NV12 1920x1080 at 30 fps", null), new CameraStreamState("camera2", null, 15, null, "Document camera cannot be used: it is in use")],
                [new CameraDeviceEntry(@"\\?\usb#cam", "USB Live Camera", "camera"), new CameraDeviceEntry(@"\\?\usb#doc", "Document camera", null)]),
            Privacy: new PrivacyInfo(
                [new Redaction(1, RedactionKind.Display, 0, 1040, 1920, 40, Fixed: true), new Redaction(2, RedactionKind.Pci, 100, 80, 400, 120, Video: RedactionVideo.Blur, Audio: RedactionAudio.Garble)],
                [new PausedScreen(2, PauseReason.Privacy)],
                Camera: null,
                Microphone: PauseReason.Break,
                Speakers: null,
                Audio: RedactionAudio.Mute),
            You: new YouInfo("Alice Smith", PersonRole.Control),
            WebRtc: [new WebRtcStreamInfo("screen1", 850, true, 1280, 720, 30, 800), new WebRtcStreamInfo("screen2", 2000, false, 1920, 1080, 30, 2000, WebRtcVideoCodec.Vp8)],
            TalkBack: new TalkBackInfo(RecordedOn: "Speakers (Realtek(R) Audio)"));

        JsonElement json = Json(ViewerProtocol.Serialize(state));

        Assert.Equal(["type", "version", "remoteControl", "layout", "recording", "streaming", "video", "sources", "audio", "camera", "cameras", "privacy", "you", "webRtc", "talkBack"], json.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Speakers (Realtek(R) Audio)", json.GetProperty("talkBack").GetProperty("recordedOn").GetString());
        Assert.Equal(JsonValueKind.Null, Json(ViewerProtocol.Serialize(state with { TalkBack = new TalkBackInfo(RecordedOn: null) })).GetProperty("talkBack").GetProperty("recordedOn").ValueKind);
        JsonElement webRtc = json.GetProperty("webRtc")[0];
        Assert.Equal(["bitrateKbps", "codec", "estimateKbps", "frameRate", "height", "reduced", "source", "width"], webRtc.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(("screen1", true, 850, "h264"), (webRtc.GetProperty("source").GetString(), webRtc.GetProperty("reduced").GetBoolean(), webRtc.GetProperty("estimateKbps").GetInt32(), webRtc.GetProperty("codec").GetString()));
        Assert.Equal("vp8", json.GetProperty("webRtc")[1].GetProperty("codec").GetString());
        Assert.Equal(("Alice Smith", "control"), (json.GetProperty("you").GetProperty("name").GetString(), json.GetProperty("you").GetProperty("role").GetString()));
        Assert.Equal(["name", "role"], json.GetProperty("you").EnumerateObject().Select(p => p.Name));
        Assert.Equal("state", json.GetProperty("type").GetString());
        Assert.Equal(AppVersion.Text, json.GetProperty("version").GetString());
        Assert.Equal("separate", json.GetProperty("layout").GetString());
        Assert.Equal("paused", json.GetProperty("recording").GetProperty("state").GetString());
        Assert.Equal("pci", json.GetProperty("recording").GetProperty("pauseReason").GetString());
        Assert.Equal(["bytes", "files", "folder", "pauseReason", "problem", "saved", "seconds", "state"], json.GetProperty("recording").EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("streaming", json.GetProperty("streaming").GetProperty("state").GetString());
        Assert.Equal(["clients", "state", "viewers"], json.GetProperty("streaming").EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("h264", json.GetProperty("video").GetProperty("mode").GetString());
        Assert.Equal(["bitrateKbps", "frameRate", "jpegQuality", "mode", "modes"], json.GetProperty("video").EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["h264", "vp8", "jpeg"], json.GetProperty("video").GetProperty("modes").EnumerateArray().Select(mode => mode.GetString()));
        Assert.Equal(
            ["bitrateKbps", "capture", "capturing", "encoder", "frameRate", "gpuPath", "hardware", "height", "id", "kind", "left", "monitor", "name", "number", "primary", "problem", "screens", "top", "videoHeight", "videoWidth", "viewers", "width"],
            json.GetProperty("sources")[0].EnumerateObject().Select(p => p.Name).Order());

        JsonElement audio = json.GetProperty("audio");
        Assert.Equal(["channels", "devices", "enabled", "sampleRate", "selected", "source"], audio.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("split", audio.GetProperty("channels").GetString());
        JsonElement device = audio.GetProperty("devices")[0];
        Assert.Equal(["default", "device", "format", "id", "kind", "name", "present", "problem", "selected", "status"], device.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("input", device.GetProperty("kind").GetString());
        Assert.Equal("capturing", device.GetProperty("status").GetString());
        Assert.Equal(["screen", "region", "window"], json.GetProperty("sources").EnumerateArray().Select(source => source.GetProperty("kind").GetString()));

        JsonElement camera = json.GetProperty("camera");
        Assert.Equal(["devices", "frameRate", "mode", "problem", "selected"], camera.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["id", "name", "selected"], camera.GetProperty("devices")[0].EnumerateObject().Select(p => p.Name).Order());

        JsonElement cameras = json.GetProperty("cameras");
        Assert.Equal(["devices", "max", "streams"], cameras.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(4, cameras.GetProperty("max").GetInt32());
        Assert.Equal(["frameRate", "id", "mode", "problem", "selected"], cameras.GetProperty("streams")[1].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["camera", "camera2"], cameras.GetProperty("streams").EnumerateArray().Select(stream => stream.GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Null, cameras.GetProperty("streams")[1].GetProperty("selected").ValueKind);
        Assert.Equal(["id", "name", "stream"], cameras.GetProperty("devices")[0].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["camera", null], cameras.GetProperty("devices").EnumerateArray().Select(entry => entry.GetProperty("stream").GetString()));

        JsonElement privacy = json.GetProperty("privacy");
        Assert.Equal(["audio", "camera", "microphone", "redactions", "screens", "speakers"], privacy.EnumerateObject().Select(p => p.Name).Order());
        JsonElement redaction = privacy.GetProperty("redactions")[1];
        Assert.Equal(["audio", "color", "fixed", "height", "id", "kind", "left", "rule", "top", "video", "width"], redaction.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(("pci", "blur", "garble", false), (redaction.GetProperty("kind").GetString(), redaction.GetProperty("video").GetString(), redaction.GetProperty("audio").GetString(), redaction.GetProperty("fixed").GetBoolean()));
        Assert.Equal(("none", "black", "mute"), (privacy.GetProperty("redactions")[0].GetProperty("audio").GetString(), privacy.GetProperty("redactions")[0].GetProperty("color").GetString(), privacy.GetProperty("audio").GetString()));
        Assert.Equal((2, "privacy"), (privacy.GetProperty("screens")[0].GetProperty("screen").GetInt32(), privacy.GetProperty("screens")[0].GetProperty("reason").GetString()));
        Assert.Equal(("break", JsonValueKind.Null), (privacy.GetProperty("microphone").GetString(), privacy.GetProperty("speakers").ValueKind));
    }

    [Fact]
    public void A_configure_request_chooses_the_camera_and_its_frame_rate()
    {
        ConfigureRequest request = ConfigureRequest.Parse(Json("""{"camera":"\\\\?\\usb#cam","cameraFrameRate":15}"""));
        Assert.Equal(@"\\?\usb#cam", request.Camera);
        Assert.Equal(15, request.CameraFrameRate);
        Assert.False(request.IsEmpty);

        Assert.Equal(ConfigureRequest.NoCamera, ConfigureRequest.Parse(Json("""{"camera":"none"}""")).Camera);
        Assert.Equal(ConfigureRequest.NoCamera, ConfigureRequest.Parse(Json("""{"camera":false}""")).Camera);
        Assert.Equal(ConfigureRequest.NoCamera, ConfigureRequest.Parse(Json("""{"camera":null}""")).Camera);

        // The fields made for one camera are a change to the first.
        Assert.Equal([new CameraChange("camera", @"\\?\usb#cam", 15)], request.CameraChanges);
        Assert.Equal([new CameraChange("camera", null, 10)], ConfigureRequest.Parse(Json("""{"cameraFrameRate":10}""")).CameraChanges);
        Assert.Empty(ConfigureRequest.Parse(Json("""{"frameRate":10}""")).CameraChanges);
    }

    [Fact]
    public void A_configure_request_changes_adds_and_removes_cameras_each_on_its_own()
    {
        ConfigureRequest request = ConfigureRequest.Parse(Json("""
            {"type":"configure","cameras":[
                {"id":"camera2","device":"\\\\?\\usb#doc","frameRate":10},
                {"id":"camera3","device":"none"},
                {"id":"camera","frameRate":20},
                {"device":"\\\\?\\usb#cam"},
                {"id":"camera4","remove":true}
            ]}
            """));

        Assert.Equal(
            [
                new CameraChange("camera2", @"\\?\usb#doc", 10),
                new CameraChange("camera3", ConfigureRequest.NoCamera, null),
                new CameraChange("camera", null, 20),
                new CameraChange(null, @"\\?\usb#cam", null),
                new CameraChange("camera4", null, null, Remove: true),
            ],
            request.Cameras!);
        Assert.Equal(request.Cameras!, request.CameraChanges);
        Assert.Equal([true, false, true, true, false], request.Cameras!.Select(change => change.KeepsOn));
        Assert.Equal(@"configure cameras [camera2 \\?\usb#doc 10 fps, camera3 none, camera 20 fps, add \\?\usb#cam, remove camera4]", request.ToString());
        Assert.Equal(ConfigureRequest.NoCamera, ConfigureRequest.Parse(Json("""{"cameras":[{"id":"camera2","device":null}]}""")).Cameras![0].Device);
        Assert.Equal(ConfigureRequest.NoCamera, ConfigureRequest.Parse(Json("""{"cameras":[{"id":"camera2","device":false}]}""")).Cameras![0].Device);
        Assert.Empty(ConfigureRequest.Parse(Json("""{"cameras":[]}""")).CameraChanges);
    }

    [Theory]
    [InlineData("""{"cameras":"camera2"}""", "cameras has to be a list")]
    [InlineData("""{"cameras":["camera2"]}""", "each change has to be an object")]
    [InlineData("""{"cameras":[{"id":"camera5","device":"x"}]}""", "id has to be camera, camera2, camera3 or camera4")]
    [InlineData("""{"cameras":[{"id":"screen1","device":"x"}]}""", "id has to be")]
    [InlineData("""{"cameras":[{"id":2,"device":"x"}]}""", "id has to be")]
    [InlineData("""{"cameras":[{"id":"camera2","name":"x"}]}""", "'name' is not something a camera has")]
    [InlineData("""{"cameras":[{"id":"camera2","device":""}]}""", "device has to be")]
    [InlineData("""{"cameras":[{"id":"camera2","frameRate":0}]}""", "frame rate")]
    [InlineData("""{"cameras":[{"id":"camera2","remove":"yes"}]}""", "remove has to be true or false")]
    [InlineData("""{"cameras":[{"id":"camera2","remove":true,"frameRate":10}]}""", "remove takes the id of the camera to remove, and nothing else")]
    [InlineData("""{"cameras":[{"remove":true}]}""", "remove takes the id")]
    [InlineData("""{"cameras":[{"frameRate":10}]}""", "adds a camera, and needs the device")]
    [InlineData("""{"cameras":[{"device":"none"}]}""", "adds a camera, and needs the device")]
    [InlineData("""{"cameras":[{"id":"camera2"}]}""", "nothing to change for camera2")]
    [InlineData("""{"cameras":[{"id":"camera2","device":"x"},{"id":"camera2","frameRate":10}]}""", "camera2 is given more than once")]
    [InlineData("""{"camera":"x","cameras":[{"id":"camera","frameRate":10}]}""", "give it in one place only")]
    [InlineData("""{"cameraFrameRate":10,"cameras":[{"id":"camera","device":"x"}]}""", "give it in one place only")]
    public void A_change_to_the_cameras_that_is_not_valid_is_refused_saying_what_is_wrong(string json, string expected)
    {
        RefusedException error = Assert.Throws<RefusedException>(() => ConfigureRequest.Parse(Json(json)));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_screen_the_camera_the_microphones_or_the_speakers_can_be_paused_on_their_own()
    {
        Assert.Equal(
            new CommandRequest(CommandTarget.Screen, CommandAction.Pause, PauseReason.Pci, Screen: 2),
            CommandRequest.Parse(Json("""{"type":"command","target":"screen","screen":2,"action":"pause","reason":"pci"}""")));
        Assert.Equal(
            new CommandRequest(CommandTarget.Screen, CommandAction.Resume, Screen: 2),
            CommandRequest.Parse(Json("""{"type":"command","target":"screen","screen":2,"action":"resume"}""")));
        Assert.Equal(new CommandRequest(CommandTarget.Camera, CommandAction.Pause), CommandRequest.Parse(Json("""{"type":"command","target":"camera","action":"pause"}""")));
        Assert.Equal(
            new CommandRequest(CommandTarget.Microphone, CommandAction.Pause, PauseReason.Privacy),
            CommandRequest.Parse(Json("""{"type":"command","target":"microphone","action":"pause","reason":"privacy"}""")));
        Assert.Equal(new CommandRequest(CommandTarget.Speakers, CommandAction.Resume), CommandRequest.Parse(Json("""{"type":"command","target":"speakers","action":"resume"}""")));

        // Only pause and resume, and a screen needs its number.
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"camera","action":"stop"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"screen","action":"pause"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"screen","screen":0,"action":"pause"}""")));
        Assert.Throws<RefusedException>(() => CommandRequest.Parse(Json("""{"type":"command","target":"speakers","action":"resume","reason":"pci"}""")));
    }

    [Fact]
    public void A_redact_request_says_how_it_looks_and_sounds_and_can_cover_every_screen()
    {
        Assert.Equal(
            new RedactRequest(RedactAction.Add, Screen: RedactionPlace.AllScreens, Kind: RedactionKind.Pci, Video: RedactionVideo.Blur, Audio: RedactionAudio.Garble),
            RedactRequest.Parse(Json("""{"type":"redact","action":"add","kind":"pci","screen":"all","video":"blur","audio":"garble"}""")));
        Assert.Equal(
            new RedactRequest(RedactAction.Add, Area: new DesktopRect(0, 0, 10, 10), Kind: RedactionKind.Display, Color: RedactionColor.Gray),
            RedactRequest.Parse(Json("""{"type":"redact","action":"add","kind":"display","color":"gray","left":0,"top":0,"width":10,"height":10}""")));
        Assert.Equal(new RedactRequest(RedactAction.Update, 4, Color: RedactionColor.White), RedactRequest.Parse(Json("""{"type":"redact","action":"update","redaction":4,"color":"white"}""")));

        string[] refused =
        [
            """{"type":"redact","action":"add","kind":"pci","screen":"every"}""",
            """{"type":"redact","action":"add","kind":"pci","screen":0}""",
            """{"type":"redact","action":"add","kind":"pci","screen":"all","video":"fuzzy"}""",
            """{"type":"redact","action":"add","kind":"pci","screen":"all","color":"pink"}""",
            """{"type":"redact","action":"add","kind":"pci","screen":"all","audio":"loud"}""",
        ];
        Assert.All(refused, json => Assert.Throws<RefusedException>(() => RedactRequest.Parse(Json(json))));
    }

    [Fact]
    public void A_redact_request_places_an_area_of_a_kind()
    {
        Assert.Equal(
            new RedactRequest(RedactAction.Add, Area: new DesktopRect(100, 80, 400, 120), Kind: RedactionKind.Pci),
            RedactRequest.Parse(Json("""{"type":"redact","action":"add","kind":"pci","left":100,"top":80,"width":400,"height":120,"id":7}""")));

        // On a screen: relative to it, or all of it.
        Assert.Equal(
            new RedactRequest(RedactAction.Add, Area: new DesktopRect(0, 0, 50, 50), Screen: 2, Kind: RedactionKind.Display),
            RedactRequest.Parse(Json("""{"type":"redact","action":"add","kind":"display","screen":2,"left":0,"top":0,"width":50,"height":50}""")));
        Assert.Equal(
            new RedactRequest(RedactAction.Add, Screen: 1, Kind: RedactionKind.Sensitive),
            RedactRequest.Parse(Json("""{"type":"redact","action":"add","kind":"sensitive","screen":1}""")));

        Assert.Equal(
            new RedactRequest(RedactAction.Update, 3, new DesktopRect(-1920, 0, 10, 10)),
            RedactRequest.Parse(Json("""{"type":"redact","action":"update","redaction":3,"left":-1920,"top":0,"width":10,"height":10}""")));
        Assert.Equal(new RedactRequest(RedactAction.Update, 3, Kind: RedactionKind.Display), RedactRequest.Parse(Json("""{"type":"redact","action":"update","redaction":3,"kind":"display"}""")));
        Assert.Equal(new RedactRequest(RedactAction.Remove, 3), RedactRequest.Parse(Json("""{"type":"redact","action":"remove","redaction":3}""")));
        Assert.Equal(new RedactRequest(RedactAction.Clear), RedactRequest.Parse(Json("""{"type":"redact","action":"clear"}""")));

        string[] refused =
        [
            """{"type":"redact","action":"add","left":1,"top":1,"width":10,"height":10}""",           // no kind
            """{"type":"redact","action":"add","kind":"pci"}""",                                       // nowhere
            """{"type":"redact","action":"add","kind":"pci","left":1,"top":1,"width":10}""",           // no height
            """{"type":"redact","action":"add","kind":"pci","left":1,"top":1,"width":0,"height":10}""",
            """{"type":"redact","action":"add","kind":"pci","left":1.5,"top":1,"width":10,"height":10}""",
            """{"type":"redact","action":"add","kind":"secret","screen":1}""",
            """{"type":"redact","action":"update","left":1,"top":1,"width":10,"height":10}""",         // which one?
            """{"type":"redact","action":"update","redaction":3}""",                                   // to what?
            """{"type":"redact","action":"remove"}""",
            """{"type":"redact","action":"remove","redaction":"3"}""",
            """{"type":"redact","action":"hide"}""",
        ];
        Assert.All(refused, json => Assert.Throws<RefusedException>(() => RedactRequest.Parse(Json(json))));
    }

    [Fact]
    public void An_error_names_the_request_it_refuses()
    {
        JsonElement json = Json(ViewerProtocol.Error("No.", Json("""{"id":42}""").GetProperty("id")));

        Assert.Equal(("error", "No.", 42), (json.GetProperty("type").GetString(), json.GetProperty("message").GetString(), json.GetProperty("request").GetInt32()));
        Assert.Equal(JsonValueKind.Null, Json(ViewerProtocol.Error("No.")).GetProperty("request").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("code").ValueKind);

        // One that answers no request says what it is about instead.
        Assert.Equal("webrtc", Json(ViewerProtocol.Error("It failed.", code: ErrorCodes.WebRtc)).GetProperty("code").GetString());
    }

    [Fact]
    public void A_media_message_starts_with_its_type_stream_number_and_timestamp()
    {
        byte[] message = ViewerProtocol.MediaMessage(ViewerProtocol.PictureMessage, 2, 0x0102030405060708, [0xAA, 0xBB]);

        Assert.Equal([1, 2, 8, 7, 6, 5, 4, 3, 2, 1, 0xAA, 0xBB], message);
    }
}
