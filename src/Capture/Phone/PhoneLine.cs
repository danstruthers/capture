using System.Diagnostics;
using Capture.Audio;
using Capture.Output;
using Capture.TalkBack;
using Capture.Video;
using SIPSorcery.SIP;

namespace Capture.Phone;

/// <summary>
/// The capture client as a phone, on its SIP account's number (--sip): one line, which a call to
/// that number rings at this PC, and which places calls through the SIP server
/// (<see cref="PhoneCall"/>). The phone window shows it and works it.
/// <para>
/// A call from the SIP server the capture client trusts (--sip-trust) that is not to watch
/// (<see cref="SipEndpoint.WatchHeader"/>) rings here, unless Do not disturb is on, which turns it
/// away as busy (486). At most <see cref="MaxCalls"/> calls are up at once: a second rings over
/// the first with a quieter tone, answering it holds the first, and a third is busy.
/// </para>
/// <para>
/// What is said goes from the microphone chosen (<see cref="PhoneDevices.OpenMicrophone"/>, open while a
/// call is answered) to the call the buttons act on (<see cref="PhoneState.Current"/>); with it
/// goes the camera's stream, or a screen's instead, from its live encoder, as a phone that
/// watches gets it. What the other side sends, and the phone's tones, go to
/// <see cref="PhoneDevices.Output"/>: at this PC the speakers callers who talk back are heard on,
/// which are not recorded (<see cref="CallerPlayback"/>), and the phone window. Thread-safe.
/// </para>
/// </summary>
internal sealed class PhoneLine : IDisposable
{
    /// <summary>The most calls up at once: the one talked on, and one waiting or held.</summary>
    public const int MaxCalls = 2;

    /// <summary>Who the phone's tones are played as (<see cref="ITalkBackOutput.Play"/>): no call's, and no viewer's.</summary>
    public const long ToneCaller = long.MinValue;

    /// <summary>
    /// What Call for help dials: the SIP server sends it to the help line of the capture client's
    /// group (which queues the caller until a helper answers). To the capture client it is an
    /// ordinary call.
    /// </summary>
    public const string HelpLine = "0";

    private static readonly TimeSpan ToneFrame = TimeSpan.FromMilliseconds(20);

    private readonly SipAccount _account;
    private readonly SIPTransport _transport;
    private readonly StreamServer _server;
    private readonly PhoneDevices _devices;
    private readonly Func<bool> _registered;
    private readonly TalkBackCallers _callers;
    private readonly object _lock = new();
    private readonly List<PhoneCall> _calls = []; // under _lock, in the order they came
    private readonly AutoResetEvent _toneChanged = new(false);
    private readonly object _cameraGate = new(); // one change of the cameras at a time (SyncCamera, ChooseCamera)
    private readonly object _microphoneGate = new(); // one choice of microphone at a time (ChooseMicrophone)
    private PhoneCallInfo? _lastEnded;
    private bool _doNotDisturb;
    private bool _muted;
    private bool _cameraOff;
    private string? _screen;
    private long _ids;
    private bool _cameraWanted;       // under _lock: whether the call talked on wants the camera's video
    private bool _cameraOnPending;    // under _lock: a camera is to be switched on (SyncCamera)
    private bool _cameraOffPending;   // under _lock: the camera switched on is to be switched off (SyncCamera)
    private long? _cameraUnwantedSince; // under _lock: since when no call wants the camera (Time's timestamp)
    private string? _cameraProblem;   // under _lock: why none could be switched on for the call
    private IPhoneMicrophone? _microphone; // under _lock: open while a call is answered
    private string? _microphoneId;    // under _lock: the microphone chosen; null for Windows' default
    private string? _microphoneName;  // under _lock: what it was called when it was chosen
    private long _microphoneOffset;   // under _lock: from the microphone's own timestamps to those sent, which go on as one microphone takes over from another
    private long? _microphoneSentAt;  // under _lock: when the last frame was sent on (Time's timestamp)
    private long _microphoneSent;     // under _lock: its timestamp
    private bool _microphoneNew;      // under _lock: whether the microphone took over from another, and has given nothing yet
    private string? _deviceProblem;   // under _lock: why the microphone or the camera chosen last is not used
    private Thread? _toneThread;
    private volatile PhoneTone _tone;
    private volatile bool _disposed;

    /// <param name="account">The SIP account: its number, and how calls are placed.</param>
    /// <param name="transport">The transport registered on, which calls go along.</param>
    /// <param name="server">The server whose streams a call sends, and which is told when what it sends changes.</param>
    /// <param name="devices">What the phone plays, shows and listens with.</param>
    /// <param name="registered">Whether the SIP server has the account registered now.</param>
    public PhoneLine(SipAccount account, SIPTransport transport, StreamServer server, PhoneDevices devices, Func<bool> registered)
    {
        _account = account;
        _transport = transport;
        _server = server;
        _devices = devices;
        _registered = registered;
        _callers = new TalkBackCallers(devices.Output, label: "Phone");
    }

    /// <summary>Raised, on the thread that noticed, when anything <see cref="State"/> shows changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised with each frame of video a call sends (the stream's live encoding, Annex B), on the
    /// live encoder's thread: for the phone window's picture of what the other side sees.
    /// </summary>
    public event Action<string, EncodedVideoFrame>? VideoSent;

    /// <summary>The phone as it is now.</summary>
    public PhoneState State
    {
        get
        {
            EncodedStream[] sources = [.. _server.Sources];
            lock (_lock)
            {
                return new PhoneState(
                    _registered(),
                    _account.User,
                    _doNotDisturb,
                    [.. _calls.Select(call => call.Info)],
                    _lastEnded,
                    _muted,
                    _cameraOff,
                    _screen,
                    CameraOf(sources),
                    [.. sources.Select(source => source.Id).Where(id => !IsCamera(id))],
                    _devices.Camera is not null,
                    _devices.Camera?.TurnedOn == true,
                    _cameraProblem,
                    _deviceProblem);
            }
        }
    }

    /// <summary>Whether calls are turned away as busy (486), while calls to watch go through.</summary>
    public bool DoNotDisturb
    {
        get
        {
            lock (_lock)
            {
                return _doNotDisturb;
            }
        }
        set
        {
            lock (_lock)
            {
                if (_doNotDisturb == value)
                {
                    return;
                }

                _doNotDisturb = value;
            }

            Log.Info(value ? "Phone: do not disturb: calls are turned away as busy." : "Phone: calls ring again.");
            Notify();
        }
    }

    /// <summary>Whether the microphone is muted: silence is sent in its place.</summary>
    public bool Muted
    {
        get
        {
            lock (_lock)
            {
                return _muted;
            }
        }
        set
        {
            lock (_lock)
            {
                if (_muted == value)
                {
                    return;
                }

                _muted = value;
            }

            Notify();
        }
    }

    /// <summary>Whether the camera is off: no video is sent, unless a screen is (<see cref="Screen"/>).</summary>
    public bool CameraOff
    {
        get
        {
            lock (_lock)
            {
                return _cameraOff;
            }
        }
        set
        {
            lock (_lock)
            {
                if (_cameraOff == value)
                {
                    return;
                }

                _cameraOff = value;
            }

            UpdateSending();
            Notify();
        }
    }

    /// <summary>The stream of the screen sent instead of the camera ("screen2"); null for the camera.</summary>
    public string? Screen
    {
        get
        {
            lock (_lock)
            {
                return _screen;
            }
        }
        set
        {
            lock (_lock)
            {
                if (_screen == value)
                {
                    return;
                }

                _screen = value;
            }

            UpdateSending();
            Notify();
        }
    }

    /// <summary>
    /// Calls <paramref name="typed"/> through the SIP server, unless it is not a number
    /// (<see cref="DialString"/>) or the phone cannot place a call now: one is being placed, one
    /// rings here, or every line is in use. A call answered and not on hold is put on hold first.
    /// </summary>
    /// <returns>Whether the call is being placed.</returns>
    public bool Dial(string typed)
    {
        if (DialString.Clean(typed) is not { } dialed)
        {
            return false;
        }

        PhoneCall call;
        PhoneCall[] talking;
        lock (_lock)
        {
            if (_disposed || _calls.Count >= MaxCalls || _calls.Any(other => other.Info.State is PhoneCallState.Calling or PhoneCallState.Ringing))
            {
                return false;
            }

            talking = [.. _calls.Where(other => other.Info is { State: PhoneCallState.Connected, OnHold: false })];
            long id = NextId();
            var info = new PhoneCallInfo(id, Incoming: false, dialed, dialed, PhoneCallState.Calling);
            call = PhoneCall.Outgoing(this, _transport, info, _callers.Join(id, () => info.Name), _account.Encrypted);
            _calls.Add(call);
            _lastEnded = null;
        }

        foreach (PhoneCall other in talking)
        {
            Hold(other, true);
        }

        Log.Info($"Phone: calling {dialed}.");
        Notify();
        call.Place(_account, dialed);
        return true;
    }

    /// <summary>
    /// Calls the help line (<see cref="HelpLine"/>), as dialing it would: a call that is up is put
    /// on hold. False, as for <see cref="Dial"/>, while a call is being placed or rings, or every
    /// line is in use.
    /// </summary>
    public bool CallForHelp()
    {
        Log.Info("Phone: calling for help.");
        return Dial(HelpLine);
    }

    /// <summary>Answers the call that rings, putting any other call answered on hold first.</summary>
    public void Answer()
    {
        PhoneCall? ringing;
        PhoneCall[] talking;
        lock (_lock)
        {
            ringing = _calls.FirstOrDefault(call => call.Info.State == PhoneCallState.Ringing);
            talking = [.. _calls.Where(call => call != ringing && call.Info is { State: PhoneCallState.Connected, OnHold: false })];
        }

        if (ringing is null)
        {
            return;
        }

        foreach (PhoneCall other in talking)
        {
            Hold(other, true);
        }

        _ = AnswerAsync(ringing);
    }

    /// <summary>Turns the call that rings away as busy (486).</summary>
    public void Decline()
    {
        PhoneCall? ringing;
        lock (_lock)
        {
            ringing = _calls.FirstOrDefault(call => call.Info.State == PhoneCallState.Ringing);
        }

        ringing?.Decline();
    }

    /// <summary>Ends the current call (<see cref="PhoneState.Current"/>): cancels it if it is not answered yet. Another call on hold stays on hold.</summary>
    public void HangUp() => Current()?.HangUp();

    /// <summary>Puts the current call on hold.</summary>
    public void Hold()
    {
        if (Current() is { } call && call.Info is { State: PhoneCallState.Connected, OnHold: false })
        {
            Hold(call, true);
        }
    }

    /// <summary>Takes the call on hold off hold (the newest, if two are), putting the one answered and not on hold, if any, on hold first.</summary>
    public void Resume()
    {
        PhoneCall? held;
        PhoneCall[] talking;
        lock (_lock)
        {
            held = _calls.LastOrDefault(call => call.Info is { State: PhoneCallState.Connected, OnHold: true });
            talking = [.. _calls.Where(call => call.Info is { State: PhoneCallState.Connected, OnHold: false })];
        }

        if (held is null)
        {
            return;
        }

        foreach (PhoneCall other in talking)
        {
            Hold(other, true);
        }

        Hold(held, false);
    }

    /// <summary>Sends a key of the dial pad (0-9, *, #) to the current call, as an RFC 4733 telephone event.</summary>
    public void SendDigit(char key) => Current()?.SendDigit(key);

    /// <summary>
    /// Closes the windows of the other side's video that stopped coming a while ago, and switches
    /// off a camera the phone switched on that no call has wanted for
    /// <see cref="PhoneDevices.KeepCameraOpen"/>: called every second or so.
    /// </summary>
    public void Tick()
    {
        _callers.Tick();
        if (_devices.Camera is not { TurnedOn: true })
        {
            return;
        }

        lock (_lock)
        {
            if (_cameraWanted || _cameraUnwantedSince is not { } since || _devices.Time.GetElapsedTime(since) < _devices.KeepCameraOpen)
            {
                return;
            }

            _cameraUnwantedSince = null;
            _cameraOffPending = true;
        }

        _ = Task.Run(SyncCamera);
    }

    /// <summary>The streams a call sends now, each from its live encoder: they have to be captured.</summary>
    internal IReadOnlyList<string> SourcesSent
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls.Select(call => call.Info.Sending).OfType<string>().Distinct()];
            }
        }
    }

    /// <summary>A frame of a stream's live encoding, for the calls that send it. Called on the live encoder's thread.</summary>
    internal void SendVideo(string sourceId, EncodedVideoFrame frame, VideoEncoding encoding)
    {
        PhoneCall[] calls;
        lock (_lock)
        {
            if (_calls.Count == 0)
            {
                return;
            }

            calls = [.. _calls];
        }

        foreach (PhoneCall call in calls)
        {
            call.SendVideo(sourceId, frame, encoding);
        }

        if (encoding == VideoEncoding.Reduced && calls.Any(call => call.Info.Sending == sourceId))
        {
            try
            {
                VideoSent?.Invoke(sourceId, frame);
            }
            catch (Exception ex)
            {
                Log.Warn($"Phone: showing the video sent failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// A call came from the SIP server, not to watch: it rings, unless Do not disturb is on or
    /// every line is in use, when it is turned away as busy (486 Busy Here).
    /// </summary>
    internal async Task Ring(SIPRequest invite, string? serverName)
    {
        string number = ViewerNames.FromCaller(invite) ?? "unknown";
        string name = serverName ?? ViewerNames.Clean(invite.Header.From?.FromName) ?? number;
        string? busy = null;
        PhoneCall? call = null;
        PhoneCallInfo? info = null;
        lock (_lock)
        {
            if (_disposed)
            {
                busy = "the capture client is stopping";
            }
            else if (_doNotDisturb)
            {
                busy = "do not disturb";
                _lastEnded = new PhoneCallInfo(NextId(), Incoming: true, number, name, PhoneCallState.Ended, Ended: "not answered: do not disturb");
            }
            else if (_calls.Count >= MaxCalls)
            {
                busy = "every line is in use";
            }
            else
            {
                long id = NextId();
                info = new PhoneCallInfo(id, Incoming: true, number, name, PhoneCallState.Ringing);
                PhoneCallInfo named = info;
                call = PhoneCall.Incoming(this, _transport, invite, info, _callers.Join(id, () => named.Name), _account.Encrypted);
                _calls.Add(call);
                _lastEnded = null;
            }
        }

        if (call is null || info is null)
        {
            Log.Info($"Phone: the call from {PhoneCall.Describe(new PhoneCallInfo(0, true, number, name, PhoneCallState.Ended))} was turned away as busy ({busy}).");
            await _transport.SendResponseAsync(SIPResponse.GetResponse(invite, SIPResponseStatusCodesEnum.BusyHere, busy is "do not disturb" ? "Do Not Disturb" : null));
            Notify();
            return;
        }

        call.Ring();
        Log.Info($"Phone: {PhoneCall.Describe(info)} is calling.");
        UpdateTone();
        Notify();
    }

    /// <summary>Asks a stream's live encoder for a key frame, for a call that begins to send it or lost it.</summary>
    internal void RequestKeyFrame(string sourceId) => _server.RequestKeyFrame(sourceId, VideoEncoding.Reduced);

    /// <summary>The SIP server registered the account, or no longer has it registered: the window says so.</summary>
    internal void OnRegistrationChanged() => Notify();

    /// <summary>The server's streams changed (a camera switched on or off, a screen added): what calls send follows, and the window is told.</summary>
    internal void OnSourcesChanged()
    {
        UpdateSending();
        Notify();
    }

    /// <summary>A call changed: what is sent and played follows, and the window is told.</summary>
    internal void OnChanged(PhoneCall call)
    {
        UpdateMicrophone(); // a call placed from here is answered
        UpdateSending();
        UpdateTone();
        Notify();
    }

    /// <summary>A call ended: it is forgotten, and what is sent and played follows.</summary>
    internal void OnEnded(PhoneCall call, PhoneCallInfo ended)
    {
        lock (_lock)
        {
            _calls.Remove(call);
            _lastEnded = ended;
        }

        Log.Info($"Phone: the call {(ended.Incoming ? "from" : "to")} {PhoneCall.Describe(ended)} ended ({ended.Ended}).");
        UpdateMicrophone();
        UpdateSending();
        UpdateTone();
        Notify();
    }

    /// <summary>Hangs up every call, and closes the microphone.</summary>
    public void Dispose()
    {
        PhoneCall[] calls;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            calls = [.. _calls];
        }

        foreach (PhoneCall call in calls)
        {
            call.End("the capture client stopped");
        }

        _toneChanged.Set();
        if (_toneThread is { } thread)
        {
            Threads.Stop(thread, TimeSpan.FromSeconds(1), "the phone's tones may still be playing");
        }

        UpdateMicrophone();
    }

    private async Task AnswerAsync(PhoneCall call)
    {
        if (await call.AnswerAsync())
        {
            UpdateMicrophone();
            UpdateSending();
            UpdateTone();
            Notify();
        }
    }

    /// <summary>Puts a call on hold or takes it off; while it is on hold, what it sends is not played.</summary>
    private void Hold(PhoneCall call, bool held)
    {
        call.Hold(held);
        _callers.Mute(call.Id, held);
        UpdateSending();
        Notify();
    }

    /// <summary>
    /// The microphones to choose from (<see cref="ChooseMicrophone"/>): Windows' default first,
    /// then those connected; and the one chosen, marked, though it is not connected now. Not for
    /// the window's thread: listing them can take a while.
    /// </summary>
    public IReadOnlyList<PhoneDevice> Microphones()
    {
        IReadOnlyList<(string Id, string Name)> connected = _devices.ListMicrophones();
        string? chosen;
        string? name;
        lock (_lock)
        {
            chosen = _microphoneId;
            name = _microphoneName;
        }

        var devices = new List<PhoneDevice> { new(null, "Windows' default", chosen is null) };
        devices.AddRange(connected.Select(device => new PhoneDevice(device.Id, device.Name, device.Id == chosen)));
        if (!devices.Any(device => device.Chosen))
        {
            devices.Add(new PhoneDevice(chosen, $"{name} (not connected)", true));
        }

        return devices;
    }

    /// <summary>The cameras to choose from (<see cref="ChooseCamera"/>). Not for the window's thread: listing them can take a while.</summary>
    public IReadOnlyList<PhoneDevice> Cameras() => _devices.Camera?.Cameras ?? [];

    /// <summary>
    /// Chooses the microphone the calls send, by its id, or (null) whichever is Windows' default.
    /// While a call is answered it takes over at once, opened before the other is let go of; if it
    /// would not open, the other stays, and <see cref="PhoneState.DeviceProblem"/> says why.
    /// </summary>
    public void ChooseMicrophone(string? id)
    {
        string? name = id is null ? null : _devices.ListMicrophones().Where(device => device.Id == id).Select(device => device.Name).FirstOrDefault();
        lock (_microphoneGate)
        {
            bool open;
            lock (_lock)
            {
                open = MicrophoneWanted() && (_microphone is null || _microphoneId != id);
                if (!open)
                {
                    Chosen();
                }
            }

            if (open)
            {
                IPhoneMicrophone microphone;
                try
                {
                    microphone = _devices.OpenMicrophone(id);
                }
                catch (Exception ex)
                {
                    Refused("microphone", ex.Message);
                    return;
                }

                IPhoneMicrophone? replaced;
                lock (_lock)
                {
                    Chosen();
                    replaced = MicrophoneWanted() ? Use(microphone) : microphone; // the call may have ended meanwhile
                }

                Close(replaced);
            }
        }

        Notify();

        void Chosen()
        {
            _microphoneName = id == _microphoneId ? name ?? _microphoneName : name ?? id;
            _microphoneId = id;
            _deviceProblem = null;
        }
    }

    /// <summary>
    /// Chooses the camera the calls send: from the next call on, or at once if one is on, or if a
    /// call goes without video for want of one. If it cannot be used, nothing changes, and
    /// <see cref="PhoneState.DeviceProblem"/> says why.
    /// </summary>
    public void ChooseCamera(string id)
    {
        if (_devices.Camera is not { } camera)
        {
            return;
        }

        string? problem;
        lock (_cameraGate)
        {
            try
            {
                problem = camera.Choose(id);
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }
        }

        if (problem is not null)
        {
            Refused("camera", problem);
            return;
        }

        lock (_lock)
        {
            _deviceProblem = null;
            _cameraOnPending |= _cameraWanted && CameraOf(_server.Sources) is null;
        }

        SyncCamera();
    }

    /// <summary>The microphone or the camera chosen cannot be used: what was used before still is.</summary>
    private void Refused(string device, string why)
    {
        Log.Warn($"Phone: the {device} was not changed: {why}");
        lock (_lock)
        {
            _deviceProblem = $"The {device} was not changed: {why}";
        }

        Notify();
    }

    private PhoneCall? Current()
    {
        lock (_lock)
        {
            return _calls.FirstOrDefault(call => call.Info.State == PhoneCallState.Calling)
                ?? _calls.FirstOrDefault(call => call.Info is { State: PhoneCallState.Connected, OnHold: false })
                ?? _calls.LastOrDefault(call => call.Info.State == PhoneCallState.Connected);
        }
    }

    /// <summary>A call's number: negative, so as never to be a viewer's (<see cref="Watcher.Id"/>), whose sound goes to the same speakers.</summary>
    private long NextId() => -Interlocked.Increment(ref _ids);

    private static bool IsCamera(string id) => id.StartsWith("camera", StringComparison.Ordinal);

    private static string? CameraOf(IEnumerable<EncodedStream> sources) => sources.Select(source => source.Id).FirstOrDefault(IsCamera);

    /// <summary>
    /// Which stream each call sends: the call talked on (answered, and neither side holding it)
    /// sends the screen chosen, or else the camera unless it is off; the others send nothing. A
    /// call that begins to send a stream gets a key frame of it, and the server is told, so that
    /// the streams sent are captured and encoded.
    /// </summary>
    private void UpdateSending()
    {
        EncodedStream[] sources = [.. _server.Sources];
        var changes = new List<(PhoneCall Call, string? Source)>();
        bool askForCamera;
        lock (_lock)
        {
            bool screenSent = _screen is { } screen && sources.Any(source => source.Id == screen);
            string? camera = CameraOf(sources);
            string? video = screenSent ? _screen : _cameraOff ? null : camera;
            PhoneCall? talking = _calls.FirstOrDefault(call => call.Info is { State: PhoneCallState.Connected, OnHold: false, HeldByOther: false });
            askForCamera = UpdateCameraWanted(!_disposed && talking is not null && !screenSent && !_cameraOff, camera is not null);
            foreach (PhoneCall call in _calls)
            {
                string? sending = call == talking ? video : null;
                if (call.Info.Sending != sending)
                {
                    changes.Add((call, sending));
                }
            }
        }

        if (askForCamera)
        {
            _ = Task.Run(SyncCamera);
        }

        if (changes.Count == 0)
        {
            return;
        }

        foreach ((PhoneCall call, string? source) in changes)
        {
            call.Sending = source;
            if (source is not null)
            {
                RequestKeyFrame(source);
            }
        }

        _server.OnPhoneChanged();
    }

    /// <summary>
    /// Under <c>_lock</c>: notes whether the call talked on wants the camera's video, which is
    /// there or not. A call that comes to want it when none is on asks for one once
    /// (<see cref="SyncCamera"/>), until it stops wanting it; then the problem, if none could be
    /// switched on, is forgotten, and the moment before a camera the phone switched on is switched
    /// off begins (<see cref="Tick"/>).
    /// </summary>
    /// <returns>Whether to ask for a camera now.</returns>
    private bool UpdateCameraWanted(bool wanted, bool there)
    {
        if (_devices.Camera is null)
        {
            return false;
        }

        if (!wanted)
        {
            _cameraWanted = false;
            _cameraProblem = null;
            _cameraUnwantedSince ??= _devices.Time.GetTimestamp();
            return false;
        }

        bool newly = !_cameraWanted;
        _cameraWanted = true;
        _cameraUnwantedSince = null;
        if (there)
        {
            _cameraProblem = null;
            return false;
        }

        _cameraOnPending |= newly;
        return newly;
    }

    /// <summary>
    /// Switches a camera on for the call that wants one, or off once none has for the moment, as
    /// asked and if that still holds, one change at a time. On the thread pool: opening a camera
    /// can take seconds. A camera that cannot be switched on leaves the call without video, and
    /// the window says why.
    /// </summary>
    private void SyncCamera()
    {
        IPhoneCamera camera = _devices.Camera!;
        lock (_cameraGate)
        {
            bool on;
            bool off;
            lock (_lock)
            {
                on = _cameraOnPending && _cameraWanted && !_disposed;
                off = _cameraOffPending && !_cameraWanted;
                _cameraOnPending = false;
                _cameraOffPending = false;
            }

            if (off && camera.TurnedOn)
            {
                camera.TurnOff();

                // A call that came to want it again meanwhile found it still on, and asked for none.
                lock (_lock)
                {
                    on = _cameraWanted && !_disposed && CameraOf(_server.Sources) is null;
                }
            }

            if (on)
            {
                string? problem;
                try
                {
                    problem = camera.TurnOn();
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                }

                if (problem is not null)
                {
                    Log.Warn($"Phone: no camera could be switched on for the call ({problem}); it goes on without video.");
                }

                lock (_lock)
                {
                    _cameraProblem = _cameraWanted ? problem : null;
                }
            }
        }

        UpdateSending();
        Notify();
    }

    /// <summary>Opens the microphone while a call is answered, and closes it once none is.</summary>
    private void UpdateMicrophone()
    {
        IPhoneMicrophone? close = null;
        bool open;
        string? chosen;
        lock (_lock)
        {
            bool wanted = MicrophoneWanted();
            open = wanted && _microphone is null;
            chosen = _microphoneId;
            if (!wanted)
            {
                close = _microphone;
                _microphone = null;
                _microphoneSentAt = null;
            }
        }

        Close(close);
        if (!open)
        {
            return;
        }

        (IPhoneMicrophone? microphone, string? problem) = OpenMicrophone(chosen);
        IPhoneMicrophone? unused = microphone;
        lock (_lock)
        {
            // Otherwise it opened twice at once, was chosen meanwhile, or is not wanted by now.
            if (_microphone is null && MicrophoneWanted())
            {
                _deviceProblem = problem;
                unused = microphone is null ? null : Use(microphone);
            }
        }

        Close(unused);
        if (problem is not null)
        {
            Notify();
        }
    }

    /// <summary>Opens the microphone chosen, or if it would not open, Windows' default; and what to say about it, if anything.</summary>
    private (IPhoneMicrophone? Microphone, string? Problem) OpenMicrophone(string? chosen)
    {
        string? problem = null;
        if (chosen is not null)
        {
            try
            {
                return (_devices.OpenMicrophone(chosen), null);
            }
            catch (Exception ex)
            {
                problem = $"Windows' default microphone is used: the one chosen would not open ({ex.Message})";
                Log.Warn($"Phone: {problem}");
            }
        }

        try
        {
            return (_devices.OpenMicrophone(null), problem);
        }
        catch (Exception ex)
        {
            problem = $"The other side hears nothing: the microphone would not open ({ex.Message})";
            Log.Warn($"Phone: {problem}");
            return (null, problem);
        }
    }

    /// <summary>Under <c>_lock</c>: whether a call is answered, and so wants the microphone.</summary>
    private bool MicrophoneWanted() => !_disposed && _calls.Any(call => call.Info.State == PhoneCallState.Connected);

    /// <summary>Under <c>_lock</c>: sends what this microphone hears from now on.</summary>
    /// <returns>The one it takes over from, to be closed outside the lock; null if there was none.</returns>
    private IPhoneMicrophone? Use(IPhoneMicrophone microphone)
    {
        IPhoneMicrophone? replaced = _microphone;
        _microphone = microphone;
        _microphoneOffset = 0;
        _microphoneNew = _microphoneSentAt is not null;
        microphone.Captured += frame => OnMicrophone(microphone, frame);
        Log.Debug($"Phone: the microphone ({microphone.Name}) is open.");
        return replaced;
    }

    /// <summary>Lets go of a microphone, if there is one. Not under <c>_lock</c>, which its thread may be waiting for.</summary>
    private static void Close(IPhoneMicrophone? microphone)
    {
        if (microphone is not null)
        {
            microphone.Dispose();
            Log.Debug($"Phone: the microphone ({microphone.Name}) is closed.");
        }
    }

    /// <summary>
    /// 20 ms of the microphone: to the call talked on, if any. On the microphone's thread. Each
    /// microphone counts its timestamps from its own start; when one takes over from another, what
    /// is sent goes on from the last frame by the time that has passed, as the other side expects.
    /// </summary>
    private void OnMicrophone(IPhoneMicrophone microphone, AudioFrame frame)
    {
        PhoneCall? talking;
        bool muted;
        lock (_lock)
        {
            if (microphone != _microphone)
            {
                return; // another has taken over
            }

            if (_microphoneNew && _microphoneSentAt is { } sentAt)
            {
                long frames = Math.Max(1, (long)Math.Round(_devices.Time.GetElapsedTime(sentAt).Ticks / (double)PcmFormat.FrameDuration));
                _microphoneOffset = _microphoneSent + (frames * PcmFormat.FrameDuration) - frame.Timestamp;
            }

            _microphoneNew = false;
            _microphoneSent = frame.Timestamp + _microphoneOffset;
            _microphoneSentAt = _devices.Time.GetTimestamp();
            if (_microphoneOffset != 0)
            {
                frame = new AudioFrame { Samples = frame.Samples, Timestamp = _microphoneSent };
            }

            talking = _calls.FirstOrDefault(call => call.Info is { State: PhoneCallState.Connected, OnHold: false, HeldByOther: false });
            muted = _muted;
        }

        talking?.SendAudio(frame, muted);
    }

    /// <summary>Plays the tone that goes with the calls now: a ring, a call waiting, a ringback, or none.</summary>
    private void UpdateTone()
    {
        PhoneTone tone;
        lock (_lock)
        {
            bool talking = _calls.Any(call => call.Info is { State: PhoneCallState.Connected, OnHold: false });
            tone = _disposed ? PhoneTone.None
                : _calls.Any(call => call.Info.State == PhoneCallState.Ringing) ? (talking ? PhoneTone.CallWaiting : PhoneTone.Ring)
                : _calls.Any(call => call.Info is { State: PhoneCallState.Calling, Alerting: true } && !call.HasEarlyMedia) ? PhoneTone.Ringback
                : PhoneTone.None;
            if (tone == _tone)
            {
                return;
            }

            _tone = tone;
            if (tone != PhoneTone.None && _toneThread is null)
            {
                _toneThread = new Thread(PlayTones) { IsBackground = true, Name = "phone-tones" };
                _toneThread.Start();
            }
        }

        _toneChanged.Set();
    }

    /// <summary>The tones' thread: plays the tone of the moment 20 ms at a time, in step with the clock, from its start each time it changes.</summary>
    private void PlayTones()
    {
        while (!_disposed)
        {
            PhoneTone tone = _tone;
            if (tone == PhoneTone.None)
            {
                _devices.Output.Silence(ToneCaller);
                _toneChanged.WaitOne();
                continue;
            }

            var clock = Stopwatch.StartNew();
            for (long frame = 0; !_disposed && _tone == tone; frame++)
            {
                _devices.Output.Play(ToneCaller, PhoneTones.Frame(tone, frame));
                TimeSpan wait = ((frame + 1) * ToneFrame) - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    _toneChanged.WaitOne(wait);
                }
            }
        }

        _devices.Output.Silence(ToneCaller);
    }

    private void Notify()
    {
        Changed?.Invoke();
        _server.OnPhoneChanged();
    }
}
