using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.DirectX;

namespace Capture.Interop;

/// <summary>
/// Helpers over Direct3D 11 and DXGI, as TerraFX.Interop.Windows declares them: making a device,
/// and compiling a shader. Everything else is called on the interfaces directly.
/// </summary>
internal static unsafe class Direct3D
{
    /// <summary>
    /// Creates a device on <paramref name="adapter"/>, or on the default graphics adapter when it is
    /// null. With <paramref name="video"/> it also serves Media Foundation's video transforms (a
    /// hardware encoder, the video processor), which some drivers want it made for.
    /// </summary>
    public static HRESULT CreateDevice(IDXGIAdapter* adapter, out ID3D11Device* device, out ID3D11DeviceContext* context, out D3D_FEATURE_LEVEL featureLevel, bool video = false) =>
        Create(adapter, adapter is null ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_UNKNOWN, out device, out context, out featureLevel, video);

    /// <summary>A device on WARP, Windows' software rasterizer: feature level 11, on any machine, with or without a graphics adapter.</summary>
    public static HRESULT CreateWarpDevice(out ID3D11Device* device, out ID3D11DeviceContext* context, out D3D_FEATURE_LEVEL featureLevel) =>
        Create(null, D3D_DRIVER_TYPE_WARP, out device, out context, out featureLevel, video: false);

    /// <summary>Compiles HLSL source with the system's d3dcompiler_47.dll; throws with the compiler's messages on failure.</summary>
    public static byte[] CompileShader(string source, string entryPoint, string target)
    {
        byte[] text = Encoding.ASCII.GetBytes(source);
        byte[] entry = Encoding.ASCII.GetBytes(entryPoint + "\0");
        byte[] profile = Encoding.ASCII.GetBytes(target + "\0");
        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        try
        {
            HRESULT hr;
            fixed (byte* sourceText = text)
            fixed (byte* entryText = entry)
            fixed (byte* profileText = profile)
            {
                hr = D3DCompile(sourceText, (nuint)text.Length, null, null, null, (sbyte*)entryText, (sbyte*)profileText, D3DCOMPILE.D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &errors);
            }

            if (hr.FAILED)
            {
                string messages = errors is null ? string.Empty : Encoding.ASCII.GetString(Contents(errors)).Trim('\0', ' ', '\r', '\n');
                throw new InvalidOperationException($"Shader compilation failed ({HResults.Describe(hr)}): {messages}");
            }

            return Contents(code).ToArray();
        }
        finally
        {
            Com.Release(code);
            Com.Release(errors);
        }

        static ReadOnlySpan<byte> Contents(ID3DBlob* blob) => new(blob->GetBufferPointer(), (int)blob->GetBufferSize());
    }

    private static HRESULT Create(IDXGIAdapter* adapter, D3D_DRIVER_TYPE driverType, out ID3D11Device* device, out ID3D11DeviceContext* context, out D3D_FEATURE_LEVEL featureLevel, bool video)
    {
        ID3D11Device* createdDevice = null;
        ID3D11DeviceContext* createdContext = null;
        D3D_FEATURE_LEVEL level = 0;
        D3D11_CREATE_DEVICE_FLAG flags = D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT | (video ? D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT : 0);
        HRESULT hr = D3D11CreateDevice(
            adapter,
            driverType,
            HMODULE.NULL,
            (uint)flags,
            null,
            0,
            D3D11.D3D11_SDK_VERSION,
            &createdDevice,
            &level,
            &createdContext);
        device = createdDevice;
        context = createdContext;
        featureLevel = level;
        return hr;
    }

    /// <summary>
    /// Creates a staging texture: one the CPU can read a picture back from, of this size and format,
    /// with one mip level and no multisampling.
    /// </summary>
    public static HRESULT CreateStaging(ID3D11Device* device, int width, int height, DXGI_FORMAT format, out ID3D11Texture2D* texture)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Texture2D* created = null;
        HRESULT hr = device->CreateTexture2D(&desc, null, &created);
        texture = created;
        return hr;
    }
}
