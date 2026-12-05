using System.Diagnostics;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>Which H.264 encoder a stream uses (--encoder).</summary>
internal enum EncoderPreference
{
    /// <summary>Hardware when a working hardware encoder exists, otherwise software.</summary>
    Auto,

    /// <summary>Only a hardware encoder: without a working one, the stream fails rather than use the software encoder.</summary>
    Hardware,

    /// <summary>The Microsoft software encoder.</summary>
    Software,
}

/// <summary>An H.264 profile; each value is its profile_idc, as MF_MT_MPEG2_PROFILE and the SPS carry it.</summary>
internal enum H264Profile
{
    Baseline = 66,
    Main = 77,
    High = 100,
}

/// <summary>How an H.264 encoder is set up; a change of any of it takes a new encoder.</summary>
/// <param name="BitrateBps">The average bit rate, in bits per second.</param>
/// <param name="GopFrames">Frames from one key frame to the next.</param>
internal sealed record H264EncoderConfig(int Width, int Height, int Fps, int BitrateBps, int GopFrames, H264Profile Profile)
{
    /// <summary>
    /// Whether the video is BT.709 (HD) rather than BT.601 (SD), by its height, as decoders assume
    /// when the stream does not say. <see cref="VideoConverter.ToNv12"/> converts to match.
    /// </summary>
    public bool Bt709 => Height >= 720;

    /// <summary>One frame's length, in ticks (100 ns).</summary>
    public long FrameDuration => MediaClock.TicksPerSecond / Fps;

    /// <summary>The H.264 media type of this video: size, frame rate, bit rate and profile, without its colour description.</summary>
    public unsafe IMFMediaType* CreateMediaType()
    {
        IMFMediaType* type = Mf.CreateVideoType(MFVideoFormat.MFVideoFormat_H264, Width, Height, Fps);
        try
        {
            Mf.Check(Mf.SetUInt32(type, MF_MT_AVG_BITRATE, (uint)BitrateBps), "Set MF_MT_AVG_BITRATE");
            Mf.Check(Mf.SetUInt32(type, MF_MT_MPEG2_PROFILE, (uint)Profile), "Set MF_MT_MPEG2_PROFILE");
            return type;
        }
        catch
        {
            Com.Release(type);
            throw;
        }
    }
}

/// <summary>One encoded H.264 access unit in Annex B format.</summary>
internal sealed class EncodedVideoFrame
{
    /// <summary>The access unit, Annex B. A key frame carries its SPS and PPS ahead of the picture once the encoder has given them (see <see cref="SequenceHeader"/>).</summary>
    public required byte[] Data { get; init; }

    public required long Timestamp { get; init; }

    public required long Duration { get; init; }

    public required bool IsKeyFrame { get; init; }

    /// <summary>On key frames: start code + SPS + start code + PPS. Null on other frames, and on a key frame that came before the encoder gave its parameter sets.</summary>
    public byte[]? SequenceHeader { get; init; }
}

/// <summary>
/// An H.264 encoder MFT configured for live, low-latency encoding of NV12 frames.
/// <para>
/// Hardware encoders are asynchronous MFTs: they ask for input and announce output through events,
/// which a dedicated thread pumps here. The Microsoft software encoder is synchronous and is driven
/// directly from the calling thread. Both deliver frames through <see cref="FrameEncoded"/>.
/// </para>
/// </summary>
internal sealed unsafe class H264Encoder : IDisposable
{
    /// <summary>Frames allowed to wait for an asynchronous encoder before the oldest is dropped.</summary>
    private const int MaxPendingInputs = 2;

    private static readonly TimeSpan SelfTestTimeout = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();
    private readonly H264EncoderConfig _config;
    private readonly IMFTransform* _transform;
    private readonly IMFActivate* _activate;
    private readonly bool _ownsActivate;
    private readonly ICodecAPI* _codecApi;
    private readonly bool _isAsync;
    private readonly bool _transformAllocatesOutput;
    private readonly IMFMediaBuffer* _outputBuffer;
    private readonly Queue<ComPtr<IMFSample>> _pendingInputs = new();
    private readonly ManualResetEventSlim _drainComplete = new(false);
    private readonly Thread? _eventThread;
    private readonly int _stallFrameLimit;

    private int _needInputCount;
    private int _framesSinceOutput;
    private readonly HandlerGuard _handlers = new("The encoded frame handler");
    private long _framesSubmitted;
    private long _droppedInputs;
    private long _lastTimestamp = -1;
    private readonly ParameterSets _parameterSets = new();
    private bool _forceKeyFrameUnsupported;
    private volatile bool _keyFrameRequested;
    private volatile Exception? _failure;
    private volatile bool _disposed;

    /// <param name="transform">The encoder MFT. The encoder takes it over, and releases it, even when construction fails.</param>
    /// <param name="activate">For a hardware encoder, the activation object it was created from; shut down when the encoder is.</param>
    /// <param name="ownsActivate">Whether the activation object is also released with the encoder.</param>
    internal H264Encoder(IMFTransform* transform, IMFActivate* activate, string name, bool isHardware, H264EncoderConfig config, bool ownsActivate = false)
    {
        _transform = transform;
        _activate = activate;
        _ownsActivate = ownsActivate;
        _config = config;
        _stallFrameLimit = Math.Max(config.Fps * 3, 30);
        Name = name;
        IsHardware = isHardware;

        try
        {
            _isAsync = UnlockIfAsync();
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
                _outputBuffer = Mf.CreateBuffer(Math.Max((int)info.cbSize, config.Width * config.Height));
            }

            ReadSequenceHeaderFromOutputType();

            Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "Encoder begin streaming");
            Mf.Check(_transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "Encoder start of stream");

            if (_isAsync)
            {
                _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "h264-encoder-events" };
                _eventThread.SetApartmentState(ApartmentState.MTA);
                _eventThread.Start();
            }
        }
        catch
        {
            // An encoder that could not be built never took ownership of the activation object:
            // the caller still has it, and shuts it down or tries another encoder.
            _disposed = true;
            ReleaseTransform(releaseActivate: false);
            throw;
        }
    }

    /// <summary>
    /// Raised for every encoded frame, in order: for a hardware (asynchronous) encoder on its event
    /// thread; for the software encoder on the thread that calls <see cref="Encode"/>, or the one
    /// that closes it while it drains.
    /// </summary>
    public event Action<EncodedVideoFrame>? FrameEncoded;

    public string Name { get; }

    public bool IsHardware { get; }

    public bool IsAsync => _isAsync;

    /// <summary>Input frames discarded because an asynchronous encoder was not ready for them.</summary>
    public long DroppedInputs => Interlocked.Read(ref _droppedInputs);

    /// <summary>Asks for the next encoded frame to be a key frame (IDR).</summary>
    public void RequestKeyFrame() => _keyFrameRequested = true;

    /// <summary>
    /// Submits one NV12 frame and takes ownership of the sample. Throws if the encoder has failed,
    /// so that the caller can replace it.
    /// </summary>
    public void Encode(IMFSample* sample)
    {
        if (_failure is { } failure)
        {
            Com.Release(sample);
            throw new InvalidOperationException($"{Name} failed: {failure.Message}", failure);
        }

        Interlocked.Increment(ref _framesSubmitted);
        if (_isAsync)
        {
            EncodeAsync(sample);
        }
        else
        {
            EncodeSync(sample);
        }
    }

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

        bool leaveTransform = false;
        try
        {
            if (_isAsync)
            {
                lock (_lock)
                {
                    while (_pendingInputs.Count > 0)
                    {
                        _pendingInputs.Dequeue().Dispose();
                    }
                }

                // End of stream first, as for the synchronous encoder: Media Foundation asks for it
                // before a drain, and an encoder may hold its last frames until it has it.
                if (drain && _failure is null)
                {
                    _transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                    if (_transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0).SUCCEEDED)
                    {
                        _drainComplete.Wait(TimeSpan.FromSeconds(1));
                    }
                }

                _disposed = true;

                // Shutting the transform down is what makes the blocking GetEvent call return.
                IMFShutdown* shutdown = Com.QueryInterface<IMFShutdown>((IUnknown*)_transform);
                if (shutdown is not null)
                {
                    shutdown->Shutdown();
                    Com.Release(shutdown);
                }

                // Releasing the transform under a thread that is still calling it could crash the
                // process; leaving it is a leak that ends with the process.
                if (_eventThread is { } thread && !Threads.Stop(thread, TimeSpan.FromSeconds(2), $"leaving {Name} behind"))
                {
                    leaveTransform = true;
                }
            }
            else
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
        }
        finally
        {
            _disposed = true;
            if (!leaveTransform)
            {
                ReleaseTransform(releaseActivate: _ownsActivate);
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
                if (keyFrameSeen.Wait(50))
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
                Mf.Check(Mf.SetUInt32(attributes, MF_TRANSFORM_ASYNC_UNLOCK, 1), "Unlock asynchronous encoder");
            }

            Mf.SetUInt32(attributes, MF_LOW_LATENCY, 1);
            return isAsync;
        }
        finally
        {
            Com.Release(attributes);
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
                throw;
            }
            finally
            {
                Com.Release(sample);
            }
        }

        Deliver(frames);
    }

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

    private void EncodeAsync(IMFSample* sample)
    {
        lock (_lock)
        {
            if (Interlocked.Increment(ref _framesSinceOutput) > _stallFrameLimit)
            {
                Com.Release(sample);
                _failure = new TimeoutException($"no output for {_stallFrameLimit} submitted frames");
                throw new InvalidOperationException($"{Name} stalled: {_failure.Message}", _failure);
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
        while (_needInputCount > 0 && _pendingInputs.Count > 0 && !_disposed)
        {
            ComPtr<IMFSample> sample = _pendingInputs.Dequeue();
            _needInputCount--;
            try
            {
                ApplyKeyFrameRequestLocked();
                Mf.Check(_transform->ProcessInput(0, sample.Get(), 0), "Encoder ProcessInput");
            }
            catch (Exception ex)
            {
                _failure ??= ex;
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
            events = Com.QueryInterface<IMFMediaEventGenerator>((IUnknown*)_transform);
            if (events is null)
            {
                throw new InvalidOperationException("the asynchronous encoder has no event generator");
            }

            while (true)
            {
                IMFMediaEvent* mediaEvent = null;
                HRESULT hr = events->GetEvent(0, &mediaEvent);
                if (hr == MF_E_SHUTDOWN || _disposed)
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
                        lock (_lock)
                        {
                            _needInputCount++;
                            FeedLocked();
                        }

                        break;

                    case METransformHaveOutput:
                        EncodedVideoFrame? frame;
                        lock (_lock)
                        {
                            frame = ProcessOutputLocked(out _);
                        }

                        if (frame is not null)
                        {
                            Deliver(frame);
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
            if (!_disposed)
            {
                _failure ??= ex;
            }
        }
        finally
        {
            Com.Release(events);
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

        IMFMediaBuffer* buffer = null;
        Mf.Check(sample->ConvertToContiguousBuffer(&buffer), "IMFSample.ConvertToContiguousBuffer");
        try
        {
            byte* pointer = null;
            uint length = 0;
            Mf.Check(buffer->Lock(&pointer, null, &length), "IMFMediaBuffer.Lock");
            try
            {
                // Parameter sets on their own are remembered, and there is nothing to show yet.
                if (_parameterSets.Complete(new ReadOnlySpan<byte>(pointer, (int)length)) is not { } unit)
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
            finally
            {
                buffer->Unlock();
            }
        }
        finally
        {
            Com.Release(buffer);
        }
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
        Interlocked.Exchange(ref _framesSinceOutput, 0);
        _handlers.Invoke(FrameEncoded, frame);
    }

    private IMFSample* CreateTestFrame(int index)
    {
        int lumaSize = _config.Width * _config.Height;
        int size = lumaSize * 3 / 2;

        IMFMediaBuffer* buffer = Mf.CreateBuffer(size);
        try
        {
            byte* pointer = null;
            Mf.Check(buffer->Lock(&pointer, null, null), "IMFMediaBuffer.Lock");
            var pixels = new Span<byte>(pointer, size);
            pixels[..lumaSize].Fill((byte)(64 + index * 16 % 128)); // a different grey each frame
            pixels[lumaSize..].Fill(128);
            buffer->Unlock();
            Mf.Check(buffer->SetCurrentLength((uint)size), "IMFMediaBuffer.SetCurrentLength");

            IMFSample* sample = Mf.CreateSample(buffer);
            sample->SetSampleTime(index * _config.FrameDuration);
            sample->SetSampleDuration(_config.FrameDuration);
            return sample;
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <param name="releaseActivate">Whether to release the activation object too: when this encoder owns it and was built.</param>
    private void ReleaseTransform(bool releaseActivate)
    {
        Com.Release(_codecApi);
        Com.Release(_outputBuffer);
        Com.Release(_transform);

        // For an activated (hardware) MFT this also lets the activation object create a fresh instance later.
        if (_activate is not null)
        {
            _activate->ShutdownObject();
            if (releaseActivate)
            {
                Com.Release(_activate);
            }
        }

        _drainComplete.Dispose();
    }
}
