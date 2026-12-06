using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// Helpers over Core Audio (the audio device list, and WASAPI for loopback capture), as
/// TerraFX.Interop.Windows declares it. Media Foundation's device sources only cover recording
/// devices; Core Audio lists both kinds and records what a playback device plays.
/// </summary>
internal static unsafe class Wasapi
{
    /// <summary>HRESULT_FROM_WIN32(ERROR_NOT_FOUND): no such device, or no default device.</summary>
    public const int E_NOTFOUND = unchecked((int)0x80070490);

    /// <summary>The device states that count as there but unusable: unplugged, disabled or not present.</summary>
    public const uint DisconnectedStates = (uint)(DEVICE.DEVICE_STATE_UNPLUGGED | DEVICE.DEVICE_STATE_DISABLED | DEVICE.DEVICE_STATE_NOTPRESENT);

    // The bytes a WAVEFORMATEXTENSIBLE adds after its WAVEFORMATEX, as its cbSize gives them.
    private const int ExtensibleExtraBytes = 22;

    /// <summary>PKEY_Device_FriendlyName: "Speakers (Realtek(R) Audio)", as Windows' sound settings show it.</summary>
    private static readonly PROPERTYKEY s_friendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14,
    };

    /// <summary>The fields of a WAVEFORMATEX / WAVEFORMATEXTENSIBLE that matter for describing PCM.</summary>
    public readonly record struct WaveFormat(int Channels, int SampleRate, int BitsPerSample, int BlockAlign, bool IsFloat, int ValidBitsPerSample, uint ChannelMask);

    /// <summary>Creates the Core Audio device enumerator, for the caller to release; returns the result rather than throwing.</summary>
    public static HRESULT CreateDeviceEnumerator(out IMMDeviceEnumerator* enumerator)
    {
        IMMDeviceEnumerator* created = null;
        Guid clsid = CLSID.CLSID_MMDeviceEnumerator;
        HRESULT hr = CoCreateInstance(&clsid, null, (uint)CLSCTX_ALL, __uuidof<IMMDeviceEnumerator>(), (void**)&created);
        enumerator = created;
        return hr;
    }

    /// <summary>IMMDeviceEnumerator::GetDevice: also finds devices that are unplugged or disabled.</summary>
    public static HRESULT GetDevice(IMMDeviceEnumerator* enumerator, string id, out IMMDevice* device)
    {
        IMMDevice* found = null;
        HRESULT hr;
        fixed (char* text = id)
        {
            hr = enumerator->GetDevice(text, &found);
        }

        device = found;
        return hr;
    }

    /// <summary>The endpoint ID string, which stays the same for as long as the device is installed; null if it cannot be read.</summary>
    public static string? GetId(IMMDevice* device)
    {
        char* text = null;
        if (device->GetId(&text).FAILED || text is null)
        {
            return null;
        }

        try
        {
            return new string(text);
        }
        finally
        {
            CoTaskMemFree(text);
        }
    }

    /// <summary>Whether a device records (eCapture) or plays (eRender); null if it cannot be read.</summary>
    public static EDataFlow? GetDataFlow(IMMDevice* device)
    {
        IMMEndpoint* endpoint = Com.QueryInterface<IMMEndpoint>((IUnknown*)device);
        if (endpoint is null)
        {
            return null;
        }

        try
        {
            EDataFlow dataFlow = default;
            return endpoint->GetDataFlow(&dataFlow).SUCCEEDED ? dataFlow : null;
        }
        finally
        {
            Com.Release(endpoint);
        }
    }

    /// <summary>The device's name as Windows' sound settings show it; null if it has none.</summary>
    public static string? GetFriendlyName(IMMDevice* device)
    {
        IPropertyStore* store = null;
        if (device->OpenPropertyStore((uint)STGM.STGM_READ, &store).FAILED)
        {
            return null;
        }

        try
        {
            PROPERTYKEY key = s_friendlyName;
            PROPVARIANT value = default;
            if (store->GetValue(&key, &value).FAILED)
            {
                return null;
            }

            try
            {
                return value.vt == (ushort)VARENUM.VT_LPWSTR && value.pwszVal is not null ? new string(value.pwszVal) : null;
            }
            finally
            {
                PropVariantClear(&value);
            }
        }
        finally
        {
            Com.Release(store);
        }
    }

    /// <summary>Reads a device format, a WAVEFORMATEX or, when its tag says so, a WAVEFORMATEXTENSIBLE (whose valid bits, channel mask and sample type then count).</summary>
    public static WaveFormat ReadFormat(WAVEFORMATEX* format)
    {
        bool isFloat = format->wFormatTag == WAVE.WAVE_FORMAT_IEEE_FLOAT;
        int validBits = format->wBitsPerSample;
        uint channelMask = 0;

        if (format->wFormatTag == WAVE.WAVE_FORMAT_EXTENSIBLE && format->cbSize >= ExtensibleExtraBytes)
        {
            var extensible = (WAVEFORMATEXTENSIBLE*)format;
            validBits = extensible->Samples.wValidBitsPerSample;
            channelMask = extensible->dwChannelMask;
            isFloat = extensible->SubFormat == *(Guid*)__uuidof<KSDATAFORMAT_SUBTYPE_IEEE_FLOAT>();
        }

        return new WaveFormat(format->nChannels, (int)format->nSamplesPerSec, format->wBitsPerSample, format->nBlockAlign, isFloat, validBits, channelMask);
    }
}
