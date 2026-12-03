using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

internal sealed class MfException : Exception
{
    public MfException(string operation, HRESULT code)
        : base($"{operation} failed: {Mf.Describe(code)}")
    {
        Code = code;
        HResult = code;
    }

    public HRESULT Code { get; }
}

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
    private const uint Align64 = 0x3f;

    /// <summary>The audio resampler MFT (wmcodecdsp.h), which TerraFX does not declare.</summary>
    public static readonly Guid ResamplerClsid = new("f447b69e-1884-4a7e-8055-346f74d6edb3");

    private static readonly Lazy<HMODULE> s_errorMessages = new(LoadErrorMessages);

    public static void Startup() => Check(MFStartup(MF_VERSION, MFSTARTUP_FULL), "MFStartup");

    public static void Shutdown() => MFShutdown();

    public static bool Failed(HRESULT hr) => hr.FAILED;

    public static void Check(HRESULT hr, string operation)
    {
        if (hr.FAILED)
        {
            throw new MfException(operation, hr);
        }
    }

    /// <summary>Windows' description of an error, from Media Foundation's messages or the system's, with its number.</summary>
    public static string Describe(HRESULT hr)
    {
        const int capacity = 512;
        char* text = stackalloc char[capacity];
        HMODULE module = s_errorMessages.Value;
        uint flags = (uint)(FORMAT.FORMAT_MESSAGE_FROM_SYSTEM | FORMAT.FORMAT_MESSAGE_IGNORE_INSERTS | (module != HMODULE.NULL ? FORMAT.FORMAT_MESSAGE_FROM_HMODULE : 0));
        uint length = FormatMessageW(flags, (void*)module, (uint)hr.Value, 0, text, capacity, null);
        string message = new string(text, 0, (int)length).Trim().TrimEnd('.');
        return message.Length == 0 ? $"0x{hr.Value:X8}" : $"{message} (0x{hr.Value:X8})";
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

    public static IMFAttributes* CreateAttributes(int initialSize = 4)
    {
        IMFAttributes* attributes = null;
        Check(MFCreateAttributes(&attributes, (uint)initialSize), "MFCreateAttributes");
        return attributes;
    }

    public static HRESULT SetUInt32<T>(T* attributes, Guid key, uint value)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->SetUINT32(&key, value);

    public static HRESULT GetUInt32<T>(T* attributes, Guid key, out uint value)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint result = 0;
        HRESULT hr = ((IMFAttributes*)attributes)->GetUINT32(&key, &result);
        value = result;
        return hr;
    }

    public static HRESULT SetGuid<T>(T* attributes, Guid key, Guid value)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->SetGUID(&key, &value);

    public static HRESULT GetGuid<T>(T* attributes, Guid key, out Guid value)
        where T : unmanaged, IMFAttributes.Interface
    {
        Guid result = default;
        HRESULT hr = ((IMFAttributes*)attributes)->GetGUID(&key, &result);
        value = result;
        return hr;
    }

    public static HRESULT SetString<T>(T* attributes, Guid key, string value)
        where T : unmanaged, IMFAttributes.Interface
    {
        fixed (char* text = value)
        {
            return ((IMFAttributes*)attributes)->SetString(&key, text);
        }
    }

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

    public static HRESULT SetBlob<T>(T* attributes, Guid key, ReadOnlySpan<byte> value)
        where T : unmanaged, IMFAttributes.Interface
    {
        fixed (byte* data = value)
        {
            return ((IMFAttributes*)attributes)->SetBlob(&key, data, (uint)value.Length);
        }
    }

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

    public static HRESULT DeleteItem<T>(T* attributes, Guid key)
        where T : unmanaged, IMFAttributes.Interface =>
        ((IMFAttributes*)attributes)->DeleteItem(&key);

    public static HRESULT SetSize<T>(T* attributes, Guid key, int width, int height)
        where T : unmanaged, IMFAttributes.Interface =>
        MFSetAttributeSize((IMFAttributes*)attributes, &key, (uint)width, (uint)height);

    public static HRESULT GetSize<T>(T* attributes, Guid key, out int width, out int height)
        where T : unmanaged, IMFAttributes.Interface
    {
        uint w = 0, h = 0;
        HRESULT hr = MFGetAttributeSize((IMFAttributes*)attributes, &key, &w, &h);
        width = (int)w;
        height = (int)h;
        return hr;
    }

    public static HRESULT SetRatio<T>(T* attributes, Guid key, int numerator, int denominator)
        where T : unmanaged, IMFAttributes.Interface =>
        MFSetAttributeRatio((IMFAttributes*)attributes, &key, (uint)numerator, (uint)denominator);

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

    public static IMFMediaType* CreateMediaType()
    {
        IMFMediaType* type = null;
        Check(MFCreateMediaType(&type), "MFCreateMediaType");
        return type;
    }

    public static IMFMediaType* CreateVideoType(Guid subtype, int width, int height, int fps)
    {
        IMFMediaType* type = CreateMediaType();
        try
        {
            Check(SetGuid(type, MF_MT_MAJOR_TYPE, MFMediaType_Video), "Set MF_MT_MAJOR_TYPE");
            Check(SetGuid(type, MF_MT_SUBTYPE, subtype), "Set MF_MT_SUBTYPE");
            Check(SetSize(type, MF_MT_FRAME_SIZE, width, height), "Set MF_MT_FRAME_SIZE");
            Check(SetRatio(type, MF_MT_FRAME_RATE, fps, 1), "Set MF_MT_FRAME_RATE");
            Check(SetRatio(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1), "Set MF_MT_PIXEL_ASPECT_RATIO");
            Check(SetUInt32(type, MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive), "Set MF_MT_INTERLACE_MODE");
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

    /// <summary>Uncompressed 16-bit integer PCM.</summary>
    public static IMFMediaType* CreatePcmType(int sampleRate, int channels)
    {
        uint blockAlign = (uint)channels * 2;
        IMFMediaType* type = CreateMediaType();
        try
        {
            Check(SetGuid(type, MF_MT_MAJOR_TYPE, MFMediaType_Audio), "Set MF_MT_MAJOR_TYPE");
            Check(SetGuid(type, MF_MT_SUBTYPE, MFAudioFormat.MFAudioFormat_PCM), "Set MF_MT_SUBTYPE");
            Check(SetUInt32(type, MF_MT_AUDIO_NUM_CHANNELS, (uint)channels), "Set MF_MT_AUDIO_NUM_CHANNELS");
            Check(SetUInt32(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate), "Set MF_MT_AUDIO_SAMPLES_PER_SECOND");
            Check(SetUInt32(type, MF_MT_AUDIO_BITS_PER_SAMPLE, 16), "Set MF_MT_AUDIO_BITS_PER_SAMPLE");
            Check(SetUInt32(type, MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign), "Set MF_MT_AUDIO_BLOCK_ALIGNMENT");
            Check(SetUInt32(type, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)sampleRate * blockAlign), "Set MF_MT_AUDIO_AVG_BYTES_PER_SECOND");
            Check(SetUInt32(type, MF_MT_ALL_SAMPLES_INDEPENDENT, 1), "Set MF_MT_ALL_SAMPLES_INDEPENDENT");
            return type;
        }
        catch
        {
            Com.Release(type);
            throw;
        }
    }

    // ---- Buffers and samples -------------------------------------------------------------------

    public static IMFMediaBuffer* CreateBuffer(int size)
    {
        IMFMediaBuffer* buffer = null;
        Check(MFCreateAlignedMemoryBuffer((uint)size, Align64, &buffer), "MFCreateAlignedMemoryBuffer");
        return buffer;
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

    /// <summary>Creates a sample holding a copy of <paramref name="data"/>.</summary>
    public static IMFSample* CreateSample(ReadOnlySpan<byte> data, long time, long duration)
    {
        IMFMediaBuffer* buffer = CreateBuffer(data.Length);
        try
        {
            byte* pointer = null;
            Check(buffer->Lock(&pointer, null, null), "IMFMediaBuffer.Lock");
            data.CopyTo(new Span<byte>(pointer, data.Length));
            buffer->Unlock();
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

    /// <summary>Media Foundation's error messages live in mferror.dll, not in the system's table.</summary>
    private static HMODULE LoadErrorMessages()
    {
        fixed (char* name = "mferror.dll")
        {
            return LoadLibraryExW(name, HANDLE.NULL, (uint)(LOAD.LOAD_LIBRARY_AS_DATAFILE | LOAD.LOAD_LIBRARY_SEARCH_SYSTEM32));
        }
    }
}
