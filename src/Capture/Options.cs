using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capture.Appearance;
using Capture.Audio;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Video;

namespace Capture;

/// <summary>
/// Settings from the configuration file and the command line. Both use the same option names; the
/// file supplies defaults and the command line overrides them. Every option is defined once, in
/// <see cref="Groups"/>: its names, what it takes, its help and what it does. The parser and the
/// help text (<see cref="Usage"/>) both come from there.
/// </summary>
internal sealed class Options
{
    /// <summary>The configuration file looked for in the current folder, then beside capture.exe, when no --config names one.</summary>
    public const string ConfigFileName = "capture.json";

    // The defaults, each written once: the settings start at them, and the help shows them.
    internal const int DefaultFps = 30;
    internal const int DefaultJpegQuality = 60;
    internal const double DefaultGopSeconds = 2;
    internal const int DefaultCameraMaxHeight = 1080;
    internal const int DefaultPort = 8081;
    internal const double DefaultStatsSeconds = 5;

    private const int HelpWidth = 88;
    private const int HelpIndent = 25;

    private const string Introduction = """
        capture - records the screens, and a camera, to MP4 and streams them to viewers.

        Video is H.264. Audio is mixed from the chosen devices as 16-bit PCM at 48 kHz mono (AAC in
        the MP4 files; Opus for viewers over WebRTC, or G.711 at 8 kHz where Opus is not taken).
        Viewers open the page it serves (http://localhost:8081/), which connects over a WebSocket,
        watches over WebRTC (or as JPEG pictures), and can control the capture.

        Usage: capture [options]

        Defaults come from capture.json (looked for in the current directory, then next to
        capture.exe); its keys are these option names without the dashes, e.g. "fps": 15,
        "videoMode": "jpeg", "record": false. The command line overrides the file, lists
        included. On/off options can be written --name, --no-name or --name=false.
        """;

    private static readonly JsonDocumentOptions ConfigFormat = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Every option, in the order and groups of the help text.</summary>
    private static readonly (string Title, Option[] Options)[] Groups =
    [
        ("Screens",
        [
            Value("--layout", "<layout>", "separate: each screen is its own stream (default)\ndesktop: all screens in one stream, arranged as they are on the desktop. Viewers can switch it.",
                (o, name, value) => o.Layout = ParseEnum<ScreenLayout>(name, value)),
            List("--screens", "<list>", "Which screens to capture, e.g. 1,3, or all (default: all). --list-devices shows the numbers.",
                (o, name, value) => o.ParseScreens(name, value), o => o.Screens.Clear()),
            Value("--region", "<area>", "Capture only this part of the desktop, as the one stream of the screens (in place of the layout's): left,top,width,height in desktop pixels; screen:left,top,width,height on that screen; or a screen's number for all of it. At least 64x64; parts on no screen are black. none for the screens as the layout has them (default).",
                (o, name, value) => o.Region = ParseRegion(name, value)),
            Value("--window", "<pattern>", "Capture only this window, as the one stream of the screens, following it as it moves: a title pattern (* and ? as in --privacy-rule), or \"window=<title>; process=<program>\". The first such window is taken, and kept until it closes (WINDOW NOT VISIBLE while it is minimized); the stream keeps the size it has then (a smaller window later is shown at its own size, a larger one scaled down to fit), and shows WINDOW NOT FOUND while none can be seen. It is the desktop where the window is, whatever is over it too, unless --window-source window. none for no window (default).",
                (o, name, value) => o.Window = ParseWindow(name, value)),
            Value("--window-source", "<source>", "What --window shows of the window. screen (default): the desktop where it is, whatever is in front of it too, its menus and tooltips included. window: the window's own picture (Windows.Graphics.Capture, Windows 10 1903 or later), even where other windows cover it, but not its menus and tooltips, which are windows of their own (Windows 10 does put in a dialog it owns while the dialog lies within it); Windows 10 draws a yellow border around the window while it is captured so. A window Windows will not capture on its own shows WINDOW CANNOT BE CAPTURED, never the screen in its place. Does nothing without --window.",
                (o, name, value) => o.WindowSource = ParseEnum<WindowSource>(name, value)),
            List("--redact", "<area>", "Always hide this part of the screens, in every recording and for every viewer, leaving the sound alone (repeatable; viewers cannot remove it): left,top,width,height in desktop pixels; screen:left,top,width,height on that screen; a screen's number for all of it; or all. Then optionally how: /black (the default), /white, /gray or /blur. E.g. 1:0,1040,1920,40/gray.",
                (o, name, value) => o.Redact.Add(ParseRedaction(name, value)), o => o.Redact.Clear()),
            List("--privacy-rule", "<rule>", "Keep windows out of the capture by themselves (repeatable): \"pause:<reason>; window=<title>; process=<program>\" pauses the recording while such a window is in the foreground; \"redact:<kind>/<look>; window=...; process=...\" covers every such window, following it, as a redaction viewers cannot remove. Give window=, process= or both; * and ? match any text and one character. E.g. \"redact:pci/blur; window=*Payment*\" or \"pause:pci; process=keepass.exe\". See Privacy rules in the README.",
                (o, name, value) => o.PrivacyRules.Add(ParsePrivacyRule(name, value)), o => o.PrivacyRules.Clear()),
        ]),
        ("Video",
        [
            Value("--fps", "<n>", $"Frames per second, {VideoSettings.MinFps}-{VideoSettings.MaxFps} (default: {DefaultFps}). Viewers can change it while the capture is running.",
                (o, name, value) => o.Fps = ParseInt(name, value, VideoSettings.MinFps, VideoSettings.MaxFps)),
            Value("--video-mode", "<mode>", "How viewers get video: h264 (WebRTC), vp8 (WebRTC, for browsers without H.264; a VP8 encoder per stream runs while a viewer gets it) or jpeg (pictures over the WebSocket, for when WebRTC cannot be used). Default: h264. Viewers can switch it. Recordings are H.264 whatever it is.",
                (o, name, value) => o.VideoMode = ParseEnum<VideoMode>(name, value)),
            Value("--bitrate", "<kbps>", "H.264 bit rate of each stream (default: from its size and the frame rate)",
                (o, name, value) => o.BitrateKbps = ParseInt(name, value, VideoSettings.MinBitrateKbps, VideoSettings.MaxBitrateKbps)),
            Value("--jpeg-quality", "<n>", $"JPEG quality, {VideoSettings.MinJpegQuality}-{VideoSettings.MaxJpegQuality} (default: {DefaultJpegQuality})",
                (o, name, value) => o.JpegQuality = ParseInt(name, value, VideoSettings.MinJpegQuality, VideoSettings.MaxJpegQuality)),
            Value("--max-width", "<px>", "Scale each screen's stream down to at most this width",
                (o, name, value) => o.MaxWidth = ParseInt(name, value, VideoSize.MinSide, 8192)),
            Value("--max-height", "<px>", "... and at most this height (the shape is kept)",
                (o, name, value) => o.MaxHeight = ParseInt(name, value, VideoSize.MinSide, 8192)),
            Value("--gop", "<seconds>", $"Key frame interval (default: {DefaultGopSeconds})",
                (o, name, value) => o.GopSeconds = ParseDouble(name, value, 0.1, 60)),
            Value("--profile", "<name>", "H.264 profile: baseline, main or high (default: baseline)",
                (o, name, value) => o.Profile = ParseEnum<H264Profile>(name, value)),
            Value("--encoder", "<mode>", "auto, hardware or software (default: auto - hardware when a working hardware encoder exists, else software)",
                (o, name, value) => o.Encoder = ParseEnum<EncoderPreference>(name, value)),
            Value("--capture", "<method>", "auto, dxgi or gdi (default: auto - DXGI desktop duplication, with GDI as the fallback). dxgi does not start without desktop duplication; if it is lost later (lock screen, mode change) GDI covers until it is back.",
                (o, name, value) => o.Capture = ParseEnum<CaptureMethod>(name, value)),
            Value("--hdr-highlights", "<mode>", "compress or clip (default: compress): what becomes, on a screen in HDR mode, of light brighter than SDR white (HDR video, games, HDR photos), in every recording and for every viewer. compress tones it down so that highlights keep their detail, dimming the brightest SDR content a little while any are on the screen; clip makes it all plain white. Either way, SDR content on its own keeps exactly the colours it was drawn with.",
                (o, name, value) => o.HdrHighlights = ParseEnum<HdrHighlights>(name, value)),
            Value("--gpu-path", "<mode>", "auto, on or off (default: auto): keep each screen stream's pictures on the GPU from desktop duplication to the H.264 encoder (redactions and the camera inset painted there, converted to NV12 there), instead of reading each back for the CPU. auto does so while the stream's encoder is a hardware one that takes Direct3D 11 surfaces; on also with the software encoder; off never. A picture with something the GPU does not paint (a blurred redaction, the PAUSED card) goes the CPU path, as do screens that are not all duplicated on one graphics adapter.",
                (o, name, value) => o.GpuPath = ParseEnum<GpuPath>(name, value)),
            Switch("--cursor", "Leave the mouse pointer out of the video", (o, on) => o.DrawCursor = on, shownOff: true),
        ]),
        ("Camera",
        [
            List("--camera", "<camera>", $"Also capture this camera, as a stream of its own: part of its name, or a number from --list-devices. Repeat it for up to {CameraSlot.MaxCameras} cameras, each once: the first is \"camera\", the next \"camera2\" and so on. none for no camera (default). Viewers can switch each one on or off, choose another, and add or remove cameras.",
                (o, name, value) => o.AddCamera(name, value), o => o.CameraSelectors.Clear()),
            Value("--camera-fps", "<n>", $"Each camera's frames per second, {VideoSettings.MinFps}-{VideoSettings.MaxFps}, separate from the screens' (default: {DefaultFps}). Viewers can change it for each camera.",
                (o, name, value) => o.CameraFps = ParseInt(name, value, VideoSettings.MinFps, VideoSettings.MaxFps)),
            Value("--camera-max-height", "<px>", $"Each camera's video is at most this tall, its shape kept (default: {DefaultCameraMaxHeight}). The screens' --max-width and --max-height do not apply to the cameras.",
                (o, name, value) => o.CameraMaxHeight = ParseInt(name, value, VideoSize.MinSide, VideoSize.MaxEncodeHeight)),
            Value("--camera-inset", "<corner>", $"Show the first camera in a corner of the screens' streams, so that one file has both, instead of recording it on its own (the other cameras are recorded on their own all the same): top-left, top-right, bottom-left or bottom-right, then optionally /percent of the stream's width, {InsetPlacement.MinPercent}-{InsetPlacement.MaxPercent} (default {InsetPlacement.DefaultPercent}), e.g. bottom-right/25. Viewers can still watch the camera on its own. none for no inset (default).",
                (o, name, value) => o.CameraInset = ParseCameraInset(name, value)),
        ]),
        ("Audio",
        [
            Value("--audio-source", "<src>", "microphone, desktop (what the PC is playing), both or none (default: microphone): Windows' default recording and playback devices. Viewers can choose any devices.",
                (o, name, value) => o.AudioSource = ParseAudioSource(name, value)),
            List("--audio-device", "<device>", "Record this device: part of its name, or a number from --list-devices (numbers change as devices come and go). Repeat it for several. A recording device takes the place of the default microphone; a playback device (recorded as what it plays) that of the default desktop audio.",
                (o, name, value) => o.AudioDeviceSelectors.Add(ParseText(name, value)), o => o.AudioDeviceSelectors.Clear()),
            Value("--audio-channels", "<layout>", "mono or split (default: mono). split records two channels: the recording devices (microphones, line in) on the left and the playback devices (what the PC plays) on the right, so that speech-to-text and review can tell the two sides apart. Viewers get the mono mix either way; set at startup only.",
                (o, name, value) => o.AudioChannels = ParseEnum<AudioChannels>(name, value)),
            Switch("--audio", "No audio at all (no audio track, nothing to switch on)", (o, on) => o.Audio = on, shownOff: true),
        ]),
        ("Recording",
        [
            Value("--output-dir", "<folder>", "Where recordings are saved (default: Capture in your Videos folder). Environment variables work: %USERPROFILE%\\Recordings",
                (o, name, value) => (o.OutputDirectory, o.OutputDirectoryGiven) = (ParseFolder(name, value), true)),
            Value("-o|--output", "<file>", "File name (default: capture-<date>-<time>.mp4), in the output folder unless it is a full path. With several streams, one file each: name-screen1.mp4, ...",
                (o, name, value) => o.Output = ParseOutputName(name, value)),
            Value("--container", "<type>", "fmp4 or mp4 (default: fmp4). Fragmented MP4 (fmp4) still plays up to its last fragment, a third of a second or so before the end, if the program is killed or crashes before finishing the file; the usual layout (mp4) then does not play at all, but suits programs that cannot read fmp4.",
                (o, name, value) => o.Container = ParseEnum<ContainerFormat>(name, value)),
            Value("--segment", "<seconds>", "Start a new file every N seconds (name-001.mp4, ...)",
                (o, name, value) => o.SegmentSeconds = ParseDouble(name, value, 1, 86_400)),
            Value("--keep-days", "<days>", "Delete recordings older than this, at startup and every hour. Only files this program named, in the output folder; none being written.",
                (o, name, value) => o.KeepDays = ParseDouble(name, value, 0.01, 36_500)),
            Value("--max-folder-gb", "<GB>", "Delete the oldest recordings while they take more than this, at startup and every hour (the same files as --keep-days).",
                (o, name, value) => o.MaxFolderGigabytes = ParseDouble(name, value, 0.01, 1_000_000)),
            Value("--copy-to", "<destination>", $"Move each recording file, once it is finished, with its event log, to this folder or share (\\\\server\\share\\path), or to cloud storage: s3://bucket/folders (Amazon S3, or S3-compatible storage with --s3-endpoint), https://<account>.blob.core.windows.net/<container>/folders or azure://<account>/<container>/folders (Azure Blob Storage), gs://bucket/folders (Google Cloud Storage). Each copy is checked against its SHA-256 before the file is deleted here. Files wait here while it cannot be reached, and are tried again (also at the next start). Environment variables work: \\\\server\\recordings\\%COMPUTERNAME% or s3://bucket/%COMPUTERNAME%. The cloud's credentials come from the environment, never from an option: Amazon S3 and S3-compatible storage the AWS SDK's own (AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY, a profile, or the instance's role); Azure a SAS in {RecordingStores.AzureSasVariable} or a connection string in {RecordingStores.AzureConnectionStringVariable}, or else DefaultAzureCredential (a managed identity, Azure CLI sign-in, ...); Google Application Default Credentials. none for no copying.",
                (o, name, value) => o.CopyTo = ParseCopyTo(name, value)),
            Value("--copy-mode", "<mode>", "move or copy (default: move). copy keeps the local files once they are copied, for --keep-days and --max-folder-gb to delete.",
                (o, name, value) => o.CopyMode = ParseEnum<OffloadMode>(name, value)),
            Value("--copy-user", "<account>", $"Connect to the --copy-to share as this Windows account (DOMAIN\\user, or user@domain), for a share this program's own account cannot open. Its password comes from the {RecordingStores.SharePasswordVariable} environment variable only. none for the program's own account (default).",
                (o, name, value) => o.CopyUser = IsNone(value) ? null : ParseStoreOption(name, value, StoreOptions.ParseUser)),
            Value("--s3-endpoint", "<url>", "With --copy-to s3://: the address of S3-compatible storage instead of Amazon S3, such as https://s3.eu-central-003.backblazeb2.com, https://<account>.r2.cloudflarestorage.com or http://minio.local:9000; its buckets are addressed by path. none for Amazon S3 (default).",
                (o, name, value) => o.S3Endpoint = IsNone(value) ? null : ParseStoreOption(name, value, StoreOptions.ParseEndpoint)),
            Value("--s3-region", "<region>", "With --copy-to s3://: the bucket's region, such as eu-west-1 (default: AWS_REGION or the AWS profile's; for S3-compatible storage, what it asks for, such as auto for R2).",
                (o, name, value) => o.S3Region = IsNone(value) ? null : ParseStoreOption(name, value, StoreOptions.ParseRegion)),
            Value("--encrypt-to", "<cert>", "Encrypt every recording and its event log to this certificate, so that only whoever holds its private key can play or read them (capture --decrypt), not this PC: a .cer file, or the thumbprint of a certificate in the Windows certificate store (\"My\", then \"Trusted People\", of the current user, then of the computer). Only its public key is needed here. RSA of 2048 bits or more. The files are name.mp4.enc and name.events.json.enc. Needs --container fmp4. none for no encryption.",
                (o, name, value) => o.ParseEncryptTo(name, value)),
            Switch("--overwrite", "Replace the output file if it exists (with --decrypt, the decrypted file)", (o, on) => o.Overwrite = on),
            Switch("--record", "Do not start recording at launch (a viewer can start it)", (o, on) => o.Record = on, shownOff: true),
            Value("--pause-key", "<keys>", $"A key that pauses and resumes the recording from any program, e.g. Ctrl+Alt+P: Ctrl, Alt, Shift or Win with a letter, digit, F1-F24, Pause or ScrollLock; then optionally /reason ({EnumNames.List<PauseReason>()}; default manual), e.g. Ctrl+Alt+P/pci",
                (o, name, value) => o.PauseKey = ParsePauseKey(name, value)),
        ]),
        ("Streaming and remote control",
        [
            Value("--port", "<n>", $"Port of the viewer page (http://host:port/, or https:// with a certificate) and of the WebSocket it connects to (default: {DefaultPort})",
                (o, name, value) => o.Port = ParseInt(name, value, 1, 65535)),
            Value("--bind", "<address>", "Listen address (default: 127.0.0.1, also called localhost; use 0.0.0.0 to accept viewers from other PCs, which also need the firewall to let them in: see the README)",
                (o, name, value) => o.Bind = ParseAddress(name, value)),
            Value("--token", "<secret>", $"Viewers must put this in the address they open: http://host:port/?token=<secret>. {MinTokenLength}-{MaxTokenLength} letters, digits and - . _ ~. With a --bind other than localhost, or a --view-token, one is made up at each start unless given here. It lets a viewer watch and control.",
                (o, name, value) => o.Token = ParseToken(name, value)),
            Value("--view-token", "<secret>", "A second token, with which viewers may only watch: not control the capture, download recordings or POST /control (GET /health and /metrics take either token). Written like --token, and different from it. With it, a --token is made up at each start unless given.",
                (o, name, value) => o.ViewToken = ParseToken(name, value)),
            Value("--people", "<file>", "A people file: each person who may connect, with a name, a role (view: watch only; control: watch and control) and only the SHA-256 of a token of their own (capture --new-token makes one). The log, the recordings' event logs and the viewer page then name who connected and who asked for what. It is read again when it changes: editing it adds, changes or revokes someone. Without --token beside it, no shared token is made up. none for no people file.",
                (o, name, value) => o.People = IsNone(value) ? null : ParseFile(name, value)),
            Value("--cert", "<file>", $"Serve HTTPS and WSS, and nothing unencrypted, with this certificate: a .pfx file with its private key. Its password is --cert-password, or the {CertificatePasswordVariable} environment variable. With --decrypt, the certificate whose private key decrypts.",
                (o, name, value) => o.CertificateFile = ParseFile(name, value)),
            Value("--cert-password", "<password>", $"The password of the --cert file. Setting the {CertificatePasswordVariable} environment variable instead keeps it off the command line.",
                (o, _, value) => o.CertificatePassword = value),
            Value("--cert-thumbprint", "<hex>", "Serve HTTPS and WSS with this certificate from the Windows certificate store (\"My\" of the current user, then of the computer), instead of --cert. It needs its private key. With --decrypt, the certificate whose private key decrypts.",
                (o, name, value) => o.CertificateThumbprint = ParseThumbprint(name, value)),
            List("--allow-origin", "<url>", "Another web origin whose pages may connect, e.g. http://192.168.1.20:8000 for a copy of the viewer page served elsewhere (repeatable; * allows any). The page this program serves is always allowed.",
                (o, name, value) => o.AllowedOrigins.Add(ParseText(name, value).TrimEnd('/')), o => o.AllowedOrigins.Clear()),
            Value("--stun", "<url>", "STUN server, e.g. stun:stun.l.google.com:19302",
                (o, name, value) => o.Stun = ParseText(name, value)),
            Value("--sip", "<user@host[:port]>", "Register with this SIP server as this user (capture@10.1.10.39, or sip:capture@10.1.10.39:5060), over TCP unless ;transport=udp or ;transport=tls is added, so that viewer pages reach the capture client through the server rather than at its own address: a page given ?url=ws://<the server's WebSocket>/?call=<user>&token=<token>. Like --bind, it lets in viewers from beyond this PC, so a token is a must: one is made up at each start unless given. ;transport=tls is for a server on the internet (port 5061 unless given): the server's certificate has to be one Windows trusts (or --sip-ca), and phones' calls have to be encrypted (SRTP). none for no SIP.",
                (o, name, value) => o.Sip = IsNone(value) ? null : ParseSip(name, value)),
            Value("--sip-ca", "<file>", "The certificate of the authority that issued the --sip server's, as a .crt, .cer or .pem file, for a server over TLS with an authority of its own: that authority is then believed about the SIP server, and no other. Without it, the ones Windows trusts are. none for no file.",
                (o, name, value) => o.SipAuthorityFile = IsNone(value) ? null : ParseFile(name, value)),
            Value("--sip-password", "<password>", $"The password of the --sip user, for a SIP server that asks for one. Setting the {SipPasswordVariable} environment variable instead keeps it off the command line.",
                (o, _, value) => o.SipPassword = value),
            Switch("--sip-trust", "Let the SIP server decide who may call: a call it passes on without a token may watch (not control the capture or download recordings), as with --view-token, and one with a token gets what its token allows. SIP that comes from anywhere else than the server is refused. For a server that checks its callers itself, such as one with groups of phones; without this, every call needs a token.",
                (o, on) => o.SipTrust = on),
            Switch("--congestion-control", "Send WebRTC viewers each stream as it is recorded, as fast as it comes, whatever their network takes. Without this, each viewer's video is paced to what its network takes, and a viewer whose network cannot take a stream gets it from a second encoder at a lower bit rate (and size or frame rate); the recording stays as it is.",
                (o, on) => o.CongestionControl = on, shownOff: true),
            Value("--max-live-encoders", "<n>", "The most of those second encoders running at once (default: one for each stream that needs one); 0 for none, when viewers on slow networks get the stream as it is, paced, with frames left out when it does not fit. Each takes CPU, or a hardware encoder's session.",
                (o, name, value) => o.MaxLiveEncoders = ParseInt(name, value, 0, 100)),
            Switch("--stream", "Do not start streaming at launch (a viewer can start it)", (o, on) => o.Stream = on, shownOff: true),
            Switch("--remote-control", "Viewers may watch but not control the capture", (o, on) => o.RemoteControl = on, shownOff: true),
            Switch("--server", "Do not listen at all: record only", (o, on) => o.Server = on, shownOff: true),
        ]),
        ("General",
        [
            Value("--config", "<file>", "Configuration file to use instead of capture.json",
                (_, _, _) => { }, commandLineOnly: true), // read before everything else, by FindConfigFile
            Value("--duration", "<seconds>", "Stop after this long (default: run until Ctrl+C)",
                (o, name, value) => o.DurationSeconds = ParseDouble(name, value, 0.1, MaxDurationSeconds)),
            Value("--stats", "<seconds>", $"Status line interval; 0 turns it off (default: {DefaultStatsSeconds})",
                (o, name, value) => o.StatsSeconds = ParseDouble(name, value, 0, 3600)),
            Value("--log-file", "<file>", "Also write the log to this file, added to the end, with dates and the full details of errors. Environment variables work: %LOCALAPPDATA%\\capture.log",
                (o, name, value) => o.LogFile = ParseFile(name, value)),
            Switch("--tray", "No icon in the notification area. The icon shows whether this PC is being recorded and whether anyone is watching; its menu pauses, resumes, starts and stops the recording, opens the viewer and quits.",
                (o, on) => o.Tray = on, shownOff: true),
            Value("--theme", "<theme>", $"How the capture client's own windows look (the phone, the card for a call, callers' video): {EnumNames.List<ThemeChoice>()}. windows (default): as Windows is set for its programs, as it changes. Windows' high contrast comes before all of them. The viewer page has a button of its own.",
                (o, name, value) => o.Theme = ParseEnum<ThemeChoice>(name, value)),
            Value("--priority", "<priority>", $"The priority capture runs at: {EnumNames.List<ProcessPriority>()}. above (default): above normal, so that other programs keeping every processor busy cannot starve the recording. normal: as other programs, which can then slow a recording to a frame or two a second. Started at another priority (start /low, /high), capture keeps that.",
                (o, name, value) => o.Priority = ParseEnum<ProcessPriority>(name, value)),
            Switch("--install-logon-task", "Start capture each time you sign in to Windows, with the other options on this command line, through a Task Scheduler task of your own (not elevated, no time limit), then end. Run it again to change the options.",
                (o, on) => o.InstallLogonTask = on, commandLineOnly: true),
            Switch("--uninstall-logon-task", "Remove the task --install-logon-task made, then end",
                (o, on) => o.UninstallLogonTask = on, commandLineOnly: true),
            Switch("--stop", $"Stop the capture client that listens on --port (default {DefaultPort}) as Ctrl+C would, and wait until its recordings are saved",
                (o, on) => o.Stop = on, commandLineOnly: true),
            Value("--pause", "<reason>", $"Pause the recording of the capture client that listens on --port, for a reason: {EnumNames.List<PauseReason>()}",
                (o, name, value) => o.PauseRequest = ParseEnum<PauseReason>(name, value), commandLineOnly: true),
            Switch("--resume", "Resume the recording of the capture client that listens on --port", (o, on) => o.ResumeRequest = on, commandLineOnly: true),
            Value("--mark", "<label>", "Put a marker in the recording of the capture client that listens on --port, with this label (its files' event logs have it)",
                (o, name, value) => o.MarkRequest = ParseText(name, value), commandLineOnly: true),
            Switch("--new-token", "Make a new token for a person in the --people file, and print it with the line to add to the file (its SHA-256), then end. The token is shown only this once.",
                (o, on) => o.NewTokenRequest = on, commandLineOnly: true),
            List("--decrypt", "<file>", $"Decrypt recordings and event logs made with --encrypt-to (name.mp4.enc, name.events.json.enc; more files can follow), each to its name without .enc, beside it or in --output-dir, then end. The private key is that of --cert (a .pfx file) or --cert-thumbprint, or else of the certificate the file names, in \"My\" of the current user, then of the computer. capture.json is not read. Exits with {DecryptCommand.UnfinishedExitCode} if a file was never finished (it is decrypted up to where it ends), 1 if one could not be decrypted.",
                (o, name, value) => o.DecryptFiles.Add(ParseFile(name, value)), o => o.DecryptFiles.Clear(), commandLineOnly: true),
            Switch("--list-devices", "List screens, cameras, audio devices and H.264 encoders", (o, on) => o.ListDevices = on, commandLineOnly: true),
            Switch("-v|--verbose", "Detailed logging", (o, on) => o.Verbose = on),
            Switch("-h|--help|-?|/?", "Show this help", (o, on) => o.Help = on, commandLineOnly: true),
            Switch("--version", "Show the version and the commit it was built from", (o, on) => o.ShowVersion = on, commandLineOnly: true),
        ]),
    ];

    /// <summary>
    /// Options for the end-to-end test only: the parser knows them, but the help does not show them
    /// and the configuration file cannot hold them.
    /// </summary>
    private static readonly Option[] TestOptions =
    [
        Value("--test-rtcp-loss", "<percent>", "Count every receiver report from a WebRTC viewer as saying at least this much of the video was lost, as on a network that loses it, to test congestion control; a viewer on this PC is then treated as one elsewhere.",
            (o, name, value) => o.TestRtcpLoss = ParseDouble(name, value, 0, 100) / 100, commandLineOnly: true),
        Value("--test-drop-video", "<percent>", "Drop this much of the video sent to WebRTC viewers, as a network that loses it, so that their browsers ask for key frames.",
            (o, name, value) => o.TestDropVideo = ParseDouble(name, value, 0, 100) / 100, commandLineOnly: true),
    ];

    /// <summary>Each option by each of its names, the --no- forms of the on/off options included.</summary>
    private static readonly Dictionary<string, (Option Option, bool Negated)> ByName = IndexByName();

    /// <summary>The help text.</summary>
    public static string Usage { get; } = BuildUsage();

    /// <summary>
    /// The keys the configuration file takes, one for each option that is not command-line only: the
    /// long name in camelCase ("videoMode" for --video-mode). The shipped capture.json mentions each.
    /// </summary>
    internal static IEnumerable<string> FileKeys =>
        Groups.SelectMany(group => group.Options)
            .Where(option => !option.CommandLineOnly)
            .Select(option => option.Names.First(name => name.StartsWith("--", StringComparison.Ordinal))[2..])
            .Select(name => string.Concat(name.Split('-').Select((part, i) => i == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..])));

    /// <summary>
    /// Capture in the user's Videos folder; the TEMP folder for an account that has no Videos folder
    /// (a service). Not TEMP for everyone: Windows can empty it on its own.
    /// </summary>
    public static string DefaultOutputDirectory { get; } = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) is { Length: > 0 } videos
        ? Path.Combine(videos, "Capture")
        : Path.TrimEndingDirectorySeparator(Path.GetTempPath());

    /// <summary>--layout: a stream for each screen, or one stream of the whole desktop. Viewers can switch it.</summary>
    public ScreenLayout Layout { get; private set; } = ScreenLayout.Separate;

    /// <summary>Screen numbers to capture; empty means all.</summary>
    public List<int> Screens { get; } = [];

    /// <summary>--region: the part of the desktop that is the one stream of the screens; null for the layout's streams.</summary>
    public RedactionPlace? Region { get; private set; }

    /// <summary>--window: the window that is the one stream of the screens, followed as it moves; null for the layout's streams.</summary>
    public WindowMatch? Window { get; private set; }

    /// <summary>--window-source: whether the window's stream shows the desktop where it is, or the window's own picture. Only with <see cref="Window"/>.</summary>
    public WindowSource WindowSource { get; private set; } = WindowSource.Screen;

    /// <summary>The areas always hidden (--redact), as given: blank in a colour, or blurred.</summary>
    public List<FixedRedaction> Redact { get; } = [];

    /// <summary>The privacy rules (--privacy-rule), in the order given: the first pause rule that matches decides the reason.</summary>
    public List<PrivacyRule> PrivacyRules { get; } = [];

    /// <summary>--fps: the screens' frames per second, at the start; viewers can change it.</summary>
    public int Fps { get; private set; } = DefaultFps;

    /// <summary>--video-mode: how viewers get video at the start, H.264 or VP8 over WebRTC, or JPEG pictures over the WebSocket. The recording is H.264 whatever it is.</summary>
    public VideoMode VideoMode { get; private set; } = VideoMode.H264;

    /// <summary>--bitrate: the H.264 bit rate of each stream, in kbit/s; null to work it out from each stream's size and frame rate.</summary>
    public int? BitrateKbps { get; private set; }

    /// <summary>--jpeg-quality: the quality of the JPEG pictures viewers get in JPEG mode, from 1 to 100.</summary>
    public int JpegQuality { get; private set; } = DefaultJpegQuality;

    /// <summary>--max-width: the widest, in pixels, a screen's stream is scaled down to, its shape kept; null for no limit. The camera has its own (<see cref="CameraMaxHeight"/>).</summary>
    public int? MaxWidth { get; private set; }

    /// <summary>--max-height: the tallest, in pixels, a screen's stream is scaled down to, its shape kept; null for no limit.</summary>
    public int? MaxHeight { get; private set; }

    /// <summary>--gop: the time between H.264 key frames, in seconds.</summary>
    public double GopSeconds { get; private set; } = DefaultGopSeconds;

    /// <summary>--profile: the H.264 profile the streams are encoded in, and offered to viewers in.</summary>
    public H264Profile Profile { get; private set; } = H264Profile.Baseline;

    /// <summary>--encoder: whether the H.264 encoder is to be hardware, software, or whichever works (hardware first).</summary>
    public EncoderPreference Encoder { get; private set; } = EncoderPreference.Auto;

    /// <summary>--capture: how the screens are read: DXGI desktop duplication, GDI, or DXGI with GDI to cover when it fails.</summary>
    public CaptureMethod Capture { get; private set; } = CaptureMethod.Auto;

    /// <summary>--hdr-highlights: whether light brighter than SDR white on a screen in HDR mode is toned down to keep its detail, or clipped to white.</summary>
    public HdrHighlights HdrHighlights { get; private set; } = HdrHighlights.Compress;

    /// <summary>--gpu-path: whether the screens' pictures stay on the GPU on their way to the H.264 encoder (see <see cref="GpuPathRules.ForSession"/> for what auto means).</summary>
    public GpuPath GpuPath { get; private set; } = GpuPath.Auto;

    /// <summary>Whether the mouse pointer is drawn into the screens' video; off with --no-cursor.</summary>
    public bool DrawCursor { get; private set; } = true;

    /// <summary>The cameras to capture (--camera), in order, as given: numbers or parts of names; none at all for no camera. Looked up when capture starts.</summary>
    public List<string> CameraSelectors { get; } = [];

    /// <summary>--camera-fps: each camera's frames per second to begin with, separate from the screens' <see cref="Fps"/>.</summary>
    public int CameraFps { get; private set; } = DefaultFps;

    /// <summary>--camera-inset: where the first camera goes in the streams of the screens, which then record it in place of a file of its own; null for no inset.</summary>
    public InsetPlacement? CameraInset { get; private set; }

    /// <summary>--camera-max-height: the tallest, in pixels, each camera's video is, its shape kept.</summary>
    public int CameraMaxHeight { get; private set; } = DefaultCameraMaxHeight;

    /// <summary>--audio-source: which of Windows' default devices are recorded: the microphone, what the PC plays, both, or none. An <see cref="AudioDeviceSelectors"/> device takes the place of the default of its kind.</summary>
    public AudioSourceKind AudioSource { get; private set; } = AudioSourceKind.Microphone;

    /// <summary>Devices to record (--audio-device), as given: numbers or parts of names. Looked up when capture starts.</summary>
    public List<string> AudioDeviceSelectors { get; } = [];

    /// <summary>Whether there is audio at all; with --no-audio there is no audio track and nothing for viewers to switch on.</summary>
    public bool Audio { get; private set; } = true;

    /// <summary>Whether the recordings' audio is one channel or split in two (--audio-channels).</summary>
    public AudioChannels AudioChannels { get; private set; } = AudioChannels.Mono;

    /// <summary>The folder recordings are saved in, as a full path.</summary>
    public string OutputDirectory { get; private set; } = DefaultOutputDirectory;

    /// <summary>Whether --output-dir was given, rather than left at its default: --decrypt then writes there rather than beside each file.</summary>
    public bool OutputDirectoryGiven { get; private set; }

    /// <summary>--encrypt-to as a .cer file, as a full path; null unless one was named (<see cref="EncryptionRecipient"/>).</summary>
    public string? EncryptToFile { get; private set; }

    /// <summary>--encrypt-to as the SHA-1 thumbprint, in upper-case hex, of a certificate in the Windows certificate store; null unless one was given.</summary>
    public string? EncryptToThumbprint { get; private set; }

    /// <summary>Whether the recordings and their event logs are encrypted (--encrypt-to).</summary>
    public bool Encrypts => EncryptToFile is not null || EncryptToThumbprint is not null;

    /// <summary>--decrypt: the encrypted files to decrypt, as full paths, instead of starting; empty for none (<see cref="DecryptCommand"/>).</summary>
    public List<string> DecryptFiles { get; } = [];

    /// <summary>The recording's file name or path; a relative one is relative to <see cref="OutputDirectory"/>.</summary>
    public string? Output { get; private set; }

    /// <summary>--container: whether the recordings are fragmented MP4, which still plays after a crash, or the usual MP4 layout.</summary>
    public ContainerFormat Container { get; private set; } = ContainerFormat.Fmp4;

    /// <summary>--segment: how long each recording file is, in seconds, before the next is started; null for one file.</summary>
    public double? SegmentSeconds { get; private set; }

    /// <summary>--overwrite: whether a recording may replace a file of the same name. Without it, a taken name is passed over for a free one, or, for an --output name, refused.</summary>
    public bool Overwrite { get; private set; }

    /// <summary>--keep-days: recordings older than this many days are deleted; null to keep them.</summary>
    public double? KeepDays { get; private set; }

    /// <summary>--max-folder-gb: the oldest recordings are deleted while they take more than this many GB; null for no limit.</summary>
    public double? MaxFolderGigabytes { get; private set; }

    /// <summary>--copy-to: where each finished recording is moved (or copied) to, a folder, a share or cloud storage; null for none (<see cref="RecordingOffload"/>, <see cref="RecordingStores"/>).</summary>
    public StoreAddress? CopyTo { get; private set; }

    /// <summary>--copy-user: the Windows account to connect to the --copy-to share as, its password from <see cref="RecordingStores.SharePasswordVariable"/>; null for the program's own.</summary>
    public string? CopyUser { get; private set; }

    /// <summary>--s3-endpoint: the address of S3-compatible storage for an s3:// --copy-to; null for Amazon S3.</summary>
    public Uri? S3Endpoint { get; private set; }

    /// <summary>--s3-region: the region of an s3:// --copy-to's bucket; null for the AWS SDK's own.</summary>
    public string? S3Region { get; private set; }

    /// <summary>--copy-mode: whether the local files are deleted once they are copied to <see cref="CopyTo"/>, or kept.</summary>
    public OffloadMode CopyMode { get; private set; } = OffloadMode.Move;

    /// <summary>The folder the recording files are written to: <see cref="OutputDirectory"/>, or that of a full --output path.</summary>
    public string RecordingFolder => Output is null ? OutputDirectory : Path.GetDirectoryName(Path.GetFullPath(Output, OutputDirectory))!;

    /// <summary>Whether recording starts at launch; with --no-record, a viewer can start it.</summary>
    public bool Record { get; private set; } = true;

    /// <summary>--port: the TCP port of the viewer page and its WebSocket, and the port --stop, --pause, --resume and --mark send to.</summary>
    public int Port { get; private set; } = DefaultPort;

    /// <summary>--bind: the address the server listens on; the loopback address, so that only this PC can connect, unless set.</summary>
    public IPAddress Bind { get; private set; } = IPAddress.Loopback;

    /// <summary>Whether the server listens beyond this PC's loopback address, so that other PCs may reach it.</summary>
    public bool ListensBeyondThisPc => !IPAddress.IsLoopback(Bind);

    /// <summary>The secret viewers have to give (--token); null if none was set. Listening beyond this PC without one, the capture session makes one up (<see cref="Output.ViewerAccess.NewToken"/>).</summary>
    public string? Token { get; private set; }

    /// <summary>
    /// The secret with which viewers may only watch (--view-token); null if none was set. With one,
    /// the capture session makes up a full <see cref="Token"/> if none was set.
    /// </summary>
    public string? ViewToken { get; private set; }

    /// <summary>
    /// --people: the people file, as a full path; null for none. It lists people with tokens of
    /// their own, each with a role (<see cref="Output.PeopleFile"/>); with it, no full
    /// <see cref="Token"/> is made up when none was set.
    /// </summary>
    public string? People { get; private set; }

    /// <summary>The environment variable that holds the --cert file's password when --cert-password does not.</summary>
    public const string CertificatePasswordVariable = "CAPTURE_CERT_PASSWORD";

    /// <summary>--cert: the .pfx file the server's certificate is in, as a full path; null for none. Opened at startup (<see cref="Output.ServerCertificate"/>).</summary>
    public string? CertificateFile { get; private set; }

    /// <summary>--cert-password: the password of <see cref="CertificateFile"/>; null to use <see cref="CertificatePasswordVariable"/>, if it is set.</summary>
    public string? CertificatePassword { get; private set; }

    /// <summary>--cert-thumbprint: the SHA-1 thumbprint, in upper-case hex, of the certificate to take from the Windows certificate store; null for none.</summary>
    public string? CertificateThumbprint { get; private set; }

    /// <summary>Whether the server is to serve HTTPS and WSS: a certificate was named.</summary>
    public bool UsesTls => CertificateFile is not null || CertificateThumbprint is not null;

    /// <summary>--allow-origin: other web origins whose pages may connect, without a trailing slash; "*" allows any. The page this program serves is always allowed.</summary>
    public List<string> AllowedOrigins { get; } = [];

    /// <summary>The environment variable that holds the --sip user's password when --sip-password does not.</summary>
    public const string SipPasswordVariable = "CAPTURE_SIP_PASSWORD";

    /// <summary>--sip: who the capture client registers as with a SIP server, and where that is; null for no SIP. Without its password: see <see cref="SipAccountWithPassword"/>.</summary>
    public SipAccount? Sip { get; private set; }

    /// <summary>--sip-password: the password of the <see cref="Sip"/> user; null to use <see cref="SipPasswordVariable"/>, if it is set.</summary>
    public string? SipPassword { get; private set; }

    /// <summary>--sip-ca: the file with the certificates of the authorities to believe about the <see cref="Sip"/> server's, as a full path; null for those Windows trusts. Read at startup (<see cref="SipServerTrust.LoadAuthorities"/>).</summary>
    public string? SipAuthorityFile { get; private set; }

    /// <summary>--sip-trust: calls the <see cref="Sip"/> server passes on need no token, and may then only watch; SIP from anywhere else is refused.</summary>
    public bool SipTrust { get; private set; }

    /// <summary><see cref="Sip"/> with its password, from --sip-password or else <see cref="SipPasswordVariable"/>; null for no SIP.</summary>
    public SipAccount? SipAccountWithPassword => Sip is null ? null : Sip with { Password = SipPassword ?? Environment.GetEnvironmentVariable(SipPasswordVariable), TrustsServer = SipTrust, AuthorityFile = SipAuthorityFile };

    /// <summary>
    /// Whether viewers can reach the capture client from beyond this PC: its server listens beyond
    /// the loopback address, or it is registered with a SIP server, through which they call it.
    /// Either way a token is a must.
    /// </summary>
    public bool ReachableBeyondThisPc => ListensBeyondThisPc || Sip is not null;

    /// <summary>--stun: the STUN server offered to WebRTC, e.g. stun:stun.l.google.com:19302; null for none.</summary>
    public string? Stun { get; private set; }

    /// <summary>Whether streaming to viewers starts at launch; with --no-stream, a viewer can start it.</summary>
    public bool Stream { get; private set; } = true;

    /// <summary>Whether WebRTC viewers' video is paced to their networks, and reduced for slow ones; --no-congestion-control sends it as it comes.</summary>
    public bool CongestionControl { get; private set; } = true;

    /// <summary>--max-live-encoders: the most live encoders for viewers on slow networks running at once; null for one for each stream.</summary>
    public int? MaxLiveEncoders { get; private set; }

    /// <summary>
    /// --test-rtcp-loss, for tests only and not in the help: every receiver report from a WebRTC
    /// viewer counts as saying at least this share of the packets (0 to 1) was lost.
    /// </summary>
    public double TestRtcpLoss { get; private set; }

    /// <summary>
    /// --test-drop-video, for tests only and not in the help: the share of the video packets (0 to
    /// 1) sent to WebRTC viewers that never go out (<see cref="CongestionSettings.DroppedVideo"/>).
    /// </summary>
    public double TestDropVideo { get; private set; }

    /// <summary>How WebRTC viewers' sessions cope with slow networks, as these options set it.</summary>
    public CongestionSettings ToCongestionSettings() => new(CongestionControl, TestRtcpLoss) { ThisPcToo = TestRtcpLoss > 0, DroppedVideo = TestDropVideo };

    /// <summary>Whether viewers may control the capture; with --no-remote-control they may only watch.</summary>
    public bool RemoteControl { get; private set; } = true;

    /// <summary>Whether the server listens at all; with --no-server the program only records.</summary>
    public bool Server { get; private set; } = true;

    /// <summary>--duration: how long to run, in seconds, before stopping as Ctrl+C would; null to run until stopped.</summary>
    public double? DurationSeconds { get; private set; }

    /// <summary>About 23 days: waiting for longer than about 24.8 days (int.MaxValue milliseconds) is not possible.</summary>
    internal const double MaxDurationSeconds = 2_000_000;

    /// <summary>--stats: the time between status lines, in seconds; 0 for none.</summary>
    public double StatsSeconds { get; private set; } = DefaultStatsSeconds;

    /// <summary>--list-devices: list the screens, cameras, audio devices and H.264 encoders instead of starting.</summary>
    public bool ListDevices { get; private set; }

    /// <summary>The file the log also goes to, as a full path; null for the console only.</summary>
    public string? LogFile { get; private set; }

    /// <summary>--stop: stop the capture client running on <see cref="Port"/> instead of starting one.</summary>
    public bool Stop { get; private set; }

    /// <summary>--pause: pause the recording of the capture client running on <see cref="Port"/>, for this reason, instead of starting one.</summary>
    public PauseReason? PauseRequest { get; private set; }

    /// <summary>--resume: resume the recording of the capture client running on <see cref="Port"/> instead of starting one.</summary>
    public bool ResumeRequest { get; private set; }

    /// <summary>--mark: put a marker with this label in the recording of the capture client running on <see cref="Port"/> instead of starting one.</summary>
    public string? MarkRequest { get; private set; }

    /// <summary>--new-token: print a new token for a person in the people file, and its SHA-256, instead of starting (<see cref="NewTokenCommand"/>).</summary>
    public bool NewTokenRequest { get; private set; }

    /// <summary>--pause-key: the key that pauses and resumes the recording from any program; null for none.</summary>
    public PauseKey? PauseKey { get; private set; }

    /// <summary>--tray: whether a notification-area icon shows the recording's state, with a menu (<see cref="TrayIcon"/>). On unless --no-tray.</summary>
    public bool Tray { get; private set; } = true;

    /// <summary>--theme: whether the program's own windows are dark, light, or as Windows is set (<see cref="Look.Current"/>).</summary>
    public ThemeChoice Theme { get; private set; }

    /// <summary>--priority: the priority capture runs at while it records and streams (<see cref="ProcessPriorities.Apply"/>).</summary>
    public ProcessPriority Priority { get; private set; } = ProcessPriority.Above;

    /// <summary>--install-logon-task: register a Task Scheduler task that starts capture with the other options at each sign-in, instead of starting (<see cref="LogonTask"/>).</summary>
    public bool InstallLogonTask { get; private set; }

    /// <summary>--uninstall-logon-task: remove that task instead of starting.</summary>
    public bool UninstallLogonTask { get; private set; }

    /// <summary>-v, --verbose: log the details too (<see cref="Log.Verbose"/>).</summary>
    public bool Verbose { get; private set; }

    /// <summary>-h, --help: print <see cref="Usage"/> instead of starting.</summary>
    public bool Help { get; private set; }

    /// <summary>--version: print the version instead of starting.</summary>
    public bool ShowVersion { get; private set; }

    /// <summary>The configuration file that supplied defaults, if one was found.</summary>
    public string? ConfigFile { get; private set; }

    /// <summary>
    /// Whether <see cref="ConfigFile"/> was found in the current folder rather than given with
    /// --config or found next to capture.exe: said at startup, since whoever can put a file
    /// there can change the settings.
    /// </summary>
    public bool ConfigFromCurrentFolder { get; private set; }

    /// <summary>How the streams are encoded, as these options set it; each stream gets its frame rate (<see cref="Fps"/>, <see cref="CameraFps"/>) apart.</summary>
    public VideoSettings ToVideoSettings() =>
        new(
            BitrateBps: BitrateKbps * 1000,
            GopSeconds: GopSeconds,
            Profile: Profile,
            Encoder: Encoder,
            MaxWidth: MaxWidth,
            MaxHeight: MaxHeight,
            JpegQuality: JpegQuality);

    /// <summary>
    /// Reads the configuration file, then the command line on top of it. Throws
    /// <see cref="ArgumentException"/> with a user-facing message on bad input.
    /// </summary>
    public static Options Load(string[] args)
    {
        // Asking for help or the version never depends on the configuration file, which might be what needs fixing.
        bool help = args.Any(argument => ByName.TryGetValue(argument, out var known)
            && (known.Option.Names.Contains("--help") || known.Option.Names.Contains("--version")));

        // Nor does decrypting, which a capture.json meant for recording (its server's --cert, say) would only
        // confuse, nor making a token, which needs nothing from it.
        bool decrypting = args.Any(IsDecrypt);
        bool newToken = args.Contains("--new-token");
        string? configFile = help || decrypting || newToken ? null : FindConfigFile(args);
        var options = new Options
        {
            ConfigFile = configFile,
            ConfigFromCurrentFolder = configFile is not null
                && !args.Any(argument => argument == "--config" || argument.StartsWith("--config=", StringComparison.Ordinal))
                && !string.Equals(Path.GetDirectoryName(configFile), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase),
        };

        if (configFile is not null)
        {
            try
            {
                options.Apply(ReadConfigFile(configFile));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException($"In {configFile}: {ex.Message}");
            }
        }

        options.Apply(args);
        options.Validate();
        return options;
    }

    /// <summary>Turns the properties of a JSON configuration object into the equivalent command-line arguments.</summary>
    internal static string[] ReadConfigFile(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), ConfigFormat);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("the file has to contain a JSON object.");
        }

        var arguments = new List<string>();
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            string option = ToOptionName(property.Name);
            if (ByName.TryGetValue($"--{option}", out var known) && known.Option.CommandLineOnly)
            {
                throw new ArgumentException($"\"{property.Name}\" only makes sense on the command line.");
            }

            IEnumerable<JsonElement> values = property.Value.ValueKind == JsonValueKind.Array ? property.Value.EnumerateArray() : [property.Value];
            foreach (JsonElement value in values)
            {
                // Said here, naming the key: as command-line arguments these would only give a puzzling error.
                bool isSwitch = known.Option is { Kind: OptionKind.Switch };
                if (isSwitch && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    throw new ArgumentException($"\"{property.Name}\" is on or off: write true or false, without quotes.");
                }

                if (known.Option is { Kind: not OptionKind.Switch } && value.ValueKind == JsonValueKind.True)
                {
                    throw new ArgumentException($"\"{property.Name}\" needs a value, such as \"{property.Name}\": {known.Option.ValueName}.");
                }

                switch (value.ValueKind)
                {
                    case JsonValueKind.True:
                        arguments.Add($"--{option}");
                        break;
                    case JsonValueKind.False when known.Option is { Kind: not OptionKind.Switch }:
                        // An option with a value, such as "camera": false; the option says whether false means anything to it.
                        arguments.Add($"--{option}");
                        arguments.Add("false");
                        break;
                    case JsonValueKind.False:
                        arguments.Add(option.StartsWith("no-", StringComparison.Ordinal) ? $"--{option[3..]}" : $"--no-{option}");
                        break;
                    case JsonValueKind.String:
                        arguments.Add($"--{option}");
                        arguments.Add(value.GetString()!);
                        break;
                    case JsonValueKind.Number:
                        arguments.Add($"--{option}");
                        arguments.Add(value.GetRawText());
                        break;
                    case JsonValueKind.Null:
                        break;
                    default:
                        throw new ArgumentException($"\"{property.Name}\" has to be a string, a number, true/false, or a list of those.");
                }
            }
        }

        return [.. arguments];
    }

    private static Option Value(string names, string valueName, string help, Action<Options, string, string> apply, bool commandLineOnly = false) =>
        new(names.Split('|'), OptionKind.Value, valueName, help, (o, name, value) => apply(o, name, value!), null, false, commandLineOnly);

    private static Option List(string names, string valueName, string help, Action<Options, string, string> add, Action<Options> clear, bool commandLineOnly = false) =>
        new(names.Split('|'), OptionKind.List, valueName, help, (o, name, value) => add(o, name, value!), clear, false, commandLineOnly);

    private static bool IsDecrypt(string argument) => argument == "--decrypt" || argument.StartsWith("--decrypt=", StringComparison.Ordinal);

    /// <param name="shownOff">Whether the help shows the --no- form: the option is on unless switched off.</param>
    private static Option Switch(string names, string help, Action<Options, bool> set, bool shownOff = false, bool commandLineOnly = false) =>
        new(names.Split('|'), OptionKind.Switch, null, help, (o, _, value) => set(o, value == "on"), null, shownOff, commandLineOnly);

    private static Dictionary<string, (Option, bool)> IndexByName()
    {
        var index = new Dictionary<string, (Option, bool)>(StringComparer.Ordinal);
        foreach (Option option in Groups.SelectMany(group => group.Options).Concat(TestOptions))
        {
            foreach (string name in option.Names)
            {
                index.Add(name, (option, false));
                if (option.Kind == OptionKind.Switch && name.StartsWith("--", StringComparison.Ordinal))
                {
                    index.Add($"--no-{name[2..]}", (option, true));
                }
            }
        }

        return index;
    }

    private static string BuildUsage()
    {
        var text = new StringBuilder(Introduction.TrimEnd()).AppendLine().AppendLine();
        foreach ((string title, Option[] options) in Groups)
        {
            text.AppendLine(title);
            foreach (Option option in options)
            {
                string names = option.ShownOff
                    ? string.Join(", ", option.Names.Where(n => n.StartsWith("--", StringComparison.Ordinal)).Select(n => $"--no-{n[2..]}"))
                    : string.Join(", ", option.Names.Take(2)); // -h, --help: the rest are aliases
                string head = option.ValueName is null ? $"  {names}" : $"  {names} {option.ValueName}";
                List<string> lines = Wrap(option.Help, HelpWidth - HelpIndent);
                text.Append(head.PadRight(HelpIndent - 1));
                if (head.Length >= HelpIndent - 1)
                {
                    text.AppendLine().Append(new string(' ', HelpIndent - 1));
                }

                text.Append(' ').AppendLine(lines[0]);
                foreach (string line in lines.Skip(1))
                {
                    text.Append(new string(' ', HelpIndent)).AppendLine(line);
                }
            }

            text.AppendLine();
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>Word-wraps help text to <paramref name="width"/>; "\n" starts a new line.</summary>
    private static List<string> Wrap(string text, int width)
    {
        var lines = new List<string>();
        foreach (string paragraph in text.Split('\n'))
        {
            var line = new StringBuilder();
            foreach (string word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length > 0 && line.Length + 1 + word.Length > width)
                {
                    lines.Add(line.ToString());
                    line.Clear();
                }

                line.Append(line.Length > 0 ? " " : string.Empty).Append(word);
            }

            lines.Add(line.ToString());
        }

        return lines;
    }

    /// <summary>"videoMode" and "video-mode" both become "video-mode".</summary>
    private static string ToOptionName(string key)
    {
        var name = new StringBuilder(key.Length + 4);
        foreach (char c in key)
        {
            if (char.IsUpper(c))
            {
                if (name.Length > 0 && name[^1] != '-')
                {
                    name.Append('-');
                }

                name.Append(char.ToLowerInvariant(c));
            }
            else
            {
                name.Append(c == '_' ? '-' : c);
            }
        }

        return name.ToString();
    }

    private static string? FindConfigFile(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string? explicitPath = args[i] == "--config" && i + 1 < args.Length ? args[i + 1]
                : args[i].StartsWith("--config=", StringComparison.Ordinal) ? args[i]["--config=".Length..]
                : null;

            if (explicitPath is not null)
            {
                return File.Exists(explicitPath)
                    ? Path.GetFullPath(explicitPath)
                    : throw new ArgumentException($"The configuration file {explicitPath} does not exist.");
            }
        }

        string[] candidates = [Path.GetFullPath(ConfigFileName), Path.Combine(AppContext.BaseDirectory, ConfigFileName)];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int ParseInt(string name, string text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
        {
            throw new ArgumentException($"{name} must be a whole number from {min} to {max} (got '{text}').");
        }

        return value;
    }

    private static PauseKey ParsePauseKey(string name, string text)
    {
        try
        {
            return global::Capture.PauseKey.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be keys such as Ctrl+Alt+P, then optionally /reason ({ex.Message}; got '{text}').", ex);
        }
    }

    private static FixedRedaction ParseRedaction(string name, string text)
    {
        try
        {
            return FixedRedaction.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be left,top,width,height, screen:left,top,width,height, a screen number or all, then optionally /black, /white, /gray or /blur ({ex.Message}; got '{text}').", ex);
        }
    }

    private static PrivacyRule ParsePrivacyRule(string name, string text)
    {
        try
        {
            return PrivacyRule.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be pause[:reason] or redact[:kind][/look], then window=<pattern> and/or process=<pattern>, separated by ; ({ex.Message}; got '{text}').", ex);
        }
    }

    private static double ParseDouble(string name, string text, double min, double max)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value < min || value > max)
        {
            throw new ArgumentException($"{name} must be a number from {min} to {max} (got '{text}').");
        }

        return value;
    }

    /// <summary>One of the enum's names: not a number, and not a combination ("separate,desktop").</summary>
    private static T ParseEnum<T>(string name, string text)
        where T : struct, Enum =>
        EnumNames.Parse<T>(text) ?? throw new ArgumentException($"{name} must be {EnumNames.List<T>()} (got '{text}').");

    private static AudioSourceKind ParseAudioSource(string name, string text) => text.ToLowerInvariant() switch
    {
        "mic" => AudioSourceKind.Microphone,
        "system" or "loopback" => AudioSourceKind.Desktop,
        _ => ParseEnum<AudioSourceKind>(name, text),
    };

    /// <summary>
    /// Adds a camera's number or name to <see cref="CameraSelectors"/>; "none" (or "off", or false
    /// in the configuration file) for no camera, which drops those given before it, so that the
    /// command line can undo the configuration file. The same text twice, or more cameras than
    /// can be captured, is refused; two names for the same camera are found out once they are looked up.
    /// </summary>
    private void AddCamera(string name, string text)
    {
        string camera = ParseText(name, text);
        if (IsNone(camera))
        {
            CameraSelectors.Clear();
        }
        else if (CameraSelectors.Contains(camera, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{name} names {camera} twice: a camera is captured once at most.");
        }
        else if (CameraSelectors.Count == CameraSlot.MaxCameras)
        {
            throw new ArgumentException($"{name} can be given at most {CameraSlot.MaxCameras} times: that is the most cameras captured at once.");
        }
        else
        {
            CameraSelectors.Add(camera);
        }
    }

    /// <summary>Whether a value says "none" for an option whose default is nothing (or false in the configuration file), so that the command line can undo the file.</summary>
    private static bool IsNone(string text) => text.Trim().ToLowerInvariant() is "none" or "off" or "false";

    private static RedactionPlace? ParseRegion(string name, string text)
    {
        if (IsNone(text))
        {
            return null;
        }

        try
        {
            RedactionPlace place = RedactionPlace.Parse(text);
            return place.Screen == RedactionPlace.AllScreens
                ? throw new FormatException("all is the whole desktop: use --layout desktop")
                : place;
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be left,top,width,height, screen:left,top,width,height or a screen number ({ex.Message}; got '{text}').", ex);
        }
    }

    private static WindowMatch? ParseWindow(string name, string text)
    {
        if (IsNone(text))
        {
            return null;
        }

        try
        {
            return WindowMatch.Parse(ParseText(name, text), bareTitle: true);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be a title pattern, or window=<pattern> and/or process=<pattern> separated by ; ({ex.Message}; got '{text}').", ex);
        }
    }

    private static InsetPlacement? ParseCameraInset(string name, string text)
    {
        if (IsNone(text))
        {
            return null;
        }

        try
        {
            return InsetPlacement.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be a corner ({string.Join(", ", InsetPlacement.CornerNames)}), then optionally /percent ({ex.Message}; got '{text}').", ex);
        }
    }

    private static IPAddress ParseAddress(string name, string text)
    {
        if (text.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        return IPAddress.TryParse(text, out IPAddress? address)
            ? address
            : throw new ArgumentException($"{name} must be an IP address such as 127.0.0.1 or 0.0.0.0 (got '{text}').");
    }

    /// <summary>The fewest characters a --token or --view-token may have.</summary>
    internal const int MinTokenLength = 8;

    /// <summary>The most characters a --token or --view-token may have.</summary>
    internal const int MaxTokenLength = 128;

    /// <summary>--sip: [sip:]user@host[:port][;transport=tcp|udp|tls] (<see cref="SipAccount.Parse"/>).</summary>
    private static SipAccount ParseSip(string name, string text)
    {
        try
        {
            return SipAccount.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name} must be a SIP user and server, such as capture@10.1.10.39 or sip:capture@10.1.10.39:5060;transport=udp: {ex.Message} (got '{text}').");
        }
    }

    /// <summary>A token goes into the address as it is, so it may only use characters that need no escaping in a URL.</summary>
    private static string ParseToken(string name, string text)
    {
        string token = text.Trim();
        // The message leaves the token out: it is a secret, and the error may end up in a log.
        if (token.Length is < MinTokenLength or > MaxTokenLength)
        {
            throw new ArgumentException($"{name} must be {MinTokenLength}-{MaxTokenLength} characters long (got {token.Length}).");
        }

        if (!token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))
        {
            throw new ArgumentException($"{name} may only use letters, digits and - . _ ~ (it goes into the viewer's address as it is).");
        }

        return token;
    }

    /// <summary>
    /// A certificate's SHA-1 thumbprint: 40 hex digits, which may be written with spaces or colons
    /// between them (and with the invisible mark that copying one from the certificate dialog adds).
    /// </summary>
    private static string ParseThumbprint(string name, string text)
    {
        string digits = new([.. text.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '‎' and not '‏')]);
        return digits.Length == 40 && digits.All(char.IsAsciiHexDigit)
            ? digits.ToUpperInvariant()
            : throw new ArgumentException($"{name} must be a certificate's thumbprint: 40 hex digits, as certmgr.msc shows it (got '{text}').");
    }

    /// <summary>
    /// --encrypt-to: a certificate's thumbprint (40 hex digits, as <see cref="ParseThumbprint"/>
    /// takes them), or else a .cer file; none (or false in the configuration file) for neither.
    /// Whether the certificate is there and can be used is asked at startup (<see cref="EncryptionRecipient"/>).
    /// </summary>
    private void ParseEncryptTo(string name, string text)
    {
        (EncryptToFile, EncryptToThumbprint) = (null, null);
        if (IsNone(text))
        {
            return;
        }

        string digits = new([.. text.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '‎' and not '‏')]);
        if (digits.Length == 40 && digits.All(char.IsAsciiHexDigit))
        {
            EncryptToThumbprint = ParseThumbprint(name, text);
        }
        else
        {
            EncryptToFile = ParseFile(name, text);
        }
    }

    private static string ParseText(string name, string text) =>
        string.IsNullOrWhiteSpace(text) ? throw new ArgumentException($"{name} needs a value.") : text.Trim();

    /// <summary>A folder as a full path; a relative one is relative to the current directory. It does not have to exist yet.</summary>
    private static string ParseFolder(string name, string text)
    {
        string folder = ExpandVariables(name, text).Trim();
        if (folder.Length == 0)
        {
            throw new ArgumentException($"{name} needs a folder.");
        }

        try
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"{name} is not a usable folder (got '{text}'): {ex.Message}");
        }

        if (File.Exists(folder))
        {
            throw new ArgumentException($"{name} has to be a folder, but {folder} is a file.");
        }

        return folder;
    }

    /// <summary>
    /// Where --copy-to goes (<see cref="StoreAddress.Parse"/>), or null for "none" (or "off", or
    /// false in the configuration file), so that the command line can undo the configuration file.
    /// Whether it can be reached is not asked here: a share may be offline now, and asking could
    /// take long. The value is not repeated back in an error: an address might hold a secret.
    /// </summary>
    private static StoreAddress? ParseCopyTo(string name, string text)
    {
        if (IsNone(text))
        {
            return null;
        }

        string destination = ExpandVariables(name, text).Trim();
        if (destination.Length == 0)
        {
            throw new ArgumentException($"{name} needs a folder, a share, an s3://, gs://, azure:// or https:// address, or none.");
        }

        try
        {
            return StoreAddress.Parse(destination);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name}: {ex.Message}.", ex);
        }
    }

    /// <summary>One of --copy-to's other options, read by <paramref name="parse"/>, which throws <see cref="FormatException"/> saying what is wrong.</summary>
    private static T ParseStoreOption<T>(string name, string text, Func<string, T> parse)
    {
        try
        {
            return parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"{name}: {ex.Message}.", ex);
        }
    }

    /// <summary>A file to write to, as a full path.</summary>
    private static string ParseFile(string name, string text)
    {
        string path = ExpandVariables(name, text).Trim();
        if (path.Length == 0 || Path.EndsInDirectorySeparator(path))
        {
            throw new ArgumentException($"{name} needs a file name.");
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"{name}: \"{text}\" cannot be a file name ({ex.Message}).");
        }

        return Directory.Exists(path) ? throw new ArgumentException($"{name}: {path} is a folder; give a file name.") : path;
    }

    /// <summary>A recording's file name: ".mp4" is added unless it is there, since that is what the file is.</summary>
    private static string ParseOutputName(string name, string text)
    {
        string path = ExpandVariables(name, text).Trim();
        if (path.Length == 0 || Path.EndsInDirectorySeparator(path))
        {
            throw new ArgumentException($"{name} needs a file name. For the folder, use --output-dir.");
        }

        return Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? path : path + ".mp4";
    }

    /// <summary>
    /// Expands %NAME% environment variables, so that a configuration file can say "%USERPROFILE%\\Videos".
    /// A variable that is not set is an error rather than a folder literally called %NAME%.
    /// </summary>
    private static string ExpandVariables(string name, string text)
    {
        string expanded = Environment.ExpandEnvironmentVariables(text);
        Match unknown = Regex.Match(expanded, @"%([^%\\/]+)%");
        if (unknown.Success && Environment.GetEnvironmentVariable(unknown.Groups[1].Value) is null)
        {
            throw new ArgumentException($"{name} uses the environment variable {unknown.Value}, which is not set.");
        }

        return expanded;
    }

    /// <summary>
    /// Applies one source of options: the configuration file, or the command line. A list option
    /// given in a source replaces whatever an earlier source said; within one source, repeated
    /// list options add up.
    /// </summary>
    private void Apply(string[] args)
    {
        var listsGiven = new HashSet<Option>(ReferenceEqualityComparer.Instance);
        bool decrypting = args.Any(IsDecrypt);
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string? inlineValue = null;

            int equals = name.IndexOf('=');
            if (name.StartsWith("--", StringComparison.Ordinal) && equals > 0)
            {
                inlineValue = name[(equals + 1)..];
                name = name[..equals];
            }

            // capture --decrypt a.mp4.enc b.mp4.enc: the files after the first need no --decrypt of their own.
            if (decrypting && !name.StartsWith('-') && !ByName.ContainsKey(name))
            {
                name = "--decrypt";
                inlineValue = args[i];
            }

            if (!ByName.TryGetValue(name, out var found))
            {
                throw new ArgumentException($"Unknown option '{args[i]}'.");
            }

            (Option option, bool negated) = found;
            switch (option.Kind)
            {
                case OptionKind.Switch:
                    // --name, --no-name, or --name=true / --name=false.
                    bool on = inlineValue?.ToLowerInvariant() switch
                    {
                        null or "true" or "yes" or "on" or "1" => !negated,
                        "false" or "no" or "off" or "0" => negated,
                        _ => throw new ArgumentException($"{name} is an on/off option; give it no value, or true or false (got '{inlineValue}')."),
                    };
                    option.Apply(this, name, on ? "on" : "off");
                    break;

                case OptionKind.List:
                    if (listsGiven.Add(option))
                    {
                        option.Clear!(this);
                    }

                    option.Apply(this, name, inlineValue ?? NextValue(args, ref i, name));
                    break;

                default:
                    option.Apply(this, name, inlineValue ?? NextValue(args, ref i, name));
                    break;
            }
        }
    }

    private static string NextValue(string[] args, ref int i, string name) =>
        i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{name} needs a value.");

    private void Validate()
    {
        if (Help || ShowVersion)
        {
            return;
        }

        if (NewTokenRequest)
        {
            // It only prints a token and ends: whatever else was asked for would not be done.
            string? other = (DecryptFiles.Count > 0 ? "--decrypt" : null)
                ?? (InstallLogonTask ? "--install-logon-task" : null)
                ?? (UninstallLogonTask ? "--uninstall-logon-task" : null)
                ?? (Stop ? "--stop" : null)
                ?? (PauseRequest is not null ? "--pause" : null)
                ?? (ResumeRequest ? "--resume" : null)
                ?? (MarkRequest is not null ? "--mark" : null)
                ?? (ListDevices ? "--list-devices" : null);
            if (other is not null)
            {
                throw new ArgumentException($"--new-token cannot go with {other}.");
            }

            return;
        }

        if (DecryptFiles.Count > 0)
        {
            string? other = (InstallLogonTask ? "--install-logon-task" : null)
                ?? (UninstallLogonTask ? "--uninstall-logon-task" : null)
                ?? (Stop ? "--stop" : null)
                ?? (PauseRequest is not null ? "--pause" : null)
                ?? (ResumeRequest ? "--resume" : null)
                ?? (MarkRequest is not null ? "--mark" : null)
                ?? (ListDevices ? "--list-devices" : null);
            if (other is not null)
            {
                throw new ArgumentException($"--decrypt cannot go with {other}.");
            }

            if (CertificateFile is not null && CertificateThumbprint is not null)
            {
                throw new ArgumentException("--cert and --cert-thumbprint both name the certificate to decrypt with; give one of them.");
            }

            if (CertificatePassword is not null && CertificateFile is null)
            {
                throw new ArgumentException("--cert-password is the password of a --cert file, and no --cert was given.");
            }

            return;
        }

        if (InstallLogonTask || UninstallLogonTask)
        {
            string flag = InstallLogonTask ? "--install-logon-task" : "--uninstall-logon-task";
            string? other = (InstallLogonTask && UninstallLogonTask ? "--uninstall-logon-task" : null)
                ?? (Stop ? "--stop" : null)
                ?? (PauseRequest is not null ? "--pause" : null)
                ?? (ResumeRequest ? "--resume" : null)
                ?? (MarkRequest is not null ? "--mark" : null)
                ?? (ListDevices ? "--list-devices" : null);
            if (other is not null)
            {
                throw new ArgumentException($"{flag} cannot go with {other}.");
            }

            if (UninstallLogonTask)
            {
                return;
            }
        }

        if (ListDevices)
        {
            return;
        }

        if (!Server && !Record)
        {
            throw new ArgumentException("--no-server and --no-record together leave nothing to do.");
        }

        if (!Record && (!RemoteControl || !Server) && !Stream)
        {
            throw new ArgumentException("With recording and streaming both off at launch and remote control disabled, nothing could ever start.");
        }

        if (!CongestionControl && MaxLiveEncoders is not null)
        {
            throw new ArgumentException("--max-live-encoders limits the encoders for viewers on slow networks, and with --no-congestion-control none runs: give one or the other.");
        }

        // The tokens are not repeated back: they are secrets, and the error may end up in a log.
        if (ViewToken is not null && ViewToken == Token)
        {
            throw new ArgumentException("--view-token has to differ from --token: with the same secret, a viewer who may only watch could also control.");
        }

        if (CertificateFile is not null && CertificateThumbprint is not null)
        {
            throw new ArgumentException("--cert and --cert-thumbprint both name the server's certificate; give one of them.");
        }

        if (CertificatePassword is not null && CertificateFile is null)
        {
            throw new ArgumentException("--cert-password is the password of a --cert file, and no --cert was given.");
        }

        if (SipPassword is not null && Sip is null)
        {
            throw new ArgumentException("--sip-password is the password of a --sip user, and no --sip was given.");
        }

        if (SipAuthorityFile is not null && Sip is not { Encrypted: true })
        {
            throw new ArgumentException(Sip is null
                ? "--sip-ca is about the certificate of a --sip server, and no --sip was given."
                : "--sip-ca is about the certificate of a --sip server reached over TLS: add ;transport=tls to --sip.");
        }

        if (SipTrust && Sip is null)
        {
            throw new ArgumentException("--sip-trust lets the --sip server decide who may call, and with no --sip there is nothing to trust.");
        }

        if (Sip is not null && !Server)
        {
            throw new ArgumentException("--sip lets viewers reach the capture client's server through a SIP server, and with --no-server there is none.");
        }

        if (Encrypts && Container != ContainerFormat.Fmp4)
        {
            throw new ArgumentException("--encrypt-to needs --container fmp4 (the default): a file in the usual MP4 layout is rewritten when it is finished, which an encrypted file, written once from start to end, cannot be.");
        }

        if (Region is not null && Window is not null)
        {
            throw new ArgumentException("--region and --window both say what the stream of the screens is; give one of them.");
        }

        if ((Region is not null || Window is not null) && Screens.Count > 0)
        {
            throw new ArgumentException($"--screens does not go with {(Region is not null ? "--region" : "--window")}, which {(Region is not null ? "is cut from the screens it covers" : "is followed over every screen")}.");
        }

        if (CopyTo is FolderAddress copyFolder && string.Equals(copyFolder.Path, Path.TrimEndingDirectorySeparator(RecordingFolder), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"--copy-to has to be another folder than the one the recordings are saved in ({RecordingFolder}).");
        }

        // An option of another kind of destination is a mistake; with no --copy-to (or none, undoing capture.json's), they do nothing.
        if (CopyTo is not null && CopyUser is not null && (CopyTo as FolderAddress)?.Share is null)
        {
            throw new ArgumentException(CopyTo is FolderAddress
                ? "--copy-user is for a share given as \\\\server\\share\\path; --copy-to is a folder on this PC (or a drive letter, which is already connected)."
                : "--copy-user is for a share (\\\\server\\share\\path), not for cloud storage, whose credentials come from the environment.");
        }

        if (CopyTo is not null and not S3Address && (S3Endpoint is not null || S3Region is not null))
        {
            throw new ArgumentException($"{(S3Endpoint is not null ? "--s3-endpoint" : "--s3-region")} is for --copy-to s3://, and --copy-to is {CopyTo.Description}.");
        }
    }

    /// <summary>"1,3" or "all"; within one source the option can be given more than once, and the numbers add up.</summary>
    private void ParseScreens(string name, string text)
    {
        if (text.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            Screens.Clear();
            return;
        }

        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int number = ParseInt(name, part, 1, 64);
            if (!Screens.Contains(number))
            {
                Screens.Add(number);
            }
        }
    }

    private enum OptionKind
    {
        /// <summary>Takes one value; given again, the later one wins.</summary>
        Value,

        /// <summary>Takes one value each time; repeated, the values add up.</summary>
        List,

        /// <summary>On or off.</summary>
        Switch,
    }

    /// <param name="Names">Its names: the first one long ("--layout"), unless a short one comes first ("-o").</param>
    /// <param name="Apply">Sets it from a value (for an on/off option, "on" or "off").</param>
    /// <param name="Clear">For a list: empties it.</param>
    /// <param name="ShownOff">For an on/off option: the help shows --no-name, as it is on unless switched off.</param>
    /// <param name="CommandLineOnly">Not allowed in the configuration file.</param>
    private sealed record Option(
        string[] Names,
        OptionKind Kind,
        string? ValueName,
        string Help,
        Action<Options, string, string?> Apply,
        Action<Options>? Clear,
        bool ShownOff,
        bool CommandLineOnly);
}
