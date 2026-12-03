using TerraFX.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// COM lifetime helpers for the interface pointers TerraFX.Interop.Windows declares (Media
/// Foundation, Direct3D, DXGI, Core Audio).
/// <para>
/// COM objects are raw interface pointers, each released explicitly by whoever owns it: frame
/// buffers and GPU textures are memory the GC cannot see, so nothing waits for a finalizer. Where
/// a pointer has to be kept in a generic collection, a <see cref="ComPtr{T}"/> holds it; it is
/// released the same way, explicitly, by disposing it.
/// </para>
/// </summary>
internal static unsafe class Com
{
    /// <summary>Releases a COM object now. Null is allowed.</summary>
    public static void Release<T>(T* com)
        where T : unmanaged, IUnknown.Interface
    {
        if (com is not null)
        {
            ((IUnknown*)com)->Release();
        }
    }

    /// <summary>Releases a COM object now and clears the pointer, so that it cannot be released twice.</summary>
    public static void Release<T>(ref T* com)
        where T : unmanaged, IUnknown.Interface
    {
        T* pointer = com;
        com = null;
        Release(pointer);
    }

    /// <summary>The object's <typeparamref name="T"/> interface, as a new reference; null when it has none.</summary>
    public static T* QueryInterface<T>(IUnknown* com)
        where T : unmanaged, INativeGuid
    {
        void* result = null;
        return com is not null && com->QueryInterface(__uuidof<T>(), &result).SUCCEEDED ? (T*)result : null;
    }

    /// <summary>Holds an interface pointer the caller already owns, without taking another reference.</summary>
    public static ComPtr<T> Own<T>(T* com)
        where T : unmanaged, IUnknown.Interface
    {
        ComPtr<T> owner = default;
        owner.Attach(com);
        return owner;
    }

    /// <summary>
    /// A fixed-size character array from a Windows structure (a device name, say), up to its
    /// terminating zero.
    /// </summary>
    public static string Text(ReadOnlySpan<char> characters)
    {
        int end = characters.IndexOf('\0');
        return new string(end < 0 ? characters : characters[..end]);
    }
}
