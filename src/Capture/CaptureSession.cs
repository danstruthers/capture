using System.Security.Cryptography.X509Certificates;
using Capture.Appearance;
using Capture.Audio;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Phone;
using Capture.TalkBack;
using Capture.Video;

namespace Capture;

/// <summary>
/// Wires the pieces together and is what remote-control requests act on.
/// <para>
/// There is one video pipeline per stream: one per screen in the separate layout, or a single one
/// for the whole desktop, the region (--region) or the window (--window), and one more for each
/// camera chosen, up to four (<see cref="CameraStreams"/>). Each pipeline and the audio mixer feed
/// both the MP4 recorder and the stream server, so a stream is encoded once however many outputs
/// use it. With --camera-inset the first camera's pictures go into a corner of the streams of the
/// screens (<see cref="CameraInset"/>), and the recorder takes those in place of a file of the
/// first camera's own; the other cameras are recorded on their own all the same. Nothing is
/// captured unless something needs it: whenever the recording state, the streaming state, the set
/// of viewers or what they watch changes, the session works out which streams are in use and
/// switches each one's capture on or off to match.
/// </para>
/// <para>
/// Threads: requests arrive on the server's threads, and are carried out there (a layout change
/// builds and starts its streams on the thread that asked; a redaction changes the privacy there).
/// The recorder and the server report their changes on whichever thread made them. None of those
/// threads works out what follows from a change: each only signals the session's update thread,
/// which then works out what has to run (<see cref="UpdateDemand"/>) and sends viewers the state,
/// once for a burst of changes and at least once a second. So no class calls back into another
/// while holding a lock of its own. <c>_layoutLock</c> serializes changes to the set of streams
/// and their encoding: layout, frame rates, bit rate and JPEG quality, the cameras, and shutdown.
/// </para>
/// </summary>
internal sealed class CaptureSession : IRemoteControl, IDisposable
{
    /// <summary>How often viewers get the state even when nothing changed: the recording time and the viewer counts keep moving.</summary>
    private static readonly TimeSpan StateInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long a list of connected devices is used before it is made again: the state goes out every second.</summary>
    private static readonly TimeSpan DeviceListAge = TimeSpan.FromSeconds(2);

    /// <summary>How often the screens are looked at for changes.</summary>
    private const long ScreenCheckMilliseconds = 1000;

    private readonly Options _options;
    private readonly SessionHost _host;
    private readonly MediaClock _clock;
    private readonly PauseTimeline _pauses; // the recorder's pauses, which every stream and the audio follow
    private readonly Privacy _privacy; // redactions, and screens, camera and audio paused on their own, which the streams and the audio follow
    private readonly PrivacyControl _privacyControl; // carries out the requests that change _privacy
    private volatile VideoSettings _videoSettings; // replaced as a whole under _layoutLock (SetEncoding)
    private readonly AudioMixer? _audio;
    private readonly Mp4Recorder _recorder;
    private readonly RecordingRetention? _retention; // --keep-days and --max-folder-gb
    private readonly RecordingOffload? _offload; // --copy-to
    private readonly StreamServer? _server;
    private readonly CallerOutput? _callerOutput; // where callers who talk back are played and shown; with the server
    private readonly PhoneOutput? _phoneOutput;   // where the phone's calls are played and shown; with the server
    private PhoneWindow? _phoneWindow;            // the phone's window, once the server has a phone (--sip); made by Start
    private readonly string? _viewerToken; // the shared token that lets viewers watch and control: --token, or one made up; null with a people file and no --token
    private readonly PeopleFile? _people;   // --people: people with tokens of their own; the caller keeps it
    private readonly object _layoutLock = new();
    private readonly TimedList<AudioDeviceInfo> _audioDevices; // the devices connected, for the state
    private readonly TimedList<CameraDevice> _cameraList;      // likewise the cameras
    private readonly ConsolePresence _presence;                // the update thread's
    private readonly CameraInset? _inset;                      // --camera-inset: the first camera in a corner of each stream of the screens

    // Not disposed: a late change notification may still signal it while the session shuts down.
    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread _updateThread;

    /// <summary>Every stream: the screens', then the cameras'. Read without a lock; replaced as a whole under <c>_layoutLock</c>.</summary>
    private volatile VideoPipeline[] _pipelines = [];
    private VideoPipeline[] _screens = [];
    private readonly CameraStreams _cameras;
    private volatile int _frameRate;
    private ScreenLayout _layout;
    private IReadOnlyList<DisplayInfo> _displays;
    private StatusLine? _statusLine;
    private PrivacyRuleWatcher? _privacyRules; // --privacy-rule
    private bool _started;
    private long _nextScreenCheck;
    private bool _screensDifferedOnce;
    private string? _screenCheckFailure;
    private int _faulted;
    private volatile bool _disposed;
    private int _streamsDisposed; // 1 once the streams are disposed of: by Dispose, or by a change of streams it gave up waiting for

    /// <param name="screens">The screens to capture, as the options name them (<see cref="DisplayInfo.Select(IReadOnlyCollection{int})"/>).</param>
    /// <param name="audioSelection">What to record audio from (<see cref="AudioSelection"/>), when audio is on.</param>
    /// <param name="cameras">The cameras to capture as well, if any (at most <see cref="CameraSlot.MaxCameras"/>, each once), in order: the first is "camera", the next "camera2" and so on. One that cannot be used keeps its place without a camera, and viewers are told why.</param>
    /// <param name="host">The machine's screens, cameras, audio devices and encoders: <see cref="SessionHost.Real"/>, unless a test puts stand-ins in their place.</param>
    /// <param name="certificate">The certificate the server serves HTTPS and WSS with (<see cref="ServerCertificate"/>), or null for HTTP and WS. The caller keeps it, and disposes of it after the session.</param>
    /// <param name="encryptTo">The certificate the recordings are encrypted to (--encrypt-to, <see cref="EncryptionRecipient"/>), or null to write them as they are. The caller keeps it, and disposes of it after the session.</param>
    /// <param name="people">The people file (--people, <see cref="PeopleFile"/>), or null for none. The caller keeps it, watches it and disposes of it after the session.</param>
    /// <param name="copyTo">Where --copy-to sends the finished recordings (<see cref="RecordingStores.Create"/>); null to make it from the options here. The session takes it over.</param>
    public CaptureSession(Options options, IReadOnlyList<DisplayInfo> screens, IReadOnlyList<string> audioSelection, IReadOnlyList<CameraDevice>? cameras = null, SessionHost? host = null, X509Certificate2? certificate = null, EncryptionRecipient? encryptTo = null, PeopleFile? people = null, IRecordingStore? copyTo = null)
    {
        _options = options;
        _people = people;
        _clock = new MediaClock();
        _pauses = new PauseTimeline(_clock);
        _privacy = new Privacy(_clock);
        _host = host ?? SessionHost.Real;
        _audioDevices = new TimedList<AudioDeviceInfo>(_host.AudioEndpoints.List, DeviceListAge, "audio devices");
        _cameraList = new TimedList<CameraDevice>(_host.ListCameras, DeviceListAge, "cameras");
        _presence = new ConsolePresence(_host.KeepAwake, _host.ShowTitle);
        _frameRate = options.Fps;
        _cameras = new CameraStreams(options.CameraFps, CreateCameraPipeline, () => _host.ListCameras(), Publish, () => _started);
        PhoneCamera = new SessionPhoneCamera(this);
        _layout = options.Layout;
        _updateThread = new Thread(UpdateLoop) { IsBackground = true, Name = "session-updates" };
        _videoSettings = options.ToVideoSettings() with { GpuPath = GpuPathFor(options, _host) };
        _inset = options.CameraInset is { } placement ? new CameraInset(placement) : null;

        _displays = screens;
        _privacyControl = new PrivacyControl(_privacy, options.Redact, () => _displays, recordingEvent => _recorder!.Note(recordingEvent), options.Audio);
        _privacyControl.Changed += OnStateChanged; // _recorder is made below: nothing is noted before it is
        _privacyControl.PlaceFixed();
        VideoPipeline[] pipelines = CreateScreenPipelines(_layout, _displays);

        try
        {
            if (options.Audio)
            {
                var supervisor = new AudioDeviceSupervisor(_clock, _host.AudioEndpoints, audioSelection);
                _audio = new AudioMixer(_clock, supervisor, _pauses, _privacy, options.AudioChannels);
                Log.Info($"Audio: {DescribeAudioSelection(supervisor)} -> 16-bit PCM, {PcmFormat.SampleRate} Hz, {DescribeChannels(options.AudioChannels)} (mono for viewers: Opus, {PcmFormat.SampleRate} Hz, over WebRTC; {StreamFormat.SampleRate} Hz in JPEG mode)");
            }
            else
            {
                Log.Info("Audio: off");
            }

            TimeSpan? segment = options.SegmentSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
            _recorder = new Mp4Recorder(options.OutputDirectory, options.Output, segment, options.Overwrite, _audio is not null, format: options.Container, pauses: _pauses, audioChannels: options.AudioChannels, encryptTo: encryptTo);
            _recorder.StateChanged += OnStateChanged;
            _recorder.InForce = _privacyControl.InForce;
            Log.Info($"Recordings are saved in {_recorder.Folder}");
            if (encryptTo is not null)
            {
                LogEncryption(encryptTo);
            }

            IEnumerable<string> BeingWritten() => _recorder.GetFiles().Where(file => !file.Finished).Select(file => file.Path);
            if ((copyTo ?? RecordingStores.Create(options)) is { } store)
            {
                // Made first: it finds what an earlier run left, which retention then leaves alone until it is offloaded.
                copyTo = null; // the offload has it now, and disposes of it
                _offload = new RecordingOffload(store, options.CopyMode, _recorder.Folder, _recorder.IsRecordingFile, BeingWritten);
                _offload.Changed += OnStateChanged;
                _recorder.FileFinished += _offload.Enqueue;
            }

            if (options.KeepDays is not null || options.MaxFolderGigabytes is not null)
            {
                _retention = new RecordingRetention(
                    _recorder.Folder,
                    _recorder.IsRecordingFile,
                    () => BeingWritten().Concat(_offload?.Waiting ?? []),
                    options.KeepDays,
                    options.MaxFolderGigabytes);
            }

            if (options.Server)
            {
                _viewerToken = FullToken(options);
                var settings = new StreamSettings(
                    options.Bind, options.Port, options.AllowedOrigins, options.Stun, options.Profile, options.RemoteControl, _viewerToken, options.ViewToken, certificate, people, options.ToCongestionSettings(), options.SipAccountWithPassword);
                StreamingState initial = options.Stream ? StreamingState.Streaming : StreamingState.Stopped;
                _callerOutput = new CallerOutput(() => Look.Current(options.Theme));
                var talkBack = new TalkBackCallers(_callerOutput);
                _callerOutput.Callers = talkBack;
                talkBack.Changed += OnStateChanged;
                _phoneOutput = new PhoneOutput(_callerOutput);
                _server = new StreamServer(settings, this, initial, options.VideoMode, _audio is not null)
                {
                    TalkBack = talkBack,
                    Phone = new PhoneDevices(_phoneOutput, PhoneMicrophone.Open) { Camera = PhoneCamera, ListMicrophones = PhoneMicrophone.List },
                };
                _server.Changed += OnStateChanged;
            }

            foreach (VideoPipeline pipeline in pipelines)
            {
                Wire(pipeline);
            }

            _screens = pipelines;
            _cameras.Open(cameras ?? []);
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

            foreach (VideoPipeline camera in _cameras.Pipelines)
            {
                camera.Dispose();
            }

            _recorder?.Dispose();
            _offload?.Dispose();
            copyTo?.Dispose();
            _audio?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Raised once when capture cannot continue: on the failing screen stream's own thread when its
    /// video fails, or on the update thread when the recording stopped by itself and nobody can start
    /// it again. A failing camera does not raise it; the capture goes on without the camera.
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>Why capture could not continue, once <see cref="Faulted"/> has been raised; null until then. The program exits non-zero when it is set.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Why the last recording stopped by itself, if it did; null once a new one starts.</summary>
    public string? RecordingProblem => _recorder.GetStatus().Problem;

    /// <summary>Whether the recorder is stopped, recording or paused, now.</summary>
    public RecordingState RecordingState => _recorder.State;

    /// <summary>
    /// Raised on the update thread after each update, at least once a second, with what the person
    /// at this PC is shown (<see cref="GetPresence"/>): for the tray icon.
    /// </summary>
    public event Action<PresenceState>? PresenceUpdated;

    /// <summary>
    /// The viewer page's address with the token that lets a viewer watch and control, the first one
    /// the startup log gives (<see cref="StartupNotices.ViewerAddress"/>); null without the server.
    /// </summary>
    public string? ViewerAddress => _server is null ? null : StartupNotices.ViewerAddress(_options, _viewerToken);

    /// <summary>The callers who talk back to the person at this PC, whom the tray icon's menu mutes; null without the server.</summary>
    public TalkBackCallers? TalkBack => _server?.TalkBack;

    /// <summary>What the person at this PC is shown of the capture: whether it records, who watches (each person once, however many windows they watch in), how many cameras are on.</summary>
    public PresenceState GetPresence()
    {
        RecordingStatus status = _recorder.GetStatus();
        IReadOnlyList<Watcher>? watchers = _server is { } server ? Watcher.OnePerPerson(server.Watchers) : null;
        PhonePresence? phone = _server?.PhoneLine is { } line ? new PhonePresence(line.DoNotDisturb) : null;
        return new PresenceState(status.State, status.PauseReason, watchers, _cameras.Pipelines.Count(camera => camera.IsCapturing), _callerOutput?.Playback.Warning, phone);
    }

    /// <summary>Shows the phone window, if there is a phone (--sip): from the tray icon's menu.</summary>
    public void ShowPhone() => _phoneWindow?.Show();

    /// <summary>The cameras as the phone switches one on for a call that wants video when none is on, and off again (<see cref="PhoneDevices.Camera"/>).</summary>
    internal IPhoneCamera PhoneCamera { get; }

    /// <summary>
    /// Shows the phone window and calls the help line from it, if there is a phone, holding a call
    /// that is up: from the tray icon's menu. A beep if it cannot (a call rings or is being placed,
    /// or every line is in use); the window then shows why.
    /// </summary>
    public void CallForHelp()
    {
        if (_server?.PhoneLine is not { } line)
        {
            return;
        }

        _phoneWindow?.Show();
        if (!line.CallForHelp())
        {
            Log.Warn("Phone: the help line cannot be called now: a call is ringing or being placed, or every line is in use.");
        }
    }

    /// <summary>Turns the phone's Do not disturb on or off, if there is a phone: from the tray icon's menu.</summary>
    public void SetDoNotDisturb(bool on)
    {
        if (_server?.PhoneLine is { } line)
        {
            line.DoNotDisturb = on;
        }
    }

    /// <summary>
    /// Starts the server, the audio, the streams, the recording (unless --no-record), the privacy rules,
    /// the update thread and the status line, and logs where viewers connect. Call it once, after the
    /// constructor; requests from viewers may arrive as soon as it starts the server.
    /// </summary>
    public void Start()
    {
        _server?.Start();
        if (_server?.PhoneLine is { } phone && _phoneOutput is not null)
        {
            _phoneWindow = new PhoneWindow(phone, () => _callerOutput?.Playback.Warning, look: () => Look.Current(_options.Theme));
            _phoneOutput.Window = _phoneWindow;
        }

        StartupNotices.Log(_options, _viewerToken, _server?.Settings.Certificate, _people);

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

        if (_options.PrivacyRules.Count > 0)
        {
            if (_host.Windows is { } windows)
            {
                _privacyRules = new PrivacyRuleWatcher(_options.PrivacyRules, windows, _privacyControl, PauseForRule, ResumeForRule);
            }
            else
            {
                Log.Warn("The privacy rules cannot be applied here: there are no windows to watch.");
            }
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
    public StateMessage GetState()
    {
        IReadOnlyList<CameraDevice> cameras = _cameraList.Get();
        return new(
            RemoteControl: _options.RemoteControl,
            Layout: _layout,
            Recording: SessionState.Recording(_recorder.GetStatus(), _recorder.Folder, GetRecordings().Files),
            Streaming: new StreamingInfo(_server?.State ?? StreamingState.Stopped, _server?.ViewerCount ?? 0, _server?.ClientCount ?? 0),
            Video: new VideoInfo(_server?.Mode ?? _options.VideoMode, _frameRate, _videoSettings.JpegQuality, _videoSettings.BitrateBps / 1000, VideoInfo.Offered),
            Sources: [.. _pipelines.Select(pipeline => SessionState.Source(pipeline, _server?.ViewersOf(pipeline.Id) ?? 0))],
            Audio: _audio is null ? AudioInfo.Off : SessionState.Audio(_audio.Devices, _audioDevices.Get(), _audio.Channels),
            Camera: _cameras.First.Describe(cameras),
            Cameras: _cameras.Describe(cameras),
            Privacy: _privacyControl.Describe(),
            TalkBack: new TalkBackInfo(_callerOutput?.Playback is { Recorded: true } recorded ? recorded.Device?.Name : null));
    }

    /// <summary>
    /// Starts, stops, pauses or resumes the recording or the streaming, puts a marker in the
    /// recording, or pauses or resumes one screen, every camera or the audio devices of one kind, on the
    /// thread that asked. Throws <see cref="RefusedException"/>, with a message for the person who
    /// asked, if it cannot be done (also while the session shuts down).
    /// </summary>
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
            case (CommandTarget.Screen, _): _privacyControl.PauseScreen(command.Screen!.Value, pause ? reason : null); break;
            case (CommandTarget.Camera, _): _privacyControl.PauseCamera(pause ? reason : null); break;
            case (CommandTarget.Microphone, _): _privacyControl.PauseAudio(AudioDeviceKind.Input, pause ? reason : null); break;
            case (CommandTarget.Speakers, _): _privacyControl.PauseAudio(AudioDeviceKind.Output, pause ? reason : null); break;
        }
    }

    /// <summary>The recorder's files, each with where it was moved to if it was (--copy-to).</summary>
    public (string Folder, IReadOnlyList<RecordedFile> Files) GetRecordings() =>
        (_recorder.Folder, [.. _recorder.GetFiles().Select(file => file.Finished && _offload?.MovedTo(file.Path) is { } moved ? file with { MovedTo = moved } : file)]);

    /// <inheritdoc/>
    public IReadOnlyList<(string Id, VideoStats Stats)> GetVideoStats() => [.. _pipelines.Select(pipeline => (pipeline.Id, pipeline.GetStats()))];

    /// <inheritdoc/>
    public OffloadStatus? GetOffload() => _offload?.GetStatus();

    /// <inheritdoc cref="PrivacyControl.Redact"/>
    public void Redact(RedactRequest request)
    {
        RefuseIfShuttingDown();
        _privacyControl.Redact(request);
    }

    /// <summary>
    /// Applies the settings of a "configure" request. Their values were checked when it was read;
    /// here, before anything is applied, each is checked against what there is (audio on, the
    /// devices and the cameras connected, the screens there), so that a request that cannot be
    /// carried out changes nothing. They are then applied in this order: frame rate, bit rate and
    /// JPEG quality, cameras, video mode, layout, audio. Only a device that fails as it is opened
    /// can still refuse a setting after the ones before it have been applied.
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

            // Each camera's device and rate together, so that a camera switched on with a rate opens
            // at that rate, and the camera being switched from is not set up again for it first.
            if (settings.CameraChanges is { Count: > 0 } changes)
            {
                SetCameras(changes);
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

        if (settings.VideoMode == VideoMode.Vp8 && Vp8Support.Problem is { } vp8Problem)
        {
            throw new RefusedException($"videoMode: VP8 cannot be encoded on the capture PC: {vp8Problem}.");
        }

        _cameras.Check(settings.CameraChanges);

        if (settings.Layout is not null)
        {
            if (_options.Region is not null || _options.Window is not null)
            {
                throw new RefusedException($"layout: the capture client captures {(_options.Region is not null ? "a region of the desktop (--region)" : "a window (--window)")}, not the screens in a layout.");
            }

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
    /// The camera's stream is not touched. With a region or a window the layout makes no difference,
    /// but the stream is still set up again for screens that changed (<see cref="CheckScreens"/>).
    /// </summary>
    public void SetLayout(ScreenLayout layout)
    {
        lock (_layoutLock)
        {
            try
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
                _privacyControl.PlaceFixed(); // those given on a screen move with it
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
            finally
            {
                DisposeStreamsIfLeft();
            }
        }

        OnStateChanged();
    }

    /// <summary>
    /// Shuts the capture down and finishes the recording: stops the update thread (waiting up to 2 s),
    /// then the streams, the audio, the recorder, the offload, the retention and the server, in that
    /// order, so that the last frames reach the files. Blocks until they are closed; the streams are
    /// left to a change of streams that holds them for more than 2 s, which disposes of them when it
    /// ends, and publishes nothing more. Later calls do nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The recording ends now. Stopping the streams takes a while (each encoder finishes the
        // pictures it was given, one stream after another): what was captured before now still
        // goes into the files, and nothing after, so neither the sound nor a stream that stops
        // later runs on past this moment.
        _recorder.EndAt(_clock.Now);

        _changed.Set();
        Threads.Stop(_updateThread, TimeSpan.FromSeconds(2), "shutting down without it");

        _privacyRules?.Dispose();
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
                if (Interlocked.Exchange(ref _streamsDisposed, 1) == 0) // else a change it waited for did it (DisposeStreamsIfLeft)
                {
                    foreach (VideoPipeline pipeline in _pipelines)
                    {
                        Step(pipeline.Id, pipeline.Dispose);
                    }
                }
            }
            finally
            {
                Monitor.Exit(_layoutLock);
            }
        }
        else
        {
            Log.Warn("A change of streams is still under way; finishing the recording without waiting for it (the streams are let go when it ends).");
        }

        // The recorder before the server: closing a viewer that has stopped reading can take a
        // while, and the files must not wait for that.
        Step("audio", () => _audio?.Dispose());
        Step("recorder", _recorder.Dispose);
        Step("offload", () => _offload?.Dispose()); // after the recorder, whose last files it takes (for a few seconds)
        Step("retention", () => _retention?.Dispose());
        Step("phone window", () => _phoneWindow?.Dispose()); // before the server, which ends its calls
        Step("server", () => _server?.Dispose());
        Step("talk back", () => _callerOutput?.Dispose()); // after the server, whose callers it plays and shows
        Log.Debug($"Shut down: {string.Join(", ", steps)}.");
    }

    /// <summary>Says at startup who the recordings are encrypted to, and warns of a certificate that has expired or whose private key this PC has.</summary>
    private static void LogEncryption(EncryptionRecipient encryptTo)
    {
        Log.Info($"Recordings and their event logs are encrypted to {encryptTo.Description}: only whoever holds its private key can decrypt them (capture --decrypt).");
        if (encryptTo.DateWarning(DateTime.Now) is { } expired)
        {
            Log.Warn(expired);
        }

        if (encryptTo.HasPrivateKey)
        {
            Log.Warn($"This PC has the private key of {encryptTo.Subject} as well, so the recordings can be decrypted here. Keep only its public key (a .cer file) on the PCs that record.");
        }
    }

    /// <summary>"the default recording device (Microphone (USB Audio)) + Speakers (Realtek(R) Audio)".</summary>
    private static string DescribeAudioSelection(AudioDeviceSupervisor devices)
    {
        IReadOnlyList<AudioEntryStatus> inputs = devices.GetEntries();
        return inputs.Count == 0
            ? "nothing (silence)"
            : string.Join(" + ", inputs.Select(input => AudioSelection.Label(input.Id, input.Device)));
    }

    private static string Describe(ScreenLayout layout) => layout == ScreenLayout.Desktop ? "whole-desktop" : "separate-screens";

    /// <summary>How the recordings' sound is laid out, for the log.</summary>
    private static string DescribeChannels(AudioChannels channels) =>
        channels == AudioChannels.Split ? "stereo, split: recording devices left, playback devices right" : "mono";

    /// <summary>
    /// What --gpu-path means for this session (<see cref="GpuPathRules.ForSession"/>), said in the
    /// log. A host with encoders of its own (a test's) counts as having hardware encoders.
    /// </summary>
    private static GpuPath GpuPathFor(Options options, SessionHost host)
    {
        if (options.GpuPath == GpuPath.Off)
        {
            return GpuPath.Off;
        }

        bool hardware = host.CreateEncoder is not null || (options.Encoder != EncoderPreference.Software && H264Encoders.ListHardware().Count > 0);
        GpuPath gpuPath = GpuPathRules.ForSession(options.GpuPath, options.Encoder, hardware);
        if (gpuPath == GpuPath.Off)
        {
            // The default on a PC without a hardware encoder: nothing changes, so nothing is said but with --verbose.
            Log.Debug("GPU path (--gpu-path auto): off, as no hardware H.264 encoder can be used here; the screens' pictures are read back and converted on the CPU.");
        }
        else
        {
            Log.Info(gpuPath == GpuPath.Auto
                ? "GPU path (--gpu-path auto): each screen stream's pictures stay on the GPU while its hardware encoder takes Direct3D 11 surfaces."
                : "GPU path (--gpu-path on): each screen stream's pictures stay on the GPU on their way to the H.264 encoder, the software encoder included.");
        }

        return gpuPath;
    }

    private static void LogPipeline(VideoPipeline pipeline)
    {
        IFrameSource source = pipeline.Source;
        H264EncoderConfig config = pipeline.Config;
        string where = source is IScreenSource screen ? $" at ({screen.Area.Left},{screen.Area.Top})" : string.Empty;
        Log.Info($"  {source.Name}: {source.Width}x{source.Height}{where} -> {config.Width}x{config.Height} @ {config.Fps} fps, " +
                 $"H.264 {config.Profile} {config.BitrateBps / 1000} kbit/s; {source.Method}; " +
                 $"{pipeline.EncoderName} ({(pipeline.EncoderIsHardware ? "hardware" : "software")})");
    }

    /// <summary>A pause rule's window came to the foreground: pauses the recording for its reason, if it is being recorded. Returns whether it did.</summary>
    private bool PauseForRule(PauseReason reason)
    {
        if (_recorder.State != RecordingState.Recording)
        {
            return false;
        }

        Log.Info($"A privacy rule pauses the recording ({reason.Label()}): a window it names is in the foreground.");
        Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, reason));
        return true;
    }

    /// <summary>The window a pause rule paused the recording for left the foreground: resumes it, if it is still paused for that reason.</summary>
    private void ResumeForRule(PauseReason reason)
    {
        if (_recorder.State == RecordingState.Paused && _recorder.GetStatus().PauseReason == reason)
        {
            Log.Info("The privacy rule's window is no longer in the foreground: recording again.");
            Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Resume));
        }
    }

    private void RefuseIfShuttingDown()
    {
        if (_disposed)
        {
            throw new RefusedException("The capture client is shutting down.");
        }
    }

    /// <summary>
    /// The shared token that lets viewers watch and control: --token if it was set. Otherwise one is
    /// made up when listening beyond this PC, where a token is a must, and beside a view-only token,
    /// without which nobody could control the capture (<see cref="ViewerAccess.IdentityOf"/>); but
    /// not with a people file (--people), whose people have tokens of their own. Otherwise none.
    /// </summary>
    internal static string? FullToken(Options options) =>
        options.Token ?? (options.People is null && (options.ReachableBeyondThisPc || options.ViewToken is not null) ? ViewerAccess.NewToken() : null);

    private StreamServer Server() =>
        _server ?? throw new RefusedException("The capture client was started without its server (--no-server).");

    /// <summary>
    /// The streams of the screens: the region (--region) or the window (--window) when one is
    /// given, otherwise those the layout makes. Throws <see cref="ArgumentException"/> when the
    /// region cannot be cut from these screens.
    /// </summary>
    private IReadOnlyList<CaptureArea> ScreenAreas(ScreenLayout layout, IReadOnlyList<DisplayInfo> displays)
    {
        if (_options.Region is { } region)
        {
            return [CaptureArea.ForRegion(region, displays)];
        }

        if (_options.Window is { } window)
        {
            // The stream keeps the size the window has now; it is followed from its first picture on.
            WindowInfo? found = _host.Windows?.List().FirstOrDefault(window.Matches);
            if (found is null)
            {
                Log.Warn($"No window matching {CaptureArea.Describe(window)} can be seen now; its stream is {CaptureArea.UnseenWindowSize.Width}x{CaptureArea.UnseenWindowSize.Height} and says so until one can.");
            }

            return [CaptureArea.ForWindow(window, found?.Rect, displays, _options.WindowSource)];
        }

        return CaptureArea.ForLayout(layout, displays);
    }

    private VideoPipeline[] CreateScreenPipelines(ScreenLayout layout, IReadOnlyList<DisplayInfo> displays)
    {
        IReadOnlyList<CaptureArea> areas = ScreenAreas(layout, displays);
        var created = new List<VideoPipeline>();
        try
        {
            foreach (CaptureArea area in areas)
            {
                IScreenSource capturer = _host.OpenScreen(area, _options.DrawCursor, _options.Capture, _options.HdrHighlights, _videoSettings.GpuPath != GpuPath.Off);
                created.Add(new VideoPipeline(capturer, _frameRate, _videoSettings, _clock, _host.CreateEncoder, _pauses, _privacy, _inset));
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
        CaptureArea first = areas[0];
        Log.Info(first.Kind switch
        {
            SourceKind.Region => $"Video: one stream of a region of the desktop, {first.Width}x{first.Height} at {first.Left},{first.Top} (screen{(first.Displays.Count > 1 ? "s" : string.Empty)} {string.Join(", ", first.Displays.Select(display => display.Number))})",
            SourceKind.Window => $"Video: one stream of the window matching {CaptureArea.Describe(first.Window!)}, {first.Width}x{first.Height}, wherever it is on screen{plural} {screens}",
            SourceKind.Desktop => $"Video: one stream of the whole desktop (screen{plural} {screens})",
            _ => $"Video: one stream per screen (screen{plural} {screens})",
        });
        if (_inset is not null)
        {
            Log.Info($"  With the first camera in a corner of {(areas.Count > 1 ? "each" : "the")} stream (--camera-inset {_inset.Placement}), whenever it is captured; it is not recorded on its own.");
        }

        foreach (VideoPipeline pipeline in created)
        {
            LogPipeline(pipeline);
        }

        return [.. created];
    }

    /// <summary>
    /// A pipeline for a camera in its place, wired to the outputs (but not yet published or
    /// started). With <paramref name="modes"/> (the camera's modes, known from its current
    /// pipeline) the camera is not opened here, only once its pictures are wanted.
    /// </summary>
    private VideoPipeline CreateCameraPipeline(CameraSlot slot, CameraDevice device, int fps, IReadOnlyList<CameraMode>? modes = null)
    {
        // The cameras have their own limit (--camera-max-height), not the screens'.
        VideoSettings settings = _videoSettings with { MaxWidth = null, MaxHeight = _options.CameraMaxHeight };
        ICameraSource capturer = _host.OpenCamera(device, slot, fps, VideoPipeline.MaxOutputSize(settings), modes);

        // Only the first camera goes in the corner of the screens' streams (--camera-inset).
        var pipeline = new VideoPipeline(capturer, fps, settings, _clock, _host.CreateEncoder, _pauses, _privacy, slot == CameraSlot.First ? _inset : null);
        Log.Info($"Video: {slot.Label} ({slot.StreamId})");
        LogPipeline(pipeline);
        if (!CameraDevices.Delivers(capturer.Mode.Fps, fps))
        {
            Log.Info($"  {device.Name} delivers at most {capturer.Mode.Fps:0.##} fps; its pictures are repeated to make {fps} fps.");
        }

        Wire(pipeline);
        return pipeline;
    }

    /// <summary>
    /// Sends a new pipeline's frames to the outputs. A screen that fails ends the capture; a
    /// camera is extra, so when one fails the capture carries on without it.
    /// </summary>
    private void Wire(VideoPipeline pipeline)
    {
        string id = pipeline.Id;
        pipeline.FrameEncoded += frame =>
        {
            _recorder.WriteVideo(id, frame);
            _server?.SendVideo(id, frame);
        };

        // The live encoder's frames are for viewers on slow networks, and the VP8 encoder's for
        // viewers that get VP8: never for the recording.
        pipeline.LiveFrameEncoded += frame => _server?.SendVideo(id, frame, VideoEncoding.Reduced);
        pipeline.Vp8FrameEncoded += frame => _server?.SendVideo(id, frame, VideoEncoding.Vp8);
        pipeline.JpegEncoded += frame => _server?.SendPicture(id, frame);
        if (pipeline.Source.Kind == SourceKind.Camera)
        {
            pipeline.Faulted += exception =>
            {
                // The camera in the place whose stream this is; if it has gone since, there is nothing to drop.
                if (CameraSlot.FromStreamId(id) is { } slot)
                {
                    _cameras.Find(slot)?.OnFaulted(pipeline, exception);
                }

                OnStateChanged();
            };
        }
        else
        {
            pipeline.Faulted += OnVideoFaulted;
        }
    }

    /// <summary>
    /// Makes the screens and the cameras the current streams and tells the outputs about them. Each
    /// output works out for itself which streams are new or put in place of others, and touches
    /// only those: a recording starts files for them, and the viewers watching them get a new
    /// WebRTC session.
    /// </summary>
    private void Publish()
    {
        VideoPipeline[] pipelines = [.. _screens, .. _cameras.Pipelines];
        _pipelines = pipelines;
        if (_disposed)
        {
            return; // a change of streams Dispose gave up waiting for: the recorder and the server are closed, or closing
        }

        EncodedStream[] streams = [.. pipelines.Select(pipeline => pipeline.Stream)];

        // With the first camera inset in the streams of the screens, it is recorded there, not on its own.
        _recorder.SetSources([.. pipelines.Where(pipeline => !IsInset(pipeline)).Select(pipeline => pipeline.Stream)]);
        _server?.SetSources(streams);
    }

    /// <summary>Whether a stream is the first camera's with --camera-inset, which the streams of the screens record in their corner.</summary>
    private bool IsInset(VideoPipeline pipeline) => _inset is not null && pipeline.Id == CameraSlot.First.StreamId;

    private void SetAudioSelection(IReadOnlyList<string> entries)
    {
        AudioDeviceSupervisor devices = _audio?.Devices ?? throw new RefusedException("Audio is turned off on the capture client (--no-audio).");
        if (devices.SetSelection(entries))
        {
            Log.Info($"Audio is now recorded from {DescribeAudioSelection(devices)}.");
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

    /// <summary>
    /// Changes the cameras: switches one on or off, gives it another camera or frame rate, adds or
    /// removes one (<see cref="CameraStreams.Apply"/>). Checked again under the lock, since another
    /// request may have changed the cameras since the request was first checked.
    /// </summary>
    private void SetCameras(IReadOnlyList<CameraChange> changes)
    {
        lock (_layoutLock)
        {
            try
            {
                // Checked under the lock that Dispose takes to dispose the streams: streams built after that would never be disposed.
                RefuseIfShuttingDown();
                _cameras.Check(changes);
                _cameras.Apply(changes);
            }
            finally
            {
                DisposeStreamsIfLeft();
            }
        }
    }

    /// <summary>
    /// The session's cameras as the phone lists, chooses and switches them
    /// (<see cref="CameraStreams.ListForPhone"/>, <see cref="CameraStreams.ChooseForPhone"/>,
    /// <see cref="CameraStreams.TurnOnForPhone"/>, <see cref="CameraStreams.TurnOffForPhone"/>), under the layout lock as a viewer's change is.
    /// </summary>
    private sealed class SessionPhoneCamera(CaptureSession session) : IPhoneCamera
    {
        public bool TurnedOn => session._cameras.PhoneHasCamera;

        public IReadOnlyList<PhoneDevice> Cameras => session._cameras.ListForPhone();

        public string? Choose(string id) => Change(cameras => cameras.ChooseForPhone(id));

        public string? TurnOn() => Change(cameras => cameras.TurnOnForPhone());

        private string? Change(Func<CameraStreams, string?> change)
        {
            lock (session._layoutLock)
            {
                try
                {
                    session.RefuseIfShuttingDown();
                    return change(session._cameras);
                }
                catch (RefusedException ex)
                {
                    return ex.Message;
                }
                finally
                {
                    session.DisposeStreamsIfLeft();
                }
            }
        }

        public void TurnOff()
        {
            lock (session._layoutLock)
            {
                if (!session._disposed)
                {
                    session._cameras.TurnOffForPhone();
                }
            }
        }
    }

    /// <summary>
    /// At the end of a change of streams, under <c>_layoutLock</c>: Dispose waits only so long for
    /// one (opening cameras can take seconds), and if it gave up, the streams, the change's own
    /// included, are disposed of here instead. Whichever comes last of the two does it, once.
    /// </summary>
    private void DisposeStreamsIfLeft()
    {
        if (_disposed && Interlocked.Exchange(ref _streamsDisposed, 1) == 0)
        {
            foreach (VideoPipeline pipeline in _pipelines)
            {
                pipeline.Dispose();
            }
        }
    }

    /// <summary>Takes down the stream of each camera that failed; the screens and the other cameras carry on. Runs on the update thread only.</summary>
    private void DropFailedCameras()
    {
        if (!_cameras.HasFailed)
        {
            return; // without taking the layout lock, which a change of streams can hold for seconds
        }

        lock (_layoutLock)
        {
            if (!_disposed)
            {
                _cameras.DropIfFailed();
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

    /// <summary>
    /// Chooses again where callers who talk back are heard: a playback device that is not recorded
    /// with this program's own sound, if there is one (<see cref="CallerPlayback.Choose"/>). The
    /// devices are those listed for the state (looked up every two seconds at most); what is
    /// recorded is the audio selection's, and nothing with the audio off.
    /// </summary>
    private void ChooseCallerPlayback()
    {
        if (_callerOutput is not null)
        {
            _callerOutput.Playback = CallerPlayback.Choose(_audioDevices.Get(), _audio?.Devices.PlaybackRecordedWithOwnSound() ?? []);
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
                    DropFailedCameras();
                    CheckScreens();
                    CheckRecording();
                    UpdateDemand();
                    _server?.TalkBack.Tick();
                    _server?.PhoneLine?.Tick();
                    ChooseCallerPlayback();
                    BroadcastState();
                    PresenceState presence = GetPresence();
                    _presence.KeepAwake(presence.Recording != RecordingState.Stopped);
                    _presence.ShowTitle(ConsolePresence.Title(presence.Recording, presence.PauseReason, presence.Watchers, presence.CamerasOn, _privacyControl.Describe()));
                    PresenceUpdated?.Invoke(presence);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Bringing capture in line with its use failed: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            _presence.KeepAwake(false);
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

    /// <summary>
    /// Switches capture on for exactly the streams and outputs that are in use right now, and
    /// tells each stream's VP8 encoder what its viewers take. Runs on the update thread only.
    /// </summary>
    private void UpdateDemand()
    {
        bool recording = _recorder.WantsMedia;
        bool screensCaptured = false;
        VideoPipeline[] pipelines = _pipelines;
        IReadOnlyDictionary<string, int> vp8 = _server?.Vp8Targets() ?? new Dictionary<string, int>();
        foreach (VideoPipeline pipeline in pipelines.Where(pipeline => pipeline.Source.Kind != SourceKind.Camera))
        {
            string id = pipeline.Id;
            bool h264 = recording || (_server?.WantsH264(id) ?? false);
            bool jpeg = _server?.WantsJpeg(id) ?? false;
            // A stream whose VP8 encoder failed gets no other: capturing it for VP8 would be for nobody.
            bool wantsVp8 = vp8.ContainsKey(id) && !pipeline.Vp8Failed;
            pipeline.SetDemand(h264, jpeg, vp8: wantsVp8);
            screensCaptured |= h264 || jpeg || wantsVp8;
        }

        // Each camera: for its own stream, and the first (--camera-inset) for the insets of the
        // screens' streams, which the recording has instead of a file of its own.
        foreach (VideoPipeline camera in pipelines.Where(pipeline => pipeline.Source.Kind == SourceKind.Camera))
        {
            string id = camera.Id;
            bool inset = IsInset(camera);
            camera.SetDemand(
                h264: (recording && !inset) || (_server?.WantsH264(id) ?? false),
                jpeg: _server?.WantsJpeg(id) ?? false,
                inset: inset && screensCaptured,
                vp8: vp8.ContainsKey(id) && !camera.Vp8Failed);
        }

        _audio?.SetActive(_recorder.WantsAudio || (_server?.WantsAudio ?? false));
        UpdateLiveEncoders(pipelines);

        // Each stream a viewer gets as VP8 has one VP8 encoder, at the lowest bit rate any of them takes.
        foreach (VideoPipeline pipeline in pipelines)
        {
            pipeline.SetVp8Target(vp8.TryGetValue(pipeline.Id, out int bitrate) ? bitrate : null);
        }
    }

    /// <summary>
    /// Tells each stream what its live encoder should make for the WebRTC viewers whose networks
    /// cannot take it as it is (<see cref="StreamServer.LiveTargets"/>), up to --max-live-encoders
    /// streams at once, in the order of the streams; the others get none, and their viewers the
    /// stream as it is, paced. Runs on the update thread only, at least once a second.
    /// </summary>
    private void UpdateLiveEncoders(VideoPipeline[] pipelines)
    {
        IReadOnlyDictionary<string, int> targets = _server?.LiveTargets() ?? new Dictionary<string, int>();
        int allowed = _options.MaxLiveEncoders ?? int.MaxValue;
        foreach (VideoPipeline pipeline in pipelines)
        {
            if (targets.TryGetValue(pipeline.Id, out int bitrate) && allowed > 0)
            {
                allowed--;
                pipeline.SetLiveTarget(bitrate);
            }
            else
            {
                pipeline.SetLiveTarget(null);
            }
        }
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
