using TerraFX.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// ICodecAPI (strmif.h): how an encoder MFT's rate control, GOP and low-latency mode are set (the
/// attribute MF_LOW_LATENCY asks for low latency as well), and a key frame forced. The property
/// GUIDs are TerraFX's types from codecapi.h.
/// </summary>
internal static unsafe class CodecApi
{
    /// <summary>The GUID of a codecapi.h property, such as <see cref="CODECAPI_AVEncMPVGOPSize"/>.</summary>
    public static Guid Property<T>()
        where T : unmanaged, INativeGuid => *(Guid*)__uuidof<T>();

    public static VARIANT UInt32(uint value)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_UI4;
        variant.ulVal = value;
        return variant;
    }

    public static VARIANT Bool(bool value)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_BOOL;
        variant.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        return variant;
    }

    public static HRESULT SetValue(ICodecAPI* codecApi, Guid api, VARIANT value) => codecApi->SetValue(&api, &value);
}
