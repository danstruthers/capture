using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// An H.264 encoder MFT configured for live, low-latency encoding of NV12 frames.
/// <para>
/// Hardware encoders are asynchronous MFTs: they ask for input and announce output through events,
/// which a dedicated thread pumps (<see cref="AsyncDriver"/>). The Microsoft software encoder is
/// synchronous and is driven directly from the calling thread. Both deliver frames through
/// <see cref="FrameEncoded"/>.
/// </para>
/// </summary>
internal sealed unsafe class H264Encoder : IDisposable
{
    private static readonly TimeSpan SelfTestTimeout = TimeSpan.FromSeconds(3);

    // How long the self-test waits for a key frame after each test frame before it sends the next, in ms.
    private const int SelfTestFrameWaitMs = 50;

    // The output buffer of an encoder that does not allocate its own, in bytes a pixel, when the encoder
    // asks for less: an encoded frame is far smaller than its 1.5-byte-a-pixel NV12 picture.
    private const int OutputBytesPerPixel = 1;

    private readonly object _lock = new();
    private readonly H264EncoderConfig _config;
    private readonly IMFTransform* _transform;
    private readonly IMFActivate* _activate; // a reference of its own, for a hardware encoder
    private readonly ICodecAPI* _codecApi;
    private readonly bool _transformAllocatesOutput;
    private readonly IMFMediaBuffer* _outputBuffer;
    private readonly AsyncDriver? _async; // null for a synchronous encoder
    private readonly HandlerGuard _handlers = new("The encoded frame handler");
    private long _framesSubmitted;
    private long _lastTimestamp = -1;
    private readonly ParameterSets _parameterSets = new();
    private bool _forceKeyFrameUnsupported;
    private volatile bool _keyFrameRequested;
    private volatile Exception? _failure;
    private volatile bool _disposed;

    /// <param name="transform">The encoder MFT. The encoder takes it over, and releases it, even when construction fails.</param>
    /// <param name="activate">
    /// For a hardware encoder, the activation object it was created from. The encoder holds a
    /// reference of its own, and shuts it down and releases that when it closes (or fails to be
    /// built); the caller's reference stays the caller's.
    /// </param>
    internal H264Encoder(IMFTransform* transform, IMFActivate* activate, string name, bool isHardware, H264EncoderConfig config)
    {
        _transform = transform;
        if (activate is not null)
        {
            ((IUnknown*)activate)->AddRef();
            _activate = activate;
        }

        _config = config;
        Name = name;
        IsHardware = isHardware;

        try
        {
            bool isAsync = UnlockIfAsync();
            if (isHardware && config.Surfaces is { } surfaces)
            {
                // Before the media types, as Media Foundation gives a transform its device.
                UseSurfaces(surfaces);
            }

            _codecApi = Com.QueryInterface<ICodecAPI>((IUnknown*)transform);

            // Encoders disagree on whether properties must be set before or after the media types,
            // so try before, then retry whatever was refused once the types are in place.
            (Guid Api, VARIANT Value, string Name)[] settings = BuildCodecSettings();
            bool[] applied = new bool[settings.Length];
            ApplyCodecSettings(settings, applied);
            SetMediaTypes();
            ApplyCodecSettings(settings, applied);

            for (int i = 0; i < settings.Length; i++)
            {
                if (!applied[i])
                {
                    Log.Debug($"{Name}: encoder property '{settings[i].Name}' was not accepted.");
                }
            }

            MFT_OUTPUT_STREAM_INFO info = default;
            Mf.Check(_transform->GetOutputStreamInfo(0, &info), "Encoder GetOutputStreamInfo");
            const uint allocates = (uint)(_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES);
            _transformAllocatesOutput = (info.dwFlags & allocates) != 0;
            if (!_transformAllocatesOutput)
            {
                _outputBuffer = Mf.CreateBuffer(Math.Max((int)info.cbSize, config.Width * config.Height * OutputBytesPerPixel));
            }

            ReadSequenceHeaderFromOutputType();

            Mf.StartStreaming(_transform, "Encoder");
            if (isAsync)
            {
                _async = new AsyncDriver(this);
            }
        }
        catch
        {
            _disposed = true;
            ReleaseTransform();
            throw;
        }
    }

    /// <summary>
    /// Raised for every encoded frame, in order: for a hardware (asynchronous) encoder on its event
    /// thread; for the software encoder on the thread that calls <see cref="Encode"/>, or the one
    /// that closes it while it drains.
    /// </summary>
    public event Action<EncodedVideoFrame>? FrameEncoded;

    /// <summary>The encoder's friendly name, for the log and the state: "Microsoft H264 Encoder MFT", or the hardware MFT's.</summary>
    public string Name { get; }

    /// <summary>Whether it is a hardware encoder (a GPU's) rather than the Microsoft software encoder.</summary>
    public bool IsHardware { get; }

    /// <summary>Whether it is an asynchronous MFT, driven by events on a thread of its own (all hardware encoders are).</summary>
    public bool IsAsync => _async is not null;

    /// <summary>Input frames discarded because an asynchronous encoder was not ready for them.</summary>
    public long DroppedInputs => _async?.DroppedInputs ?? 0;

    /// <summary>
    /// The device whose Direct3D 11 surfaces it takes (--gpu-path): a hardware encoder that says it
    /// can (MF_SA_D3D11_AWARE) and took the device it was offered (<see cref="H264EncoderConfig.Surfaces"/>);
    /// null for one that takes pictures in memory.
    /// </summary>
    public GpuDevice? SurfaceDevice { get; private set; }

    /// <summary>What it asks the textures it is given to be bound as (MF_SA_D3D11_BINDFLAGS), while it takes surfaces; 0 when it does not say.</summary>
    public uint SurfaceBindFlags { get; private set; }

    /// <summary>Asks for the next encoded frame to be a key frame (IDR).</summary>
    public void RequestKeyFrame() => _keyFrameRequested = true;

    /// <summary>
    /// Submits one NV12 frame and takes ownership of the sample. Throws
    /// <see cref="InvalidOperationException"/>, with the cause inside, if the encoder has failed, so
    /// that the caller can replace it: an error, or an asynchronous encoder that stalled (gave
    /// nothing back for three seconds' worth of frames).
    /// </summary>
    public void Encode(IMFSample* sample)
    {
        if (_failure is { } failure)
        {
            Com.Release(sample);
            throw Failed(failure);
        }

        Interlocked.Increment(ref _framesSubmitted);
        if (_async is not null)
        {
            _async.Encode(sample);
        }
        else
        {
            EncodeSync(sample);
        }
    }

    /// <summary>
    /// <see cref="Close"/> with a drain: frames the encoder still holds are delivered first (for the
    /// software encoder on this thread, for a hardware one on its event thread). Blocks until that is
    /// done; a hardware encoder is given up to 1 s to drain, and 2 s more for its event thread to stop.
    /// </summary>
    public void Dispose() => Close(drain: true);

    /// <param name="drain">Whether to let the encoder finish and deliver frames it is still holding.</param>
    public void Close(bool drain)
    {
        if (_disposed)
        {
            return;
        }

        // An encoder that was never given a frame holds nothing, and the Microsoft encoder takes
        // about a second to answer a drain in that state; a stream nobody watched would pay that on every shutdown.
        drain &= Interlocked.Read(ref _framesSubmitted) > 0;

        bool release = true;
        try
        {
            if (_async is not null)
            {
                release = _async.Close(drain);
            }
            else
            {
                CloseSync(drain);
            }
        }
        finally
        {
            _disposed = true;
            if (release)
            {
                ReleaseTransform();
            }
        }
    }

    /// <summary>
    /// Feeds synthetic frames until the encoder produces a key frame with its SPS/PPS. This proves
    /// the whole path (type negotiation, events, output retrieval) works on the installed driver
    /// before the encoder is trusted with the live stream.
    /// </summary>
    internal void SelfTest()
    {
        using var keyFrameSeen = new ManualResetEventSlim(false);

        void OnFrame(EncodedVideoFrame frame)
        {
            if (frame.IsKeyFrame && frame.SequenceHeader is not null)
            {
                keyFrameSeen.Set();
            }
        }

        FrameEncoded += OnFrame;
        try
        {
            var elapsed = Stopwatch.StartNew();
            for (int i = 0; elapsed.Elapsed < SelfTestTimeout; i++)
            {
                Encode(CreateTestFrame(i));
                if (keyFrameSeen.Wait(SelfTestFrameWaitMs))
                {
                    return;
                }
            }

            throw new TimeoutException($"no key frame was produced within {SelfTestTimeout.TotalSeconds:0} s");
        }
        finally
        {
            FrameEncoded -= OnFrame;
        }
    }

    private bool UnlockIfAsync()
    {
        IMFAttributes* attributes = null;
        if (_transform->GetAttributes(&attributes).FAILED || attributes is null)
        {
            return false;
        }

        try
        {
            bool isAsync = Mf.GetUInt32(attributes, MF_TRANSFORM_ASYNC, out uint value).SUCCEEDED && value != 0;
            if (isAsync)
            {
                Mf.Set(attributes, MF_TRANSFORM_ASYNC_UNLOCK, 1);
            }

            Mf.SetUInt32(attributes, MF_LOW_LATENCY, 1);
            return isAsync;
        }
        finally
        {
            Com.Release(attributes);
        }
    }

    /// <summary>
    /// Offers the encoder <paramref name="device"/>, through its Media Foundation device manager,
    /// if it says it takes Direct3D 11 surfaces; sets <see cref="SurfaceDevice"/> if it takes it.
    /// One that does not keeps taking pictures in memory.
    /// </summary>
    private void UseSurfaces(GpuDevice device)
    {
        IMFAttributes* attributes = null;
        if (_transform->GetAttributes(&attributes).FAILED || attributes is null)
        {
            return;
        }

        bool aware;
        try
        {
            aware = Mf.GetUInt32(attributes, MF_SA_D3D11_AWARE, out uint value).SUCCEEDED && value != 0;
        }
        finally
        {
            Com.Release(attributes);
        }

        if (!aware)
        {
            Log.Debug($"{Name} does not take Direct3D 11 surfaces; it is given its pictures in memory.");
            return;
        }

        HRESULT hr;
        try
        {
            hr = _transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (nuint)device.Manager);
        }
        catch (MfException ex)
        {
            Log.Debug($"{Name}: the graphics device cannot be handed to it ({ex.Message}); it is given its pictures in memory.");
            return;
        }

        if (hr.FAILED)
        {
            Log.Debug($"{Name} refused the graphics device ({HResults.Describe(hr)}); it is given its pictures in memory.");
            return;
        }

        SurfaceDevice = device;
        IMFAttributes* input = null;
        if (_transform->GetInputStreamAttributes(0, &input).SUCCEEDED && input is not null)
        {
            SurfaceBindFlags = Mf.GetUInt32(input, MF_SA_D3D11_BINDFLAGS, out uint flags).SUCCEEDED ? flags : 0;
            Com.Release(input);
        }
    }

    private (Guid Api, VARIANT Value, string Name)[] BuildCodecSettings() =>
    [
        (CodecApi.Property<CODECAPI_AVEncCommonRateControlMode>(), CodecApi.UInt32((uint)eAVEncCommonRateControlMode.eAVEncCommonRateControlMode_CBR), "rate control mode (CBR)"),
        (CodecApi.Property<CODECAPI_AVEncCommonMeanBitRate>(), CodecApi.UInt32((uint)_config.BitrateBps), "mean bit rate"),
        (CodecApi.Property<CODECAPI_AVLowLatencyMode>(), CodecApi.Bool(true), "low latency mode"),
        (CodecApi.Property<CODECAPI_AVEncMPVGOPSize>(), CodecApi.UInt32((uint)_config.GopFrames), "GOP size"),
        (CodecApi.Property<CODECAPI_AVEncMPVDefaultBPictureCount>(), CodecApi.UInt32(0), "B-frame count"),
    ];

    private void ApplyCodecSettings((Guid Api, VARIANT Value, string Name)[] settings, bool[] applied)
    {
        if (_codecApi is null)
        {
            return;
        }

        for (int i = 0; i < settings.Length; i++)
        {
            if (!applied[i])
            {
                applied[i] = CodecApi.SetValue(_codecApi, settings[i].Api, settings[i].Value).SUCCEEDED;
            }
        }
    }

    private void SetMediaTypes()
    {
        string size = $"{_config.Width}x{_config.Height}@{_config.Fps}";

        // An encoder's output type has to be set first; its input types depend on it.
        IMFMediaType* outputType = _config.CreateMediaType();
        try
        {
            SetType(outputType, isOutput: true, $"Encoder SetOutputType(H264 {size} {_config.Profile})");
        }
        finally
        {
            Com.Release(outputType);
        }

        IMFMediaType* inputType = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_NV12, _config.Width, _config.Height, _config.Fps);
        try
        {
            SetType(inputType, isOutput: false, $"Encoder SetInputType(NV12 {size})");
        }
        finally
        {
            Com.Release(inputType);
        }
    }

    private void SetType(IMFMediaType* type, bool isOutput, string operation)
    {
        Mf.SetYuvColorInfo(type, _config.Bt709);
        HRESULT hr = ApplyType(type, isOutput);
        if (hr.FAILED)
        {
            // The colour description is optional; some encoders refuse types that carry it.
            Mf.ClearYuvColorInfo(type);
            hr = ApplyType(type, isOutput);
        }

        Mf.Check(hr, operation);
    }

    private HRESULT ApplyType(IMFMediaType* type, bool isOutput) => isOutput
        ? _transform->SetOutputType(0, type, 0)
        : _transform->SetInputType(0, type, 0);

    private void ReadSequenceHeaderFromOutputType()
    {
        IMFMediaType* type = null;
        if (_transform->GetOutputCurrentType(0, &type).FAILED || type is null)
        {
            return;
        }

        try
        {
            if (Mf.GetBlob(type, MF_MT_MPEG_SEQUENCE_HEADER) is { } header)
            {
                _parameterSets.Remember(header);
            }
        }
        finally
        {
            Com.Release(type);
        }
    }

    private void EncodeSync(IMFSample* sample)
    {
        List<EncodedVideoFrame>? frames = null;
        lock (_lock)
        {
            try
            {
                ApplyKeyFrameRequestLocked();
                HRESULT hr = _transform->ProcessInput(0, sample, 0);
                if (hr == MF_E_NOTACCEPTING)
                {
                    DrainSyncLocked(ref frames);
                    hr = _transform->ProcessInput(0, sample, 0);
                }

                Mf.Check(hr, "Encoder ProcessInput");
                DrainSyncLocked(ref frames);
            }
            catch (Exception ex)
            {
                _failure = ex;
                throw Failed(ex);
            }
            finally
            {
                Com.Release(sample);
            }
        }

        Deliver(frames);
    }

    /// <summary>Lets the synchronous encoder finish (unless <paramref name="drain"/> is false) and stop streaming.</summary>
    private void CloseSync(bool drain)
    {
        List<EncodedVideoFrame>? frames = null;
        lock (_lock)
        {
            if (drain && _failure is null)
            {
                _transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                if (_transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0).SUCCEEDED)
                {
                    try
                    {
                        DrainSyncLocked(ref frames);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"{Name}: drain failed: {ex.Message}");
                    }
                }
            }

            _disposed = true;
        }

        Deliver(frames);
        _transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
    }

    /// <summary>The exception <see cref="Encode"/> throws for a failed encoder, with the cause inside.</summary>
    private InvalidOperationException Failed(Exception cause) => new($"{Name} failed: {cause.Message}", cause);

    private void DrainSyncLocked(ref List<EncodedVideoFrame>? frames)
    {
        while (true)
        {
            EncodedVideoFrame? frame = ProcessOutputLocked(out bool needMoreInput);
            if (frame is not null)
            {
                (frames ??= []).Add(frame);
            }

            if (needMoreInput)
            {
                return;
            }
        }
    }

    private void ApplyKeyFrameRequestLocked()
    {
        if (!_keyFrameRequested)
        {
            return;
        }

        _keyFrameRequested = false;
        if (_codecApi is null || _forceKeyFrameUnsupported)
        {
            return;
        }

        HRESULT hr = CodecApi.SetValue(_codecApi, CodecApi.Property<CODECAPI_AVEncVideoForceKeyFrame>(), CodecApi.UInt32(1));
        if (hr.FAILED)
        {
            _forceKeyFrameUnsupported = true;
            Log.Warn($"{Name} cannot produce key frames on request ({HResults.Describe(hr)}); new viewers and file segments wait for the next scheduled key frame.");
        }
    }

    /// <summary>Retrieves at most one output sample from the transform.</summary>
    private EncodedVideoFrame? ProcessOutputLocked(out bool needMoreInput)
    {
        needMoreInput = false;
        if (_disposed)
        {
            needMoreInput = true;
            return null;
        }

        IMFSample* ownSample = null;
        IMFSample* provided = null;
        try
        {
            if (!_transformAllocatesOutput)
            {
                // A fresh sample every time (so no attributes leak from one frame to the next) around one reused buffer.
                Mf.Check(_outputBuffer->SetCurrentLength(0), "Reset encoder output buffer");
                ownSample = Mf.CreateSample(_outputBuffer);
            }

            HRESULT hr = Mf.ProcessOutput(_transform, ownSample, out provided);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                needMoreInput = true;
                return null;
            }

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                RenegotiateOutputType();
                return null;
            }

            Mf.Check(hr, "Encoder ProcessOutput");
            IMFSample* output = ownSample is not null ? ownSample : provided; // a transform that provides samples may have had none
            return output is null ? null : ReadFrame(output);
        }
        finally
        {
            Com.Release(ownSample);
            Com.Release(provided);
        }
    }

    private void RenegotiateOutputType()
    {
        for (uint index = 0; ; index++)
        {
            IMFMediaType* type = null;
            Mf.Check(_transform->GetOutputAvailableType(0, index, &type), "Encoder GetOutputAvailableType after stream change");
            try
            {
                if (Mf.GetGuid(type, MF_MT_SUBTYPE, out Guid subtype).SUCCEEDED && subtype == MFVideoFormat.MFVideoFormat_H264)
                {
                    Mf.Check(_transform->SetOutputType(0, type, 0), "Encoder SetOutputType after stream change");
                    ReadSequenceHeaderFromOutputType();
                    return;
                }
            }
            finally
            {
                Com.Release(type);
            }
        }
    }

    private EncodedVideoFrame? ReadFrame(IMFSample* sample)
    {
        uint totalLength = 0;
        if (sample->GetTotalLength(&totalLength).FAILED || totalLength == 0)
        {
            return null;
        }

        long sampleTime = 0;
        long sampleDuration = 0;
        long timestamp = sample->GetSampleTime(&sampleTime).FAILED ? _lastTimestamp + _config.FrameDuration : sampleTime;
        long duration = sample->GetSampleDuration(&sampleDuration).FAILED || sampleDuration <= 0 ? _config.FrameDuration : sampleDuration;

        // Parameter sets on their own are remembered, and there is nothing to show yet.
        if (Mf.Read(sample, (data, length) => _parameterSets.Complete(new ReadOnlySpan<byte>(data, length))) is not { } unit)
        {
            return null;
        }

        _lastTimestamp = timestamp;
        return new EncodedVideoFrame
        {
            Data = unit.Data,
            Timestamp = timestamp,
            Duration = duration,
            IsKeyFrame = unit.IsKeyFrame,
            SequenceHeader = unit.IsKeyFrame ? _parameterSets.SequenceHeader : null,
        };
    }

    private void Deliver(List<EncodedVideoFrame>? frames)
    {
        if (frames is null)
        {
            return;
        }

        foreach (EncodedVideoFrame frame in frames)
        {
            Deliver(frame);
        }
    }

    private void Deliver(EncodedVideoFrame frame)
    {
        _async?.Delivered();
        _handlers.Invoke(FrameEncoded, frame);
    }

    private IMFSample* CreateTestFrame(int index)
    {
        // NV12: a different grey each frame, no colour.
        int lumaSize = _config.Width * _config.Height;
        byte[] pixels = new byte[lumaSize * 3 / 2];
        pixels.AsSpan(0, lumaSize).Fill((byte)(64 + index * 16 % 128));
        pixels.AsSpan(lumaSize).Fill(128);
        return Mf.CreateSample(pixels, index * _config.FrameDuration, _config.FrameDuration);
    }

    private void ReleaseTransform()
    {
        Com.Release(_codecApi);
        Com.Release(_outputBuffer);
        Com.Release(_transform);

        // For an activated (hardware) MFT this also lets the activation object create a fresh instance later.
        if (_activate is not null)
        {
            _activate->ShutdownObject();
            Com.Release(_activate);
        }

        _async?.Dispose();
    }

    /// <summary>
    /// Drives an asynchronous (hardware) encoder: it asks for each input frame and announces each
    /// output frame with an event, which a thread of the driver's own pumps. Frames wait for the
    /// encoder's request in a short queue; when it is full, the oldest is dropped. An encoder that
    /// takes three seconds' worth of frames without giving one back counts as stalled, and fails.
    /// Uses the encoder's lock, and its transform, failure and disposed state.
    /// </summary>
    private sealed class AsyncDriver : IDisposable
    {
        /// <summary>Frames allowed to wait for the encoder before the oldest is dropped.</summary>
        private const int MaxPendingInputs = 2;

        // An encoder that takes this many seconds' worth of frames without giving one back has stalled;
        // but never fewer than MinStallFrames, so that a low frame rate gives it time.
        private const int StallSeconds = 3;
        private const int MinStallFrames = 30;

        // How long Close waits for the encoder to drain, and then for the event thread to stop.
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

        private readonly H264Encoder _encoder;
        private readonly Queue<ComPtr<IMFSample>> _pendingInputs = new();
        private readonly ManualResetEventSlim _drainComplete = new(false);
        private readonly Thread _eventThread;
        private readonly int _stallFrameLimit;
        private int _needInputCount;
        private int _framesSinceOutput;
        private long _droppedInputs;

        /// <summary>Starts pumping the encoder's events.</summary>
        public AsyncDriver(H264Encoder encoder)
        {
            _encoder = encoder;
            _stallFrameLimit = Math.Max(encoder._config.Fps * StallSeconds, MinStallFrames);
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "h264-encoder-events" };
            _eventThread.SetApartmentState(ApartmentState.MTA);
            _eventThread.Start();
        }

        /// <summary>Input frames discarded because the encoder was not ready for them.</summary>
        public long DroppedInputs => Interlocked.Read(ref _droppedInputs);

        /// <summary>A frame came out: the encoder is not stalled.</summary>
        public void Delivered() => Interlocked.Exchange(ref _framesSinceOutput, 0);

        /// <summary>
        /// Lets the encoder finish (unless <paramref name="drain"/> is false, or it failed), and
        /// stops the event thread. False if that thread would not stop: then the transform must not
        /// be released under it (a leak that ends with the process).
        /// </summary>
        public bool Close(bool drain)
        {
            lock (_encoder._lock)
            {
                while (_pendingInputs.Count > 0)
                {
                    _pendingInputs.Dequeue().Dispose();
                }
            }

            // End of stream first, as for the synchronous encoder: Media Foundation asks for it
            // before a drain, and an encoder may hold its last frames until it has it.
            IMFTransform* transform = _encoder._transform;
            if (drain && _encoder._failure is null)
            {
                transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                if (transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0).SUCCEEDED)
                {
                    _drainComplete.Wait(DrainTimeout);
                }
            }

            _encoder._disposed = true;

            // Shutting the transform down is what makes the blocking GetEvent call return.
            IMFShutdown* shutdown = Com.QueryInterface<IMFShutdown>((IUnknown*)transform);
            if (shutdown is not null)
            {
                shutdown->Shutdown();
                Com.Release(shutdown);
            }

            return Threads.Stop(_eventThread, StopTimeout, $"leaving {_encoder.Name} behind");
        }

        /// <summary>Frees the drain signal; called once the event thread has stopped (<see cref="Close"/>).</summary>
        public void Dispose() => _drainComplete.Dispose();

        /// <summary>Queues a frame (dropping the oldest if the queue is full) and hands the encoder what it has asked for; takes ownership of the sample.</summary>
        public void Encode(IMFSample* sample)
        {
            lock (_encoder._lock)
            {
                if (Interlocked.Increment(ref _framesSinceOutput) > _stallFrameLimit)
                {
                    Com.Release(sample);
                    _encoder._failure = new TimeoutException($"it stalled: no output for {_stallFrameLimit} submitted frames");
                    throw _encoder.Failed(_encoder._failure);
                }

                while (_pendingInputs.Count >= MaxPendingInputs)
                {
                    _pendingInputs.Dequeue().Dispose();
                    Interlocked.Increment(ref _droppedInputs);
                }

                _pendingInputs.Enqueue(Com.Own(sample));
                FeedLocked();
            }
        }

        /// <summary>Hands queued frames to an asynchronous encoder, one per outstanding input request.</summary>
        private void FeedLocked()
        {
            while (_needInputCount > 0 && _pendingInputs.Count > 0 && !_encoder._disposed)
            {
                ComPtr<IMFSample> sample = _pendingInputs.Dequeue();
                _needInputCount--;
                try
                {
                    _encoder.ApplyKeyFrameRequestLocked();
                    Mf.Check(_encoder._transform->ProcessInput(0, sample.Get(), 0), "Encoder ProcessInput");
                }
                catch (Exception ex)
                {
                    _encoder._failure ??= ex;
                }
                finally
                {
                    sample.Dispose();
                }
            }
        }

        private void EventLoop()
        {
            IMFMediaEventGenerator* events = null;
            try
            {
                events = Com.QueryInterface<IMFMediaEventGenerator>((IUnknown*)_encoder._transform);
                if (events is null)
                {
                    throw new InvalidOperationException("the asynchronous encoder has no event generator");
                }

                while (true)
                {
                    IMFMediaEvent* mediaEvent = null;
                    HRESULT hr = events->GetEvent(0, &mediaEvent);
                    if (hr == MF_E_SHUTDOWN || _encoder._disposed)
                    {
                        Com.Release(mediaEvent);
                        return;
                    }

                    Mf.Check(hr, "Encoder GetEvent");

                    uint type = 0;
                    HRESULT status = default;
                    try
                    {
                        Mf.Check(mediaEvent->GetType(&type), "IMFMediaEvent.GetType");
                        mediaEvent->GetStatus(&status);
                    }
                    finally
                    {
                        Com.Release(mediaEvent);
                    }

                    switch ((int)type)
                    {
                        case METransformNeedInput:
                            lock (_encoder._lock)
                            {
                                _needInputCount++;
                                FeedLocked();
                            }

                            break;

                        case METransformHaveOutput:
                            EncodedVideoFrame? frame;
                            lock (_encoder._lock)
                            {
                                frame = _encoder.ProcessOutputLocked(out _);
                            }

                            if (frame is not null)
                            {
                                _encoder.Deliver(frame);
                            }

                            break;

                        case METransformDrainComplete:
                            _drainComplete.Set();
                            break;

                        case MEError:
                            throw new MfException("Encoder error event", status);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_encoder._disposed)
                {
                    _encoder._failure ??= ex;
                }
            }
            finally
            {
                Com.Release(events);
            }
        }
    }
}
