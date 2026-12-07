using System.Runtime.CompilerServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>A Media Foundation call that failed: "Set MF_MT_SUBTYPE failed: ..."; its <see cref="Exception.HResult"/> is the call's.</summary>
internal sealed class MfException : Exception
{
    /// <param name="operation">What was being done, as the message starts: "Set MF_MT_SUBTYPE".</param>
    /// <param name="code">The failed call's result.</param>
    public MfException(string operation, HRESULT code)
        : base($"{operation} failed: {HResults.Describe(code)}.")
    {
        HResult = code;
    }
}

/// <summary>Reads a sample's bytes where they are (<see cref="Mf.Read"/>): valid only during the call.</summary>
internal unsafe delegate T SampleReader<T>(byte* data, int length);

/// <summary>
/// Small helpers over Media Foundation, as TerraFX.Interop.Windows declares it: error checks,
/// attributes, media types and samples. Releasing objects is <see cref="Com"/>'s.
/// <para>
/// The attribute helpers take keys by value: TerraFX's GUIDs are properties, and a copy on the
/// stack is a place whose address can be passed safely.
/// </para>
/// </summary>
internal static unsafe class Mf
{
    // MFCreateAlignedMemoryBuffer's alignment: one less than the 64 bytes wanted.
    private const uint Align64 = 0x3f;

    /// <summary>Starts Media Foundation for the process; throws <see cref="MfException"/> if it cannot. Called once, before Media Foundation is used.</summary>
    public static void Startup() => Check(MFStartup(MF_VERSION, MFSTARTUP_FULL), "MFStartup");

    /// <summary>Shuts Media Foundation down again, once nothing of it is in use: the balance of <see cref="Startup"/>.</summary>
    public static void Shutdown() => MFShutdown();

    /// <summary>Throws an <see cref="MfException"/> for <paramref name="operation"/> if <paramref name="hr"/> failed.</summary>
    public static void Check(HRESULT hr, string operation)
    {
        if (hr.FAILED)
        {
            throw new MfException(operation, hr);
        }
    }

    /// <summary>Creates one of Windows' own transforms (an encoder, the video processor, the resampler).</summary>
    public static IMFTransform* CreateTransform(Guid clsid, string name)
    {
        IMFTransform* transform = null;
        Check(CoCreateInstance(&clsid, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IMFTransform>(), (void**)&transform), $"Create the {name}");
        return transform;
    }

    /// <summary>
    /// Takes over an array of activation objects that Media Foundation allocated (MFTEnumEx,
    /// MFEnumDeviceSources): the objects for the caller to release, and the array freed.
    /// </summary>
    public static List<ComPtr<IMFActivate>> TakeActivates(IMFActivate** activates, uint count)
    {
        var result = new List<ComPtr<IMFActivate>>((int)count);
        if (activates is not null)
        {
            for (uint i = 0; i < count; i++)
            {
                result.Add(Com.Own(activates[i]));
            }

            CoTaskMemFree(activates);
        }

        return result;
    }

    // ---- Attributes ----------------------------------------------------------------------------

    /// <summary>An empty attribute store, with room for <paramref name="initialSize"/> (it grows as needed), for the caller to release.</summary>
    public static IMFAttributes* CreateAttributes(int initialSize = 4)
    {
        IMFAttributes* attributes = null;
        Check(MFCreateAttributes(&attributes, (uint)initialSize), "MFCreateAttributes");
        return attributes;
    }

    /// <summary>Sets a UINT32 attribute; throws <see cref="MfException"/> ("Set MF_MT_...", named after the key as written) if it cannot.</summary>
    public static void Set<T>(T* attributes, Guid key, uint value, [CallerArgumentExpression(nameof(key))] string name = "")
        where T : unmanaged, IMFAttributes.Interface => Check(SetUInt32(attributes, key, value), $"Set {name}");

    /// <summary>Sets a GUID attribute; throws <see cref="MfException"/> if it cannot.</summary>
    public static void Set<T>(T* attributes, Guid key, Guid value, [CallerArgumentExpression(nameof(key))] string name = "")
        where T : unmanaged, IMFAttributes.Interface => Check(SetGuid(attributes, key, value), $"Set {name}");

    /// <summary>Sets a string attribute; throws <see cref="MfException"/> if it cannot.</summary>
    public static void Set<T>(T* attributes, Guid key, string value, [CallerArgumentExpression(nameof(key))] string name = "")
        where T : unmanaged, IMFAttributes.Interface => Check(SetString(attributes, key, value), $"Set {name}");

    /// <summary>Sets a blob attribute; throws <see cref="MfException"/> if it cannot.</summary>
    public static void Set<T>(T* attributes, Guid key, ReadOnlySpan<byte> value, [CallerArgumentExpression(nameof(key))] string name = "")
        where T : unmanaged, IMFAttributes.Interface => Check(SetBlob(attributes, key, value), $"Set {name}");

    // The attribute calls below return Media Foundation's result rather than throw, for callers
    // to whom a missing attribute is an answer (Check them otherwise).

    /// <summary>Sets a UINT32 attribute.</summary>
    public static HRESULT SetUInt32<T>(T* attributes, Guid key, uint value)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->SetUINT32(&key, value);

    /// <summary>Reads a UINT32 attribute; <paramref name="value"/> is 0 if it fails (MF_E_ATTRIBUTENOTFOUND when it is not set).</summary>
    public static HRESULT GetUInt32<T>(T* attributes, Guid key, out uint value)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint result = 0;
        HRESULT hr = ((IMFAttributes*)attributes)->GetUINT32(&key, &result);
        value = result;
        return hr;
    }

    /// <summary>Sets a GUID attribute.</summary>
    public static HRESULT SetGuid<T>(T* attributes, Guid key, Guid value)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->SetGUID(&key, &value);

    /// <summary>Reads a GUID attribute; <paramref name="value"/> is empty if it fails.</summary>
    public static HRESULT GetGuid<T>(T* attributes, Guid key, out Guid value)
        where T : unmanaged, IMFAttributes.Interface
    {
        Guid result = default;
        HRESULT hr = ((IMFAttributes*)attributes)->GetGUID(&key, &result);
        value = result;
        return hr;
    }

    /// <summary>Sets a string attribute; the store keeps its own copy.</summary>
    public static HRESULT SetString<T>(T* attributes, Guid key, string value)
        where T : unmanaged, IMFAttributes.Interface
    {
        fixed (char* text = value)
        {
            return ((IMFAttributes*)attributes)->SetString(&key, text);
        }
    }

    /// <summary>Reads a string attribute; null if it is not set or cannot be read.</summary>
    public static string? GetString<T>(T* attributes, Guid key)
        where T : unmanaged, IMFAttributes.Interface
    {
        char* text = null;
        uint length = 0;
        if (((IMFAttributes*)attributes)->GetAllocatedString(&key, &text, &length).FAILED)
        {
            return null;
        }

        try
        {
            return new string(text, 0, (int)length);
        }
        finally
        {
            CoTaskMemFree(text);
        }
    }

    /// <summary>Sets a blob (byte array) attribute; the store keeps its own copy.</summary>
    public static HRESULT SetBlob<T>(T* attributes, Guid key, ReadOnlySpan<byte> value)
        where T : unmanaged, IMFAttributes.Interface
    {
        fixed (byte* data = value)
        {
            return ((IMFAttributes*)attributes)->SetBlob(&key, data, (uint)value.Length);
        }
    }

    /// <summary>Reads a blob attribute as a copy; null if it is not set, is empty or cannot be read.</summary>
    public static byte[]? GetBlob<T>(T* attributes, Guid key)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint size = 0;
        if (((IMFAttributes*)attributes)->GetBlobSize(&key, &size).FAILED || size == 0)
        {
            return null;
        }

        byte[] blob = new byte[size];
        fixed (byte* data = blob)
        {
            return ((IMFAttributes*)attributes)->GetBlob(&key, data, size, null).FAILED ? null : blob;
        }
    }

    /// <summary>Removes an attribute; succeeds if it was not set.</summary>
    public static HRESULT DeleteItem<T>(T* attributes, Guid key)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->DeleteItem(&key);

    /// <summary>Sets a size attribute such as MF_MT_FRAME_SIZE, in pixels (two UINT32s packed in one UINT64).</summary>
    public static HRESULT SetSize<T>(T* attributes, Guid key, int width, int height)
        where T : unmanaged, IMFAttributes.Interface =>
        MFSetAttributeSize((IMFAttributes*)attributes, &key, (uint)width, (uint)height);

    /// <summary>Reads a size attribute such as MF_MT_FRAME_SIZE, in pixels; both are 0 if it fails.</summary>
    public static HRESULT GetSize<T>(T* attributes, Guid key, out int width, out int height)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint w = 0, h = 0;
        HRESULT hr = MFGetAttributeSize((IMFAttributes*)attributes, &key, &w, &h);
        width = (int)w;
        height = (int)h;
        return hr;
    }

    /// <summary>Sets a ratio attribute such as MF_MT_FRAME_RATE (frames per second as numerator / denominator).</summary>
    public static HRESULT SetRatio<T>(T* attributes, Guid key, int numerator, int denominator)
        where T : unmanaged, IMFAttributes.Interface =>
        MFSetAttributeRatio((IMFAttributes*)attributes, &key, (uint)numerator, (uint)denominator);

    /// <summary>Reads a ratio attribute such as MF_MT_FRAME_RATE; both are 0 if it fails.</summary>
    public static HRESULT GetRatio<T>(T* attributes, Guid key, out int numerator, out int denominator)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint n = 0, d = 0;
        HRESULT hr = MFGetAttributeRatio((IMFAttributes*)attributes, &key, &n, &d);
        numerator = (int)n;
        denominator = (int)d;
        return hr;
    }

    // ---- Media types ---------------------------------------------------------------------------

    /// <summary>An empty media type, for the caller to fill in and release; throws <see cref="MfException"/> if it cannot be made.</summary>
    public static IMFMediaType* CreateMediaType()
    {
        IMFMediaType* type = null;
        Check(MFCreateMediaType(&type), "MFCreateMediaType");
        return type;
    }

    /// <summary>
    /// A progressive video type of <paramref name="subtype"/> (NV12, H.264, ...), <paramref name="width"/>
    /// by <paramref name="height"/> pixels with square pixels, at <paramref name="fps"/> frames a
    /// second; for the caller to release. It has no colour information (<see cref="SetYuvColorInfo"/>).
    /// </summary>
    public static IMFMediaType* CreateVideoType(Guid subtype, int width, int height, int fps)
    {
        IMFMediaType* type = CreateMediaType();
        try
        {
            Set(type, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            Set(type, MF_MT_SUBTYPE, subtype);
            Check(SetSize(type, MF_MT_FRAME_SIZE, width, height), "Set MF_MT_FRAME_SIZE");
            Check(SetRatio(type, MF_MT_FRAME_RATE, fps, 1), "Set MF_MT_FRAME_RATE");
            Check(SetRatio(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1), "Set MF_MT_PIXEL_ASPECT_RATIO");
            Set(type, MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
            return type;
        }
        catch
        {
            Com.Release(type);
            throw;
        }
    }

    /// <summary>
    /// Tags a YUV type as limited-range BT.709 (HD) or BT.601 (SD), which is what decoders assume
    /// for those sizes when the bitstream does not say otherwise.
    /// </summary>
    public static void SetYuvColorInfo(IMFMediaType* type, bool bt709)
    {
        SetUInt32(type, MF_MT_YUV_MATRIX, (uint)(bt709 ? MFVideoTransferMatrix.MFVideoTransferMatrix_BT709 : MFVideoTransferMatrix.MFVideoTransferMatrix_BT601));
        SetUInt32(type, MF_MT_VIDEO_PRIMARIES, (uint)(bt709 ? MFVideoPrimaries.MFVideoPrimaries_BT709 : MFVideoPrimaries.MFVideoPrimaries_SMPTE170M));
        SetUInt32(type, MF_MT_TRANSFER_FUNCTION, (uint)MFVideoTransferFunction.MFVideoTransFunc_709);
        SetUInt32(type, MF_MT_VIDEO_NOMINAL_RANGE, (uint)MFNominalRange.MFNominalRange_16_235);
    }

    /// <summary>Takes away what <see cref="SetYuvColorInfo"/> set.</summary>
    public static void ClearYuvColorInfo(IMFMediaType* type)
    {
        DeleteItem(type, MF_MT_YUV_MATRIX);
        DeleteItem(type, MF_MT_VIDEO_PRIMARIES);
        DeleteItem(type, MF_MT_TRANSFER_FUNCTION);
        DeleteItem(type, MF_MT_VIDEO_NOMINAL_RANGE);
    }

    /// <summary>Uncompressed 16-bit integer PCM.</summary>
    public static IMFMediaType* CreatePcmType(int sampleRate, int channels)
    {
        uint blockAlign = (uint)channels * 2;
        IMFMediaType* type = CreateMediaType();
        try
        {
            Set(type, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            Set(type, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_PCM);
            Set(type, MF_MT_AUDIO_NUM_CHANNELS, (uint)channels);
            Set(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate);
            Set(type, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            Set(type, MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign);
            Set(type, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)sampleRate * blockAlign);
            Set(type, MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
            return type;
        }
        catch
        {
            Com.Release(type);
            throw;
        }
    }

    // ---- Buffers and samples -------------------------------------------------------------------

    /// <summary>An empty memory buffer of <paramref name="size"/> bytes, aligned to 64 bytes, for the caller to release.</summary>
    public static IMFMediaBuffer* CreateBuffer(int size)
    {
        IMFMediaBuffer* buffer = null;
        Check(MFCreateAlignedMemoryBuffer((uint)size, Align64, &buffer), "MFCreateAlignedMemoryBuffer");
        return buffer;
    }

    /// <summary>An empty sample with a buffer of its own of <paramref name="size"/> bytes, for a transform to write its output into.</summary>
    public static IMFSample* CreateOutputSample(int size)
    {
        IMFMediaBuffer* buffer = CreateBuffer(size);
        try
        {
            return CreateSample(buffer);
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <summary>
    /// Reads a sample's data where it is: hands <paramref name="read"/> its bytes as one block
    /// (copied together first if the sample holds several buffers), valid only during the call.
    /// </summary>
    public static T Read<T>(IMFSample* sample, SampleReader<T> read)
    {
        IMFMediaBuffer* buffer = null;
        Check(sample->ConvertToContiguousBuffer(&buffer), "IMFSample.ConvertToContiguousBuffer");
        try
        {
            byte* data = null;
            uint length = 0;
            Check(buffer->Lock(&data, null, &length), "IMFMediaBuffer.Lock");
            try
            {
                return read(data, (int)length);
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

    /// <summary>A sample holding <paramref name="buffer"/>, which it takes a reference of its own to.</summary>
    public static IMFSample* CreateSample(IMFMediaBuffer* buffer)
    {
        IMFSample* sample = null;
        Check(MFCreateSample(&sample), "MFCreateSample");
        HRESULT hr = sample->AddBuffer(buffer);
        if (hr.FAILED)
        {
            Com.Release(sample);
            Check(hr, "IMFSample.AddBuffer");
        }

        return sample;
    }

    /// <summary>
    /// A new sample around the (first) buffer of <paramref name="earlier"/>, with a time of its own:
    /// for samples that only read the buffer, so that it is not copied. The caller keeps its
    /// reference to <paramref name="earlier"/> and owns the new sample.
    /// </summary>
    public static IMFSample* ShareBuffer(IMFSample* earlier, long time, long duration)
    {
        IMFMediaBuffer* buffer = null;
        Check(earlier->GetBufferByIndex(0, &buffer), "IMFSample.GetBufferByIndex");
        try
        {
            IMFSample* sample = CreateSample(buffer);
            sample->SetSampleTime(time);
            sample->SetSampleDuration(duration);
            return sample;
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <summary>
    /// Creates a sample holding a copy of <paramref name="data"/>; <paramref name="retouch"/>, if
    /// given, is then handed the copy (its first byte) to change it in place.
    /// </summary>
    public static IMFSample* CreateSample(ReadOnlySpan<byte> data, long time, long duration, Action<IntPtr>? retouch = null)
    {
        IMFMediaBuffer* buffer = CreateBuffer(data.Length);
        try
        {
            byte* pointer = null;
            Check(buffer->Lock(&pointer, null, null), "IMFMediaBuffer.Lock");
            try
            {
                data.CopyTo(new Span<byte>(pointer, data.Length));
                retouch?.Invoke((IntPtr)pointer);
            }
            finally
            {
                buffer->Unlock();
            }

            Check(buffer->SetCurrentLength((uint)data.Length), "IMFMediaBuffer.SetCurrentLength");

            IMFSample* sample = CreateSample(buffer);
            sample->SetSampleTime(time);
            sample->SetSampleDuration(duration);
            return sample;
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <summary>
    /// A sample holding a Direct3D 11 texture (a DXGI surface buffer), for the caller to release: it
    /// holds a reference to the texture for as long as it, or anything that took its buffer, lasts.
    /// Whoever cannot read a surface locks the buffer as any other, and Media Foundation copies the
    /// texture back for them.
    /// </summary>
    public static IMFSample* CreateSurfaceSample(TerraFX.Interop.DirectX.ID3D11Texture2D* texture, long time, long duration)
    {
        IMFMediaBuffer* buffer = null;
        Check(MFCreateDXGISurfaceBuffer(__uuidof<TerraFX.Interop.DirectX.ID3D11Texture2D>(), (IUnknown*)texture, 0, false, &buffer), "MFCreateDXGISurfaceBuffer");
        try
        {
            // Its length is the picture's, laid out without padding, as a buffer in memory would be.
            IMF2DBuffer* twoD = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);
            uint length = 0;
            try
            {
                Check(twoD is null ? E.E_NOINTERFACE : twoD->GetContiguousLength(&length), "IMF2DBuffer.GetContiguousLength");
            }
            finally
            {
                Com.Release(twoD);
            }

            Check(buffer->SetCurrentLength(length), "IMFMediaBuffer.SetCurrentLength");
            IMFSample* sample = CreateSample(buffer);
            sample->SetSampleTime(time);
            sample->SetSampleDuration(duration);
            return sample;
        }
        finally
        {
            Com.Release(buffer);
        }
    }

    /// <summary>
    /// A new sample around the texture of a surface sample (<see cref="CreateSurfaceSample"/>), with
    /// a time of its own and a buffer of its own: for a reader on another thread. Media Foundation
    /// refuses to lock one surface buffer from two threads at once, so readers that may lock it at
    /// the same time (two encoders) each need their own. The caller owns the new sample.
    /// </summary>
    public static IMFSample* ShareSurface(IMFSample* earlier, long time, long duration)
    {
        IMFMediaBuffer* buffer = null;
        IMFDXGIBuffer* surface = null;
        TerraFX.Interop.DirectX.ID3D11Texture2D* texture = null;
        try
        {
            Check(earlier->GetBufferByIndex(0, &buffer), "IMFSample.GetBufferByIndex");
            surface = Com.QueryInterface<IMFDXGIBuffer>((IUnknown*)buffer);
            Check(surface is null ? E.E_NOINTERFACE : surface->GetResource(__uuidof<TerraFX.Interop.DirectX.ID3D11Texture2D>(), (void**)&texture), "IMFDXGIBuffer.GetResource");
            return CreateSurfaceSample(texture, time, duration);
        }
        finally
        {
            Com.Release(texture);
            Com.Release(surface);
            Com.Release(buffer);
        }
    }

    /// <summary>Whether a sample's (first) buffer is a Direct3D surface rather than memory.</summary>
    public static bool IsSurface(IMFSample* sample)
    {
        IMFMediaBuffer* buffer = null;
        if (sample->GetBufferByIndex(0, &buffer).FAILED)
        {
            return false;
        }

        IMFDXGIBuffer* surface = Com.QueryInterface<IMFDXGIBuffer>((IUnknown*)buffer);
        Com.Release(buffer);
        Com.Release(surface);
        return surface is not null;
    }

    /// <summary>
    /// Copies <paramref name="length"/> bytes laid out without padding (as a buffer in memory holds a
    /// picture) into a sample's buffer, which may be a surface; Media Foundation lays them out as the
    /// buffer needs, and copies them to a surface's texture.
    /// </summary>
    public static void CopyInto(IMFSample* sample, byte* data, int length)
    {
        IMFMediaBuffer* buffer = null;
        Check(sample->GetBufferByIndex(0, &buffer), "IMFSample.GetBufferByIndex");
        IMF2DBuffer* twoD = Com.QueryInterface<IMF2DBuffer>((IUnknown*)buffer);
        try
        {
            Check(twoD is null ? E.E_NOINTERFACE : twoD->ContiguousCopyFrom(data, (uint)length), "IMF2DBuffer.ContiguousCopyFrom");
        }
        finally
        {
            Com.Release(twoD);
            Com.Release(buffer);
        }
    }

    /// <summary>A copy of a sample's data in memory, with its time and duration, for the caller to release: a surface is read back.</summary>
    public static IMFSample* CopyToMemory(IMFSample* sample)
    {
        long time = 0;
        long duration = 0;
        sample->GetSampleTime(&time);
        sample->GetSampleDuration(&duration);
        IMFMediaBuffer* buffer = null;
        Check(sample->ConvertToContiguousBuffer(&buffer), "IMFSample.ConvertToContiguousBuffer");
        try
        {
            byte* data = null;
            uint length = 0;
            Check(buffer->Lock(&data, null, &length), "IMFMediaBuffer.Lock");
            try
            {
                return CreateSample(new ReadOnlySpan<byte>(data, (int)length), time, duration);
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

    /// <summary>Tells a transform whose types are set that samples are about to come; <paramref name="name"/> names it in errors.</summary>
    public static void StartStreaming(IMFTransform* transform, string name)
    {
        Check(transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), $"{name} begin streaming");
        Check(transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), $"{name} start of stream");
    }

    /// <summary>
    /// Asks a one-stream transform for one output sample. With <paramref name="into"/>, the
    /// transform fills that sample, which stays the caller's. Without, the transform provides the
    /// sample, returned in <paramref name="provided"/> for the caller to release. Returns the result
    /// as it is: MF_E_TRANSFORM_NEED_MORE_INPUT and MF_E_TRANSFORM_STREAM_CHANGE are not errors for a caller.
    /// </summary>
    public static HRESULT ProcessOutput(IMFTransform* transform, IMFSample* into, out IMFSample* provided)
    {
        MFT_OUTPUT_DATA_BUFFER buffer = default;
        buffer.pSample = into;
        uint status = 0;
        HRESULT hr = transform->ProcessOutput(0, 1, &buffer, &status);
        Com.Release(buffer.pEvents);
        provided = into is null ? buffer.pSample : null;
        return hr;
    }
}
