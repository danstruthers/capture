using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>
/// A screen stream's picture on the GPU (--gpu-path): one B8G8R8A8 texture the stream's size, put
/// together from its screens' images (<see cref="Copy"/>) as <see cref="ScreenCapturer"/> puts them
/// together in memory, and read back when the CPU needs the picture (<see cref="Read"/>). Every
/// step copies bytes as they are: an SDR screen's image is copied, an HDR screen's (R8G8B8A8 holding
/// BGRA bytes) is drawn through a shader that only swaps its channels back, which gives each byte
/// back exactly; so the picture is byte for byte the one the CPU would have put together.
/// <para>
/// Calls that bind shaders or wait for the GPU run inside the device's lock (<see cref="GpuDevice.Lock"/>), which the caller holds.
/// Threads: the capture thread.
/// </para>
/// </summary>
internal sealed unsafe class GpuComposer : IDisposable
{
    // A triangle that covers the viewport, and a pixel shader that takes each pixel from the image,
    // swapping red and blue back: the image is R8G8B8A8 holding BGRA bytes, the picture B8G8R8A8.
    private const string SwapShaderSource = """
        Texture2D<float4> Image : register(t0);

        cbuffer Placement : register(b0)
        {
            int2 Offset; // the image's pixel = the picture's pixel + Offset
        };

        float4 Cover(uint id : SV_VertexID) : SV_Position
        {
            float2 corner = float2((id << 1) & 2, id & 2);
            return float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
        }

        float4 Swap(float4 position : SV_Position) : SV_Target
        {
            float4 bgra = Image.Load(int3(int2(position.xy) + Offset, 0));
            return float4(bgra.b, bgra.g, bgra.r, bgra.a);
        }
        """;

    private static readonly Lazy<byte[]> s_coverBytecode = new(() => Direct3D.CompileShader(SwapShaderSource, "Cover", "vs_4_0"));
    private static readonly Lazy<byte[]> s_swapBytecode = new(() => Direct3D.CompileShader(SwapShaderSource, "Swap", "ps_4_0"));

    private readonly GpuDevice _device;
    private readonly int _width;
    private readonly int _height;
    private readonly Dictionary<nint, nint> _imageViews = []; // HDR images' shader views, by texture
    private readonly HashSet<nint> _imagesUsed = [];          // the images drawn since the last Finish
    private ID3D11Texture2D* _picture;
    private ID3D11RenderTargetView* _target;
    private ID3D11Texture2D* _staging;
    private int _stagingWidth;
    private int _stagingHeight;
    private ID3D11VertexShader* _cover;
    private ID3D11PixelShader* _swap;
    private ID3D11Buffer* _placement;

    /// <summary>A picture <paramref name="width"/> by <paramref name="height"/> on <paramref name="device"/>, black to begin with. Throws if it cannot be made.</summary>
    public GpuComposer(GpuDevice device, int width, int height)
    {
        _device = device;
        _width = width;
        _height = height;
        try
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
            };

            ID3D11Texture2D* picture = null;
            HResults.Check(device.Device->CreateTexture2D(&desc, null, &picture), "create the GPU picture");
            _picture = picture;

            ID3D11RenderTargetView* target = null;
            HResults.Check(device.Device->CreateRenderTargetView((ID3D11Resource*)_picture, null, &target), "create the GPU picture's view");
            _target = target;

            // Zeros, as the CPU's bitmap starts out: parts of the area no screen covers stay so.
            Clear();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The device the picture is on.</summary>
    public GpuDevice Device => _device;

    /// <summary>The picture's width.</summary>
    public int Width => _width;

    /// <summary>The picture's height.</summary>
    public int Height => _height;

    /// <summary>The picture: B8G8R8A8, top-down, the stream's size.</summary>
    public ID3D11Texture2D* Picture => _picture;

    /// <summary>Makes the whole picture zeros (black, and alpha 0), as the CPU's bitmap starts out.</summary>
    public void Clear()
    {
        float* zero = stackalloc float[4] { 0, 0, 0, 0 };
        _device.Context->ClearRenderTargetView(_target, zero);
    }

    /// <summary>
    /// Puts <paramref name="part"/> of <paramref name="image"/> (in the image's pixels) at
    /// (<paramref name="x"/>, <paramref name="y"/>) in the picture. The part has to lie within both.
    /// </summary>
    public void Copy(GpuImage image, DesktopRect part, int x, int y)
    {
        if (part.IsEmpty)
        {
            return;
        }

        if (!image.BgraInRgba)
        {
            var box = Box(part);
            _device.Context->CopySubresourceRegion((ID3D11Resource*)_picture, 0, (uint)x, (uint)y, 0, (ID3D11Resource*)image.Texture, 0, &box);
            return;
        }

        DrawSwapped(image.Texture, part, x, y);
        _imagesUsed.Add((nint)image.Texture);
    }

    /// <summary>
    /// Says the picture is put together: the views of HDR images not drawn since the last call are
    /// let go. A view keeps its image alive, and a screen's image is a new texture each time its
    /// duplication is set up again (after the lock screen, say).
    /// </summary>
    public void Finish()
    {
        foreach (nint texture in _imageViews.Keys.Where(texture => !_imagesUsed.Contains(texture)).ToList())
        {
            Com.Release((ID3D11ShaderResourceView*)_imageViews[texture]);
            _imageViews.Remove(texture);
        }

        _imagesUsed.Clear();
    }

    /// <summary>
    /// Reads <paramref name="rect"/> of the picture into <paramref name="destination"/> (where its
    /// top-left pixel goes) as BGRA rows <paramref name="stride"/> bytes apart. Waits for the GPU.
    /// </summary>
    public void Read(DesktopRect rect, byte* destination, int stride)
    {
        EnsureStaging(rect.Width, rect.Height);
        ID3D11DeviceContext* context = _device.Context;
        var box = Box(rect);
        context->CopySubresourceRegion((ID3D11Resource*)_staging, 0, 0, 0, 0, (ID3D11Resource*)_picture, 0, &box);

        D3D11_MAPPED_SUBRESOURCE mapped = default;
        HResults.Check(context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "read the GPU picture");
        try
        {
            int rowBytes = rect.Width * 4;
            for (int row = 0; row < rect.Height; row++)
            {
                Buffer.MemoryCopy((byte*)mapped.pData + (long)row * mapped.RowPitch, destination + (long)row * stride, rowBytes, rowBytes);
            }
        }
        finally
        {
            context->Unmap((ID3D11Resource*)_staging, 0);
        }
    }

    /// <summary>Writes BGRA rows <paramref name="stride"/> bytes apart over <paramref name="rect"/> of the picture.</summary>
    public void Write(DesktopRect rect, byte* source, int stride)
    {
        var box = Box(rect);
        _device.Context->UpdateSubresource((ID3D11Resource*)_picture, 0, &box, source, (uint)stride, 0);
    }

    /// <summary>Releases the textures, views and shaders.</summary>
    public void Dispose()
    {
        foreach (nint view in _imageViews.Values)
        {
            Com.Release((ID3D11ShaderResourceView*)view);
        }

        _imageViews.Clear();
        Com.Release(ref _placement);
        Com.Release(ref _swap);
        Com.Release(ref _cover);
        Com.Release(ref _staging);
        Com.Release(ref _target);
        Com.Release(ref _picture);
    }

    /// <summary>A rectangle as the box Direct3D copies, of the front slice.</summary>
    internal static D3D11_BOX Box(DesktopRect rect) => new()
    {
        left = (uint)rect.Left,
        top = (uint)rect.Top,
        front = 0,
        right = (uint)rect.Right,
        bottom = (uint)rect.Bottom,
        back = 1,
    };

    private void EnsureStaging(int width, int height)
    {
        if (_staging is not null && _stagingWidth >= width && _stagingHeight >= height)
        {
            return;
        }

        Com.Release(ref _staging);
        width = Math.Max(width, _stagingWidth);
        height = Math.Max(height, _stagingHeight);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Texture2D* staging = null;
        HResults.Check(_device.Device->CreateTexture2D(&desc, null, &staging), "create the GPU picture's staging texture");
        _staging = staging;
        (_stagingWidth, _stagingHeight) = (width, height);
    }

    /// <summary>Draws part of an R8G8B8A8 image holding BGRA bytes into the picture, its channels swapped back.</summary>
    private void DrawSwapped(ID3D11Texture2D* image, DesktopRect part, int x, int y)
    {
        ID3D11Device* device = _device.Device;
        ID3D11DeviceContext* context = _device.Context;
        if (_swap is null)
        {
            byte[] cover = s_coverBytecode.Value;
            byte[] swap = s_swapBytecode.Value;
            ID3D11VertexShader* vertexShader = null;
            ID3D11PixelShader* pixelShader = null;
            fixed (byte* code = cover)
            {
                HResults.Check(device->CreateVertexShader(code, (nuint)cover.Length, null, &vertexShader), "create the picture's vertex shader");
            }

            _cover = vertexShader;
            fixed (byte* code = swap)
            {
                HResults.Check(device->CreatePixelShader(code, (nuint)swap.Length, null, &pixelShader), "create the picture's pixel shader");
            }

            _swap = pixelShader;
            var settings = new D3D11_BUFFER_DESC { ByteWidth = 16, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER };
            ID3D11Buffer* placement = null;
            HResults.Check(device->CreateBuffer(&settings, null, &placement), "create the picture's shader settings");
            _placement = placement;
        }

        if (!_imageViews.TryGetValue((nint)image, out nint viewPointer))
        {
            ID3D11ShaderResourceView* created = null;
            HResults.Check(device->CreateShaderResourceView((ID3D11Resource*)image, null, &created), "create an HDR screen image's view");
            viewPointer = (nint)created;
            _imageViews[(nint)image] = viewPointer;
        }

        int* offset = stackalloc int[4] { part.Left - x, part.Top - y, 0, 0 };
        context->UpdateSubresource((ID3D11Resource*)_placement, 0, null, offset, 0, 0);

        var viewport = new D3D11_VIEWPORT { TopLeftX = x, TopLeftY = y, Width = part.Width, Height = part.Height, MinDepth = 0, MaxDepth = 1 };
        ID3D11RenderTargetView* target = _target;
        ID3D11ShaderResourceView* view = (ID3D11ShaderResourceView*)viewPointer;
        ID3D11Buffer* placementBuffer = _placement;
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(_cover, null, 0);
        context->PSSetShader(_swap, null, 0);
        context->PSSetShaderResources(0, 1, &view);
        context->PSSetConstantBuffers(0, 1, &placementBuffer);
        context->RSSetState(null);
        context->RSSetViewports(1, &viewport);
        context->OMSetBlendState(null, null, 0xFFFFFFFF);
        context->OMSetRenderTargets(1, &target, null);
        context->Draw(3, 0);

        // Unbound, the textures can be copied to and from freely.
        view = null;
        target = null;
        context->PSSetShaderResources(0, 1, &view);
        context->OMSetRenderTargets(0, &target, null);
    }
}
