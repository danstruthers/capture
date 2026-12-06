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

    /// <summary>A VT_UI4 value, as most codecapi.h properties take (a GOP size, a bit rate in bit/s, a rate control mode).</summary>
    public static VARIANT UInt32(uint value)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_UI4;
        variant.ulVal = value;
        return variant;
    }

    /// <summary>A VT_BOOL value (VARIANT_TRUE or VARIANT_FALSE), as the on/off properties take.</summary>
    public static VARIANT Bool(bool value)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_BOOL;
        variant.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        return variant;
    }

    /// <summary>
    /// Sets property <paramref name="api"/> (a GUID from <see cref="Property{T}"/>) to <paramref name="value"/>.
    /// Returns the encoder's answer rather than throwing: an encoder may not support a property.
    /// </summary>
    public static HRESULT SetValue(ICodecAPI* codecApi, Guid api, VARIANT value) => codecApi->SetValue(&api, &value);
}
