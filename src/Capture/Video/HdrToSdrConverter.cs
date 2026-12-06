using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>
/// Turns the picture of a screen in HDR mode back into the 8-bit SDR picture apps drew, on the GPU.
/// <para>
/// In HDR mode Windows composes the desktop in scRGB: linear light, BT.709 primaries, 1.0 = 80
/// nits, in 16-bit floats. SDR content is placed in it by decoding its sRGB values and scaling
/// them so that white is as bright as the "SDR content brightness" setting. This shader undoes
/// exactly that (divide by the white level, encode as sRGB), so SDR content comes out with the
/// values it was drawn with. HDR content brighter than SDR white is clipped to white.
/// </para>
/// <para>
/// The 8-bit BGRA that desktop duplication would otherwise give for an HDR screen does no such
/// scaling, which makes everything look too bright and pale.
/// </para>
/// </summary>
internal sealed unsafe class HdrToSdrConverter : IDisposable
{
    private const int ThreadGroupSize = 16;

    /// <summary>
    /// The size of the shader's settings buffer, in bytes: its one float (Scale), padded to the 16
    /// bytes Direct3D makes every constant buffer a multiple of. <see cref="Convert"/> fills it with four floats.
    /// </summary>
    private const uint SettingsBytes = 16;

    // Writes BGRA into an RGBA texture: storing to a B8G8R8A8 view is optional for GPUs, R8G8B8A8
    // is not, and swapping the channels here gives the bytes the BGRA order the rest expects.
    private static readonly string ShaderSource = $$"""
        Texture2D<float4> Desktop : register(t0);
        RWTexture2D<unorm float4> Picture : register(u0);

        cbuffer Settings : register(b0)
        {
            float Scale; // 80 nits / SDR white level in nits
        };

        [numthreads({{ThreadGroupSize}}, {{ThreadGroupSize}}, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Picture.GetDimensions(width, height);
            if (id.x >= width || id.y >= height)
            {
                return;
            }

            float3 light = saturate(Desktop[id.xy].rgb * Scale);
            float3 encoded = light <= 0.0031308 ? light * 12.92 : 1.055 * pow(light, 1.0 / 2.4) - 0.055;
            Picture[id.xy] = float4(encoded.b, encoded.g, encoded.r, 1);
        }
        """;

    private static readonly Lazy<byte[]> s_bytecode = new(() => Direct3D.CompileShader(ShaderSource, "main", "cs_5_0"));

    private readonly ID3D11DeviceContext* _context;
    private readonly int _width;
    private readonly int _height;
    private ID3D11Texture2D* _desktop;
    private ID3D11ShaderResourceView* _desktopView;
    private ID3D11Texture2D* _picture;
    private ID3D11UnorderedAccessView* _pictureView;
    private ID3D11Buffer* _settings;
    private ID3D11ComputeShader* _shader;
    private double _whiteLevel;

    /// <summary>Sets up the conversion of <paramref name="width"/> x <paramref name="height"/> pictures on a device of feature level 11.0 or later.</summary>
    public HdrToSdrConverter(ID3D11Device* device, ID3D11DeviceContext* context, int width, int height)
    {
        _context = context;
        _width = width;
        _height = height;

        try
        {
            byte[] bytecode = s_bytecode.Value;
            ID3D11ComputeShader* shader = null;
            fixed (byte* code = bytecode)
            {
                HResults.Check(device->CreateComputeShader(code, (nuint)bytecode.Length, null, &shader), "create the conversion shader");
            }

            _shader = shader;

            var desktop = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            ID3D11Texture2D* desktopTexture = null;
            HResults.Check(device->CreateTexture2D(&desktop, null, &desktopTexture), "create the HDR texture");
            _desktop = desktopTexture;

            ID3D11ShaderResourceView* desktopView = null;
            HResults.Check(device->CreateShaderResourceView((ID3D11Resource*)_desktop, null, &desktopView), "create the HDR texture view");
            _desktopView = desktopView;

            D3D11_TEXTURE2D_DESC picture = desktop;
            picture.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            picture.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS;
            ID3D11Texture2D* pictureTexture = null;
            HResults.Check(device->CreateTexture2D(&picture, null, &pictureTexture), "create the SDR texture");
            _picture = pictureTexture;

            ID3D11UnorderedAccessView* pictureView = null;
            HResults.Check(device->CreateUnorderedAccessView((ID3D11Resource*)_picture, null, &pictureView), "create the SDR texture view");
            _pictureView = pictureView;

            var settings = new D3D11_BUFFER_DESC
            {
                ByteWidth = SettingsBytes,
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            };
            ID3D11Buffer* buffer = null;
            HResults.Check(device->CreateBuffer(&settings, null, &buffer), "create the shader settings");
            _settings = buffer;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The converted picture: an R8G8B8A8 texture whose bytes are in BGRA order. Copy it to a
    /// staging texture of the same format to read it.
    /// </summary>
    public ID3D11Texture2D* Picture => _picture;

    /// <summary>Copies a desktop image (R16G16B16A16 float, the converter's size) in, to be converted by <see cref="Convert"/>.</summary>
    public void Load(ID3D11Texture2D* desktopTexture) => _context->CopyResource((ID3D11Resource*)_desktop, (ID3D11Resource*)desktopTexture);

    /// <summary>Converts the last loaded image into <see cref="Picture"/>, with SDR white at <paramref name="whiteLevel"/> nits.</summary>
    public void Convert(double whiteLevel)
    {
        if (whiteLevel != _whiteLevel)
        {
            float* settings = stackalloc float[4] { (float)(DisplayConfig.ScRgbWhiteNits / whiteLevel), 0, 0, 0 };
            _context->UpdateSubresource((ID3D11Resource*)_settings, 0, null, settings, 0, 0);
            _whiteLevel = whiteLevel;
        }

        ID3D11Buffer* constants = _settings;
        ID3D11ShaderResourceView* input = _desktopView;
        ID3D11UnorderedAccessView* output = _pictureView;
        _context->CSSetShader(_shader, null, 0);
        _context->CSSetConstantBuffers(0, 1, &constants);
        _context->CSSetShaderResources(0, 1, &input);
        _context->CSSetUnorderedAccessViews(0, 1, &output, null);
        _context->Dispatch((uint)((_width + ThreadGroupSize - 1) / ThreadGroupSize), (uint)((_height + ThreadGroupSize - 1) / ThreadGroupSize), 1);

        // Unbound, the textures can be copied to and from freely.
        input = null;
        output = null;
        _context->CSSetUnorderedAccessViews(0, 1, &output, null);
        _context->CSSetShaderResources(0, 1, &input);
    }

    /// <summary>Releases the textures, views, shader and settings buffer; the device context is the caller's.</summary>
    public void Dispose()
    {
        Com.Release(ref _settings);
        Com.Release(ref _pictureView);
        Com.Release(ref _picture);
        Com.Release(ref _desktopView);
        Com.Release(ref _desktop);
        Com.Release(ref _shader);
    }
}
