using Capture.Output;
using Capture.Phone;
using Capture.Video;

namespace Capture;

/// <summary>
/// The cameras' side of a <see cref="CaptureSession"/>: up to <see cref="CameraSlot.MaxCameras"/>
/// cameras, each a <see cref="CameraStream"/> of its own in its place (<see cref="CameraSlot"/>),
/// with a stream, a pipeline and recording files of its own. The first ("camera") is always there,
/// captured or switched off; the others are there from when they are wanted (--camera given again,
/// or a viewer adds one) until a viewer removes them, also while the camera chosen for them
/// cannot be used. One camera failing, being unplugged or being refused leaves the others alone.
/// <para>
/// A camera is captured in one place at a time: a request that would capture it in a second place
/// is refused, and so is one that moves it to another place without switching it off (or
/// removing it) where it is.
/// </para>
/// <para>
/// The phone switches a camera on as the first for a call when none is on
/// (<see cref="TurnOnForPhone"/>): the one used last (or chosen in the phone window,
/// <see cref="ChooseForPhone"/>), else the first named at the start, else the
/// first connected; and off again (<see cref="TurnOffForPhone"/>) unless a viewer has changed the
/// first camera since.
/// </para>
/// <para>
/// Threads: everything that changes the cameras runs under the session's layout lock, but
/// <see cref="CameraStream.OnFaulted"/>, which a failed pipeline calls on its own thread.
/// <see cref="Streams"/>, <see cref="Pipelines"/> and <see cref="Describe"/> can be read from any thread.
/// </para>
/// </summary>
internal sealed class CameraStreams
{
    private readonly int _frameRate;
    private readonly Func<CameraSlot, CameraDevice, int, IReadOnlyList<CameraMode>?, VideoPipeline> _createPipeline;
    private readonly Func<IReadOnlyList<CameraDevice>> _listCameras;
    private readonly Action _publish;
    private readonly Func<bool> _started;

    // In the order of their places, the first always first. Replaced as a whole under the layout lock.
    private volatile CameraStream[] _streams;

    private volatile string? _lastUsed;    // the id of the camera captured last, anywhere: for the phone
    private volatile string? _named;       // the id of the first camera named at the start (--camera)
    private volatile string? _phoneCamera; // the id of the camera the phone switched on as the first, until a viewer changes the first

    /// <param name="frameRate">Each camera's frame rate to begin with (--camera-fps).</param>
    /// <param name="createPipeline">Makes a pipeline for a camera in a place (as <see cref="CameraStream"/> takes it, for that place).</param>
    /// <param name="listCameras">The cameras connected now.</param>
    /// <param name="publish">Makes the current pipelines, the cameras' included, the streams the outputs see.</param>
    /// <param name="started">Whether the session has started, so that a new pipeline starts at once.</param>
    public CameraStreams(
        int frameRate,
        Func<CameraSlot, CameraDevice, int, IReadOnlyList<CameraMode>?, VideoPipeline> createPipeline,
        Func<IReadOnlyList<CameraDevice>> listCameras,
        Action publish,
        Func<bool> started)
    {
        _frameRate = frameRate;
        _createPipeline = createPipeline;
        _listCameras = listCameras;
        _publish = publish;
        _started = started;
        _streams = [Create(CameraSlot.First)];
    }

    /// <summary>Every camera there is, captured or not, in the order of their places; the first is always there.</summary>
    public IReadOnlyList<CameraStream> Streams => _streams;

    /// <summary>The first camera ("camera"), which the state's "camera" and --camera-inset are about.</summary>
    public CameraStream First => _streams[0];

    /// <summary>The pipelines of the cameras being captured, in the order of their places.</summary>
    public IReadOnlyList<VideoPipeline> Pipelines => [.. _streams.Select(stream => stream.Pipeline).OfType<VideoPipeline>()];

    /// <summary>Whether a camera's failure is waiting for <see cref="DropIfFailed"/>; read without the layout lock.</summary>
    public bool HasFailed => _streams.Any(stream => stream.HasFailed);

    /// <summary>Whether the first camera is on because the phone switched it on (<see cref="TurnOnForPhone"/>), and no viewer has changed it since; read without the layout lock.</summary>
    public bool PhoneHasCamera => _phoneCamera is { } id && First.Device?.Id == id;

    /// <summary>
    /// Captures <paramref name="devices"/> from the start, the first as "camera", the next as
    /// "camera2" and so on. One that cannot be used stays in its place without a camera, and
    /// viewers are told why. Before the session is shared with other threads.
    /// </summary>
    public void Open(IReadOnlyList<CameraDevice> devices)
    {
        if (devices.Count > CameraSlot.MaxCameras)
        {
            throw new ArgumentException($"At most {CameraSlot.MaxCameras} cameras can be captured at once.", nameof(devices));
        }

        if (devices.Count > 1)
        {
            _streams = [_streams[0], .. Enumerable.Range(1, devices.Count - 1).Select(index => Create(new CameraSlot(index)))];
        }

        _named = devices.FirstOrDefault()?.Id;
        for (int i = 0; i < devices.Count; i++)
        {
            _streams[i].Open(devices[i]);
            if (_streams[i].Device is { } opened)
            {
                _lastUsed = opened.Id;
            }
        }
    }

    /// <summary>
    /// Switches a camera on as the first for the phone's calls, unless a camera is on already
    /// (which is left as it is): the one captured last, else the first named at the start, else
    /// the first connected. Under the layout lock.
    /// </summary>
    /// <returns>Null once a camera is on; otherwise why none could be.</returns>
    public string? TurnOnForPhone()
    {
        if (_streams.Any(stream => stream.Pipeline is not null))
        {
            return null;
        }

        if (NextForPhone(_listCameras()) is not { } device)
        {
            return "no camera is connected";
        }

        try
        {
            First.Set(device.Id, null);
        }
        catch (RefusedException ex)
        {
            return WithoutPlace(ex.Message, CameraSlot.First);
        }

        _phoneCamera = device.Id;
        _lastUsed = device.Id;
        Log.Info($"Phone: {device.Name} is switched on for a call; it is recorded while it is on.");
        return null;
    }

    /// <summary>
    /// The cameras the phone window offers: those connected, with the one the phone's calls send
    /// marked: the first that is on, or the one <see cref="TurnOnForPhone"/> would switch on. From any thread.
    /// </summary>
    public IReadOnlyList<PhoneDevice> ListForPhone()
    {
        IReadOnlyList<CameraDevice> connected = _listCameras();
        CameraDevice? on = _streams.Select(stream => stream.Device).FirstOrDefault(device => device is not null);
        CameraDevice? chosen = on ?? NextForPhone(connected);
        return Listed(connected, on is null ? [] : [on], camera => new PhoneDevice(camera.Id, camera.Name, camera.Id == chosen?.Id));
    }

    /// <summary>
    /// Chooses the camera the phone's calls send: in place of the first camera that is on, as a
    /// viewer's change is, but still the phone's to switch off if it switched that one on; or,
    /// with none on, the one <see cref="TurnOnForPhone"/> switches on next. Under the layout lock.
    /// </summary>
    /// <returns>Null once it is chosen; otherwise why it could not be, and nothing has changed.</returns>
    public string? ChooseForPhone(string id)
    {
        CameraStream? on = _streams.FirstOrDefault(stream => stream.Pipeline is not null);
        CameraSlot slot = on?.Slot ?? CameraSlot.First;
        bool phones = PhoneHasCamera && slot == CameraSlot.First;
        try
        {
            Check([new CameraChange(slot.StreamId, id, null)]);
            on?.Set(id, null);
        }
        catch (RefusedException ex)
        {
            return WithoutPlace(ex.Message, slot);
        }

        _lastUsed = id;
        if (phones)
        {
            _phoneCamera = id;
        }

        return null;
    }

    /// <summary>The camera to switch on for the phone, of these: the one used last, else the first named at the start, else the first; null if there is none.</summary>
    private CameraDevice? NextForPhone(IReadOnlyList<CameraDevice> connected)
    {
        CameraDevice? Connected(string? id) => connected.FirstOrDefault(camera => camera.Id == id);
        return Connected(_lastUsed) ?? Connected(_named) ?? connected.FirstOrDefault();
    }

    /// <summary>Why a camera was refused, without the place it begins with ("camera: "), which says nothing to a person at the phone window.</summary>
    private static string WithoutPlace(string refusal, CameraSlot slot) =>
        refusal.StartsWith($"{slot}: ", StringComparison.Ordinal) ? refusal[$"{slot}: ".Length..] : refusal;

    /// <summary>Switches off the camera <see cref="TurnOnForPhone"/> switched on, unless a viewer has changed the first camera since. Under the layout lock.</summary>
    public void TurnOffForPhone()
    {
        bool mine = PhoneHasCamera;
        _phoneCamera = null;
        if (mine)
        {
            Log.Info("Phone: no call wants the camera any more.");
            First.Set(null, null);
        }
    }

    /// <summary>
    /// Refuses changes to the cameras (<see cref="ConfigureRequest.CameraChanges"/>) that could not
    /// be carried out, before any is applied, naming the camera: a camera to change that is not
    /// there, a camera to capture that is not connected, or that is captured, or chosen, for
    /// another camera too, or more cameras than there can be. They are looked at in the order
    /// <see cref="Apply"/> takes them. Changes nothing.
    /// </summary>
    public void Check(IReadOnlyList<CameraChange> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        CameraStream[] streams = _streams;
        IReadOnlyList<CameraDevice>? connected = null;
        HashSet<CameraSlot> places = [.. streams.Select(stream => stream.Slot)];
        HashSet<CameraSlot> freed = [.. changes.Where(change => !change.KeepsOn).Select(change => SlotOf(change))];
        HashSet<CameraSlot> named = Named(changes);
        var chosen = new Dictionary<string, CameraSlot>(); // device id -> where this request captures it
        foreach (CameraChange change in InOrder(changes))
        {
            CameraSlot slot;
            if (change.Adds)
            {
                slot = FreeSlot(places.Concat(named).ToHashSet()) ?? throw new RefusedException($"cameras: {CameraSlot.MaxCameras} cameras are there already, the most there can be.");
            }
            else
            {
                slot = SlotOf(change);
                if (change.Remove)
                {
                    if (slot != CameraSlot.First)
                    {
                        places.Remove(slot); // the first stays, switched off
                    }

                    continue;
                }

                if (!places.Contains(slot) && (change.Device is null || change.Device == ConfigureRequest.NoCamera))
                {
                    throw new RefusedException($"{slot}: there is no such camera; give it a device to add it.");
                }
            }

            places.Add(slot);
            if (change.Device is not { } device || device == ConfigureRequest.NoCamera)
            {
                continue;
            }

            if (streams.FirstOrDefault(stream => stream.Slot == slot)?.Device?.Id != device && !(connected ??= _listCameras()).Any(camera => camera.Id == device))
            {
                throw new RefusedException($"{slot}: that camera is not connected (any more).");
            }

            if (chosen.TryGetValue(device, out CameraSlot other))
            {
                throw new RefusedException($"{slot}: {NameOf(device, connected)} is chosen for {other} too; a camera can be captured in one place only.");
            }

            chosen[device] = slot;
            if (streams.FirstOrDefault(stream => stream.Slot != slot && stream.Device?.Id == device) is { } holder && !freed.Contains(holder.Slot))
            {
                throw new RefusedException($"{slot}: {holder.Device!.Name} is captured as {holder.Slot} already; switch it off there first.");
            }
        }
    }

    /// <summary>
    /// Applies changes to the cameras, checked with <see cref="Check"/>: first those that switch a
    /// camera off or remove it, which lets go of their cameras, then the others in order. Only a
    /// camera that fails as it is opened can still refuse a change after the ones before it have
    /// been applied; a camera being added that fails is not added.
    /// </summary>
    public void Apply(IReadOnlyList<CameraChange> changes)
    {
        HashSet<CameraSlot> named = Named(changes);
        foreach (CameraChange change in InOrder(changes))
        {
            CameraSlot slot = change.Adds ? FreeSlot(_streams.Select(stream => stream.Slot).Concat(named).ToHashSet())!.Value : SlotOf(change);
            if (slot == CameraSlot.First)
            {
                _phoneCamera = null; // the viewer's choice now, which the phone leaves as it is
            }

            CameraStream? stream = Find(slot);
            if (change.Remove)
            {
                if (stream is not null)
                {
                    stream.Set(null, null);
                    if (slot != CameraSlot.First)
                    {
                        _streams = [.. _streams.Where(other => other != stream)];
                        Log.Info($"{slot.LabelAtStart} is removed.");
                    }
                }
            }
            else if (stream is null)
            {
                Add(slot, change.Device!, change.FrameRate);
            }
            else if (change.Device is { } device)
            {
                stream.Set(device == ConfigureRequest.NoCamera ? null : device, change.FrameRate);
            }
            else if (change.FrameRate is { } fps)
            {
                stream.SetFrameRate(fps);
            }

            if (change.KeepsOn && Find(slot)?.Device is { } captured)
            {
                _lastUsed = captured.Id;
            }
        }
    }

    /// <summary>Takes down the pipeline of each camera that failed, saying why; the others carry on.</summary>
    public void DropIfFailed()
    {
        foreach (CameraStream stream in _streams)
        {
            stream.DropIfFailed();
        }
    }

    /// <summary>The camera in this place, if it is there.</summary>
    public CameraStream? Find(CameraSlot slot) => _streams.FirstOrDefault(stream => stream.Slot == slot);

    /// <summary>
    /// The "cameras" part of the state, given the cameras connected now: each camera's stream, and
    /// each camera there is with the stream that captures it (listed even once unplugged, since it
    /// is still the one chosen there).
    /// </summary>
    public CamerasState Describe(IReadOnlyList<CameraDevice> connected)
    {
        CameraStream[] streams = _streams;
        var captured = new List<(CameraDevice Device, CameraSlot Slot)>();
        foreach (CameraStream stream in streams)
        {
            if (stream.Device is { } device)
            {
                captured.Add((device, stream.Slot));
            }
        }

        string? StreamOf(string id) => captured.Where(entry => entry.Device.Id == id).Select(entry => entry.Slot.StreamId).FirstOrDefault();
        List<CameraDeviceEntry> devices = Listed(connected, captured.Select(entry => entry.Device), camera => new CameraDeviceEntry(camera.Id, camera.Name, StreamOf(camera.Id)));
        return new CamerasState(CameraSlot.MaxCameras, [.. streams.Select(stream => stream.DescribeStream())], devices);
    }

    /// <summary>
    /// The cameras the state lists, each as <paramref name="entry"/> makes it: those connected now,
    /// then those captured that are not (unplugged, but still the ones chosen).
    /// </summary>
    internal static List<T> Listed<T>(IReadOnlyList<CameraDevice> connected, IEnumerable<CameraDevice> captured, Func<CameraDevice, T> entry)
    {
        var listed = connected.Select(entry).ToList();
        listed.AddRange(captured.Where(device => !connected.Any(camera => camera.Id == device.Id)).Select(entry));
        return listed;
    }

    /// <summary>The changes in the order they are applied: those that let go of a camera first.</summary>
    private static IEnumerable<CameraChange> InOrder(IReadOnlyList<CameraChange> changes) =>
        changes.Where(change => !change.KeepsOn).Concat(changes.Where(change => change.KeepsOn));

    /// <summary>The place a change names; not for one that adds a camera.</summary>
    private static CameraSlot SlotOf(CameraChange change) =>
        CameraSlot.FromStreamId(change.Stream) ?? throw new RefusedException($"cameras: id has to be {CameraSlot.ListIds()}.");

    /// <summary>
    /// The places changes name to capture a camera in. A camera the same request adds goes in
    /// another: in one of them, it would be opened only to be replaced, or switched off.
    /// </summary>
    private static HashSet<CameraSlot> Named(IReadOnlyList<CameraChange> changes) =>
        [.. changes.Where(change => !change.Adds && change.KeepsOn).Select(SlotOf)];

    /// <summary>The first place no camera is in; null when every place has one.</summary>
    private static CameraSlot? FreeSlot(IReadOnlySet<CameraSlot> taken) =>
        CameraSlot.All.Where(slot => !taken.Contains(slot)).Select(slot => (CameraSlot?)slot).FirstOrDefault();

    /// <summary>A camera's name, for a refusal; its id when it is not connected.</summary>
    private static string NameOf(string device, IReadOnlyList<CameraDevice>? connected) =>
        connected?.FirstOrDefault(camera => camera.Id == device)?.Name ?? device;

    /// <summary>
    /// Adds a camera in its place among the others, capturing <paramref name="device"/>. It is
    /// there while it opens, so that its stream is published with the others; if the camera cannot
    /// be used, it is taken out again and the request refused.
    /// </summary>
    private void Add(CameraSlot slot, string device, int? fps)
    {
        CameraStream added = Create(slot);
        CameraStream[] before = _streams;
        _streams = [.. before.Append(added).OrderBy(stream => stream.Slot.Index)];
        try
        {
            added.Set(device, fps);
        }
        catch
        {
            _streams = before;
            throw;
        }

        Log.Info($"{slot.LabelAtStart} is added.");
    }

    private CameraStream Create(CameraSlot slot) =>
        new(slot, _frameRate, (device, fps, modes) => _createPipeline(slot, device, fps, modes), _listCameras, _publish, _started);
}
