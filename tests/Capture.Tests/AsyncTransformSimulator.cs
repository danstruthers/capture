using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.S;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>
/// Stands in for a hardware H.264 encoder on machines that have none. It wraps the Microsoft
/// software encoder but behaves the way hardware encoder MFTs do: it is asynchronous (has to be
/// unlocked, asks for each input with an event, announces each output with an event), allocates
/// its own output samples, and ends its event stream when shut down.
/// <para>
/// It can also say it takes Direct3D 11 surfaces (<see cref="D3D11Aware"/>), as hardware encoders
/// do: it then takes the device manager it is given (MFT_MESSAGE_SET_D3D_MANAGER), and counts the
/// surfaces and the pictures in memory it is handed; the software encoder inside reads surfaces back.
/// </para>
/// <para>
/// The encoder takes a native IMFTransform, so this object is made into a COM object with
/// <see cref="ComWrappers"/>: <see cref="AsTransform"/> hands out an IMFTransform pointer that also
/// answers for IMFMediaEventGenerator, IMFShutdown and ICodecAPI. The vtables are TerraFX's
/// layouts, filled in by name; every method an encoder client never calls returns E_NOTIMPL.
/// </para>
/// </summary>
internal sealed unsafe class AsyncTransformSimulator
{
    private static readonly SimulatorComWrappers s_comWrappers = new();

    private readonly IMFTransform* _inner;
    private readonly ICodecAPI* _innerCodecApi;
    private readonly IMFAttributes* _attributes;
    private readonly BlockingCollection<(uint Type, HRESULT Status)> _events = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Queue<ComPtr<IMFSample>> _outputs = new();
    private readonly object _lock = new();
    private int _inputRequests;
    private uint _outputBufferSize;
    private int _outputsGiven;
    private bool _streamChangePending;
    private bool _errorSent;
    private int _surfaceInputs;
    private int _memoryInputs;

    public AsyncTransformSimulator()
    {
        _inner = Mf.CreateTransform(CLSID.CLSID_MSH264EncoderMFT, "software H.264 encoder");
        _innerCodecApi = Com.QueryInterface<ICodecAPI>((IUnknown*)_inner);
        _attributes = Mf.CreateAttributes(2);
        Mf.SetUInt32(_attributes, MF_TRANSFORM_ASYNC, 1);
    }

    /// <summary>Lets go of the wrapped encoder once nothing holds the COM object any more.</summary>
    ~AsyncTransformSimulator()
    {
        while (_outputs.TryDequeue(out ComPtr<IMFSample> sample))
        {
            sample.Dispose();
        }

        Com.Release(_innerCodecApi);
        Com.Release(_inner);
        Com.Release(_attributes);
    }

    /// <summary>When false the transform accepts input but never produces anything, like a hung driver.</summary>
    public bool ProducesOutput { get; set; } = true;

    /// <summary>How many inputs it asks for at the start, before any comes; hardware encoders often ask for several.</summary>
    public int InputRequestsAtStart { get; set; } = 1;

    /// <summary>Once it has taken this many inputs it asks for no more, as a busy encoder that falls behind.</summary>
    public int? StopRequestingInputAfter { get; set; }

    /// <summary>Once it has taken this many inputs it sends an MEError event, as a device that was lost.</summary>
    public int? ErrorEventAfter { get; set; }

    /// <summary>Once it has taken this many inputs every further ProcessInput fails.</summary>
    public int? FailProcessInputAfter { get; set; }

    /// <summary>
    /// Before handing out this output (counting from 0), ProcessOutput answers once with
    /// MF_E_TRANSFORM_STREAM_CHANGE and announces the output again, as an encoder that changes its
    /// output type mid-stream: the caller has to set the output type again.
    /// </summary>
    public int? StreamChangeBeforeOutput { get; set; }

    /// <summary>How many times the output type was set after a stream change.</summary>
    public int OutputTypeChanges { get; private set; }

    public int InputsAccepted { get; private set; }

    /// <summary>
    /// Whether it says it takes Direct3D 11 surfaces (MF_SA_D3D11_AWARE), and so takes a device
    /// manager; set before the encoder is made around it.
    /// </summary>
    public bool D3D11Aware
    {
        get => Mf.GetUInt32(_attributes, MF_SA_D3D11_AWARE, out uint aware).SUCCEEDED && aware != 0;
        set => Mf.SetUInt32(_attributes, MF_SA_D3D11_AWARE, value ? 1u : 0u);
    }

    /// <summary>The device manager it was given (MFT_MESSAGE_SET_D3D_MANAGER), as a number to compare; 0 for none.</summary>
    public nuint DeviceManager { get; private set; }

    /// <summary>What it asks the surfaces it is given to be bound as (MF_SA_D3D11_BINDFLAGS on its input); 0 to say nothing.</summary>
    public uint RequestedBindFlags { get; set; }

    /// <summary>Inputs that were Direct3D surfaces.</summary>
    public int SurfaceInputs => Volatile.Read(ref _surfaceInputs);

    /// <summary>Inputs that were pictures in memory.</summary>
    public int MemoryInputs => Volatile.Read(ref _memoryInputs);

    public int KeyFrameRequests { get; private set; }

    public bool WasShutDown => _shutdown.IsCancellationRequested;

    public bool WasUnlocked => Mf.GetUInt32(_attributes, MF_TRANSFORM_ASYNC_UNLOCK, out uint unlocked).SUCCEEDED && unlocked != 0;

    /// <summary>An H.264 encoder that takes a new simulator, set up by <paramref name="configure"/>, for a hardware encoder.</summary>
    public static H264Encoder CreateEncoder(H264EncoderConfig config, Action<AsyncTransformSimulator>? configure = null) =>
        CreateEncoder(config, out _, configure);

    /// <summary>As <see cref="CreateEncoder(H264EncoderConfig, Action{AsyncTransformSimulator}?)"/>, handing out the simulator too, to see what the encoder did with it.</summary>
    public static H264Encoder CreateEncoder(H264EncoderConfig config, out AsyncTransformSimulator simulator, Action<AsyncTransformSimulator>? configure = null)
    {
        simulator = new AsyncTransformSimulator();
        configure?.Invoke(simulator);
        return new H264Encoder(simulator.AsTransform(), activate: null, "simulated hardware encoder", isHardware: true, config);
    }

    /// <summary>This simulator as an IMFTransform: a new reference, which the caller (the encoder) owns.</summary>
    public IMFTransform* AsTransform()
    {
        nint unknown = s_comWrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
        try
        {
            return Com.QueryInterface<IMFTransform>((IUnknown*)unknown);
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    // ---- What the COM methods below do ----------------------------------------------------------

    private HRESULT SetType(uint stream, IMFMediaType* type, uint flags, bool isOutput)
    {
        if (!WasUnlocked)
        {
            return MF_E_TRANSFORM_ASYNC_LOCKED;
        }

        if (isOutput && _streamChangePending)
        {
            // The type the caller chose after the stream change; the wrapped encoder keeps its own.
            _streamChangePending = false;
            OutputTypeChanges++;
            return S_OK;
        }

        return isOutput ? _inner->SetOutputType(stream, type, flags) : _inner->SetInputType(stream, type, flags);
    }

    private HRESULT GetOutputStreamInfo(uint stream, MFT_OUTPUT_STREAM_INFO* info)
    {
        HRESULT hr = _inner->GetOutputStreamInfo(stream, info);
        _outputBufferSize = info->cbSize;
        info->dwFlags |= (uint)_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES;
        return hr;
    }

    private HRESULT ProcessMessage(MFT_MESSAGE_TYPE message, nuint parameter)
    {
        if (message == MFT_MESSAGE_SET_D3D_MANAGER)
        {
            // Taken by one that takes surfaces; the software encoder inside never sees it.
            if (!D3D11Aware)
            {
                return E.E_NOTIMPL;
            }

            DeviceManager = parameter;
            return S_OK;
        }

        HRESULT hr = _inner->ProcessMessage(message, parameter);

        if (message == MFT_MESSAGE_NOTIFY_START_OF_STREAM)
        {
            for (int i = 0; i < InputRequestsAtStart; i++)
            {
                RequestInput();
            }
        }
        else if (message == MFT_MESSAGE_COMMAND_DRAIN)
        {
            PullOutputs();
            _events.Add((METransformDrainComplete, S_OK));
        }

        return hr;
    }

    private HRESULT ProcessInput(uint stream, IMFSample* sample, uint flags)
    {
        lock (_lock)
        {
            if (_inputRequests == 0)
            {
                return MF_E_NOTACCEPTING; // input is only allowed in answer to a request
            }

            if (InputsAccepted >= FailProcessInputAfter)
            {
                return E.E_FAIL;
            }

            _inputRequests--;
            InputsAccepted++;
        }

        Interlocked.Increment(ref Mf.IsSurface(sample) ? ref _surfaceInputs : ref _memoryInputs);

        if (InputsAccepted >= ErrorEventAfter && !_errorSent)
        {
            _errorSent = true;
            _events.Add((MEError, E.E_FAIL));
            return S_OK;
        }

        if (ProducesOutput)
        {
            HRESULT hr = _inner->ProcessInput(stream, sample, flags);
            if (hr.FAILED)
            {
                return hr;
            }

            PullOutputs();
        }

        if (StopRequestingInputAfter is null || InputsAccepted < StopRequestingInputAfter)
        {
            RequestInput();
        }

        return S_OK;
    }

    private HRESULT ProcessOutput(MFT_OUTPUT_DATA_BUFFER* buffers, uint* status)
    {
        *status = 0;
        ComPtr<IMFSample> sample;
        lock (_lock)
        {
            if (_outputsGiven == StreamChangeBeforeOutput && OutputTypeChanges == 0 && !_streamChangePending)
            {
                _streamChangePending = true;
                _events.Add((METransformHaveOutput, S_OK)); // the output is still there, to be asked for again
                return MF_E_TRANSFORM_STREAM_CHANGE;
            }

            if (!_outputs.TryDequeue(out sample))
            {
                return E.E_UNEXPECTED; // output is only allowed in answer to an announcement
            }

            _outputsGiven++;
        }

        // The caller takes over this reference, as it would from a real transform that provides samples.
        buffers[0].pSample = sample.Detach();
        return S_OK;
    }

    private HRESULT GetEvent(IMFMediaEvent** mediaEvent)
    {
        *mediaEvent = null;
        try
        {
            (uint type, HRESULT status) = _events.Take(_shutdown.Token);
            Guid none = Guid.Empty;
            return MFCreateMediaEvent(type, &none, status, null, mediaEvent);
        }
        catch (OperationCanceledException)
        {
            return MF_E_SHUTDOWN;
        }
    }

    private HRESULT SetCodecValue(Guid* api, VARIANT* value)
    {
        if (*api == CodecApi.Property<CODECAPI_AVEncVideoForceKeyFrame>())
        {
            KeyFrameRequests++;
        }

        return _innerCodecApi is null ? E.E_NOTIMPL : _innerCodecApi->SetValue(api, value);
    }

    private void RequestInput()
    {
        lock (_lock)
        {
            _inputRequests++;
        }

        _events.Add((METransformNeedInput, S_OK));
    }

    /// <summary>Moves whatever the software encoder has finished into the output queue and announces each sample.</summary>
    private void PullOutputs()
    {
        while (true)
        {
            IMFMediaBuffer* buffer = null;
            Mf.Check(MFCreateMemoryBuffer(_outputBufferSize, &buffer), "MFCreateMemoryBuffer");
            IMFSample* sample = Mf.CreateSample(buffer);
            Com.Release(buffer);

            if (Mf.ProcessOutput(_inner, sample, out _).FAILED)
            {
                Com.Release(sample);
                return; // MF_E_TRANSFORM_NEED_MORE_INPUT: nothing more for now
            }

            lock (_lock)
            {
                _outputs.Enqueue(Com.Own(sample));
            }

            _events.Add((METransformHaveOutput, S_OK));
        }
    }

    // ---- The COM object -------------------------------------------------------------------------

    private static AsyncTransformSimulator Instance(void* self) =>
        ComWrappers.ComInterfaceDispatch.GetInstance<AsyncTransformSimulator>((ComWrappers.ComInterfaceDispatch*)self);

    /// <summary>
    /// Fills every slot after IUnknown's. It ignores its arguments, which is safe for any signature
    /// on x64 and Arm64, where the caller cleans up the stack.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int NotImplemented(void* self) => E.E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetAttributes(IMFTransform* self, IMFAttributes** attributes)
    {
        // A COM caller receives its own reference, which it releases.
        IMFAttributes* own = Instance(self)._attributes;
        ((IUnknown*)own)->AddRef();
        *attributes = own;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int SetInputType(IMFTransform* self, uint stream, IMFMediaType* type, uint flags) =>
        Guard(() => Instance(self).SetType(stream, type, flags, isOutput: false));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int SetOutputType(IMFTransform* self, uint stream, IMFMediaType* type, uint flags) =>
        Guard(() => Instance(self).SetType(stream, type, flags, isOutput: true));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetInputStreamInfo(IMFTransform* self, uint stream, MFT_INPUT_STREAM_INFO* info) =>
        Instance(self)._inner->GetInputStreamInfo(stream, info);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetInputStreamAttributes(IMFTransform* self, uint stream, IMFAttributes** attributes)
    {
        AsyncTransformSimulator simulator = Instance(self);
        *attributes = null;
        if (simulator.RequestedBindFlags == 0)
        {
            return E.E_NOTIMPL;
        }

        // A new store each time, which the caller releases.
        IMFAttributes* input = Mf.CreateAttributes(1);
        Mf.SetUInt32(input, MF_SA_D3D11_BINDFLAGS, simulator.RequestedBindFlags);
        *attributes = input;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetOutputStreamInfo(IMFTransform* self, uint stream, MFT_OUTPUT_STREAM_INFO* info) =>
        Instance(self).GetOutputStreamInfo(stream, info);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetInputAvailableType(IMFTransform* self, uint stream, uint index, IMFMediaType** type) =>
        Instance(self)._inner->GetInputAvailableType(stream, index, type);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetOutputAvailableType(IMFTransform* self, uint stream, uint index, IMFMediaType** type) =>
        Instance(self)._inner->GetOutputAvailableType(stream, index, type);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetInputCurrentType(IMFTransform* self, uint stream, IMFMediaType** type) =>
        Instance(self)._inner->GetInputCurrentType(stream, type);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetOutputCurrentType(IMFTransform* self, uint stream, IMFMediaType** type) =>
        Instance(self)._inner->GetOutputCurrentType(stream, type);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetInputStatus(IMFTransform* self, uint stream, uint* flags) =>
        Instance(self)._inner->GetInputStatus(stream, flags);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetOutputStatus(IMFTransform* self, uint* flags) =>
        Instance(self)._inner->GetOutputStatus(flags);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int ProcessMessage(IMFTransform* self, MFT_MESSAGE_TYPE message, nuint parameter) =>
        Guard(() => Instance(self).ProcessMessage(message, parameter));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int ProcessInput(IMFTransform* self, uint stream, IMFSample* sample, uint flags) =>
        Guard(() => Instance(self).ProcessInput(stream, sample, flags));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int ProcessOutput(IMFTransform* self, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* buffers, uint* status) =>
        Guard(() => Instance(self).ProcessOutput(buffers, status));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetEvent(IMFMediaEventGenerator* self, uint flags, IMFMediaEvent** mediaEvent) =>
        Guard(() => Instance(self).GetEvent(mediaEvent));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int Shutdown(IMFShutdown* self)
    {
        Instance(self)._shutdown.Cancel();
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int SetValue(ICodecAPI* self, Guid* api, VARIANT* value) =>
        Guard(() => Instance(self).SetCodecValue(api, value));

    /// <summary>No exception may cross into the native caller; it gets the exception's HRESULT instead.</summary>
    private static int Guard(Func<HRESULT> call)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    private sealed class SimulatorComWrappers : ComWrappers
    {
        private static readonly ComInterfaceEntry* s_entries = CreateEntries();

        protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
        {
            count = 4;
            return s_entries;
        }

        protected override object CreateObject(nint externalComObject, CreateObjectFlags flags) => throw new NotSupportedException();

        protected override void ReleaseObjects(IEnumerable objects) => throw new NotSupportedException();

        private static ComInterfaceEntry* CreateEntries()
        {
            GetIUnknownImpl(out nint queryInterface, out nint addRef, out nint release);

            var transform = NewVtable<IMFTransform.Vtbl<IMFTransform>>(queryInterface, addRef, release);
            transform->GetAttributes = &GetAttributes;
            transform->SetInputType = &SetInputType;
            transform->SetOutputType = &SetOutputType;
            transform->GetInputStreamInfo = &GetInputStreamInfo;
            transform->GetInputStreamAttributes = &GetInputStreamAttributes;
            transform->GetOutputStreamInfo = &GetOutputStreamInfo;
            transform->GetInputAvailableType = &GetInputAvailableType;
            transform->GetOutputAvailableType = &GetOutputAvailableType;
            transform->GetInputCurrentType = &GetInputCurrentType;
            transform->GetOutputCurrentType = &GetOutputCurrentType;
            transform->GetInputStatus = &GetInputStatus;
            transform->GetOutputStatus = &GetOutputStatus;
            transform->ProcessMessage = &ProcessMessage;
            transform->ProcessInput = &ProcessInput;
            transform->ProcessOutput = &ProcessOutput;

            var events = NewVtable<IMFMediaEventGenerator.Vtbl<IMFMediaEventGenerator>>(queryInterface, addRef, release);
            events->GetEvent = &GetEvent;

            var shutdown = NewVtable<IMFShutdown.Vtbl<IMFShutdown>>(queryInterface, addRef, release);
            shutdown->Shutdown = &Shutdown;

            var codecApi = NewVtable<ICodecAPI.Vtbl<ICodecAPI>>(queryInterface, addRef, release);
            codecApi->SetValue = &SetValue;

            var entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SimulatorComWrappers), sizeof(ComInterfaceEntry) * 4);
            entries[0] = new ComInterfaceEntry { IID = IID.IID_IMFTransform, Vtable = (nint)transform };
            entries[1] = new ComInterfaceEntry { IID = IID.IID_IMFMediaEventGenerator, Vtable = (nint)events };
            entries[2] = new ComInterfaceEntry { IID = IID.IID_IMFShutdown, Vtable = (nint)shutdown };
            entries[3] = new ComInterfaceEntry { IID = IID.IID_ICodecAPI, Vtable = (nint)codecApi };
            return entries;
        }

        /// <summary>A vtable with IUnknown's three methods first and E_NOTIMPL in every other slot.</summary>
        private static T* NewVtable<T>(nint queryInterface, nint addRef, nint release)
            where T : unmanaged
        {
            int slots = sizeof(T) / sizeof(nint);
            var table = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SimulatorComWrappers), sizeof(T));
            table[0] = queryInterface;
            table[1] = addRef;
            table[2] = release;
            for (int i = 3; i < slots; i++)
            {
                table[i] = (nint)(delegate* unmanaged[MemberFunction]<void*, int>)&NotImplemented;
            }

            return (T*)table;
        }
    }
}
