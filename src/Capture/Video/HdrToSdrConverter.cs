using Capture.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace Capture.Video;

/// <summary>What becomes of light brighter than SDR white on a screen in HDR mode (--hdr-highlights).</summary>
internal enum HdrHighlights
{
    /// <summary>
    /// Toned down to fit below white, so that highlights keep their detail. While there are any on
    /// the screen, the brightest SDR content is dimmed a little to make room for them; while there
    /// are none, SDR content keeps exactly the values it was drawn with.
    /// </summary>
    Compress,

    /// <summary>Clipped to plain white; SDR content always keeps exactly the values it was drawn with.</summary>
    Clip,
}

/// <summary>
/// Turns the picture of a screen in HDR mode back into the 8-bit SDR picture apps drew, on the GPU.
/// <para>
/// In HDR mode Windows composes the desktop in scRGB: linear light, BT.709 primaries, 1.0 = 80
/// nits, in 16-bit floats. SDR content is placed in it by decoding its sRGB values and scaling
/// them so that white is as bright as the "SDR content brightness" setting. This shader undoes
/// exactly that (divide by the white level, encode as sRGB), so SDR content comes out with the
/// values it was drawn with.
/// </para>
/// <para>
/// HDR content (video, games, photos) can be brighter than SDR white. With
/// <see cref="HdrHighlights.Clip"/> all of that is plain white. With
/// <see cref="HdrHighlights.Compress"/> it is tone mapped: a first pass finds the brightest light
/// in the picture, a second follows it with a peak that rises within a tenth of a second and falls
/// over a second or so (so that whites do not flicker as HDR content comes and goes), and the
/// conversion bends the light above a knee so that the peak just reaches white. Light below the
/// knee is left alone, and each pixel keeps the ratios of its red, green and blue, so hues do not
/// shift. The knee is lower the brighter the peak: SDR white itself is dimmed while highlights are
/// on the screen. Once the picture has nothing brighter than SDR white and the peak has come down
/// to it, nothing is bent, and the picture is nearly what clipping gives: a pixel just above white
/// is scaled down as a whole, keeping its hue, where clipping would cut each channel. All of it stays on
/// the GPU: nothing waits for the peak to be read back (<see cref="Settling"/> only looks).
/// </para>
/// <para>
/// The 8-bit BGRA that desktop duplication would otherwise give for an HDR screen does no such
/// scaling, which makes everything look too bright and pale.
/// </para>
/// </summary>
internal sealed unsafe class HdrToSdrConverter : IDisposable
{
    private const int ThreadGroupSize = 16;

    /// <summary>Each thread of the pass that finds the peak looks at this many pixels squared, so that fewer groups add theirs to the picture's.</summary>
    private const int MeasureSpan = 4;

    /// <summary>The width and height of the pixels each group of that pass looks at.</summary>
    private const int MeasureGroupSize = ThreadGroupSize * MeasureSpan;

    /// <summary>
    /// The size of the shaders' settings buffer, in bytes: Scale and Seconds, padded to the 16
    /// bytes Direct3D makes every constant buffer a multiple of. <see cref="Convert"/> fills it with four floats.
    /// </summary>
    private const uint SettingsBytes = 16;

    /// <summary>The size of the tone mapping's state on the GPU, in bytes: eight 32-bit values (see the shaders' StateLayout).</summary>
    private const uint StateBytes = 32;

    /// <summary>Where the state says whether the peak is still moving (<see cref="Settling"/>).</summary>
    private const int SettlingOffset = 12;

    // Writes BGRA into an RGBA texture: storing to a B8G8R8A8 view is optional for GPUs, R8G8B8A8
    // is not, and swapping the channels here gives the bytes the BGRA order the rest expects.
    private static readonly string ClipShaderSource = $$"""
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

    // Three passes over one state buffer: Measure finds the picture's peak, Smooth (one thread)
    // follows it and works out the curve, Compress converts. The compiler reads the source as
    // ASCII, so the comments in it are plain ASCII too.
    private static readonly string CompressShaderSource = $$"""
        Texture2D<float4> Desktop : register(t0);
        RWTexture2D<unorm float4> Picture : register(u0);
        RWByteAddressBuffer State : register(u1);

        cbuffer Settings : register(b0)
        {
            float Scale;   // 80 nits / SDR white level in nits
            float Seconds; // since the picture converted before, for the smoothing of the peak
        };

        // StateLayout: the state's bytes.
        #define PEAK 0      // the picture's brightest light, as the bits of a float (InterlockedMax); Smooth clears it
        #define LEVEL 4     // log2 of the smoothed peak, in SDR whites
        #define STARTED 8   // 1 once LEVEL holds a peak; the first picture takes its own
        #define SETTLING 12 // 1 while LEVEL has not reached the picture's own peak
        #define CURVE 16    // knee, peak, 1 - knee, 1 / E^2 (E: the peak's excess over the knee, in units of 1 - knee)

        #define RISE_SECONDS 0.04 // the time constant of a rising peak: 92 % of the way in 0.1 s
        #define FALL_SECONDS 0.4  // of a falling one: 92 % of the way in 1 s
        #define SNAP 0.01         // a level this close to the picture's own (0.7 %) takes it, so that it settles
        #define SDR_MARGIN 0.004  // a peak this little above SDR white is SDR white (16-bit floats, rounding)
        #define MAX_LIGHT 10000.0 // keeps infinities out of the sums

        // The light at a pixel, in SDR whites. NaN and the negative values of colours outside sRGB
        // count as no light, as saturate makes them.
        float3 Light(uint2 pixel)
        {
            return clamp(Desktop[pixel].rgb * Scale, 0, MAX_LIGHT);
        }

        groupshared float GroupLight[{{ThreadGroupSize * ThreadGroupSize}}];

        // Each thread looks at {{MeasureSpan}} x {{MeasureSpan}} pixels, {{ThreadGroupSize}} apart (neighbouring threads
        // read neighbouring pixels), the group finds the brightest of its threads', and adds it to
        // the picture's with one InterlockedMax: positive floats compare as their bits do.
        [numthreads({{ThreadGroupSize}}, {{ThreadGroupSize}}, 1)]
        void Measure(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID, uint index : SV_GroupIndex)
        {
            uint width, height;
            Desktop.GetDimensions(width, height);
            uint2 first = group.xy * {{MeasureGroupSize}} + thread.xy;
            float brightest = 0;

            [unroll]
            for (uint y = 0; y < {{MeasureSpan}}; y++)
            {
                [unroll]
                for (uint x = 0; x < {{MeasureSpan}}; x++)
                {
                    uint2 pixel = first + uint2(x, y) * {{ThreadGroupSize}};
                    if (pixel.x < width && pixel.y < height)
                    {
                        float3 light = Light(pixel);
                        brightest = max(brightest, max(light.r, max(light.g, light.b)));
                    }
                }
            }

            GroupLight[index] = brightest;
            GroupMemoryBarrierWithGroupSync();

            [unroll]
            for (uint stride = {{ThreadGroupSize * ThreadGroupSize / 2}}; stride > 0; stride /= 2)
            {
                if (index < stride)
                {
                    GroupLight[index] = max(GroupLight[index], GroupLight[index + stride]);
                }

                GroupMemoryBarrierWithGroupSync();
            }

            if (index == 0)
            {
                State.InterlockedMax(PEAK, asuint(GroupLight[0]));
            }
        }

        // Follows the picture's peak in log2 (as the eye does), never below SDR white, and works out the curve for it.
        [numthreads(1, 1, 1)]
        void Smooth()
        {
            // Read and cleared for the next picture in one step: the compiler moves a plain load of
            // it after a store of zero to it. (The other loads here are safe: what is stored needs them.)
            uint peakBits;
            State.InterlockedExchange(PEAK, 0, peakBits);
            float target = log2(max(asfloat(peakBits), 1));

            float level = target;
            if (State.Load(STARTED) != 0)
            {
                level = asfloat(State.Load(LEVEL));
                float timeConstant = target > level ? RISE_SECONDS : FALL_SECONDS;
                level = target + (level - target) * exp(-Seconds / timeConstant);
                if (abs(level - target) < SNAP)
                {
                    level = target;
                }
            }

            State.Store3(LEVEL, uint3(asuint(level), 1, level != target ? 1 : 0));
            // No brighter than SDR white: min(L, 1), as clipping. Otherwise a knee that is lower
            // the brighter the peak, and the excess above it, in units of (1 - knee).
            float peak = exp2(level);
            float4 curve = float4(1, 1, 0, 0);
            if (peak > 1 + SDR_MARGIN)
            {
                float knee = clamp(1 - 0.25 * level, 0.5, 1);
                float excess = (peak - knee) / (1 - knee);
                curve = float4(knee, peak, 1 - knee, 1 / (excess * excess));
            }

            State.Store4(CURVE, asuint(curve));
        }

        // Identity below the knee; above it extended Reinhard on the excess e, which leaves the
        // knee with slope 1 and reaches 1 at the peak; light above the peak (it lags) is 1. The
        // pixel is scaled as a whole, keeping its hue.
        [numthreads({{ThreadGroupSize}}, {{ThreadGroupSize}}, 1)]
        void Compress(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Picture.GetDimensions(width, height);
            if (id.x >= width || id.y >= height)
            {
                return;
            }

            float4 curve = asfloat(State.Load4(CURVE));
            float knee = curve.x;
            float peak = curve.y;
            float span = curve.z;
            float inverseExcessSquared = curve.w;

            float3 light = Light(id.xy);
            float brightest = max(light.r, max(light.g, light.b));
            if (brightest > knee)
            {
                float mapped = 1;
                if (brightest < peak)
                {
                    float e = (brightest - knee) / span;
                    mapped = knee + span * e * (1 + e * inverseExcessSquared) / (1 + e);
                }

                light *= mapped / brightest;
            }

            light = saturate(light);
            float3 encoded = light <= 0.0031308 ? light * 12.92 : 1.055 * pow(light, 1.0 / 2.4) - 0.055;
            Picture[id.xy] = float4(encoded.b, encoded.g, encoded.r, 1);
        }
        """;

    private static readonly Lazy<byte[]> s_clipBytecode = new(() => Direct3D.CompileShader(ClipShaderSource, "main", "cs_5_0"));
    private static readonly Lazy<byte[]> s_measureBytecode = new(() => Direct3D.CompileShader(CompressShaderSource, "Measure", "cs_5_0"));
    private static readonly Lazy<byte[]> s_smoothBytecode = new(() => Direct3D.CompileShader(CompressShaderSource, "Smooth", "cs_5_0"));
    private static readonly Lazy<byte[]> s_compressBytecode = new(() => Direct3D.CompileShader(CompressShaderSource, "Compress", "cs_5_0"));

    private readonly ID3D11DeviceContext* _context;
    private readonly int _width;
    private readonly int _height;
    private readonly HdrHighlights _highlights;
    private ID3D11Texture2D* _desktop;
    private ID3D11ShaderResourceView* _desktopView;
    private ID3D11Texture2D* _picture;
    private ID3D11UnorderedAccessView* _pictureView;
    private ID3D11Buffer* _settings;
    private ID3D11ComputeShader* _clipShader;
    private ID3D11ComputeShader* _measureShader;
    private ID3D11ComputeShader* _smoothShader;
    private ID3D11ComputeShader* _compressShader;
    private ID3D11Buffer* _state;
    private ID3D11UnorderedAccessView* _stateView;
    private ID3D11Buffer* _stateCopy;
    private TimeSpan? _lastTime;

    /// <summary>
    /// Sets up the conversion of <paramref name="width"/> x <paramref name="height"/> pictures on a
    /// device of feature level 11.0 or later, with highlights compressed or clipped.
    /// </summary>
    public HdrToSdrConverter(ID3D11Device* device, ID3D11DeviceContext* context, int width, int height, HdrHighlights highlights = HdrHighlights.Compress)
    {
        _context = context;
        _width = width;
        _height = height;
        _highlights = highlights;

        try
        {
            if (highlights == HdrHighlights.Clip)
            {
                _clipShader = CreateShader(device, s_clipBytecode.Value);
            }
            else
            {
                _measureShader = CreateShader(device, s_measureBytecode.Value);
                _smoothShader = CreateShader(device, s_smoothBytecode.Value);
                _compressShader = CreateShader(device, s_compressBytecode.Value);
                CreateState(device);
            }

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
            // Read by a shader too, where a stream composes its picture on the GPU (GpuComposer).
            picture.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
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

    /// <summary>
    /// Whether the peak the highlights are compressed for was still moving towards the last
    /// converted image's own after <see cref="Convert"/>: converting the same image again, a moment
    /// later, gives a different picture. A still screen is converted again until this is false, so
    /// that it ends up as it should be (SDR content exact once HDR content has gone). Never waits for
    /// the GPU: if it has not got that far yet, the answer is true. Always false with
    /// <see cref="HdrHighlights.Clip"/>, and before the first <see cref="Convert"/>.
    /// </summary>
    public bool Settling
    {
        get
        {
            if (_stateCopy is null || _lastTime is null)
            {
                return false;
            }

            D3D11_MAPPED_SUBRESOURCE mapped = default;
            if (_context->Map((ID3D11Resource*)_stateCopy, 0, D3D11_MAP.D3D11_MAP_READ, (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped).FAILED)
            {
                return true; // still drawing
            }

            try
            {
                return *(uint*)((byte*)mapped.pData + SettlingOffset) != 0;
            }
            finally
            {
                _context->Unmap((ID3D11Resource*)_stateCopy, 0);
            }
        }
    }

    /// <summary>Copies a desktop image (R16G16B16A16 float, the converter's size) in, to be converted by <see cref="Convert"/>.</summary>
    public void Load(ID3D11Texture2D* desktopTexture) => _context->CopyResource((ID3D11Resource*)_desktop, (ID3D11Resource*)desktopTexture);

    /// <summary>
    /// Converts the last loaded image into <see cref="Picture"/>, with SDR white at
    /// <paramref name="whiteLevel"/> nits. <paramref name="time"/> is when, on any clock that only
    /// goes forward: the peak highlights are compressed for follows the images' own at a pace set by
    /// the time between them.
    /// </summary>
    public void Convert(double whiteLevel, TimeSpan time)
    {
        double seconds = _lastTime is { } last ? Math.Max((time - last).TotalSeconds, 0) : 0;
        _lastTime = time;

        float* settings = stackalloc float[4] { (float)(DisplayConfig.ScRgbWhiteNits / whiteLevel), (float)seconds, 0, 0 };
        _context->UpdateSubresource((ID3D11Resource*)_settings, 0, null, settings, 0, 0);

        ID3D11Buffer* constants = _settings;
        ID3D11ShaderResourceView* input = _desktopView;
        ID3D11UnorderedAccessView** outputs = stackalloc ID3D11UnorderedAccessView*[2] { _pictureView, _stateView };
        uint groupsX = (uint)((_width + ThreadGroupSize - 1) / ThreadGroupSize);
        uint groupsY = (uint)((_height + ThreadGroupSize - 1) / ThreadGroupSize);

        _context->CSSetConstantBuffers(0, 1, &constants);
        _context->CSSetShaderResources(0, 1, &input);
        if (_highlights == HdrHighlights.Clip)
        {
            _context->CSSetUnorderedAccessViews(0, 1, outputs, null);
            _context->CSSetShader(_clipShader, null, 0);
            _context->Dispatch(groupsX, groupsY, 1);
        }
        else
        {
            // Direct3D 11 finishes each dispatch's writes to the state before the next reads it.
            _context->CSSetUnorderedAccessViews(0, 2, outputs, null);
            _context->CSSetShader(_measureShader, null, 0);
            _context->Dispatch((uint)((_width + MeasureGroupSize - 1) / MeasureGroupSize), (uint)((_height + MeasureGroupSize - 1) / MeasureGroupSize), 1);
            _context->CSSetShader(_smoothShader, null, 0);
            _context->Dispatch(1, 1, 1);
            _context->CSSetShader(_compressShader, null, 0);
            _context->Dispatch(groupsX, groupsY, 1);
        }

        // Unbound, the textures can be copied to and from freely.
        input = null;
        outputs[0] = null;
        outputs[1] = null;
        _context->CSSetUnorderedAccessViews(0, 2, outputs, null);
        _context->CSSetShaderResources(0, 1, &input);

        if (_stateCopy is not null)
        {
            // For Settling, which looks without waiting.
            _context->CopyResource((ID3D11Resource*)_stateCopy, (ID3D11Resource*)_state);
        }
    }

    /// <summary>Releases the textures, views, shaders and buffers; the device context is the caller's.</summary>
    public void Dispose()
    {
        Com.Release(ref _stateCopy);
        Com.Release(ref _stateView);
        Com.Release(ref _state);
        Com.Release(ref _settings);
        Com.Release(ref _pictureView);
        Com.Release(ref _picture);
        Com.Release(ref _desktopView);
        Com.Release(ref _desktop);
        Com.Release(ref _compressShader);
        Com.Release(ref _smoothShader);
        Com.Release(ref _measureShader);
        Com.Release(ref _clipShader);
    }

    private static ID3D11ComputeShader* CreateShader(ID3D11Device* device, byte[] bytecode)
    {
        ID3D11ComputeShader* shader = null;
        fixed (byte* code = bytecode)
        {
            HResults.Check(device->CreateComputeShader(code, (nuint)bytecode.Length, null, &shader), "create the conversion shader");
        }

        return shader;
    }

    /// <summary>The tone mapping's state on the GPU, starting at zero (no peak yet), and a copy of it the CPU can read.</summary>
    private void CreateState(ID3D11Device* device)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = StateBytes,
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS,
        };
        byte* zeros = stackalloc byte[(int)StateBytes];
        new Span<byte>(zeros, (int)StateBytes).Clear();
        var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = zeros };
        ID3D11Buffer* state = null;
        HResults.Check(device->CreateBuffer(&desc, &initial, &state), "create the tone mapping state");
        _state = state;

        var viewDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
        {
            Format = DXGI_FORMAT_R32_TYPELESS,
            ViewDimension = D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_BUFFER,
        };
        viewDesc.Buffer.NumElements = StateBytes / 4;
        viewDesc.Buffer.Flags = (uint)D3D11_BUFFER_UAV_FLAG.D3D11_BUFFER_UAV_FLAG_RAW;
        ID3D11UnorderedAccessView* view = null;
        HResults.Check(device->CreateUnorderedAccessView((ID3D11Resource*)_state, &viewDesc, &view), "create the tone mapping state view");
        _stateView = view;

        var copyDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = StateBytes,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Buffer* copy = null;
        HResults.Check(device->CreateBuffer(&copyDesc, null, &copy), "create the tone mapping state copy");
        _stateCopy = copy;
    }
}
