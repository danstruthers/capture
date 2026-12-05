using Capture.Audio;
using Capture.Output;
using Capture.Video;
using TerraFX.Interop.Windows;

namespace Capture;

/// <summary>
/// Wires the pieces together and is what remote-control requests act on.
/// <para>
/// There is one video pipeline per stream: one per screen in the separate layout, or a single one
/// for the whole desktop, and one more for the camera when one is chosen. Each pipeline and the
/// audio mixer feed both the MP4 recorder and the stream server, so a stream is encoded once
/// however many outputs use it. Nothing is captured unless something needs it: whenever the
/// recording state, the streaming state, the set of viewers or what they watch changes, the
/// session works out which streams are in use and switches each one's capture on or off to match.
/// </para>
/// <para>
/// Threads: requests arrive on the server's threads, and are carried out there (a layout change
/// builds and starts its streams on the thread that asked; a redaction changes the privacy there).
/// The recorder and the server report their changes on whichever thread made them. None of those
/// threads works out what follows from a change: each only signals the session's update thread,
/// which then works out what has to run (<see cref="UpdateDemand"/>) and sends viewers the state,
/// once for a burst of changes and at least once a second. So no class calls back into another
/// while holding a lock of its own. <c>_layoutLock</c> serializes changes to the set of streams
/// and their encoding: layout, frame rates, bit rate and JPEG quality, the camera, and shutdown.
/// </para>
/// </summary>
internal sealed class CaptureSession : IRemoteControl, IDisposable
{
    /// <summary>How often viewers get the state even when nothing changed: the recording time and the viewer counts keep moving.</summary>
    private static readonly TimeSpan StateInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long a list of connected devices is used before it is made again: the state goes out every second.</summary>
    private const long DeviceListMilliseconds = 2000;

    /// <summary>How often the screens are looked at for changes.</summary>
    private const long ScreenCheckMilliseconds = 1000;

    private readonly Options _options;
    private readonly SessionHost _host;
    private readonly MediaClock _clock;
    private readonly PauseTimeline _pauses; // the recorder's pauses, which every stream and the audio follow
    private readonly Privacy _privacy; // redactions, and screens, camera and audio paused on their own, which the streams and the audio follow
    private volatile VideoSettings _videoSettings; // replaced as a whole under _layoutLock (SetEncoding)
    private readonly AudioMixer? _audio;
    private readonly Mp4Recorder _recorder;
    private readonly RecordingRetention? _retention; // --keep-days and --max-folder-gb
    private readonly StreamServer? _server;
    private readonly string? _viewerToken; // what viewers have to give: --token, or one made up
    private readonly object _layoutLock = new();
    private readonly object _deviceListLock = new();

    // Not disposed: a late change notification may still signal it while the session shuts down.
    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread _updateThread;

    /// <summary>Every stream: the screens', then the camera's. Read without a lock; replaced as a whole under <c>_layoutLock</c>.</summary>
    private volatile VideoPipeline[] _pipelines = [];
    private VideoPipeline[] _screens = [];
    private readonly CameraStream _camera;
    private volatile int _frameRate;
    private ScreenLayout _layout;
    private IReadOnlyList<DisplayInfo> _displays;
    private StatusLine? _statusLine;
    private IReadOnlyList<AudioDeviceInfo> _audioDevices = [];
    private long? _audioDevicesListedAt;
    private IReadOnlyList<CameraDevice> _cameras = [];
    private long? _camerasListedAt;
    private bool _started;
    private long _nextScreenCheck;
    private bool _screensDifferedOnce;
    private string? _screenCheckFailure;
    private bool _keepingAwake;
    private string? _title;
    private bool _titleWorks = true;
    private int _faulted;
    private volatile bool _disposed;

    /// <param name="screens">The screens to capture, as the options name them (<see cref="DisplayInfo.Select(IReadOnlyCollection{int})"/>).</param>
    /// <param name="audioSelection">What to record audio from (<see cref="AudioSelection"/>), when audio is on.</param>
    /// <param name="camera">The camera to capture as well, if any. If it cannot be used, the capture starts without it and viewers are told why.</param>
    /// <param name="host">The machine's screens, cameras, audio devices and encoders: <see cref="SessionHost.Real"/>, unless a test puts stand-ins in their place.</param>
    public CaptureSession(Options options, IReadOnlyList<DisplayInfo> screens, IReadOnlyList<string> audioSelection, CameraDevice? camera = null, SessionHost? host = null)
    {
        _options = options;
        _clock = new MediaClock();
        _pauses = new PauseTimeline(_clock);
        _privacy = new Privacy(_clock);
        _host = host ?? SessionHost.Real;
        _frameRate = options.Fps;
        _camera = new CameraStream(options.CameraFps, CreateCameraPipeline, () => _host.ListCameras(), Publish, () => _started);
        _layout = options.Layout;
        _updateThread = new Thread(UpdateLoop) { IsBackground = true, Name = "session-updates" };
        _videoSettings = options.ToVideoSettings();

        _displays = screens;
        PlaceFixedRedactions();
        VideoPipeline[] pipelines = CreateScreenPipelines(_layout, _displays);

        try
        {
            if (options.Audio)
            {
                var supervisor = new AudioDeviceSupervisor(_clock, _host.AudioEndpoints, audioSelection);
                _audio = new AudioMixer(_clock, supervisor, _pauses, _privacy);
                Log.Info($"Audio: {DescribeAudioSelection(supervisor)} -> 16-bit PCM, {PcmFormat.SampleRate} Hz, mono ({StreamFormat.SampleRate} Hz for viewers)");
            }
            else
            {
                Log.Info("Audio: off");
            }

            TimeSpan? segment = options.SegmentSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
            _recorder = new Mp4Recorder(options.OutputDirectory, options.Output, segment, options.Overwrite, _audio is not null, format: options.Container, pauses: _pauses);
            _recorder.StateChanged += OnStateChanged;
            _recorder.InForce = PrivacyInForce;
            Log.Info($"Recordings are saved in {_recorder.Folder}");
            if (options.KeepDays is not null || options.MaxFolderGigabytes is not null)
            {
                _retention = new RecordingRetention(
                    _recorder.Folder,
                    _recorder.IsRecordingFile,
                    () => _recorder.GetFiles().Where(file => !file.Finished).Select(file => file.Path),
                    options.KeepDays,
                    options.MaxFolderGigabytes);
            }

            if (options.Server)
            {
                // Beyond this PC a token is a must: one is made up if none was set.
                _viewerToken = options.Token ?? (System.Net.IPAddress.IsLoopback(options.Bind) ? null : StreamServer.NewToken());
                var settings = new StreamSettings(options.Bind, options.Port, options.AllowedOrigins, options.Stun, options.Profile, options.RemoteControl, _viewerToken);
                StreamingState initial = options.Stream ? StreamingState.Streaming : StreamingState.Stopped;
                _server = new StreamServer(settings, this, initial, options.VideoMode, _audio is not null);
                _server.Changed += OnStateChanged;
            }

            foreach (VideoPipeline pipeline in pipelines)
            {
                Wire(pipeline);
            }

            _screens = pipelines;
            if (camera is not null)
            {
                _camera.Open(camera);
            }

            Publish();

            (string rate, string? warning) = _recorder.DescribeCost(_pipelines.Select(pipeline => pipeline.Config.BitrateBps));
            Log.Info(rate);
            if (warning is not null)
            {
                Log.Warn(warning);
            }

            if (_audio is not null)
            {
                _audio.FrameMixed += OnAudioFrame;
            }
        }
        catch
        {
            foreach (VideoPipeline pipeline in pipelines)
            {
                pipeline.Dispose();
            }

            _camera.Pipeline?.Dispose();
            _recorder?.Dispose();
            _audio?.Dispose();
            throw;
        }
    }

    /// <summary>Raised once when capture cannot continue.</summary>
    public event Action<Exception>? Faulted;

    public Exception? Failure { get; private set; }

    /// <summary>Why the last recording stopped by itself, if it did; null once a new one starts.</summary>
    public string? RecordingProblem => _recorder.GetStatus().Problem;

    public RecordingState RecordingState => _recorder.State;

    public void Start()
    {
        if (_server is not null)
        {
            _server.Start();
            string control = _options.RemoteControl ? "watch and control" : "watch";
            string streaming = $"Streaming is {(_options.Stream ? $"on ({Describe(_options.VideoMode)})" : "off until a viewer starts it")}.";
            IReadOnlyList<(string Url, string? Adapter)> addresses = StreamServer.ViewerAddresses(_options.Bind, _options.Port);
            string query = _viewerToken is null ? string.Empty : $"?token={_viewerToken}";
            if (addresses.Count == 1)
            {
                Log.Info($"Open {addresses[0].Url}{query} in a browser to {control}. {streaming}");
            }
            else
            {
                Log.Info($"Listening on port {_options.Port} of every address. Open one of these in a browser to {control}. {streaming}");
                foreach ((string url, string? adapter) in addresses)
                {
                    Log.Info($"  {url}{query} ({adapter})");
                }
            }

            if (_viewerToken is not null && _options.Token is null)
            {
                Log.Info("The token in the address is what lets a viewer in. It is a new one at each start; to keep one, set \"token\" in capture.json (or --token).");
            }

            if (!System.Net.IPAddress.IsLoopback(_options.Bind))
            {
                Log.Info($"Viewers on other PCs need Windows Firewall to let capture.exe in (TCP port {_options.Port}, and UDP for WebRTC); " +
                         "see \"Watching from another PC\" in the README.");
            }
        }

        foreach (string warning in ExposureWarnings(_options, _viewerToken))
        {
            Log.Warn(warning);
        }

        _audio?.Start();
        lock (_layoutLock)
        {
            foreach (VideoPipeline pipeline in _pipelines)
            {
                pipeline.Start();
            }

            _started = true;
        }

        if (_options.Record)
        {
            _recorder.Start();
        }
        else
        {
            Log.Info("Recording is off until a viewer starts it.");
        }

        _changed.Set(); // the first update: switch on what is already needed
        _updateThread.Start();

        if (_options.StatsSeconds > 0)
        {
            TimeSpan interval = TimeSpan.FromSeconds(_options.StatsSeconds);
            _statusLine = new StatusLine(interval, _clock, () => _pipelines, _recorder, _audio, _server);
        }
    }

    /// <summary>The state viewers are sent: each part made by <see cref="SessionState"/> or the piece it is about.</summary>
    public StateMessage GetState() =>
        new(
            RemoteControl: _options.RemoteControl,
            Layout: _layout,
            Recording: SessionState.Recording(_recorder.GetStatus(), _recorder.Folder, _recorder.GetFiles()),
            Streaming: new StreamingInfo(_server?.State ?? StreamingState.Stopped, _server?.ViewerCount ?? 0, _server?.ClientCount ?? 0),
            Video: new VideoInfo(_server?.Mode ?? _options.VideoMode, _frameRate, _videoSettings.JpegQuality, _videoSettings.BitrateBps / 1000),
            Sources: [.. _pipelines.Select(pipeline => SessionState.Source(pipeline, _server?.ViewersOf(pipeline.Id) ?? 0))],
            Audio: _audio is null ? AudioInfo.Off : SessionState.Audio(_audio.Devices, ConnectedAudioDevices()),
            Camera: _camera.Describe(ConnectedCameras()),
            Privacy: DescribePrivacy());

    public void Execute(CommandRequest command)
    {
        RefuseIfShuttingDown();
        PauseReason reason = command.Reason ?? PauseReason.Manual;
        bool pause = command.Action == CommandAction.Pause;
        switch (command.Target, command.Action)
        {
            case (CommandTarget.Recording, CommandAction.Start): _recorder.Start(); break;
            case (CommandTarget.Recording, CommandAction.Stop): _recorder.Stop(); break;
            case (CommandTarget.Recording, CommandAction.Pause): _recorder.Pause(reason); break;
            case (CommandTarget.Recording, CommandAction.Resume): _recorder.Resume(); break;
            case (CommandTarget.Recording, CommandAction.Mark): _recorder.Mark(command.Label); break;
            case (CommandTarget.Streaming, CommandAction.Start): Server().StartStreaming(); break;
            case (CommandTarget.Streaming, CommandAction.Stop): Server().StopStreaming(); break;
            case (CommandTarget.Streaming, CommandAction.Pause): Server().PauseStreaming(); break;
            case (CommandTarget.Streaming, CommandAction.Resume): Server().ResumeStreaming(); break;
            case (CommandTarget.Screen, _): PauseScreen(command.Screen!.Value, pause ? reason : null); break;
            case (CommandTarget.Camera, _): PauseCamera(pause ? reason : null); break;
            case (CommandTarget.Microphone, _): PauseAudio(AudioDeviceKind.Input, "The microphones", pause ? reason : null); break;
            case (CommandTarget.Speakers, _): PauseAudio(AudioDeviceKind.Output, "The speakers", pause ? reason : null); break;
        }
    }

    public (string Folder, IReadOnlyList<RecordedFile> Files) GetRecordings() => (_recorder.Folder, _recorder.GetFiles());

    public IReadOnlyList<(string Id, VideoStats Stats)> GetVideoStats() => [.. _pipelines.Select(pipeline => (pipeline.Id, pipeline.GetStats()))];

    /// <summary>
    /// Hides an area of the screens from now on, moves one, changes how it looks or sounds, or
    /// stops. An area is cut to the screens being captured. Every screen's stream, recorded or
    /// watched, shows the redactions from its next picture; while a pci or sensitive redaction is there,
    /// the audio is silence or garbled (and is still recorded). Redactions set in the options
    /// (--redact) cannot be changed or removed.
    /// </summary>
    public void Redact(RedactRequest request)
    {
        RefuseIfShuttingDown();
        RedactionAudio audioBefore = _privacy.Audio;
        try
        {
            switch (request.Action)
            {
                case RedactAction.Add:
                    var look = new RedactionLook(request.Video ?? RedactionVideo.Blank, request.Color ?? RedactionColor.Black);
                    Redaction added = _privacy.Add(Place(new RedactionPlace(request.Area, request.Screen)), request.Kind!.Value, look, request.Audio);
                    Log.Info($"Redacting {added.Area} (redaction {added.Id}: {added.Describe()}).");
                    Note("redact", $"redaction {added.Id} added over {added.Area}: {added.Describe()}", redaction: added);
                    break;

                case RedactAction.Update:
                    int id = request.Redaction!.Value;
                    DesktopRect? area = request.Area is not null || request.Screen is not null ? Place(new RedactionPlace(request.Area, request.Screen)) : null;
                    Redaction updated = _privacy.Update(id, area, request.Kind, request.Video, request.Color, request.Audio) ?? throw NoSuchRedaction(id);
                    Log.Info($"Redaction {id} is now {updated.Area} ({updated.Describe()}).");
                    Note("redact", $"redaction {id} is now over {updated.Area}: {updated.Describe()}", redaction: updated);
                    break;

                case RedactAction.Remove:
                    Redaction? removed = _privacy.Screens.Redactions.FirstOrDefault(redaction => redaction.Id == request.Redaction);
                    if (!_privacy.Remove(request.Redaction!.Value))
                    {
                        throw NoSuchRedaction(request.Redaction.Value);
                    }

                    Log.Info($"Stopped redaction {request.Redaction}; {Count(_privacy.Screens.Redactions.Count, "redaction")} left.");
                    Note("redact", $"redaction {request.Redaction} removed", redaction: removed);
                    break;

                default:
                    int cleared = _privacy.Clear();
                    Log.Info(cleared == 0 ? "No redaction to stop." : $"Stopped {Count(cleared, "redaction")}.");
                    if (cleared > 0)
                    {
                        Note("redact", $"{Count(cleared, "redaction")} removed: every one but those set in the options");
                    }

                    break;
            }
        }
        catch (Exception ex) when (ex is (InvalidOperationException or ArgumentException) and not RefusedException)
        {
            throw new RefusedException(ex.Message, ex); // one set in the options, or a sound its kind does not allow (Privacy throws these)
        }

        RedactionAudio audio = _privacy.Audio;
        if (audio != audioBefore)
        {
            Log.Info(audio switch
            {
                RedactionAudio.Mute => "The sound is muted while card details or other sensitive data are redacted.",
                RedactionAudio.Garble => "The sound is garbled while card details or other sensitive data are redacted.",
                _ => "The sound is back: no redaction mutes or garbles it now.",
            });
            Note("sound", audio.Describe() ?? "the sound back");
        }

        OnStateChanged();
    }

    private static RefusedException NoSuchRedaction(int id) => new($"There is no redaction {id} (any more).");

    /// <summary>What is kept out of the capture now, as events for a file that begins: each redaction, and what is paused on its own.</summary>
    private IEnumerable<RecordingEvent> PrivacyInForce()
    {
        ScreenPrivacy screens = _privacy.Screens;
        foreach (Redaction redaction in screens.Redactions)
        {
            yield return new RecordingEvent(0, default, "redact", $"redaction {redaction.Id} over {redaction.Area}: {redaction.Describe()}") { Redaction = redaction };
        }

        foreach (PausedScreen paused in screens.PausedScreens)
        {
            yield return new RecordingEvent(0, default, "pause-screen", $"screen {paused.Screen} paused for {paused.Reason.Label()}") { Reason = paused.Reason, Screen = paused.Screen };
        }

        if (_privacy.Camera is { } camera)
        {
            yield return new RecordingEvent(0, default, "pause-camera", $"the camera paused for {camera.Label()}") { Reason = camera };
        }

        foreach ((string devices, PauseTimeline pauses) in new[] { ("microphones", _privacy.Microphone), ("speakers", _privacy.Speakers) })
        {
            if (pauses.Current is { } reason)
            {
                yield return new RecordingEvent(0, default, $"pause-{devices}", $"the {devices} paused for {reason.Label()}") { Reason = reason };
            }
        }

        if (_privacy.Audio.Describe() is { } sound)
        {
            yield return new RecordingEvent(0, default, "sound", sound);
        }
    }

    /// <summary>Writes a privacy change in the event log of every file being recorded (<see cref="Mp4Recorder.Note"/>).</summary>
    private void Note(string type, string text, PauseReason? reason = null, int? screen = null, Redaction? redaction = null) =>
        _recorder.Note(new RecordingEvent(0, default, type, text) { Reason = reason, Screen = screen, Redaction = redaction });

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";

    /// <summary>The refusal for a screen that is not among those captured.</summary>
    private static string NotCaptured(int number, IReadOnlyList<DisplayInfo> displays) =>
        $"Screen {number} is not being captured (screens: {string.Join(", ", displays.Select(display => display.Number))}).";

    private PrivacyInfo DescribePrivacy()
    {
        ScreenPrivacy screens = _privacy.Screens;
        return new PrivacyInfo(
            screens.Redactions,
            screens.PausedScreens,
            _privacy.Camera,
            _privacy.Microphone.Current,
            _privacy.Speakers.Current,
            Privacy.AudioOf(screens.Redactions));
    }

    /// <summary>
    /// Where a redaction goes on the desktop, cut to the screens being captured. Refused if a screen
    /// it names is not captured, or if less than <see cref="Privacy.MinSize"/> pixels of it each way
    /// are on the screens: it would hide nothing.
    /// </summary>
    private DesktopRect Place(RedactionPlace place) =>
        TryPlace(place, out DesktopRect area, out string? problem) ? area : throw new RefusedException(problem);

    private bool TryPlace(RedactionPlace place, out DesktopRect area, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? problem)
    {
        IReadOnlyList<DisplayInfo> displays = _displays;
        DesktopRect bounds;
        DesktopRect wanted;
        if (place.Screen is { } number and not RedactionPlace.AllScreens)
        {
            DisplayInfo? display = displays.FirstOrDefault(d => d.Number == number);
            if (display is null)
            {
                area = default;
                problem = NotCaptured(number, displays);
                return false;
            }

            bounds = display.Rect;
            wanted = place.Area?.Offset(display.Left, display.Top) ?? bounds;
        }
        else
        {
            // On the desktop, or (with no area) every screen: all of what is captured.
            bounds = DesktopRect.Bounds(displays.Select(display => display.Rect));
            wanted = place.Area ?? bounds;
        }

        area = wanted.Intersect(bounds);
        if (area.Width < Privacy.MinSize || area.Height < Privacy.MinSize)
        {
            problem = $"The area to redact ({place}) has to cover at least {Privacy.MinSize}x{Privacy.MinSize} pixels of the screens being captured ({bounds}).";
            return false;
        }

        problem = null;
        return true;
    }

    /// <summary>
    /// Puts the redactions set in the options (--redact) where they belong on the screens as they
    /// are now: at the start, and whenever the screens change.
    /// </summary>
    private void PlaceFixedRedactions()
    {
        var areas = new List<(DesktopRect Area, RedactionLook Look)>();
        foreach (FixedRedaction redaction in _options.Redact)
        {
            if (TryPlace(redaction.Place, out DesktopRect area, out string? problem))
            {
                areas.Add((area, redaction.Look));
            }
            else
            {
                Log.Warn($"--redact {redaction}: {problem} It is left out until it fits.");
            }
        }

        _privacy.SetFixed(areas);
        if (areas.Count > 0)
        {
            Log.Info($"Always redacted: {string.Join("; ", areas.Select(fixedOne => fixedOne.Look == default ? fixedOne.Area.ToString() : $"{fixedOne.Area} ({fixedOne.Look})"))}.");
        }
    }

    private void PauseScreen(int number, PauseReason? reason)
    {
        IReadOnlyList<DisplayInfo> displays = _displays;
        if (reason is not null && !displays.Any(display => display.Number == number))
        {
            throw new RefusedException(NotCaptured(number, displays));
        }

        if (_privacy.PauseScreen(number, reason))
        {
            Log.Info(reason is { } r ? $"Screen {number} is paused ({r.Label()}): it is not recorded or streamed, and shows PAUSED instead." : $"Screen {number} is captured again.");
            Note(reason is null ? "resume-screen" : "pause-screen", reason is { } why ? $"screen {number} paused for {why.Label()}" : $"screen {number} resumed", reason, number);
            OnStateChanged();
        }
    }

    private void PauseCamera(PauseReason? reason)
    {
        if (_privacy.PauseCamera(reason))
        {
            Log.Info(reason is { } r ? $"The camera is paused ({r.Label()}): it shows the PAUSED card and is not captured." : "The camera is captured again.");
            Note(reason is null ? "resume-camera" : "pause-camera", reason is { } why ? $"the camera paused for {why.Label()}" : "the camera resumed", reason);
            OnStateChanged();
        }
    }

    /// <summary>Pauses the microphones or the speakers on their own (the audio goes on, as silence from them), or resumes them.</summary>
    /// <param name="what">"The microphones" or "The speakers", for the log.</param>
    private void PauseAudio(AudioDeviceKind kind, string what, PauseReason? reason)
    {
        if (_audio is null)
        {
            throw new RefusedException("Audio is turned off on the capture client (--no-audio).");
        }

        if (_privacy.PauseAudio(kind, reason))
        {
            Log.Info(reason is { } r ? $"{what} are paused ({r.Label()}): silence from them is recorded." : $"{what} are recorded again.");
            string devices = kind == AudioDeviceKind.Input ? "microphones" : "speakers";
            Note(reason is null ? $"resume-{devices}" : $"pause-{devices}", reason is { } why ? $"the {devices} paused for {why.Label()}" : $"the {devices} resumed", reason);
            OnStateChanged();
        }
    }

    /// <summary>
    /// Applies the settings of a "configure" request. Their values were checked when it was read;
    /// here, before anything is applied, each is checked against what there is (audio on, the
    /// devices and the camera connected, the screens there), so that a request that cannot be
    /// carried out changes nothing. They are then applied in this order: frame rate, bit rate and
    /// JPEG quality, camera, video mode, layout, audio. Only a device that fails as it is opened can still refuse a setting
    /// after the ones before it have been applied.
    /// </summary>
    public void Configure(ConfigureRequest settings)
    {
        RefuseIfShuttingDown();
        Check(settings);

        try
        {
            if (settings.FrameRate is { } fps)
            {
                SetFrameRate(fps);
            }

            if (settings.BitrateKbps is not null || settings.JpegQuality is not null)
            {
                int? bitrate = settings.BitrateKbps switch
                {
                    null => _videoSettings.BitrateBps,
                    ConfigureRequest.AutomaticBitrate => null,
                    { } kbps => kbps * 1000,
                };
                SetEncoding(bitrate, settings.JpegQuality ?? _videoSettings.JpegQuality);
            }

            // Together, so that a camera switched on with a rate opens at that rate, and the camera
            // being switched from is not set up again for it first.
            if (settings.Camera is { } camera)
            {
                SetCamera(camera == ConfigureRequest.NoCamera ? null : camera, settings.CameraFrameRate);
            }
            else if (settings.CameraFrameRate is { } cameraFps)
            {
                SetCameraFrameRate(cameraFps);
            }

            if (settings.VideoMode is { } mode)
            {
                Server().SetMode(mode);
            }

            if (settings.Layout is { } layout)
            {
                SetLayout(layout);
            }

            if (settings.AudioDevices is { } entries)
            {
                SetAudioSelection(entries);
            }
        }
        finally
        {
            // Whatever did change, before a setting was refused, viewers hear about.
            if (!settings.IsEmpty)
            {
                OnStateChanged();
            }
        }
    }

    /// <summary>Refuses a "configure" request that could not be carried out, naming the setting, before anything is applied. Changes nothing.</summary>
    private void Check(ConfigureRequest settings)
    {
        if (settings.VideoMode is not null && _server is null)
        {
            throw new RefusedException("videoMode: the capture client was started without its server (--no-server).");
        }

        if (settings.Camera is { } camera && camera != ConfigureRequest.NoCamera
            && _camera.Device?.Id != camera
            && !_host.ListCameras().Any(device => device.Id == camera))
        {
            throw new RefusedException("camera: that camera is not connected (any more).");
        }

        if (settings.Layout is not null)
        {
            LookUpDisplays("layout: ");
        }

        if (settings.AudioDevices is { } entries)
        {
            AudioDeviceSupervisor devices = _audio?.Devices ?? throw new RefusedException("audioDevices: audio is turned off on the capture client (--no-audio).");
            devices.Check(entries);
        }
    }

    /// <summary>
    /// The screens the options name, looked up now. Throws <see cref="RefusedException"/>, its
    /// message after <paramref name="prefix"/>, when they cannot be: one named is not attached, or
    /// Windows lists none at all for a moment.
    /// </summary>
    private IReadOnlyList<DisplayInfo> LookUpDisplays(string prefix = "")
    {
        try
        {
            return _host.SelectDisplays(_options.Screens);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new RefusedException(prefix + ex.Message, ex);
        }
    }

    /// <summary>
    /// Switches between one stream per screen and one stream for the whole desktop. The screens are
    /// looked up again, so this also picks up screens that were added, removed or rearranged. A
    /// recording in progress carries on with the new streams (<see cref="Mp4Recorder.SetSources"/>).
    /// The camera's stream is not touched.
    /// </summary>
    public void SetLayout(ScreenLayout layout)
    {
        lock (_layoutLock)
        {
            // Checked under the lock that Dispose takes to dispose the streams: streams built after that would never be disposed.
            RefuseIfShuttingDown();

            IReadOnlyList<DisplayInfo> displays = LookUpDisplays();
            if (layout == _layout && displays.SequenceEqual(_displays))
            {
                return;
            }

            Log.Info(layout == _layout ? "The screens have changed; setting the streams up again." : $"Switching to the {Describe(layout)} layout.");

            // Build the new streams before taking down the old ones, so a failure leaves things as they were.
            // A screen can only be duplicated once at a time, so the new streams take each screen's
            // desktop duplication over from the old ones when they start capturing.
            VideoPipeline[] created = CreateScreenPipelines(layout, displays);

            // The old streams' last frames still reach the recorder and the viewers while they shut down.
            foreach (VideoPipeline pipeline in _screens)
            {
                pipeline.Dispose();
            }

            _layout = layout;
            _displays = displays;
            PlaceFixedRedactions(); // those given on a screen move with it
            foreach (VideoPipeline pipeline in created)
            {
                Wire(pipeline);
                if (_started)
                {
                    pipeline.Start();
                }
            }

            _screens = created;
            Publish();
        }

        OnStateChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _changed.Set();
        Threads.Stop(_updateThread, TimeSpan.FromSeconds(2), "shutting down without it");

        _statusLine?.Dispose();

        // Sources first, so the last frames reach the outputs before those are closed.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name, Action action)
        {
            long started = timer.ElapsedMilliseconds;
            action();
            steps.Add($"{name} {timer.ElapsedMilliseconds - started} ms");
        }

        // A change of layout or camera holds the lock while it builds streams, which can take a few
        // seconds. Wait that long, but no longer: the recording still has to be finalized before
        // Windows ends a process whose console was closed.
        if (Monitor.TryEnter(_layoutLock, TimeSpan.FromSeconds(2)))
        {
            try
            {
                foreach (VideoPipeline pipeline in _pipelines)
                {
                    Step(pipeline.Id, pipeline.Dispose);
                }
            }
            finally
            {
                Monitor.Exit(_layoutLock);
            }
        }
        else
        {
            Log.Warn("A change of streams is still under way; finishing the recording without waiting for it.");
        }

        // The recorder before the server: closing a viewer that has stopped reading can take a
        // while, and the files must not wait for that.
        Step("audio", () => _audio?.Dispose());
        Step("recorder", _recorder.Dispose);
        Step("retention", () => _retention?.Dispose());
        Step("server", () => _server?.Dispose());
        Log.Debug($"Shut down: {string.Join(", ", steps)}.");
    }

    /// <summary>"the default recording device (Microphone (USB Audio)) + Speakers (Realtek(R) Audio)".</summary>
    private static string DescribeAudioSelection(AudioDeviceSupervisor devices)
    {
        IReadOnlyList<AudioEntryStatus> inputs = devices.GetEntries();
        return inputs.Count == 0
            ? "nothing (silence)"
            : string.Join(" + ", inputs.Select(input => AudioSelection.Label(input.Id, input.Device)));
    }

    /// <summary>
    /// Settings that let others see more than a capture client on its own PC normally shows, each
    /// said once at startup, whether it came from the command line or a capture.json: listening
    /// beyond this PC, letting any web page connect, and saving to another computer.
    /// </summary>
    /// <param name="token">The token viewers need, or null if they need none.</param>
    internal static IEnumerable<string> ExposureWarnings(Options options, string? token)
    {
        string watch = options.RemoteControl ? "watch and control the capture" : "watch the capture";
        if (options.Server && !System.Net.IPAddress.IsLoopback(options.Bind))
        {
            yield return $"Listening beyond this PC ({options.Bind}): anyone on the network who has the token can {watch}.";
        }

        if (options.Server && options.AllowedOrigins.Contains("*"))
        {
            yield return token is null
                ? $"--allow-origin * lets any web site open in a browser on this PC {watch}. Name the viewer page's origin instead, or set a --token."
                : "--allow-origin * lets a page from any web site connect; only the token keeps them out.";
        }

        if (IsNetworkFolder(options.OutputDirectory))
        {
            yield return $"Recordings are saved on another computer ({options.OutputDirectory}): whoever can read that folder can watch them.";
        }
    }

    /// <summary>A shared folder (\\server\share) or a drive letter mapped to one.</summary>
    internal static bool IsNetworkFolder(string folder)
    {
        if (folder.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (folder.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return !folder.StartsWith(@"\\?\", StringComparison.Ordinal) && !folder.StartsWith(@"\\.\", StringComparison.Ordinal);
        }

        try
        {
            return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Describe(VideoMode mode) => mode == VideoMode.Jpeg ? "JPEG over WebSocket" : "H.264 over WebRTC";

    private static string Describe(ScreenLayout layout) => layout == ScreenLayout.Desktop ? "whole-desktop" : "separate-screens";

    private static void LogPipeline(VideoPipeline pipeline)
    {
        IFrameSource source = pipeline.Source;
        H264EncoderConfig config = pipeline.Config;
        string where = source is IScreenSource screen ? $" at ({screen.Area.Left},{screen.Area.Top})" : string.Empty;
        Log.Info($"  {pipeline.Name}: {source.Width}x{source.Height}{where} -> {config.Width}x{config.Height} @ {config.Fps} fps, " +
                 $"H.264 {config.Profile} {config.BitrateBps / 1000} kbit/s; {pipeline.CaptureMethod}; " +
                 $"{pipeline.EncoderName} ({(pipeline.EncoderIsHardware ? "hardware" : "software")})");
    }

    private void RefuseIfShuttingDown()
    {
        if (_disposed)
        {
            throw new RefusedException("The capture client is shutting down.");
        }
    }

    private StreamServer Server() =>
        _server ?? throw new RefusedException("The capture client was started without its server (--no-server).");

    private VideoPipeline[] CreateScreenPipelines(ScreenLayout layout, IReadOnlyList<DisplayInfo> displays)
    {
        IReadOnlyList<CaptureArea> areas = CaptureArea.ForLayout(layout, displays);
        var created = new List<VideoPipeline>();
        try
        {
            foreach (CaptureArea area in areas)
            {
                IScreenSource capturer = _host.OpenScreen(area, _options.DrawCursor, _options.Capture);
                created.Add(new VideoPipeline(capturer, _frameRate, _videoSettings, _clock, _host.CreateEncoder, _pauses, _privacy));
            }
        }
        catch
        {
            foreach (VideoPipeline pipeline in created)
            {
                pipeline.Dispose();
            }

            throw;
        }

        string screens = string.Join(", ", displays.Select(display => display.Number));
        string plural = displays.Count > 1 ? "s" : string.Empty;
        Log.Info(layout == ScreenLayout.Desktop
            ? $"Video: one stream of the whole desktop (screen{plural} {screens})"
            : $"Video: one stream per screen (screen{plural} {screens})");

        foreach (VideoPipeline pipeline in created)
        {
            LogPipeline(pipeline);
        }

        return [.. created];
    }

    /// <summary>
    /// A pipeline for the camera, wired to the outputs (but not yet published or started). With
    /// <paramref name="modes"/> (the camera's modes, known from its current pipeline) the camera is
    /// not opened here, only once its pictures are wanted.
    /// </summary>
    private VideoPipeline CreateCameraPipeline(CameraDevice device, int fps, IReadOnlyList<CameraMode>? modes = null)
    {
        // The camera has its own limit (--camera-max-height), not the screens'.
        VideoSettings settings = _videoSettings with { MaxWidth = null, MaxHeight = _options.CameraMaxHeight };
        ICameraSource capturer = _host.OpenCamera(device, fps, VideoPipeline.MaxOutputSize(settings), modes);
        var pipeline = new VideoPipeline(capturer, fps, settings, _clock, _host.CreateEncoder, _pauses, _privacy);
        Log.Info("Video: the camera");
        LogPipeline(pipeline);
        if (!CameraDevices.Delivers(capturer.Mode.Fps, fps))
        {
            Log.Info($"  {device.Name} delivers at most {capturer.Mode.Fps:0.##} fps; its pictures are repeated to make {fps} fps.");
        }

        Wire(pipeline);
        return pipeline;
    }

    /// <summary>
    /// Sends a new pipeline's frames to the outputs. A screen that fails ends the capture; the
    /// camera is extra, so when it fails the capture carries on without it.
    /// </summary>
    private void Wire(VideoPipeline pipeline)
    {
        string id = pipeline.Id;
        pipeline.FrameEncoded += frame =>
        {
            _recorder.WriteVideo(id, frame);
            _server?.SendVideo(id, frame);
        };
        pipeline.JpegEncoded += frame => _server?.SendPicture(id, frame);
        if (pipeline.Source.Kind == SourceKind.Camera)
        {
            pipeline.Faulted += exception =>
            {
                _camera.OnFaulted(pipeline, exception);
                OnStateChanged();
            };
        }
        else
        {
            pipeline.Faulted += OnVideoFaulted;
        }
    }

    /// <summary>
    /// Makes the screens and the camera the current streams and tells the outputs about them. Each
    /// output works out for itself which streams are new or put in place of others, and touches
    /// only those: a recording starts files for them, and the viewers watching them get a new
    /// WebRTC session.
    /// </summary>
    private void Publish()
    {
        VideoPipeline[] pipelines = _camera.Pipeline is { } camera ? [.. _screens, camera] : _screens;
        _pipelines = pipelines;
        EncodedStream[] streams = [.. pipelines.Select(pipeline => pipeline.Stream)];
        _recorder.SetSources(streams);
        _server?.SetSources(streams);
    }

    private void SetAudioSelection(IReadOnlyList<string> entries)
    {
        AudioDeviceSupervisor devices = _audio?.Devices ?? throw new RefusedException("Audio is turned off on the capture client (--no-audio).");
        IReadOnlyList<string> before = devices.Selection;
        devices.SetSelection(entries);
        if (!devices.Selection.SequenceEqual(before))
        {
            Log.Info($"Audio is now recorded from {DescribeAudioSelection(devices)}.");
        }
    }

    /// <summary>The connected audio devices, listed again at most every two seconds.</summary>
    private IReadOnlyList<AudioDeviceInfo> ConnectedAudioDevices() =>
        Listed(ref _audioDevices, ref _audioDevicesListedAt, AudioDevices.Enumerate, "audio devices");

    /// <summary>The connected cameras, listed again at most every two seconds.</summary>
    private IReadOnlyList<CameraDevice> ConnectedCameras() =>
        Listed(ref _cameras, ref _camerasListedAt, _host.ListCameras, "cameras");

    private IReadOnlyList<T> Listed<T>(ref IReadOnlyList<T> list, ref long? listedAt, Func<IReadOnlyList<T>> enumerate, string what)
    {
        lock (_deviceListLock)
        {
            long now = Environment.TickCount64;
            if (listedAt is not { } at || now - at >= DeviceListMilliseconds)
            {
                try
                {
                    list = enumerate();
                }
                catch (Exception ex)
                {
                    Log.Debug($"Listing the {what} failed: {ex.Message}");
                }

                listedAt = now;
            }

            return list;
        }
    }

    /// <summary>
    /// Changes the H.264 bit rate of every stream (null: each works its own out) and the quality of
    /// the JPEG pictures, while running. Each stream's encoder is replaced before its next frame.
    /// New streams (a layout change, another camera) are set up with them too.
    /// </summary>
    private void SetEncoding(int? bitrateBps, int jpegQuality)
    {
        lock (_layoutLock)
        {
            if (bitrateBps == _videoSettings.BitrateBps && jpegQuality == _videoSettings.JpegQuality)
            {
                return;
            }

            _videoSettings = _videoSettings with { BitrateBps = bitrateBps, JpegQuality = jpegQuality };
            foreach (VideoPipeline pipeline in _pipelines)
            {
                pipeline.SetBitrate(bitrateBps);
                pipeline.SetJpegQuality(jpegQuality);
            }
        }

        Log.Info($"Encoding: H.264 at {(bitrateBps is { } bps ? $"{bps / 1000} kbit/s a stream" : "a bit rate worked out for each stream")}, JPEG quality {jpegQuality}.");
    }

    private void SetFrameRate(int fps)
    {
        // Under the layout lock: a layout change builds its new streams at _frameRate, and must see
        // either the old rate (and get the change below) or the new one.
        lock (_layoutLock)
        {
            if (fps == _frameRate)
            {
                return;
            }

            _frameRate = fps;
            foreach (VideoPipeline pipeline in _screens)
            {
                pipeline.SetFrameRate(fps);
            }
        }

        Log.Info($"Frame rate is now {fps} fps.");
    }

    /// <summary>Changes the camera's frame rate (<see cref="CameraStream.SetFrameRate"/>).</summary>
    private void SetCameraFrameRate(int fps)
    {
        lock (_layoutLock)
        {
            RefuseIfShuttingDown();
            _camera.SetFrameRate(fps);
        }
    }

    /// <summary>Captures the camera with this id as well, or (null) no camera; at <paramref name="fps"/>, when given (<see cref="CameraStream.Set"/>).</summary>
    private void SetCamera(string? id, int? fps)
    {
        lock (_layoutLock)
        {
            // Checked under the lock that Dispose takes to dispose the streams: streams built after that would never be disposed.
            RefuseIfShuttingDown();
            _camera.Set(id, fps);
        }
    }

    /// <summary>Takes down the camera's stream if it failed; the screens carry on. Runs on the update thread only.</summary>
    private void DropFailedCamera()
    {
        if (!_camera.HasFailed)
        {
            return; // without taking the layout lock, which a change of streams can hold for seconds
        }

        lock (_layoutLock)
        {
            if (!_disposed)
            {
                _camera.DropIfFailed();
            }
        }
    }

    /// <summary>Something changed (on any thread, possibly under that thread's locks): only wakes the update thread.</summary>
    private void OnStateChanged()
    {
        if (!_disposed)
        {
            _changed.Set();
        }
    }

    /// <summary>The update thread: see the class remarks.</summary>
    private void UpdateLoop()
    {
        try
        {
            while (!_disposed)
            {
                _changed.WaitOne(StateInterval);
                if (_disposed)
                {
                    return;
                }

                try
                {
                    DropFailedCamera();
                    CheckScreens();
                    CheckRecording();
                    UpdateDemand();
                    BroadcastState();
                    KeepAwake(_recorder.State != RecordingState.Stopped);
                    UpdateTitle();
                }
                catch (Exception ex)
                {
                    Log.Warn($"Bringing capture in line with its use failed: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            KeepAwake(false);
        }
    }

    /// <summary>
    /// While recording, keeps Windows from going to sleep, which would stop an unattended recording
    /// part way. The screens may still turn off. Asked by this (long-lived) thread, as Windows
    /// wants: the request belongs to the thread that made it.
    /// </summary>
    private void KeepAwake(bool awake)
    {
        if (awake == _keepingAwake)
        {
            return;
        }

        _keepingAwake = awake;
        TerraFX.Interop.Windows.Windows.SetThreadExecutionState(awake ? ES.ES_CONTINUOUS | ES.ES_SYSTEM_REQUIRED : ES.ES_CONTINUOUS);
        Log.Debug(awake ? "Keeping the PC awake while recording." : "The PC may sleep again.");
    }

    /// <summary>
    /// The console window's title says what the capture client is doing, so that it shows even
    /// when the window is minimised: "capture: recording · 2 watching · camera".
    /// </summary>
    private void UpdateTitle()
    {
        if (!_titleWorks)
        {
            return;
        }

        var parts = new List<string>
        {
            _recorder.State switch
            {
                RecordingState.Recording => "recording",
                RecordingState.Paused => $"recording paused ({_recorder.GetStatus().PauseReason?.Label()})",
                _ => "not recording",
            },
        };

        if (_server is not null)
        {
            parts.Add($"{_server.ViewerCount} watching");
        }

        if (_camera.Pipeline is { IsCapturing: true })
        {
            parts.Add("camera on");
        }

        ScreenPrivacy privacy = _privacy.Screens;
        if (privacy.Redactions.Count is > 0 and int redacted)
        {
            parts.Add($"{redacted} redacted{(_privacy.Audio.Describe() is { } sound ? $", {sound}" : string.Empty)}");
        }

        foreach (PausedScreen paused in privacy.PausedScreens)
        {
            parts.Add($"screen {paused.Screen} paused");
        }

        if (_privacy.Camera is not null)
        {
            parts.Add("camera paused");
        }

        if (_privacy.Microphone.Current is not null)
        {
            parts.Add("microphones paused");
        }

        if (_privacy.Speakers.Current is not null)
        {
            parts.Add("speakers paused");
        }

        string title = $"capture: {string.Join(" · ", parts)}";
        if (title == _title)
        {
            return;
        }

        try
        {
            Console.Title = title;
            _title = title;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            _titleWorks = false; // no console window
        }
    }

    /// <summary>
    /// Looks at the screens about once a second. When they differ from the ones being captured (a
    /// screen was added, removed, moved, rotated or changed resolution) twice in a row, so that a
    /// mode change has settled, the streams are set up again for them. Runs on the update thread only.
    /// </summary>
    private void CheckScreens()
    {
        long now = Environment.TickCount64;
        if (now < _nextScreenCheck)
        {
            return;
        }

        _nextScreenCheck = now + ScreenCheckMilliseconds;
        IReadOnlyList<DisplayInfo> displays;
        try
        {
            displays = _host.SelectDisplays(_options.Screens);
            _screenCheckFailure = null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // A screen named in --screens that has gone, or none at all for a moment: keep what there is.
            if (ex.Message != _screenCheckFailure)
            {
                _screenCheckFailure = ex.Message;
                Log.Warn($"The screens cannot be looked up as configured ({ex.Message}); capturing them as they were.");
            }

            return;
        }

        if (displays.SequenceEqual(_displays))
        {
            _screensDifferedOnce = false;
            return;
        }

        if (!_screensDifferedOnce)
        {
            _screensDifferedOnce = true;
            return;
        }

        _screensDifferedOnce = false;
        try
        {
            SetLayout(_layout);
        }
        catch (Exception ex)
        {
            Log.Warn($"The streams could not be set up again for the changed screens: {ex.Message}");
        }
    }

    /// <summary>
    /// A recording that stopped by itself is shown to viewers, who can start another. When nobody
    /// can (no server, or no remote control), the run has failed: it ends, and exits non-zero.
    /// </summary>
    private void CheckRecording()
    {
        if (RecordingProblem is { } problem && (_server is null || !_options.RemoteControl))
        {
            Fail(new InvalidOperationException($"Recording stopped: {problem}"), "Nobody can start recording again, so the capture ends.");
        }
    }

    /// <summary>Switches capture on for exactly the streams and outputs that are in use right now. Runs on the update thread only.</summary>
    private void UpdateDemand()
    {
        bool recording = _recorder.WantsMedia;
        foreach (VideoPipeline pipeline in _pipelines)
        {
            string id = pipeline.Id;
            pipeline.SetDemand(
                h264: recording || (_server?.WantsH264(id) ?? false),
                jpeg: _server?.WantsJpeg(id) ?? false);
        }

        _audio?.SetActive(_recorder.WantsAudio || (_server?.WantsAudio ?? false));
    }

    private void BroadcastState()
    {
        try
        {
            _server?.BroadcastState();
        }
        catch (Exception ex)
        {
            Log.Debug($"State broadcast failed: {ex.Message}");
        }
    }

    private void OnAudioFrame(AudioFrame frame)
    {
        _recorder.WriteAudio(frame);
        _server?.SendAudio(frame);
    }

    private void OnVideoFaulted(Exception exception)
    {
        Fail(exception, $"Video capture failed: {exception.Message}");
    }

    /// <summary>Ends the capture, once: it cannot do what it was started for.</summary>
    private void Fail(Exception exception, string message)
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 0)
        {
            Log.Error(message, exception);
            Failure = exception;
            Faulted?.Invoke(exception);
        }
    }
}
