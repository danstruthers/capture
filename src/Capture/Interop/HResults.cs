using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// What a failed Windows call means, for people. Every message about an HRESULT goes through
/// <see cref="Describe"/>: <see cref="MfException"/>, <see cref="Check"/>, the few places that say
/// it in words of their own first (desktop duplication's access denied), and the rest.
/// </summary>
internal static unsafe class HResults
{
    private static readonly Lazy<HMODULE> s_mediaFoundationMessages = new(LoadMediaFoundationMessages);

    /// <summary>
    /// The error in words, then its number: plain words for those a device or the desktop commonly
    /// gives, otherwise Windows' own (Media Foundation's messages, then the system's); just the
    /// number when Windows has none. No full stop, so that it can go inside a sentence.
    /// </summary>
    public static string Describe(HRESULT hr)
    {
        string? words = hr.Value switch
        {
            Wasapi.E_NOTFOUND => "the device is not there",
            AUDCLNT.AUDCLNT_E_DEVICE_INVALIDATED => "the device was unplugged or turned off",
            DXGI_ERROR_UNSUPPORTED => "not supported for this display or session",
            DXGI_ERROR_NOT_CURRENTLY_AVAILABLE => "too many applications are already duplicating the desktop",
            _ => WindowsMessage(hr),
        };

        return words is null ? $"0x{hr.Value:X8}" : $"{words} (0x{hr.Value:X8})";
    }

    /// <summary>Throws an <see cref="InvalidOperationException"/> if the call failed: "Could not <paramref name="action"/>: why."</summary>
    /// <param name="action">What the call was for, as a verb phrase: "open the playback device".</param>
    public static void Check(HRESULT hr, string action)
    {
        if (hr.FAILED)
        {
            throw new InvalidOperationException($"Could not {action}: {Describe(hr)}.");
        }
    }

    private static string? WindowsMessage(HRESULT hr)
    {
        const int capacity = 512;
        char* text = stackalloc char[capacity];
        HMODULE module = s_mediaFoundationMessages.Value;
        uint flags = (uint)(FORMAT.FORMAT_MESSAGE_FROM_SYSTEM | FORMAT.FORMAT_MESSAGE_IGNORE_INSERTS | (module != HMODULE.NULL ? FORMAT.FORMAT_MESSAGE_FROM_HMODULE : 0));
        uint length = FormatMessageW(flags, (void*)module, (uint)hr.Value, 0, text, capacity, null);
        string message = new string(text, 0, (int)length).Trim().TrimEnd('.');
        return message.Length == 0 ? null : message;
    }

    private static HMODULE LoadMediaFoundationMessages()
    {
        fixed (char* name = "mferror.dll")
        {
            return LoadLibraryExW(name, HANDLE.NULL, (uint)(LOAD.LOAD_LIBRARY_AS_DATAFILE | LOAD.LOAD_LIBRARY_SEARCH_SYSTEM32));
        }
    }
}
